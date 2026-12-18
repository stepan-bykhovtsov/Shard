using System.Text;
using Shard.Compiler.Ast;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Compiler.CodeGen;

/// <summary>
/// Top-level code generation contract producing target source code from a validated <see cref="ISymbolTable"/>.
/// </summary>
public interface ICodeEmitter
{
    /// <summary>
    /// Generates complete compilable C# source code for all interfaces, implementations, runtime shims, and functions in <paramref name="symbols"/>.
    /// Must be stateless or reset internal state on each invocation so repeated calls are idempotent.
    /// </summary>
    string Emit(ISymbolTable symbols, CompileOptions? options = null);
}

/// <summary>
/// Emits C# expressions and infers Shard expression types during code generation.
/// </summary>
public interface IExpressionEmitter
{
    /// <summary>
    /// Emits a valid C# expression string for <paramref name="expr"/> within <paramref name="scope"/>.
    /// </summary>
    string Emit(Expr expr, EmitterScope scope, ISymbolTable symbols);

    /// <summary>
    /// Infers the Shard type name of <paramref name="expr"/> within <paramref name="scope"/>,
    /// or returns <see langword="null"/> when inference is not possible.
    /// </summary>
    string? InferType(Expr expr, EmitterScope scope, ISymbolTable symbols);

    /// <summary>
    /// Resolves the C# variable expression holding the active capability for <paramref name="interfaceName"/> in <paramref name="scope"/>.
    /// Throws <see cref="InvalidOperationException"/> if the capability is missing.
    /// </summary>
    string ResolveCapabilityVar(string interfaceName, EmitterScope scope);
}

/// <summary>
/// Emits C# statements, blocks, and functions.
/// </summary>
public interface IStatementEmitter
{
    /// <summary>
    /// Emits a function or method declaration into <paramref name="output"/> with the specified indentation and modifiers.
    /// </summary>
    void EmitFunction(
        StringBuilder output,
        FunctionDecl fn,
        EmitterScope parentScope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent,
        bool isStatic,
        bool isPublic,
        string? overrideName = null);

    /// <summary>
    /// Emits a <see cref="TestNode"/> execution call into <paramref name="output"/> when emitting in test mode.
    /// </summary>
    void EmitTestNode(
        StringBuilder output,
        TestNode test,
        EmitterScope parentScope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent);

    /// <summary>
    /// Emits a brace-delimited block statement into <paramref name="output"/> in a fresh child <see cref="EmitterScope"/>.
    /// </summary>
    void EmitBlock(
        StringBuilder output,
        BlockStmt block,
        EmitterScope parentScope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent);

    /// <summary>
    /// Emits a single statement into <paramref name="output"/>.
    /// </summary>
    void EmitStatement(
        StringBuilder output,
        Stmt stmt,
        EmitterScope scope,
        ISymbolTable symbols,
        IImplementationEmitter implEmitter,
        EmissionContext context,
        int indent);
}

/// <summary>
/// Emits C# classes for named <c>Impl:Interface</c> declarations and anonymous <c>use Interface { ... }</c> blocks.
/// </summary>
public interface IImplementationEmitter
{
    /// <summary>
    /// Emits a named implementation class into <paramref name="output"/>.
    /// </summary>
    void EmitNamed(StringBuilder output, ImplementationDecl impl, ISymbolTable symbols, EmissionContext context);

    /// <summary>
    /// Synthesizes an anonymous implementation class into <paramref name="context"/> and returns its C# <c>new __AnonImpl_N(...)</c> instantiation expression.
    /// </summary>
    string EmitAnonymous(string interfaceName, IReadOnlyList<MemberDecl> members, EmitterScope outerScope, ISymbolTable symbols, EmissionContext context);
}

/// <summary>
/// Emits runtime support classes (such as <c>__RuntimeConsole</c>, <c>__RuntimeClock</c>, <c>__RuntimeSystem</c>)
/// when the corresponding STL interfaces are present in <paramref name="symbols"/>.
/// </summary>
public interface IRuntimeSupportEmitter
{
    void Emit(StringBuilder output, ISymbolTable symbols, CompileMode mode = CompileMode.Run);
}
