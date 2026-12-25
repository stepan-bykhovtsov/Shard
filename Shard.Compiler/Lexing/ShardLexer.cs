using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Shard.Compiler.Lexing;

internal sealed class LexerCursor(string source, string fileName)
{
    private int _pos;
    private int _line = 1;
    private int _col = 1;

    public string Source { get; } = source;
    public int Position => _pos;

    public bool IsAtEnd(int offset = 0) => _pos + offset >= Source.Length;
    public char Peek(int offset = 0) => IsAtEnd(offset) ? '\0' : Source[_pos + offset];

    public bool Matches(string text)
    {
        if (IsAtEnd(text.Length - 1))
            return false;

        for (int i = 0; i < text.Length; i++)
        {
            if (Source[_pos + i] != text[i])
                return false;
        }

        return true;
    }

    public char Advance()
    {
        char c = Source[_pos++];
        if (c == '\n')
        {
            _line++;
            _col = 1;
        }
        else
        {
            _col++;
        }
        return c;
    }

    public void Advance(int count)
    {
        for (int i = 0; i < count; i++)
            Advance();
    }

    public (int Line, int Column, int Offset) CapturePosition() => (_line, _col, _pos);

    public SourceSpan CreateSpan(int line, int column, int length, int offset) =>
        new(fileName, line, column, length, offset);

    public SourceSpan CurrentSpan(int length) =>
        new(fileName, _line, _col, length, _pos);
}

public sealed class ShardLexer : ILexer
{
    private static readonly (string Lexeme, TokenKind Kind)[] MultiCharOperators =
    [
        ("...", TokenKind.Ellipsis),
        ("..", TokenKind.Range),
        ("::", TokenKind.DoubleColon),
        ("?:", TokenKind.Elvis),
        ("->", TokenKind.Arrow),
        ("--", TokenKind.MinusMinus),
        ("-=", TokenKind.MinusEquals),
        ("++", TokenKind.PlusPlus),
        ("+=", TokenKind.PlusEquals),
        ("===", TokenKind.EqualsEqualsEquals),
        ("==", TokenKind.EqualsEquals),
        ("!==", TokenKind.BangEqualsEquals),
        ("!=", TokenKind.BangEquals),
        ("<=", TokenKind.LessEquals),
        (">=", TokenKind.GreaterEquals),
        ("&&", TokenKind.AndAnd),
        ("||", TokenKind.OrOr),
    ];

    private static readonly Dictionary<char, TokenKind> SingleCharTokens = new()
    {
        ['.'] = TokenKind.Dot,
        [':'] = TokenKind.Colon,
        ['?'] = TokenKind.Question,
        ['-'] = TokenKind.Minus,
        ['+'] = TokenKind.Plus,
        ['='] = TokenKind.Equals,
        ['!'] = TokenKind.Bang,
        ['<'] = TokenKind.Less,
        ['>'] = TokenKind.Greater,
        ['('] = TokenKind.LParen,
        [')'] = TokenKind.RParen,
        ['['] = TokenKind.LBracket,
        [']'] = TokenKind.RBracket,
        [';'] = TokenKind.Semicolon,
        [','] = TokenKind.Comma,
        ['#'] = TokenKind.Hash,
        ['*'] = TokenKind.Star,
        ['/'] = TokenKind.Slash,
        ['%'] = TokenKind.Percent,
        ['|'] = TokenKind.Pipe,
    };

    private readonly LexerCursor _cursor;
    private readonly Stack<(int Depth, bool IsTriple)> _interpolationStack = new();
    private bool _inStringText;
    private bool _activeStringTriple;
    private bool _expectingImportPath;
    private bool _inImportPath;

    public ShardLexer(string source, string fileName = "<input>")
    {
        ArgumentNullException.ThrowIfNull(source);
        _cursor = new LexerCursor(source, fileName ?? "<input>");
    }

    public IReadOnlyList<Token> Tokenize()
    {
        var tokens = new List<Token>();

        while (!_cursor.IsAtEnd())
        {
            if (_inStringText)
                ReadStringSegment(tokens);
            else
                ReadNextToken(tokens);
        }

        tokens.Add(new Token(TokenKind.EndOfFile, "", _cursor.CurrentSpan(0)));
        return tokens;
    }

    private void ReadNextToken(List<Token> tokens)
    {
        char c = _cursor.Peek();
        if (TryConsumeTrivia(c, tokens))
            return;

        if (TryConsumeRawString(tokens) || TryConsumeStringOrBrace(c, tokens))
        {
            _expectingImportPath = false;
            _inImportPath = false;
            return;
        }

        if (char.IsDigit(c))
        {
            _expectingImportPath = false;
            _inImportPath = false;
            tokens.Add(ReadNumber());
            return;
        }

        var token = IsIdentifierStart(c) ? ReadIdentifierOrKeyword() : ReadOperatorOrPunctuation();
        UpdateImportPathState(token.Kind);
        tokens.Add(token);
    }

    private void UpdateImportPathState(TokenKind kind)
    {
        if (kind == TokenKind.KwImport)
        {
            _expectingImportPath = true;
            _inImportPath = false;
        }
        else if (kind == TokenKind.Identifier)
        {
            if (_expectingImportPath)
            {
                _expectingImportPath = false;
                _inImportPath = true;
            }
        }
        else if (kind == TokenKind.Slash)
        {
            _expectingImportPath = false;
        }
        else
        {
            _expectingImportPath = false;
            _inImportPath = false;
        }
    }

    private bool TryConsumeTrivia(char c, List<Token> tokens)
    {
        if (c is ' ' or '\t' or '\r')
        {
            _inImportPath = false;
            _cursor.Advance();
            return true;
        }

        if (c == '\n')
        {
            _expectingImportPath = false;
            _inImportPath = false;
            ConsumeNewLine(tokens);
            return true;
        }

        return TrySkipComment(c);
    }

    private bool TrySkipComment(char c)
    {
        if (c != '/')
            return false;

        char next = _cursor.Peek(1);
        if (next == '/')
        {
            SkipLineComment();
            return true;
        }

        if (next == '*')
        {
            if (_inImportPath)
                return false;

            SkipBlockComment();
            return true;
        }

        return false;
    }

    private void ConsumeNewLine(List<Token> tokens)
    {
        var span = _cursor.CurrentSpan(1);
        _cursor.Advance();
        if (tokens.Count > 0 && tokens[^1].Kind != TokenKind.NewLine)
            tokens.Add(new Token(TokenKind.NewLine, "\\n", span));
    }

    private void SkipLineComment()
    {
        while (!_cursor.IsAtEnd() && _cursor.Peek() != '\n')
            _cursor.Advance();
    }

    private void SkipBlockComment()
    {
        _cursor.Advance(2);
        while (!_cursor.IsAtEnd())
        {
            if (_cursor.Peek() == '*' && _cursor.Peek(1) == '/')
            {
                _cursor.Advance(2);
                return;
            }

            _cursor.Advance();
        }
    }

    private bool TryConsumeStringOrBrace(char c, List<Token> tokens) => c switch
    {
        '"' => ConsumeStringStart(tokens),
        '\'' => ConsumeCharLiteral(tokens),
        '{' => ConsumeOpenBrace(tokens),
        '}' => ConsumeCloseBrace(tokens),
        _ => false
    };

    private bool ConsumeCharLiteral(List<Token> tokens)
    {
        var (startLine, startCol, startPos) = _cursor.CapturePosition();
        _cursor.Advance();

        if (_cursor.IsAtEnd() || _cursor.Peek() is '\n' or '\r')
        {
            tokens.Add(new Token(TokenKind.Error, "Unterminated char literal", _cursor.CreateSpan(startLine, startCol, _cursor.Position - startPos, startPos)));
            return true;
        }

        if (_cursor.Peek() == '\'')
        {
            _cursor.Advance();
            tokens.Add(new Token(TokenKind.Error, "Empty char literal", _cursor.CreateSpan(startLine, startCol, _cursor.Position - startPos, startPos)));
            return true;
        }

        char value;
        if (_cursor.Peek() == '\\')
        {
            var (escLine, escCol, escPos) = _cursor.CapturePosition();
            _cursor.Advance();
            if (_cursor.IsAtEnd() || _cursor.Peek() is '\n' or '\r')
            {
                tokens.Add(new Token(TokenKind.Error, "Unterminated char literal", _cursor.CreateSpan(startLine, startCol, _cursor.Position - startPos, startPos)));
                return true;
            }
            char esc = _cursor.Advance();
            if (!TryUnescapeChar(esc, out value))
            {
                while (!_cursor.IsAtEnd() && _cursor.Peek() is not ('\'' or '\n' or '\r'))
                    _cursor.Advance();
                if (_cursor.Peek() == '\'')
                    _cursor.Advance();
                tokens.Add(new Token(TokenKind.Error, $"Unknown escape sequence '\\{esc}'", _cursor.CreateSpan(escLine, escCol, _cursor.Position - escPos, escPos)));
                return true;
            }
        }
        else
        {
            value = _cursor.Advance();
        }

        if (_cursor.Peek() != '\'')
        {
            while (!_cursor.IsAtEnd() && _cursor.Peek() is not ('\'' or '\n' or '\r'))
                _cursor.Advance();
            if (_cursor.Peek() == '\'')
                _cursor.Advance();
            tokens.Add(new Token(TokenKind.Error, "Invalid char literal", _cursor.CreateSpan(startLine, startCol, _cursor.Position - startPos, startPos)));
            return true;
        }

        _cursor.Advance();
        tokens.Add(new Token(TokenKind.CharLiteral, value.ToString(), _cursor.CreateSpan(startLine, startCol, _cursor.Position - startPos, startPos)));
        return true;
    }

    private bool TryConsumeRawString(List<Token> tokens)
    {
        if (_cursor.Peek() != 'r' || _cursor.Peek(1) != '"')
            return false;

        bool isTriple = _cursor.Matches("r\"\"\"");
        int openLen = isTriple ? 4 : 2;
        var openSpan = _cursor.CurrentSpan(openLen);
        _cursor.Advance(openLen);
        tokens.Add(new Token(TokenKind.StringStart, isTriple ? "r\"\"\"" : "r\"", openSpan));

        var (startLine, startCol, startPos) = _cursor.CapturePosition();
        var sb = new StringBuilder();
        while (!_cursor.IsAtEnd())
        {
            if (isTriple)
            {
                if (_cursor.Matches("\"\"\""))
                {
                    if (_cursor.Peek(3) == '"')
                    {
                        sb.Append(_cursor.Advance());
                        continue;
                    }
                    FlushStringText(tokens, sb, startLine, startCol, startPos, _cursor.Position);
                    var closeSpan = _cursor.CurrentSpan(3);
                    _cursor.Advance(3);
                    tokens.Add(new Token(TokenKind.StringEnd, "\"\"\"", closeSpan));
                    return true;
                }
                char ch = _cursor.Advance();
                if (ch == '\r' && _cursor.Peek() == '\n')
                    continue;
                sb.Append(ch);
            }
            else
            {
                if (_cursor.Peek() == '"')
                {
                    FlushStringText(tokens, sb, startLine, startCol, startPos, _cursor.Position);
                    var closeSpan = _cursor.CurrentSpan(1);
                    _cursor.Advance();
                    tokens.Add(new Token(TokenKind.StringEnd, "\"", closeSpan));
                    return true;
                }
                sb.Append(_cursor.Advance());
            }
        }

        FlushStringText(tokens, sb, startLine, startCol, startPos, _cursor.Position);
        tokens.Add(new Token(TokenKind.Error, "Unterminated raw string", _cursor.CurrentSpan(0)));
        return true;
    }

    private bool ConsumeStringStart(List<Token> tokens)
    {
        bool isTriple = _cursor.Matches("\"\"\"");
        int len = isTriple ? 3 : 1;
        var span = _cursor.CurrentSpan(len);
        _cursor.Advance(len);
        tokens.Add(new Token(TokenKind.StringStart, isTriple ? "\"\"\"" : "\"", span));
        _inStringText = true;
        _activeStringTriple = isTriple;
        return true;
    }

    private bool ConsumeOpenBrace(List<Token> tokens)
    {
        var span = _cursor.CurrentSpan(1);
        _cursor.Advance();
        if (_interpolationStack.Count > 0)
        {
            var top = _interpolationStack.Pop();
            _interpolationStack.Push((top.Depth + 1, top.IsTriple));
        }
        tokens.Add(new Token(TokenKind.LBrace, "{", span));
        return true;
    }

    private bool ConsumeCloseBrace(List<Token> tokens)
    {
        var span = _cursor.CurrentSpan(1);
        _cursor.Advance();
        if (_interpolationStack.Count > 0)
        {
            var top = _interpolationStack.Pop();
            if (top.Depth == 0)
            {
                tokens.Add(new Token(TokenKind.InterpolationEnd, "}", span));
                _inStringText = true;
                _activeStringTriple = top.IsTriple;
                return true;
            }
            _interpolationStack.Push((top.Depth - 1, top.IsTriple));
        }
        tokens.Add(new Token(TokenKind.RBrace, "}", span));
        return true;
    }

    private void ReadStringSegment(List<Token> tokens)
    {
        ReadStringTextSegment(tokens);
        ConsumeStringTerminator(tokens);
        _inStringText = false;
    }

    private bool IsAtStringClose() => _activeStringTriple
        ? _cursor.Matches("\"\"\"") && _cursor.Peek(3) != '"'
        : _cursor.Peek() == '"';

    private void ReadStringTextSegment(List<Token> tokens)
    {
        var (startLine, startCol, startPos) = _cursor.CapturePosition();
        var sb = new StringBuilder();

        while (!_cursor.IsAtEnd() && _cursor.Peek() != '{' && !IsAtStringClose())
        {
            if (_cursor.Peek() == '\\')
            {
                var (escLine, escCol, escPos) = _cursor.CapturePosition();
                _cursor.Advance();
                if (_cursor.IsAtEnd())
                {
                    FlushStringText(tokens, sb, startLine, startCol, startPos, escPos);
                    tokens.Add(new Token(TokenKind.Error, "Unterminated escape sequence", _cursor.CreateSpan(escLine, escCol, _cursor.Position - escPos, escPos)));
                    return;
                }

                char esc = _cursor.Advance();
                if (TryUnescapeString(esc, out char unescaped))
                {
                    sb.Append(unescaped);
                }
                else
                {
                    FlushStringText(tokens, sb, startLine, startCol, startPos, escPos);
                    tokens.Add(new Token(TokenKind.Error, $"Unknown escape sequence '\\{esc}'", _cursor.CreateSpan(escLine, escCol, _cursor.Position - escPos, escPos)));
                    (startLine, startCol, startPos) = _cursor.CapturePosition();
                }
                continue;
            }

            char ch = _cursor.Advance();
            if (_activeStringTriple && ch == '\r' && _cursor.Peek() == '\n')
                continue;
            sb.Append(ch);
        }

        FlushStringText(tokens, sb, startLine, startCol, startPos, _cursor.Position);
    }

    private void FlushStringText(List<Token> tokens, StringBuilder sb, int startLine, int startCol, int startPos, int endPos)
    {
        if (sb.Length == 0)
            return;

        tokens.Add(new Token(TokenKind.StringText, sb.ToString(), _cursor.CreateSpan(startLine, startCol, endPos - startPos, startPos)));
        sb.Clear();
    }

    private void ConsumeStringTerminator(List<Token> tokens)
    {
        if (_cursor.IsAtEnd())
        {
            tokens.Add(new Token(TokenKind.Error, "Unterminated string", _cursor.CurrentSpan(0)));
            return;
        }

        if (_cursor.Peek() == '{')
        {
            var termSpan = _cursor.CurrentSpan(1);
            _cursor.Advance();
            tokens.Add(new Token(TokenKind.InterpolationStart, "{", termSpan));
            _interpolationStack.Push((0, _activeStringTriple));
            return;
        }

        int len = _activeStringTriple ? 3 : 1;
        var endSpan = _cursor.CurrentSpan(len);
        _cursor.Advance(len);
        tokens.Add(new Token(TokenKind.StringEnd, _activeStringTriple ? "\"\"\"" : "\"", endSpan));
        _activeStringTriple = false;
    }

    private Token ReadNumber()
    {
        var (startLine, startCol, start) = _cursor.CapturePosition();
        ConsumeDigits();

        bool isDouble = false;
        if (_cursor.Peek() == '.' && char.IsDigit(_cursor.Peek(1)))
        {
            isDouble = true;
            _cursor.Advance();
            ConsumeDigits();
        }

        string lexeme = _cursor.Source[start.._cursor.Position];
        return new Token(
            isDouble ? TokenKind.DoubleLiteral : TokenKind.IntLiteral,
            lexeme,
            _cursor.CreateSpan(startLine, startCol, lexeme.Length, start));
    }

    private void ConsumeDigits()
    {
        while (!_cursor.IsAtEnd() && char.IsDigit(_cursor.Peek()))
            _cursor.Advance();
    }

    private Token ReadIdentifierOrKeyword()
    {
        var (startLine, startCol, start) = _cursor.CapturePosition();
        while (!_cursor.IsAtEnd() && IsIdentifierPart(_cursor.Peek()))
            _cursor.Advance();

        string lexeme = _cursor.Source[start.._cursor.Position];
        return new Token(
            KeywordTable.Resolve(lexeme),
            lexeme,
            _cursor.CreateSpan(startLine, startCol, lexeme.Length, start));
    }

    private Token ReadOperatorOrPunctuation()
    {
        var (startLine, startCol, start) = _cursor.CapturePosition();
        if (TryMatchMultiCharOperator(startLine, startCol, start, out var multiToken))
            return multiToken;

        char c = _cursor.Advance();
        var kind = SingleCharTokens.GetValueOrDefault(c, TokenKind.Error);
        return new Token(kind, c.ToString(), _cursor.CreateSpan(startLine, startCol, 1, start));
    }

    private bool TryMatchMultiCharOperator(int startLine, int startCol, int startOffset, [NotNullWhen(true)] out Token? token)
    {
        foreach (var (lexeme, kind) in MultiCharOperators)
        {
            if (!_cursor.Matches(lexeme))
                continue;

            _cursor.Advance(lexeme.Length);
            token = new Token(kind, lexeme, _cursor.CreateSpan(startLine, startCol, lexeme.Length, startOffset));
            return true;
        }

        token = null;
        return false;
    }

    private static bool IsIdentifierStart(char c) => char.IsLetter(c) || c == '_';
    private static bool IsIdentifierPart(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static bool TryUnescapeString(char c, out char result)
    {
        switch (c)
        {
            case 'n': result = '\n'; return true;
            case 't': result = '\t'; return true;
            case 'r': result = '\r'; return true;
            case 'b': result = '\b'; return true;
            case 'f': result = '\f'; return true;
            case '"': result = '"'; return true;
            case '\\': result = '\\'; return true;
            case '{': result = '{'; return true;
            default: result = c; return false;
        }
    }

    private static bool TryUnescapeChar(char c, out char result)
    {
        switch (c)
        {
            case 'n': result = '\n'; return true;
            case 't': result = '\t'; return true;
            case 'r': result = '\r'; return true;
            case 'b': result = '\b'; return true;
            case 'f': result = '\f'; return true;
            case '\'': result = '\''; return true;
            case '"': result = '"'; return true;
            case '\\': result = '\\'; return true;
            case '0': result = '\0'; return true;
            default: result = c; return false;
        }
    }
}

public sealed class ShardLexerFactory : ILexerFactory
{
    public ILexer Create(string source, string fileName = "<input>")
    {
        ArgumentNullException.ThrowIfNull(source);
        return new ShardLexer(source, fileName);
    }
}
