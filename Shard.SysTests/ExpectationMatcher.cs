using System.Text.RegularExpressions;

namespace Shard.SysTests;

/// <summary>
/// Compares actual compiler/program results against <see cref="TestCase"/> expectations.
/// </summary>
public static class ExpectationMatcher
{
    public static List<string> MatchBuildOnly(TestCase test, ProcessResult buildResult)
    {
        var failures = new List<string>();
        if (buildResult.TimedOut)
        {
            failures.Add("Build timed out.");
            return failures;
        }

        var diagnostics = DiagnosticParser.ParseDiagnostics(buildResult.Stderr);

        if (test.Outcome == ExpectedOutcome.CompileFail)
        {
            if (buildResult.ExitCode == 0)
                failures.Add("Expected compilation failure (non-zero exit code), but build succeeded with exit code 0.");

            MatchDiagnostics(failures, diagnostics, test.ExpectedErrorLines, test.ExpectedErrors, "error", test.AllowExtraErrors);
            if (test.ExpectedWarnings.Count > 0)
                MatchDiagnostics(failures, diagnostics, null, test.ExpectedWarnings, "warning", test.AllowExtraWarnings);

            return failures;
        }

        if (buildResult.ExitCode != 0)
        {
            failures.Add($"Expected build success (exit code 0), got exit code {buildResult.ExitCode}.");
            if (!string.IsNullOrWhiteSpace(buildResult.Stderr))
                failures.Add($"Build stderr:\n{Indent(DiagnosticParser.NormalizeLineEndings(buildResult.Stderr))}");
            return failures;
        }

        if (test.ExpectedWarnings.Count > 0)
            MatchDiagnostics(failures, diagnostics, null, test.ExpectedWarnings, "warning", test.AllowExtraWarnings);

        if (test.ExpectedStderr is not null)
            MatchOutput(failures, "stderr", buildResult.Stderr, test.ExpectedStderr, test.StderrMode);

        return failures;
    }

    public static List<string> MatchRun(TestCase test, ProcessResult runResult)
    {
        var failures = new List<string>();
        if (runResult.TimedOut)
        {
            failures.Add("Program execution timed out.");
            return failures;
        }

        int expectedExit = test.ExpectedExitCode ?? (test.Outcome == ExpectedOutcome.Panic ? DiagnosticParser.DefaultPanicExitCode : 0);
        if (runResult.ExitCode != expectedExit)
            failures.Add($"Expected exit code {expectedExit}, got {runResult.ExitCode}.");

        if (test.StdoutMode != OutputMatchMode.Ignore)
            MatchOutput(failures, "stdout", runResult.Stdout, test.ExpectedStdout ?? string.Empty, test.StdoutMode);

        if (test.Outcome == ExpectedOutcome.Panic)
        {
            MatchPanic(failures, test, runResult.Stderr);
        }
        else if (test.StderrMode != OutputMatchMode.Ignore)
        {
            MatchOutput(failures, "stderr", runResult.Stderr, test.ExpectedStderr ?? string.Empty, test.StderrMode);
        }

        return failures;
    }

    private static void MatchOutput(
        List<string> failures,
        string streamName,
        string actualRaw,
        string expectedRaw,
        OutputMatchMode mode)
    {
        string actual = DiagnosticParser.NormalizeLineEndings(actualRaw);
        string expected = DiagnosticParser.NormalizeLineEndings(expectedRaw);

        switch (mode)
        {
            case OutputMatchMode.Exact:
                if (!string.Equals(actual, expected, StringComparison.Ordinal))
                {
                    failures.Add(
                        $"{streamName} mismatch (exact).\n  Expected:\n{Indent(FormatVisible(expected))}\n  Actual:\n{Indent(FormatVisible(actual))}");
                }
                break;

            case OutputMatchMode.Contains:
                if (!actual.Contains(expected, StringComparison.Ordinal))
                {
                    failures.Add(
                        $"{streamName} mismatch (expected to contain substring).\n  Expected substring:\n{Indent(FormatVisible(expected))}\n  Actual:\n{Indent(FormatVisible(actual))}");
                }
                break;

            case OutputMatchMode.Regex:
                if (!Regex.IsMatch(actual, expected, RegexOptions.CultureInvariant))
                {
                    failures.Add(
                        $"{streamName} mismatch (expected to match regex).\n  Pattern:\n{Indent(expected)}\n  Actual:\n{Indent(FormatVisible(actual))}");
                }
                break;
        }
    }

    private static void MatchPanic(List<string> failures, TestCase test, string actualStderrRaw)
    {
        string actualStderr = DiagnosticParser.NormalizeLineEndings(actualStderrRaw);

        if (test.ExpectedPanicExactText is not null)
        {
            string expected = DiagnosticParser.NormalizeLineEndings(test.ExpectedPanicExactText);
            if (!string.Equals(actualStderr, expected, StringComparison.Ordinal))
            {
                failures.Add(
                    $"panic stderr mismatch (exact).\n  Expected:\n{Indent(FormatVisible(expected))}\n  Actual:\n{Indent(FormatVisible(actualStderr))}");
            }
            return;
        }

        if (!DiagnosticParser.TryExtractPanicMessage(actualStderr, out string panicMessage))
        {
            failures.Add(
                $"Expected standardized panic line starting with 'panic: ' on stderr.\n  Actual stderr:\n{Indent(FormatVisible(actualStderr))}");
            return;
        }

        var expectation = test.ExpectedPanic!;
        if (expectation.Message is not null && !string.Equals(panicMessage, expectation.Message, StringComparison.Ordinal))
            failures.Add($"Panic message mismatch. Expected '{expectation.Message}', got '{panicMessage}'.");

        if (expectation.MessageContains is not null && !panicMessage.Contains(expectation.MessageContains, StringComparison.Ordinal))
            failures.Add($"Panic message '{panicMessage}' does not contain '{expectation.MessageContains}'.");

        if (expectation.MessageRegex is not null && !Regex.IsMatch(panicMessage, expectation.MessageRegex, RegexOptions.CultureInvariant))
            failures.Add($"Panic message '{panicMessage}' does not match regex '{expectation.MessageRegex}'.");
    }

    private static void MatchDiagnostics(
        List<string> failures,
        IReadOnlyList<ParsedDiagnostic> allDiagnostics,
        IReadOnlyList<string>? exactLines,
        IReadOnlyList<DiagnosticExpectation> structured,
        string defaultSeverity,
        bool allowExtra)
    {
        var actual = allDiagnostics
            .Where(d => string.Equals(d.Severity, defaultSeverity, StringComparison.Ordinal))
            .ToList();

        if (exactLines is not null)
        {
            var actualLines = actual.Select(d => d.RawLine).ToList();
            if (!actualLines.SequenceEqual(exactLines, StringComparer.Ordinal))
            {
                failures.Add(
                    $"Standardized {defaultSeverity} diagnostics mismatch.\n  Expected:\n{Indent(string.Join('\n', exactLines))}\n  Actual:\n{Indent(actualLines.Count > 0 ? string.Join('\n', actualLines) : "<none>")}");
            }
            return;
        }

        var remaining = new List<ParsedDiagnostic>(actual);
        foreach (var expected in structured)
        {
            string expectedSeverity = (expected.Severity ?? defaultSeverity).Trim().ToLowerInvariant();
            int matchIdx = remaining.FindIndex(d => MatchesDiagnostic(d, expected, expectedSeverity));
            if (matchIdx < 0)
            {
                string actualDump = actual.Count > 0
                    ? string.Join('\n', actual.Select(d => d.RawLine))
                    : "<none>";
                failures.Add(
                    $"Missing expected {expectedSeverity} diagnostic ({DescribeExpectation(expected)}).\n  Actual diagnostics:\n{Indent(actualDump)}");
            }
            else
            {
                remaining.RemoveAt(matchIdx);
            }
        }

        if (!allowExtra && remaining.Count > 0)
        {
            failures.Add(
                $"Unexpected extra {defaultSeverity} diagnostic(s):\n{Indent(string.Join('\n', remaining.Select(d => d.RawLine)))}");
        }
    }

    private static bool MatchesDiagnostic(ParsedDiagnostic actual, DiagnosticExpectation expected, string expectedSeverity)
    {
        if (!string.Equals(actual.Severity, expectedSeverity, StringComparison.Ordinal))
            return false;
        if (expected.Code is not null && !string.Equals(actual.Code, expected.Code, StringComparison.Ordinal))
            return false;
        if (expected.File is not null && !string.Equals(actual.File, expected.File.Replace('\\', '/'), StringComparison.Ordinal))
            return false;
        if (expected.Line is not null && actual.Line != expected.Line.Value)
            return false;
        if (expected.Column is not null && actual.Column != expected.Column.Value)
            return false;
        if (expected.Message is not null && !string.Equals(actual.Message, expected.Message, StringComparison.Ordinal))
            return false;
        if (expected.MessageContains is not null && !actual.Message.Contains(expected.MessageContains, StringComparison.Ordinal))
            return false;
        if (expected.MessageRegex is not null && !Regex.IsMatch(actual.Message, expected.MessageRegex, RegexOptions.CultureInvariant))
            return false;

        return true;
    }

    private static string DescribeExpectation(DiagnosticExpectation e)
    {
        var parts = new List<string>();
        if (e.Code is not null) parts.Add($"code={e.Code}");
        if (e.File is not null) parts.Add($"file={e.File}");
        if (e.Line is not null) parts.Add($"line={e.Line}");
        if (e.Column is not null) parts.Add($"col={e.Column}");
        if (e.Message is not null) parts.Add($"message='{e.Message}'");
        if (e.MessageContains is not null) parts.Add($"contains='{e.MessageContains}'");
        if (e.MessageRegex is not null) parts.Add($"regex='{e.MessageRegex}'");
        return string.Join(", ", parts);
    }

    private static string FormatVisible(string text) =>
        text.Length == 0 ? "<empty>" : text;

    private static string Indent(string text) =>
        string.Join('\n', text.Split('\n').Select(line => "    " + line));
}
