using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shard.SysTests;

public enum ExpectedOutcome
{
    Run,
    CompilePass,
    CompileFail,
    Panic
}

public enum OutputMatchMode
{
    Exact,
    Contains,
    Regex,
    Ignore
}

public enum RunMode
{
    Artifact,
    Direct
}

public sealed record DiagnosticExpectation
{
    public string? Severity { get; init; }
    public string? Code { get; init; }
    public string? File { get; init; }
    public int? Line { get; init; }
    public int? Column { get; init; }
    public string? Message { get; init; }
    public string? MessageContains { get; init; }
    public string? MessageRegex { get; init; }
}

public sealed record PanicExpectation
{
    public string? Message { get; init; }
    public string? MessageContains { get; init; }
    public string? MessageRegex { get; init; }
}

public sealed record TestManifest
{
    public string? Expect { get; init; }
    public int? ExitCode { get; init; }
    public string? Stdin { get; init; }
    public string? Stdout { get; init; }
    public string? StdoutMode { get; init; }
    public string? Stderr { get; init; }
    public string? StderrMode { get; init; }
    public JsonElement? Panic { get; init; }
    public IReadOnlyList<DiagnosticExpectation>? Errors { get; init; }
    public IReadOnlyList<DiagnosticExpectation>? Warnings { get; init; }
    public bool AllowExtraErrors { get; init; }
    public bool AllowExtraWarnings { get; init; }
    public int? TimeoutSeconds { get; init; }
    public string? Description { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtraFields { get; init; }
}

public sealed record TestCase(
    string Id,
    string Version,
    string Group,
    string Subgroup,
    string Name,
    string ProjectDir,
    ExpectedOutcome Outcome,
    int? ExpectedExitCode,
    string Stdin,
    string? ExpectedStdout,
    OutputMatchMode StdoutMode,
    string? ExpectedStderr,
    OutputMatchMode StderrMode,
    string? ExpectedPanicExactText,
    PanicExpectation? ExpectedPanic,
    IReadOnlyList<string>? ExpectedErrorLines,
    IReadOnlyList<DiagnosticExpectation> ExpectedErrors,
    bool AllowExtraErrors,
    IReadOnlyList<DiagnosticExpectation> ExpectedWarnings,
    bool AllowExtraWarnings,
    int? TimeoutSeconds,
    string? Description);

public sealed record ParsedDiagnostic(
    string Severity,
    string Code,
    string? File,
    int Line,
    int Column,
    string Message,
    string RawLine);

public sealed record ProcessResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    bool TimedOut);

public sealed record TestResult(
    TestCase TestCase,
    bool Passed,
    TimeSpan Duration,
    IReadOnlyList<string> Failures);
