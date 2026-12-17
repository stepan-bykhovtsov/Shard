namespace Shard.Compiler.Parsing;

public sealed class TokenStream : ITokenStream
{
    private readonly IReadOnlyList<Token> _tokens;
    private int _pos;

    public TokenStream(IReadOnlyList<Token> tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        if (tokens.Count == 0)
            throw new ArgumentException("Token list must not be empty.", nameof(tokens));

        _tokens = tokens;
    }

    public Token Peek(int offset = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        return _pos + offset < _tokens.Count ? _tokens[_pos + offset] : _tokens[^1];
    }

    public Token Previous()
    {
        if (_pos == 0)
            throw new InvalidOperationException("Cannot access Previous() before advancing.");

        return _tokens[_pos - 1];
    }

    public Token Advance()
    {
        if (_pos >= _tokens.Count)
            throw new InvalidOperationException("Cannot advance past the end of the token stream.");

        return _tokens[_pos++];
    }

    public bool Check(TokenKind kind) => Peek().Kind == kind;

    public bool Match(TokenKind kind)
    {
        if (!Check(kind)) return false;
        Advance();
        return true;
    }

    public Token Consume(TokenKind kind, string message)
    {
        if (Check(kind)) return Advance();
        throw new ParseException(message, Peek());
    }

    public void SkipNewLines()
    {
        while (Check(TokenKind.NewLine))
            Advance();
    }

    public Token PeekSkippingNewLines()
    {
        int offset = 0;
        while (Peek(offset).Kind == TokenKind.NewLine)
            offset++;
        return Peek(offset);
    }

    public bool IsStatementTerminator() =>
        Peek().Kind is TokenKind.NewLine or TokenKind.Semicolon or TokenKind.RBrace or TokenKind.EndOfFile;

    public bool IsExprTerminator() =>
        IsStatementTerminator() || Peek().Kind is TokenKind.RParen or TokenKind.RBracket or TokenKind.Comma;

    public void ExpectEndOfStatement()
    {
        if (Peek().Kind is TokenKind.NewLine or TokenKind.RBrace or TokenKind.EndOfFile)
            return;
        if (Match(TokenKind.Semicolon))
            return;

        throw new ParseException("Expected end of statement (new line, ';' or '}')", Peek());
    }
}
