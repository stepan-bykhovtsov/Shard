namespace Shard.Compiler.Parsing.Expressions;

/// <summary>
/// Provides binary operator precedence and associativity rules for Pratt expression parsing.
/// Higher integer values bind tighter.
/// </summary>
public interface IOperatorPrecedenceTable
{
    /// <summary>
    /// Returns the binding precedence for <paramref name="kind"/>, or <c>0</c> if the token is not a binary operator.
    /// </summary>
    int GetBinaryPrecedence(TokenKind kind);

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="kind"/> is right-associative (e.g. <see cref="TokenKind.Elvis"/>).
    /// </summary>
    bool IsRightAssociative(TokenKind kind);
}
