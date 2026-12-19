namespace Shard.Compiler.Semantics;

public enum DiagnosticSeverity
{
    Warning,
    Error
}

public sealed record Diagnostic(
    DiagnosticSeverity Severity,
    string Message,
    string? File = null,
    int Line = 0,
    int Column = 0,
    string? Code = null,
    string? RawMessage = null);
