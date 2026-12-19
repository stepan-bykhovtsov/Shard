using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics;

/// <summary>
/// Top-level semantic analysis contract that validates declarations, capability flows, and type rules.
/// </summary>
public interface ISemanticAnalyzer
{
    /// <summary>
    /// Analyzes all <paramref name="units"/> against the registered symbols and returns all emitted warnings and errors.
    /// Calling <see cref="Analyze"/> on new inputs does not leak diagnostics from previous runs.
    /// </summary>
    IReadOnlyList<Diagnostic> Analyze(IReadOnlyList<CompilationUnit> units);
}

/// <summary>
/// Semantic analysis contract for expressions and expression-level capability checks.
/// </summary>
public interface IExpressionTypeAnalyzer
{
    /// <summary>
    /// Validates <paramref name="expr"/> within <paramref name="scope"/>, emits diagnostics via <paramref name="diagnostics"/>,
    /// and returns the inferred Shard type name (or <see langword="null"/> when unknown or void-like/error).
    /// </summary>
    string? Analyze(Expr expr, SemanticScope scope, IDiagnosticSink diagnostics);

    /// <summary>
    /// Verifies that every capability in <paramref name="requirements"/> is available in <paramref name="scope"/>,
    /// marking matching providers as read and reporting missing, revoked, or unassembled composite errors.
    /// </summary>
    void CheckRequiredCapabilities(
        IReadOnlyList<CapabilityRequirement> requirements,
        SemanticScope scope,
        string ownerDisplay,
        IDiagnosticSink diagnostics,
        IReadOnlyDictionary<string, ShardType>? typeMap = null);
}

/// <summary>
/// Semantic analysis contract for statements and lexical blocks.
/// </summary>
public interface IStatementAnalyzer
{
    /// <summary>
    /// Analyzes <paramref name="block"/> in a fresh child lexical scope of <paramref name="parentScope"/>.
    /// </summary>
    void AnalyzeBlock(BlockStmt block, SemanticScope parentScope, IDiagnosticSink diagnostics);

    /// <summary>
    /// Analyzes <paramref name="stmt"/> within <paramref name="scope"/>.
    /// </summary>
    void AnalyzeStatement(Stmt stmt, SemanticScope scope, IDiagnosticSink diagnostics);

    /// <summary>
    /// Analyzes a <see cref="TestNode"/> (top-level or nested) within <paramref name="parentScope"/>.
    /// </summary>
    void AnalyzeTestNode(TestNode test, SemanticScope parentScope, IDiagnosticSink diagnostics);
}

/// <summary>
/// Semantic analysis contract for functions, named implementations, and anonymous <c>use Interface { ... }</c> blocks.
/// </summary>
public interface IImplementationAnalyzer
{
    /// <summary>
    /// Validates a function declaration (parameters, <c>with</c> capabilities, and body) in a child of <paramref name="parentScope"/>.
    /// </summary>
    void AnalyzeFunction(FunctionDecl function, SemanticScope parentScope, IDiagnosticSink diagnostics);

    /// <summary>
    /// Validates a named <c>Impl:Interface</c> declaration including constructor parameters, <c>uses</c> capabilities,
    /// fields, delegations, and interface method completeness.
    /// </summary>
    void AnalyzeImplementation(ImplementationDecl implementation, IDiagnosticSink diagnostics);

    /// <summary>
    /// Validates member declarations against <paramref name="interfaceName"/> (shared by named and anonymous implementations).
    /// </summary>
    void AnalyzeMembers(
        string implDisplayName,
        string interfaceName,
        IReadOnlyList<MemberDecl> members,
        SemanticScope memberScope,
        IDiagnosticSink diagnostics);

    /// <summary>
    /// Activates declared <c>with</c> or <c>uses</c> capabilities into <paramref name="scope"/>,
    /// rejecting libraries and unknown interfaces.
    /// </summary>
    void ActivateDeclaredCapabilities(
        IReadOnlyList<CapabilityRequirement> capabilities,
        SemanticScope scope,
        string clauseName,
        IDiagnosticSink diagnostics);
}

/// <summary>
/// Context-aware diagnostic collector passed through semantic analysis components.
/// </summary>
public interface IDiagnosticSink
{
    /// <summary>
    /// Current human-readable declaration context (e.g. <c>file.shard -&gt; main</c>).
    /// </summary>
    string CurrentContext { get; set; }

    /// <summary>
    /// Current 1-based source line within the active file, or <c>0</c> if unavailable.
    /// </summary>
    int CurrentLine { get => 0; set { } }

    /// <summary>
    /// Records an error diagnostic prefixed with <see cref="CurrentContext"/>.
    /// </summary>
    void Error(string message);

    /// <summary>
    /// Records a warning diagnostic prefixed with <see cref="CurrentContext"/>.
    /// </summary>
    void Warning(string message);
}
