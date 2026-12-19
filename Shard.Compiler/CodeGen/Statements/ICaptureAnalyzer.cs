using Shard.Compiler.Ast;
using Shard.Compiler.CodeGen;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Compiler.CodeGen.Statements;

/// <summary>
/// Analyzes anonymous <c>use Interface { ... }</c> implementations to discover free outer locals and capabilities
/// that must be captured as constructor parameters on the synthesized C# class.
/// </summary>
public interface ICaptureAnalyzer
{
    /// <summary>
    /// Returns the ordered, deduplicated list of outer locals and capabilities referenced by <paramref name="members"/>
    /// that are not shadowed by own members or method parameters.
    /// </summary>
    IReadOnlyList<CapturedVar> CollectCapturedVars(
        IReadOnlyList<MemberDecl> members,
        EmitterScope outerScope,
        ISymbolTable symbols);
}
