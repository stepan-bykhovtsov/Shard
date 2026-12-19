using System.Text.RegularExpressions;

namespace Shard.SysTests;

/// <summary>
/// Parses standardized compiler diagnostic lines and standardized runtime panic output.
/// </summary>
public static partial class DiagnosticParser
{
    public const int DefaultPanicExitCode = 101;
    private const string PanicPrefix = "panic: ";

    [GeneratedRegex(@"^(?<sev>error|warning)\[(?<code>[A-Z][A-Z0-9_]*)\]: (?<loc>.+?): (?<msg>.*)$")]
    private static partial Regex DiagnosticLineRegex();

    public static IReadOnlyList<ParsedDiagnostic> ParseDiagnostics(string stderr)
    {
        var result = new List<ParsedDiagnostic>();
        foreach (string line in SplitNormalizedLines(stderr))
        {
            if (line.Length == 0)
                continue;

            var match = DiagnosticLineRegex().Match(line);
            if (!match.Success)
                continue;

            string loc = match.Groups["loc"].Value;
            var (file, lineNo, colNo) = ParseLocation(loc);
            result.Add(new ParsedDiagnostic(
                Severity: match.Groups["sev"].Value,
                Code: match.Groups["code"].Value,
                File: file,
                Line: lineNo,
                Column: colNo,
                Message: match.Groups["msg"].Value,
                RawLine: line));
        }

        return result;
    }

    public static bool TryExtractPanicMessage(string stderr, out string panicMessage)
    {
        string normalized = NormalizeLineEndings(stderr);
        int nlIndex = normalized.IndexOf('\n');
        string firstLine = nlIndex >= 0 ? normalized[..nlIndex] : normalized;

        if (firstLine.StartsWith(PanicPrefix, StringComparison.Ordinal))
        {
            panicMessage = firstLine[PanicPrefix.Length..];
            return true;
        }

        panicMessage = string.Empty;
        return false;
    }

    public static string NormalizeLineEndings(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n');

    public static string[] SplitNormalizedLines(string text)
    {
        string normalized = NormalizeLineEndings(text);
        if (normalized.Length == 0)
            return [];

        return normalized.TrimEnd('\n').Split('\n');
    }

    private static (string? File, int Line, int Column) ParseLocation(string location)
    {
        if (location == "<global>")
            return (null, 0, 0);

        int lastColon = location.LastIndexOf(':');
        if (lastColon > 1 && int.TryParse(location[(lastColon + 1)..], out int trailing))
        {
            string beforeLast = location[..lastColon];
            int prevColon = beforeLast.LastIndexOf(':');
            if (prevColon > 1 && int.TryParse(beforeLast[(prevColon + 1)..], out int lineNum))
                return (beforeLast[..prevColon].Replace('\\', '/'), lineNum, trailing);

            return (beforeLast.Replace('\\', '/'), trailing, 0);
        }

        return (location.Replace('\\', '/'), 0, 0);
    }
}
