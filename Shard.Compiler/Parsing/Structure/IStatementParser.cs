using Shard.Compiler.Ast;
using Shard.Compiler.Parsing;

namespace Shard.Compiler.Parsing.Structure;

/// <summary>
/// Parses Shard statements and code blocks.
/// </summary>
public interface IStatementParser
{
    /// <summary>
    /// Parses a brace-delimited block statement <c>{ ... }</c>.
    /// Throws <see cref="ParseException"/> if opening or closing braces are missing.
    /// </summary>
    BlockStmt ParseBlock(ITokenStream tokens);

    /// <summary>
    /// Parses a single statement including control flow, declarations, capability directives, or expression statements,
    /// and consumes/verifies its statement terminator where required.
    /// </summary>
    Stmt ParseStatement(ITokenStream tokens);

    /// <summary>
    /// Parses a <c>val</c> or <c>var</c> declaration without consuming the trailing statement terminator,
    /// allowing reuse inside both regular statements and class/implementation member lists.
    /// </summary>
    VarDeclStmt ParseValVarDecl(ITokenStream tokens);

    /// <summary>
    /// Parses a brace-delimited member declaration block for anonymous interface implementations.
    /// </summary>
    List<MemberDecl> ParseMemberBlock(ITokenStream tokens) =>
        throw new InvalidOperationException("Declaration parser is required to parse anonymous implementation blocks.");

    /// <summary>
    /// Parses a <c>test</c> node (named block, named expression, or unnamed expression).
    /// </summary>
    TestNode ParseTestNode(ITokenStream tokens);
}
