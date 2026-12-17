using Shard.Compiler.Ast;

namespace Shard.Compiler.Parsing;

/// <summary>
/// Parses Shard top-level declarations and type/library/implementation member declarations.
/// </summary>
public interface IDeclarationParser
{
    /// <summary>
    /// Parses a single top-level declaration (<c>interface</c>, <c>library</c>, <c>data</c>, <c>fun</c>, <c>test</c>, or <c>Impl:Interface</c>).
    /// Throws <see cref="ParseException"/> if the current token cannot begin any top-level declaration.
    /// </summary>
    TopLevelDecl ParseTopLevelDecl(ITokenStream tokens);

    /// <summary>
    /// Parses a brace-delimited list of member declarations <c>{ ... }</c> shared by interfaces,
    /// libraries, named implementations, and anonymous <c>use Interface { ... }</c> blocks.
    /// </summary>
    List<MemberDecl> ParseMemberBlock(ITokenStream tokens);
}
