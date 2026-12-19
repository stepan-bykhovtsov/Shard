using Shard.Compiler;
using Shard.Compiler.Semantics;

namespace Shard.Cli;

/// <summary>
/// Formats compiler diagnostics, parse errors, and CLI errors using the standardized single-line format:
/// <c>severity[CODE]: location: message</c>.
/// </summary>
internal static class DiagnosticFormatter
{
    public const string ParseErrorCode = "E_PARSE";
    public const string CompileErrorCode = "E_COMPILE";
    public const string CompileWarningCode = "W_COMPILE";
    public const string BuildErrorCode = "E_BUILD";
    public const string IoErrorCode = "E_IO";
    public const string NoSourcesErrorCode = "E_NO_SOURCES";
    public const string NoEntryErrorCode = "E_NO_ENTRY";
    public const string UsageErrorCode = "E_USAGE";

    public static string Format(Diagnostic diagnostic)
    {
        string severity = diagnostic.Severity == DiagnosticSeverity.Warning ? "warning" : "error";
        string code = diagnostic.Code ?? (diagnostic.Severity == DiagnosticSeverity.Warning ? CompileWarningCode : CompileErrorCode);
        string location = FormatLocation(diagnostic.File, diagnostic.Line, diagnostic.Column);
        string message = NormalizeMessage(diagnostic.RawMessage ?? diagnostic.Message);
        return $"{severity}[{code}]: {location}: {message}";
    }

    public static string Format(ParseException ex)
    {
        var span = ex.Token.Span;
        string location = FormatLocation(span.File, span.Line, span.Column);
        string message = NormalizeMessage(ex.RawMessage);
        return $"error[{ParseErrorCode}]: {location}: {message}";
    }

    public static string FormatError(string code, string? location, string message) =>
        $"error[{code}]: {FormatLocation(location, 0, 0)}: {NormalizeMessage(message)}";

    public static string FormatLocation(string? file, int line, int column)
    {
        if (string.IsNullOrEmpty(file))
            return "<global>";

        string normalized = file.Replace('\\', '/');
        if (line <= 0)
            return normalized;

        return column > 0
            ? $"{normalized}:{line}:{column}"
            : $"{normalized}:{line}";
    }

    public static string NormalizeMessage(string message) =>
        message.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
}
