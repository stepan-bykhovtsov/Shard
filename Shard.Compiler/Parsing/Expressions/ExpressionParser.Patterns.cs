using Shard.Compiler.Ast;
using Shard.Compiler.Parsing.Structure;

namespace Shard.Compiler.Parsing.Expressions;

public sealed partial class ExpressionParser
{
    private MatchExpr ParseMatchExpr(ITokenStream tokens, IStatementParser statements)
    {
        tokens.Consume(TokenKind.KwMatch, "Expected 'match'");
        tokens.Consume(TokenKind.LParen, "Expected '(' after 'match'");
        tokens.SkipNewLines();
        var scrutinees = new List<Expr> { ParseExpression(tokens, statements) };
        while (tokens.Match(TokenKind.Comma))
        {
            tokens.SkipNewLines();
            scrutinees.Add(ParseExpression(tokens, statements));
        }
        tokens.SkipNewLines();
        tokens.Consume(TokenKind.RParen, "Expected ')' after match target");

        var arms = ParsingHelpers.ParseBraceBlock(tokens, t => ParseMatchArm(t, statements));
        return new MatchExpr(scrutinees, arms);
    }

    private MatchArm ParseMatchArm(ITokenStream tokens, IStatementParser statements)
    {
        int line = tokens.Peek().Span.Line;
        Pattern pattern;
        if (tokens.Match(TokenKind.KwElse))
        {
            pattern = new WildcardPattern().WithLine(line);
            if (tokens.Check(TokenKind.KwIf))
                throw new ParseException("'else' match arm cannot have an 'if' guard", tokens.Peek());
        }
        else
        {
            pattern = ParsePattern(tokens, statements);
        }

        Expr? guard = null;
        if (tokens.Match(TokenKind.KwIf))
            guard = ParseExpression(tokens, statements);

        tokens.SkipNewLines();
        tokens.Consume(TokenKind.Arrow, "Expected '->' in match arm");
        tokens.SkipNewLines();
        Expr body;
        bool prevInMatchArm = _inMatchArm;
        _inMatchArm = true;
        try
        {
            body = ParseMatchArmBody(tokens, statements);
        }
        finally
        {
            _inMatchArm = prevInMatchArm;
        }
        ExpectMatchArmSeparator(tokens);
        return new MatchArm(pattern, guard, body).WithLine(line);
    }

    private Expr ParseMatchArmBody(ITokenStream tokens, IStatementParser statements)
    {
        if (!tokens.Check(TokenKind.LBrace))
            return ParseExpression(tokens, statements);

        return LambdaAndAnonImplParser.LooksLikeArrowLambdaAtBrace(tokens)
            ? _lambdaParser.ParseLambdaExpr(tokens, statements)
            : ParseBlockExpr(tokens, statements);
    }

    private static void ExpectMatchArmSeparator(ITokenStream tokens)
    {
        if (tokens.Match(TokenKind.Comma) || tokens.Match(TokenKind.Semicolon))
            return;

        if (tokens.Peek().Kind is not (TokenKind.NewLine or TokenKind.RBrace or TokenKind.EndOfFile))
            throw new ParseException("Expected newline, ',', ';', or '}' after match arm", tokens.Peek());
    }

    private Expr ParseContextualVariantExpr(ITokenStream tokens, IStatementParser statements)
    {
        int line = tokens.Peek().Span.Line;
        tokens.Consume(TokenKind.Dot, "Expected '.'");
        string variantName = tokens.Consume(TokenKind.Identifier, "Expected variant name after '.'").Lexeme;
        if (tokens.Match(TokenKind.LParen))
        {
            var args = ParsingHelpers.ParseDelimitedSeparatedList(
                tokens,
                TokenKind.RParen,
                "Expected ')'",
                t => ParseExpression(t, statements));
            return new ContextualVariantExpr(variantName, PositionalArgs: args).WithLine(line);
        }

        return new ContextualVariantExpr(variantName).WithLine(line);
    }

    internal Pattern ParsePattern(ITokenStream tokens, IStatementParser statements)
    {
        int line = tokens.Peek().Span.Line;
        var first = ParseSinglePattern(tokens, statements);
        if (!tokens.Check(TokenKind.Pipe))
            return first;

        var alternatives = new List<Pattern> { first };
        while (tokens.Match(TokenKind.Pipe))
        {
            tokens.SkipNewLines();
            alternatives.Add(ParseSinglePattern(tokens, statements));
        }
        return new OrPattern(alternatives).WithLine(line);
    }

    private Pattern ParseSinglePattern(ITokenStream tokens, IStatementParser statements)
    {
        int line = tokens.Peek().Span.Line;
        Pattern pat = tokens.Peek().Kind switch
        {
            TokenKind.LParen => ParseTupleOrGroupedPattern(tokens, statements),
            TokenKind.Dot => ParseVariantPattern(tokens, statements, typeName: null, ns: null),
            TokenKind.KwNull => new LiteralPattern(ConsumeNullLiteral(tokens)),
            TokenKind.KwTrue => new LiteralPattern(ConsumeBoolLiteral(tokens, true)),
            TokenKind.KwFalse => new LiteralPattern(ConsumeBoolLiteral(tokens, false)),
            TokenKind.CharLiteral or TokenKind.IntLiteral or TokenKind.Minus or TokenKind.DoubleLiteral or TokenKind.StringStart
                => ParseLiteralOrRangePattern(tokens, statements),
            TokenKind.Identifier => ParseIdentifierOrVariantPattern(tokens, statements),
            _ => throw new ParseException("Expected pattern", tokens.Peek())
        };
        return pat.WithLine(line);
    }

    private Pattern ParseTupleOrGroupedPattern(ITokenStream tokens, IStatementParser statements)
    {
        tokens.Consume(TokenKind.LParen, "Expected '('");
        tokens.SkipNewLines();
        var first = ParsePattern(tokens, statements);
        tokens.SkipNewLines();
        if (!tokens.Match(TokenKind.Comma))
        {
            tokens.Consume(TokenKind.RParen, "Expected ')'");
            return first;
        }

        var items = new List<Pattern> { first };
        do
        {
            tokens.SkipNewLines();
            items.Add(ParsePattern(tokens, statements));
            tokens.SkipNewLines();
        } while (tokens.Match(TokenKind.Comma));

        tokens.Consume(TokenKind.RParen, "Expected ')'");
        return new TuplePattern(items);
    }

    private Pattern ParseLiteralOrRangePattern(ITokenStream tokens, IStatementParser statements)
    {
        var start = ParsePatternLiteral(tokens, statements);
        if (!tokens.Match(TokenKind.Range))
            return new LiteralPattern(start);

        var end = ParsePatternLiteral(tokens, statements);
        return new RangePattern(start, end);
    }

    private Expr ParsePatternLiteral(ITokenStream tokens, IStatementParser statements)
    {
        if (tokens.Match(TokenKind.Minus))
        {
            var tok = tokens.Peek();
            return tok.Kind switch
            {
                TokenKind.IntLiteral => new UnaryExpr("-", ParsingHelpers.ParseIntLiteralExpr(tokens.Advance())),
                TokenKind.DoubleLiteral => new UnaryExpr("-", ParseDoubleLiteral(tokens.Advance())),
                _ => throw new ParseException("Expected numeric literal after '-'", tok)
            };
        }

        return tokens.Peek().Kind switch
        {
            TokenKind.IntLiteral => ParsingHelpers.ParseIntLiteralExpr(tokens.Advance()),
            TokenKind.DoubleLiteral => ParseDoubleLiteral(tokens.Advance()),
            TokenKind.CharLiteral => new CharLiteralExpr(tokens.Advance().Lexeme[0]),
            TokenKind.StringStart => ConsumeAndParseString(tokens, statements),
            _ => throw new ParseException("Expected literal in pattern", tokens.Peek())
        };
    }

    private Pattern ParseIdentifierOrVariantPattern(ITokenStream tokens, IStatementParser statements)
    {
        if (tokens.Peek().Lexeme == "_" && tokens.Peek(1).Kind != TokenKind.Dot)
        {
            tokens.Advance();
            return new WildcardPattern();
        }

        string? ns = ParsingHelpers.ParseOptionalNamespacePrefix(tokens);
        string name = tokens.Consume(TokenKind.Identifier, "Expected identifier or variant").Lexeme;
        if (tokens.Check(TokenKind.Dot))
            return ParseVariantPattern(tokens, statements, name, ns);

        if (ns is not null)
            throw new ParseException($"Expected '.' after qualified type '{ns}/{name}' in pattern", tokens.Peek());

        return new BindingPattern(name);
    }

    private VariantPattern ParseVariantPattern(ITokenStream tokens, IStatementParser statements, string? typeName, string? ns)
    {
        tokens.Match(TokenKind.Dot);

        string variantName = tokens.Consume(TokenKind.Identifier, "Expected variant name").Lexeme;
        List<Pattern>? args = null;
        if (tokens.Match(TokenKind.LParen))
        {
            args = ParsingHelpers.ParseDelimitedSeparatedList(
                tokens,
                TokenKind.RParen,
                "Expected ')'",
                t => ParsePattern(t, statements));
        }

        string? alias = null;
        if (tokens.Match(TokenKind.KwAs))
            alias = tokens.Consume(TokenKind.Identifier, "Expected binding name after 'as'").Lexeme;

        return new VariantPattern(typeName, ns, variantName, PositionalArgs: args, Alias: alias);
    }

    private bool CanContinueDotAcrossNewline(ITokenStream tokens, Expr prevExpr, int primaryCol) =>
        !_inMatchArm
        && prevExpr is not (ErrorVarExpr or ReturnExpr)
        && tokens.PeekSkippingNewLines().Span.Column > primaryCol
        && !LooksLikeNextLineVariantPattern(tokens);

    private static bool LooksLikeNextLineVariantPattern(ITokenStream tokens)
    {
        int i = SkipNewLinesAt(tokens, 0);
        if (tokens.Peek(i).Kind != TokenKind.Dot || tokens.Peek(i + 1).Kind != TokenKind.Identifier)
            return false;
        i = SkipBalancedParensAt(tokens, i + 2);
        if (tokens.Peek(i).Kind == TokenKind.KwAs && tokens.Peek(i + 1).Kind == TokenKind.Identifier)
            i += 2;
        return tokens.Peek(i).Kind is TokenKind.Arrow or TokenKind.Pipe or TokenKind.KwIf;
    }

    private static int SkipNewLinesAt(ITokenStream tokens, int index)
    {
        while (tokens.Peek(index).Kind == TokenKind.NewLine)
            index++;
        return index;
    }

    private static int SkipBalancedParensAt(ITokenStream tokens, int index)
    {
        if (tokens.Peek(index).Kind != TokenKind.LParen)
            return index;
        int depth = 1;
        index++;
        while (depth > 0 && tokens.Peek(index).Kind != TokenKind.EndOfFile)
        {
            var kind = tokens.Peek(index).Kind;
            depth += kind == TokenKind.LParen ? 1 : kind == TokenKind.RParen ? -1 : 0;
            index++;
        }
        return index;
    }

    private bool LooksLikeExtendedIsPattern(ITokenStream tokens)
    {
        var first = tokens.Peek();
        if (first.Kind is TokenKind.CharLiteral or TokenKind.IntLiteral or TokenKind.DoubleLiteral or TokenKind.StringStart or TokenKind.Minus or TokenKind.KwTrue or TokenKind.KwFalse)
            return true;
        if (first.Kind == TokenKind.Dot && tokens.Peek(1).Kind == TokenKind.Identifier)
            return true;

        int offset = 0;
        if (first.Kind == TokenKind.Identifier)
        {
            while (tokens.Peek(offset).Kind == TokenKind.Identifier && tokens.Peek(offset + 1).Kind == TokenKind.Slash)
                offset += 2;
            if (tokens.Peek(offset).Kind == TokenKind.Identifier)
            {
                offset++;
                if (tokens.Peek(offset).Kind == TokenKind.Dot && tokens.Peek(offset + 1).Kind == TokenKind.Identifier)
                {
                    offset += 2;
                    return tokens.Peek(offset).Kind is TokenKind.LParen or TokenKind.Pipe or TokenKind.KwAs;
                }
                return tokens.Peek(offset).Kind == TokenKind.Pipe;
            }
        }
        return false;
    }
}
