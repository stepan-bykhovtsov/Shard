using System.Globalization;
using System.Text;
using Shard.Compiler.Ast;

namespace Shard.Compiler.Parsing;

internal static class ParsingHelpers
{
    public static List<T> ParseSeparatedList<T>(
        ITokenStream tokens,
        Func<ITokenStream, T> parseItem,
        bool skipTrailingNewLines = false)
    {
        var items = new List<T>();
        do
        {
            tokens.SkipNewLines();
            items.Add(parseItem(tokens));
            if (skipTrailingNewLines)
                tokens.SkipNewLines();
        } while (tokens.Match(TokenKind.Comma));

        return items;
    }

    public static List<T> ParseDelimitedSeparatedList<T>(
        ITokenStream tokens,
        TokenKind closingKind,
        string closingMessage,
        Func<ITokenStream, T> parseItem,
        bool allowEmpty = true)
    {
        tokens.SkipNewLines();
        var items = !allowEmpty || !tokens.Check(closingKind)
            ? ParseSeparatedList(tokens, parseItem, skipTrailingNewLines: true)
            : [];

        tokens.Consume(closingKind, closingMessage);
        return items;
    }

    public static List<T> ParseBraceBlock<T>(ITokenStream tokens, Func<ITokenStream, T> parseItem)
    {
        tokens.SkipNewLines();
        tokens.Consume(TokenKind.LBrace, "Expected '{'");
        tokens.SkipNewLines();
        return ParseUntilClosingBrace(tokens, parseItem);
    }

    public static List<T> ParseUntilClosingBrace<T>(ITokenStream tokens, Func<ITokenStream, T> parseItem)
    {
        var items = new List<T>();
        while (!tokens.Check(TokenKind.RBrace) && !tokens.Check(TokenKind.EndOfFile))
        {
            items.Add(parseItem(tokens));
            tokens.SkipNewLines();
        }

        tokens.Consume(TokenKind.RBrace, "Expected '}'");
        return items;
    }

    public static bool TryConsumeClauseKeyword(ITokenStream tokens, TokenKind keyword)
    {
        if (tokens.PeekSkippingNewLines().Kind != keyword)
            return false;

        tokens.SkipNewLines();
        tokens.Advance();
        return true;
    }

    public static bool TryFindClosingGenericBracket(ITokenStream tokens, int startOffset, out int closingOffset)
    {
        closingOffset = -1;
        int offset = startOffset;
        if (tokens.Peek(offset).Kind != TokenKind.Less)
            return false;

        offset++;
        SkipNewLinesAt(tokens, ref offset);
        while (true)
        {
            if (!TrySkipTypeArg(tokens, ref offset))
                return false;

            SkipNewLinesAt(tokens, ref offset);
            var next = tokens.Peek(offset).Kind;
            if (next == TokenKind.Comma)
            {
                offset++;
                SkipNewLinesAt(tokens, ref offset);
                continue;
            }

            if (next == TokenKind.Greater)
            {
                closingOffset = offset;
                return true;
            }

            return false;
        }
    }

    private static void SkipNewLinesAt(ITokenStream tokens, ref int offset)
    {
        while (tokens.Peek(offset).Kind == TokenKind.NewLine)
            offset++;
    }

    private static bool TrySkipTypeArg(ITokenStream tokens, ref int offset)
    {
        if (tokens.Peek(offset).Kind == TokenKind.IntLiteral)
        {
            offset++;
            return true;
        }

        return TrySkipTypeRef(tokens, ref offset);
    }

    public static int ParseIntLiteral(Token token, string kindLabel)
    {
        if (!int.TryParse(token.Lexeme, NumberStyles.None, CultureInfo.InvariantCulture, out int value))
            throw new ParseException($"{kindLabel} '{token.Lexeme}' is out of range", token);

        return value;
    }

    public static IntLiteralExpr ParseIntLiteralExpr(Token token)
    {
        if (long.TryParse(token.Lexeme, NumberStyles.None, CultureInfo.InvariantCulture, out long value))
            return new IntLiteralExpr(value);

        if (ulong.TryParse(token.Lexeme, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            return new IntLiteralExpr(0) { RawText = token.Lexeme };

        throw new ParseException($"Integer literal '{token.Lexeme}' is out of range", token);
    }

    public static Expr? ParseOptionalInitializer(ITokenStream tokens, Func<ITokenStream, Expr> parseExpr)
    {
        if (!tokens.Match(TokenKind.Equals))
            return null;

        tokens.SkipNewLines();
        return parseExpr(tokens);
    }

    public static bool TryConsumeInnerModifier(ITokenStream tokens)
    {
        if (!IsInnerModifier(tokens))
            return false;

        tokens.Advance();
        return true;
    }

    public static bool IsInnerModifier(ITokenStream tokens, int offset = 0)
    {
        if (tokens.Peek(offset).Kind != TokenKind.Identifier || tokens.Peek(offset).Lexeme != "inner")
            return false;

        var next = tokens.Peek(offset + 1).Kind;
        if (next is TokenKind.KwVal or TokenKind.KwVar or TokenKind.KwMut or TokenKind.KwUses)
            return true;

        if (next != TokenKind.Identifier)
            return false;

        int typeEnd = offset + 1;
        if (!TrySkipQualifiedGenericName(tokens, ref typeEnd))
            return false;
        if (tokens.Peek(typeEnd).Kind == TokenKind.Question)
            typeEnd++;
        return tokens.Peek(typeEnd).Kind == TokenKind.Identifier;
    }

    public static bool LooksLikeQualifiedPrefix(ITokenStream tokens, int startOffset = 0)
    {
        int offset = startOffset;
        if (tokens.Peek(offset).Kind != TokenKind.Identifier)
            return false;

        offset++;
        while (tokens.Peek(offset).Kind == TokenKind.Slash && tokens.Peek(offset + 1).Kind == TokenKind.Identifier)
            offset += 2;

        return tokens.Peek(offset).Kind == TokenKind.Hash && tokens.Peek(offset + 1).Kind == TokenKind.Identifier;
    }

    public static bool TrySkipQualifiedName(ITokenStream tokens, ref int offset)
    {
        if (tokens.Peek(offset).Kind != TokenKind.Identifier)
            return false;

        if (LooksLikeQualifiedPrefix(tokens, offset))
        {
            offset++;
            while (tokens.Peek(offset).Kind == TokenKind.Slash && tokens.Peek(offset + 1).Kind == TokenKind.Identifier)
                offset += 2;

            // Consume '#' and final identifier
            offset += 2;
            return true;
        }

        offset++;
        return true;
    }

    public static bool TrySkipQualifiedGenericName(ITokenStream tokens, ref int offset)
    {
        if (!TrySkipQualifiedName(tokens, ref offset))
            return false;

        if (tokens.Peek(offset).Kind == TokenKind.Less)
        {
            if (!TryFindClosingGenericBracket(tokens, offset, out int closingOffset))
                return false;
            offset = closingOffset + 1;
        }

        return true;
    }

    public static bool TrySkipTypeRef(ITokenStream tokens, ref int offset)
    {
        if (!TrySkipPrimaryTypeRef(tokens, ref offset))
            return false;

        if (tokens.Peek(offset).Kind != TokenKind.KwOr)
            return true;

        offset++;
        return TrySkipPrimaryTypeRef(tokens, ref offset);
    }

    public static bool TrySkipPrimaryTypeRef(ITokenStream tokens, ref int offset)
    {
        if (tokens.Peek(offset).Kind == TokenKind.LParen)
            return TrySkipParenthesizedTypeRef(tokens, ref offset);

        if (tokens.Peek(offset).Kind == TokenKind.KwMut)
            offset++;

        if (!TrySkipQualifiedGenericName(tokens, ref offset))
            return false;

        if (tokens.Peek(offset).Kind == TokenKind.Colon)
        {
            offset++;
            if (tokens.Peek(offset).Kind != TokenKind.Identifier)
                return false;
            offset++;
            if (tokens.Peek(offset).Kind == TokenKind.Less)
            {
                if (!TryFindClosingGenericBracket(tokens, offset, out int ifaceClosing))
                    return false;
                offset = ifaceClosing + 1;
            }
        }

        if (tokens.Peek(offset).Kind == TokenKind.Question)
            offset++;

        return true;
    }

    private static bool TrySkipParenthesizedTypeRef(ITokenStream tokens, ref int offset)
    {
        offset++; // '('
        SkipNewLinesAt(tokens, ref offset);
        if (tokens.Peek(offset).Kind == TokenKind.RParen)
        {
            offset++;
            if (tokens.Peek(offset).Kind != TokenKind.Arrow)
                return false;
            offset++;
            return TrySkipPrimaryTypeRef(tokens, ref offset);
        }

        if (!TrySkipTypeRef(tokens, ref offset))
            return false;

        SkipNewLinesAt(tokens, ref offset);
        if (tokens.Peek(offset).Kind == TokenKind.Comma)
        {
            while (tokens.Peek(offset).Kind == TokenKind.Comma)
            {
                offset++;
                SkipNewLinesAt(tokens, ref offset);
                if (!TrySkipTypeRef(tokens, ref offset))
                    return false;
                SkipNewLinesAt(tokens, ref offset);
            }

            if (tokens.Peek(offset).Kind != TokenKind.RParen)
                return false;
            offset++;
            if (tokens.Peek(offset).Kind != TokenKind.Arrow)
                return false;
            offset++;
            return TrySkipPrimaryTypeRef(tokens, ref offset);
        }

        if (tokens.Peek(offset).Kind != TokenKind.RParen)
            return false;
        offset++;

        if (tokens.Peek(offset).Kind == TokenKind.Arrow)
        {
            offset++;
            return TrySkipPrimaryTypeRef(tokens, ref offset);
        }

        if (tokens.Peek(offset).Kind == TokenKind.Question)
            offset++;
        return true;
    }

    public static string? ParseOptionalNamespacePrefix(ITokenStream tokens) =>
        LooksLikeQualifiedPrefix(tokens) ? ParseNamespacePrefix(tokens) : null;

    public static string ParseNamespacePrefix(ITokenStream tokens)
    {
        var segments = new List<string>
        {
            tokens.Consume(TokenKind.Identifier, "Expected namespace segment").Lexeme
        };
        while (tokens.Match(TokenKind.Slash))
            segments.Add(tokens.Consume(TokenKind.Identifier, "Expected namespace segment after '/'").Lexeme);

        tokens.Consume(TokenKind.Hash, "Expected '#'");
        return string.Join("/", segments);
    }

    public static string NormalizeTestSourceName(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.Length == 0)
            return trimmed;

        var sb = new StringBuilder(trimmed.Length);
        var interpolationDepths = new Stack<int>();
        bool inString = false;
        bool inChar = false;

        int i = 0;
        while (i < trimmed.Length)
        {
            if (inChar)
            {
                inChar = ConsumeCharStep(trimmed, ref i, sb);
                continue;
            }

            if (inString)
            {
                inString = ConsumeStringStep(trimmed, ref i, sb, interpolationDepths);
                continue;
            }

            if (char.IsWhiteSpace(trimmed[i]))
            {
                ConsumeWhitespaceRun(trimmed, ref i, sb);
                continue;
            }

            ConsumeNormalChar(trimmed[i++], sb, interpolationDepths, ref inString, ref inChar);
        }

        return sb.ToString();
    }

    private static bool ConsumeCharStep(string text, ref int index, StringBuilder sb)
    {
        char c = text[index++];
        sb.Append(c);
        if (c == '\\' && index < text.Length)
        {
            sb.Append(text[index++]);
            return true;
        }

        return c != '\'';
    }

    private static bool ConsumeStringStep(string text, ref int index, StringBuilder sb, Stack<int> interpolationDepths)
    {
        char c = text[index++];
        sb.Append(c);
        if (c == '\\' && index < text.Length)
        {
            sb.Append(text[index++]);
            return true;
        }

        if (c == '"')
            return false;

        if (c == '{')
        {
            interpolationDepths.Push(0);
            return false;
        }

        return true;
    }

    private static void ConsumeWhitespaceRun(string text, ref int index, StringBuilder sb)
    {
        int start = index;
        bool hasNewLine = false;
        while (index < text.Length && char.IsWhiteSpace(text[index]))
        {
            if (text[index] is '\r' or '\n')
                hasNewLine = true;
            index++;
        }

        if (hasNewLine)
            sb.Append(' ');
        else
            sb.Append(text, start, index - start);
    }

    private static void ConsumeNormalChar(
        char c,
        StringBuilder sb,
        Stack<int> interpolationDepths,
        ref bool inString,
        ref bool inChar)
    {
        sb.Append(c);
        if (c == '"')
        {
            inString = true;
        }
        else if (c == '\'')
        {
            inChar = true;
        }
        else if (c == '{' && interpolationDepths.Count > 0)
        {
            interpolationDepths.Push(interpolationDepths.Pop() + 1);
        }
        else if (c == '}' && interpolationDepths.Count > 0)
        {
            int depth = interpolationDepths.Pop();
            if (depth == 0)
                inString = true;
            else
                interpolationDepths.Push(depth - 1);
        }
    }
}
