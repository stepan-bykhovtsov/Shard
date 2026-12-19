using System.Text.Json;

namespace Shard.SysTests;

/// <summary>
/// Discovers system test projects under <c>sys_tests/&lt;version&gt;/&lt;group&gt;/&lt;subgroup&gt;/&lt;test&gt;/</c>.
/// </summary>
public static class TestDiscovery
{
    private const string ManifestFileName = "test.json";
    private const string StdinFileName = "stdin.txt";
    private const string StdoutFileName = "stdout.txt";
    private const string StderrFileName = "stderr.txt";
    private const string ErrorsFileName = "errors.txt";
    private const string PanicFileName = "panic.txt";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static IReadOnlyList<TestCase> Discover(string rootDir, string? filter = null)
    {
        string fullRoot = Path.GetFullPath(rootDir);
        if (!Directory.Exists(fullRoot))
            throw new DirectoryNotFoundException($"System tests directory not found: {fullRoot}");

        var cases = new List<TestCase>();
        foreach (string versionDir in GetSortedSubdirectories(fullRoot))
        {
            string version = Path.GetFileName(versionDir);
            foreach (string groupDir in GetSortedSubdirectories(versionDir))
            {
                string group = Path.GetFileName(groupDir);
                foreach (string subgroupDir in GetSortedSubdirectories(groupDir))
                {
                    string subgroup = Path.GetFileName(subgroupDir);
                    foreach (string testDir in GetSortedSubdirectories(subgroupDir))
                    {
                        string testName = Path.GetFileName(testDir);
                        string id = $"{version}/{group}/{subgroup}/{testName}";
                        if (!MatchesFilter(id, filter))
                            continue;

                        cases.Add(LoadTestCase(id, version, group, subgroup, testName, testDir));
                    }
                }
            }
        }

        return cases;
    }

    private static IEnumerable<string> GetSortedSubdirectories(string parentDir) =>
        Directory.GetDirectories(parentDir)
            .Where(d => !Path.GetFileName(d).StartsWith('.'))
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);

    private static bool MatchesFilter(string id, string? filter) =>
        string.IsNullOrWhiteSpace(filter) || id.Contains(filter, StringComparison.OrdinalIgnoreCase);

    private static TestCase LoadTestCase(
        string id,
        string version,
        string group,
        string subgroup,
        string testName,
        string testDir)
    {
        string manifestPath = Path.Combine(testDir, ManifestFileName);
        TestManifest? manifest = File.Exists(manifestPath)
            ? ParseManifest(manifestPath, id)
            : null;

        string? stdinSidecar = ReadOptionalText(testDir, StdinFileName);
        string? stdoutSidecar = ReadOptionalText(testDir, StdoutFileName);
        string? stderrSidecar = ReadOptionalText(testDir, StderrFileName);
        string? errorsSidecar = ReadOptionalText(testDir, ErrorsFileName);
        string? panicSidecar = ReadOptionalText(testDir, PanicFileName);

        ValidateNoDuplicates(id, manifest, stdinSidecar, stdoutSidecar, stderrSidecar, errorsSidecar, panicSidecar);

        ExpectedOutcome outcome = ResolveOutcome(id, manifest, errorsSidecar, panicSidecar);
        string stdin = manifest?.Stdin is not null
            ? DiagnosticParser.NormalizeLineEndings(manifest.Stdin)
            : stdinSidecar ?? string.Empty;

        string? expectedStdout = manifest?.Stdout is not null
            ? DiagnosticParser.NormalizeLineEndings(manifest.Stdout)
            : stdoutSidecar;
        OutputMatchMode stdoutMode = ResolveStdoutMode(id, outcome, manifest?.StdoutMode, expectedStdout);

        string? expectedStderr = manifest?.Stderr is not null
            ? DiagnosticParser.NormalizeLineEndings(manifest.Stderr)
            : stderrSidecar;
        OutputMatchMode stderrMode = ResolveStderrMode(id, outcome, manifest?.StderrMode, expectedStderr);

        var (panicExactText, panicExpectation) = ResolvePanic(id, manifest?.Panic, panicSidecar);
        IReadOnlyList<string>? expectedErrorLines = errorsSidecar is not null
            ? DiagnosticParser.SplitNormalizedLines(errorsSidecar).Where(l => l.Length > 0).ToList()
            : null;

        int? expectedExitCode = outcome switch
        {
            ExpectedOutcome.Run => manifest?.ExitCode ?? 0,
            ExpectedOutcome.Panic => manifest?.ExitCode ?? DiagnosticParser.DefaultPanicExitCode,
            _ => manifest?.ExitCode
        };

        ValidateExpectationConsistency(id, outcome, expectedErrorLines, manifest?.Errors, panicExactText, panicExpectation);

        return new TestCase(
            Id: id,
            Version: version,
            Group: group,
            Subgroup: subgroup,
            Name: testName,
            ProjectDir: testDir,
            Outcome: outcome,
            ExpectedExitCode: expectedExitCode,
            Stdin: stdin,
            ExpectedStdout: expectedStdout,
            StdoutMode: stdoutMode,
            ExpectedStderr: expectedStderr,
            StderrMode: stderrMode,
            ExpectedPanicExactText: panicExactText,
            ExpectedPanic: panicExpectation,
            ExpectedErrorLines: expectedErrorLines,
            ExpectedErrors: manifest?.Errors ?? [],
            AllowExtraErrors: manifest?.AllowExtraErrors ?? false,
            ExpectedWarnings: manifest?.Warnings ?? [],
            AllowExtraWarnings: manifest?.AllowExtraWarnings ?? false,
            TimeoutSeconds: manifest?.TimeoutSeconds,
            Description: manifest?.Description);
    }

    private static TestManifest ParseManifest(string manifestPath, string testId)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<TestManifest>(File.ReadAllText(manifestPath), JsonOptions);
            if (manifest is null)
                throw new InvalidDataException($"Test manifest '{manifestPath}' deserialized to null.");

            if (manifest.ExtraFields is { Count: > 0 })
            {
                string unknown = string.Join(", ", manifest.ExtraFields.Keys);
                throw new InvalidDataException($"Test '{testId}' has unknown field(s) in {ManifestFileName}: {unknown}");
            }

            return manifest;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Test '{testId}' has invalid JSON in {ManifestFileName}: {ex.Message}", ex);
        }
    }

    private static void ValidateNoDuplicates(
        string id,
        TestManifest? manifest,
        string? stdinSidecar,
        string? stdoutSidecar,
        string? stderrSidecar,
        string? errorsSidecar,
        string? panicSidecar)
    {
        if (manifest?.Stdin is not null && stdinSidecar is not null)
            throw new InvalidDataException($"Test '{id}' specifies both 'stdin' in {ManifestFileName} and {StdinFileName}.");
        if (manifest?.Stdout is not null && stdoutSidecar is not null)
            throw new InvalidDataException($"Test '{id}' specifies both 'stdout' in {ManifestFileName} and {StdoutFileName}.");
        if (manifest?.Stderr is not null && stderrSidecar is not null)
            throw new InvalidDataException($"Test '{id}' specifies both 'stderr' in {ManifestFileName} and {StderrFileName}.");
        if (manifest?.Errors is { Count: > 0 } && errorsSidecar is not null)
            throw new InvalidDataException($"Test '{id}' specifies both 'errors' in {ManifestFileName} and {ErrorsFileName}.");
        if (manifest?.Panic is not null && panicSidecar is not null)
            throw new InvalidDataException($"Test '{id}' specifies both 'panic' in {ManifestFileName} and {PanicFileName}.");
    }

    private static ExpectedOutcome ResolveOutcome(
        string id,
        TestManifest? manifest,
        string? errorsSidecar,
        string? panicSidecar)
    {
        if (manifest?.Expect is { } raw)
        {
            return raw.Trim().ToLowerInvariant() switch
            {
                "run" => ExpectedOutcome.Run,
                "compile_pass" => ExpectedOutcome.CompilePass,
                "compile_fail" => ExpectedOutcome.CompileFail,
                "panic" => ExpectedOutcome.Panic,
                _ => throw new InvalidDataException(
                    $"Test '{id}' has unknown 'expect' value '{raw}'. Expected one of: run, compile_pass, compile_fail, panic.")
            };
        }

        if (errorsSidecar is not null || manifest?.Errors is { Count: > 0 })
            return ExpectedOutcome.CompileFail;
        if (panicSidecar is not null || manifest?.Panic is not null)
            return ExpectedOutcome.Panic;

        return ExpectedOutcome.Run;
    }

    private static OutputMatchMode ResolveStdoutMode(
        string id,
        ExpectedOutcome outcome,
        string? rawMode,
        string? expectedStdout)
    {
        if (rawMode is not null)
            return ParseMatchMode(id, "stdoutMode", rawMode);

        if (expectedStdout is not null)
            return OutputMatchMode.Exact;

        return outcome == ExpectedOutcome.Panic ? OutputMatchMode.Ignore : OutputMatchMode.Exact;
    }

    private static OutputMatchMode ResolveStderrMode(
        string id,
        ExpectedOutcome outcome,
        string? rawMode,
        string? expectedStderr)
    {
        if (rawMode is not null)
            return ParseMatchMode(id, "stderrMode", rawMode);

        if (expectedStderr is not null)
            return OutputMatchMode.Exact;

        return outcome == ExpectedOutcome.Run ? OutputMatchMode.Exact : OutputMatchMode.Ignore;
    }

    private static OutputMatchMode ParseMatchMode(string id, string fieldName, string rawMode) =>
        rawMode.Trim().ToLowerInvariant() switch
        {
            "exact" => OutputMatchMode.Exact,
            "contains" => OutputMatchMode.Contains,
            "regex" => OutputMatchMode.Regex,
            "ignore" => OutputMatchMode.Ignore,
            _ => throw new InvalidDataException(
                $"Test '{id}' has unknown '{fieldName}' value '{rawMode}'. Expected one of: exact, contains, regex, ignore.")
        };

    private static (string? ExactText, PanicExpectation? Expectation) ResolvePanic(
        string id,
        JsonElement? manifestPanic,
        string? panicSidecar)
    {
        if (panicSidecar is not null)
            return (panicSidecar, null);

        if (manifestPanic is not { } elem)
            return (null, null);

        if (elem.ValueKind == JsonValueKind.String)
            return (null, new PanicExpectation { Message = elem.GetString() });

        if (elem.ValueKind == JsonValueKind.Object)
        {
            var expectation = elem.Deserialize<PanicExpectation>(JsonOptions)
                ?? throw new InvalidDataException($"Test '{id}' has invalid 'panic' object in {ManifestFileName}.");
            return (null, expectation);
        }

        throw new InvalidDataException($"Test '{id}' has invalid 'panic' value in {ManifestFileName}. Expected string or object.");
    }

    private static void ValidateExpectationConsistency(
        string id,
        ExpectedOutcome outcome,
        IReadOnlyList<string>? expectedErrorLines,
        IReadOnlyList<DiagnosticExpectation>? expectedErrors,
        string? panicExactText,
        PanicExpectation? panicExpectation)
    {
        if (outcome == ExpectedOutcome.CompileFail && expectedErrorLines is null && expectedErrors is not { Count: > 0 })
            throw new InvalidDataException($"Test '{id}' has expect='compile_fail' but defines neither '{ErrorsFileName}' nor 'errors'.");

        if (outcome == ExpectedOutcome.Panic && panicExactText is null && panicExpectation is null)
            throw new InvalidDataException($"Test '{id}' has expect='panic' but defines neither '{PanicFileName}' nor 'panic'.");
    }

    private static string? ReadOptionalText(string dir, string fileName)
    {
        string path = Path.Combine(dir, fileName);
        return File.Exists(path)
            ? DiagnosticParser.NormalizeLineEndings(File.ReadAllText(path))
            : null;
    }
}
