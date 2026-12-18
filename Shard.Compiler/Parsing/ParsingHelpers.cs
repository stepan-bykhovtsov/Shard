using System.Globalization;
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
        if (tokens.Peek(startOffset).Kind != TokenKind.Less)
            return false;

        int i = startOffset + 1;
        int depth = 1;
        while (depth > 0)
        {
            if (!TryStepGenericDepth(tokens.Peek(i).Kind, ref depth))
                return false;

            if (depth == 0)
            {
                closingOffset = i;
                return true;
            }

            i++;
        }

        return false;
    }

    public static int ParseIntLiteral(Token token, string kindLabel)
    {
        if (!int.TryParse(token.Lexeme, NumberStyles.None, CultureInfo.InvariantCulture, out int value))
            throw new ParseException($"{kindLabel} '{token.Lexeme}' is out of range", token);

        return value;
    }

    public static Expr? ParseOptionalInitializer(ITokenStream tokens, Func<ITokenStream, Expr> parseExpr)
    {
        if (!tokens.Match(TokenKind.Equals))
            return null;

        tokens.SkipNewLines();
        return parseExpr(tokens);
    }

    public static bool IsInnerModifier(ITokenStream tokens, int offset = 0)
    {
        if (tokens.Peek(offset).Kind != TokenKind.Identifier || tokens.Peek(offset).Lexeme != "inner")
            return false;

        var next = tokens.Peek(offset + 1).Kind;
        if (next is TokenKind.KwVal or TokenKind.KwVar or TokenKind.KwMut or TokenKind.KwUses)
            return true;

        if (next == TokenKind.Identifier)
        {
            int typeEnd = offset + 1;
            if (!TrySkipQualifiedName(tokens, ref typeEnd))
                return false;
            if (tokens.Peek(typeEnd).Kind == TokenKind.Less && TryFindClosingGenericBracket(tokens, typeEnd, out int closing))
                typeEnd = closing + 1;
            if (tokens.Peek(typeEnd).Kind == TokenKind.Question)
                typeEnd++;
            return tokens.Peek(typeEnd).Kind == TokenKind.Identifier;
        }

        return false;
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

    private static bool TryStepGenericDepth(TokenKind kind, ref int depth)
    {
        if (kind == TokenKind.Less)
        {
            depth++;
            return true;
        }

        if (kind == TokenKind.Greater)
        {
            depth--;
            return true;
        }

        return kind is TokenKind.Identifier or TokenKind.IntLiteral
            or TokenKind.Comma or TokenKind.Question or TokenKind.KwMut or TokenKind.KwOr
            or TokenKind.Slash or TokenKind.Hash;
    }

    public static string NormalizeTestSourceName(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.Length == 0)
            return trimmed;

        var sb = new System.Text.StringBuilder(trimmed.Length);
        var interpolationDepths = new Stack<int>();
        bool inString = false;
        bool inChar = false;

        int i = 0;
        while (i < trimmed.Length)
        {
            char c = trimmed[i];
            if (inChar)
            {
                sb.Append(c);
                i++;
                if (c == '\\' && i < trimmed.Length)
                {
                    sb.Append(trimmed[i++]);
                }
                else if (c == '\'')
                {
                    inChar = false;
                }
                continue;
            }

            if (inString)
            {
                sb.Append(c);
                i++;
                if (c == '\\' && i < trimmed.Length)
                {
                    sb.Append(trimmed[i++]);
                }
                else if (c == '"')
                {
                    inString = false;
                }
                else if (c == '{')
                {
                    inString = false;
                    interpolationDepths.Push(0);
                }
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                int start = i;
                bool hasNewLine = false;
                while (i < trimmed.Length && char.IsWhiteSpace(trimmed[i]))
                {
                    if (trimmed[i] is '\r' or '\n')
                        hasNewLine = true;
                    i++;
                }

                if (hasNewLine)
                    sb.Append(' ');
                else
                    sb.Append(trimmed, start, i - start);
                continue;
            }

            sb.Append(c);
            i++;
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

        return sb.ToString();
    }
}
