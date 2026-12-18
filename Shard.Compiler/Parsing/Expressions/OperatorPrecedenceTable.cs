namespace Shard.Compiler.Parsing.Expressions;

public sealed class OperatorPrecedenceTable : IOperatorPrecedenceTable
{
    private static readonly Dictionary<TokenKind, int> Precedences = new()
    {
        [TokenKind.Elvis] = 10,
        [TokenKind.OrOr] = 20,
        [TokenKind.AndAnd] = 30,
        [TokenKind.EqualsEqualsEquals] = 40,
        [TokenKind.EqualsEquals] = 40,
        [TokenKind.BangEqualsEquals] = 40,
        [TokenKind.BangEquals] = 40,
        [TokenKind.Less] = 50,
        [TokenKind.LessEquals] = 50,
        [TokenKind.Greater] = 50,
        [TokenKind.GreaterEquals] = 50,
        [TokenKind.Range] = 60,
        [TokenKind.Plus] = 70,
        [TokenKind.Minus] = 70,
        [TokenKind.Star] = 80,
        [TokenKind.Slash] = 80,
        [TokenKind.Percent] = 80,
    };

    public int GetBinaryPrecedence(TokenKind kind) => Precedences.GetValueOrDefault(kind);

    public bool IsRightAssociative(TokenKind kind) => kind == TokenKind.Elvis;
}
