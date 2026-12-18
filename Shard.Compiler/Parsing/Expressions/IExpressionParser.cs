using Shard.Compiler.Ast;
using Shard.Compiler.Parsing;
using Shard.Compiler.Parsing.Structure;

namespace Shard.Compiler.Parsing.Expressions;

/// <summary>
/// Parses Shard expressions using operator precedence rules.
/// </summary>
public interface IExpressionParser
{
    /// <summary>
    /// Parses an expression with binding power strictly greater than <paramref name="minPrecedence"/>.
    /// When <paramref name="allowTrailingLambda"/> is <see langword="false"/>, a trailing <c>{ ... }</c> block
    /// is not attached as a lambda argument (used by constructs such as <c>use Interface { ... }</c>).
    /// </summary>
    Expr ParseExpression(ITokenStream tokens, IStatementParser statements, int minPrecedence = 0, bool allowTrailingLambda = true);

    /// <summary>
    /// Parses a string literal or interpolated string after its opening <see cref="TokenKind.StringStart"/> token has been consumed.
    /// </summary>
    Expr ParseStringLiteralOrInterpolated(ITokenStream tokens, IStatementParser statements);
}
