namespace Shard.Compiler.Parsing;

public sealed class TokenStream : ITokenStream
{
    private readonly IReadOnlyList<Token> _tokens;
    private readonly string? _sourceText;
    private int _pos;

    public TokenStream(IReadOnlyList<Token> tokens, string? sourceText = null)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        if (tokens.Count == 0)
            throw new ArgumentException("Token list must not be empty.", nameof(tokens));

        _tokens = tokens;
        _sourceText = sourceText;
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

    public string SliceSource(Token first, Token last)
    {
        if (_sourceText is not null)
        {
            int start = Math.Clamp(first.Span.Offset, 0, _sourceText.Length);
            int end = Math.Clamp(last.Span.Offset + last.Span.Length, start, _sourceText.Length);
            return _sourceText[start..end];
        }

        // Fallback when TokenStream was constructed without sourceText
        int firstIdx = -1;
        int lastIdx = -1;
        for (int i = 0; i < _tokens.Count; i++)
        {
            if (ReferenceEquals(_tokens[i], first)) firstIdx = i;
            if (ReferenceEquals(_tokens[i], last)) { lastIdx = i; break; }
        }
        if (firstIdx < 0 || lastIdx < firstIdx)
            return first.Lexeme;

        var parts = new List<string>(lastIdx - firstIdx + 1);
        for (int i = firstIdx; i <= lastIdx; i++)
        {
            if (_tokens[i].Kind != TokenKind.NewLine)
                parts.Add(_tokens[i].Lexeme);
        }
        return string.Join(" ", parts);
    }
}
