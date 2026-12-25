using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Compiler.Pipeline;

/// <summary>
/// Represents a single Shard source file passed into the compiler pipeline.
/// </summary>
public sealed record SourceFile(string FilePath, string Content);

/// <summary>
/// Result of compiling one or more <see cref="SourceFile"/>s through lexing, parsing, semantic analysis, and code generation.
/// </summary>
public sealed record CompilationOutput(
    IReadOnlyList<CompilationUnit> Units,
    ISymbolTable Symbols,
    IReadOnlyList<Diagnostic> Diagnostics,
    string? EmittedCode)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
}

/// <summary>
/// Compilation mode controlling entry point and test code emission.
/// </summary>
public enum CompileMode
{
    Run,
    Test
}

/// <summary>
/// Target backend selected for code emission.
/// </summary>
public enum CompileBackend
{
    C,
    CSharp
}

/// <summary>
/// Options controlling code generation behavior.
/// </summary>
public sealed record CompileOptions(
    CompileMode Mode = CompileMode.Run,
    CompileBackend Backend = CompileBackend.C,
    bool Release = false);

/// <summary>
/// Result returned by a backend code emitter.
/// </summary>
public sealed record EmitResult(
    string? Code,
    IReadOnlyList<Diagnostic> Diagnostics);

/// <summary>
/// Pluggable backend emitter translating a semantically validated <see cref="ISymbolTable"/> into target code.
/// </summary>
public interface IBackendEmitter
{
    CompileBackend Backend { get; }
    EmitResult Emit(ISymbolTable symbols, CompileOptions? options = null);
}

/// <summary>
/// High-level compiler pipeline orchestrating lexing, parsing, symbol registration, semantic analysis, and code emission.
/// </summary>
public interface IShardCompiler
{
    /// <summary>
    /// Parses all <paramref name="sources"/> (without running semantic analysis or code generation).
    /// Throws <see cref="ParseException"/> on the first syntactic error.
    /// </summary>
    IReadOnlyList<CompilationUnit> Parse(IReadOnlyList<SourceFile> sources);

    /// <summary>
    /// Runs the full compilation pipeline on <paramref name="sources"/>.
    /// Returns <see cref="CompilationOutput"/> with <see cref="CompilationOutput.EmittedCode"/> populated only when <see cref="CompilationOutput.HasErrors"/> is <see langword="false"/>,
    /// unless <paramref name="skipCodeGen"/> is <see langword="true"/>.
    /// </summary>
    CompilationOutput Compile(IReadOnlyList<SourceFile> sources, bool skipCodeGen = false, CompileOptions? options = null);
}
