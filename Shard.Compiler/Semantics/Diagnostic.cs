namespace Shard.Compiler.Semantics;

public enum DiagnosticSeverity
{
    Warning,
    Error
}

public sealed record Diagnostic(DiagnosticSeverity Severity, string Message);
