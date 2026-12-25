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
        Expr body = ParseMatchArmBody(tokens, statements);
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
        tokens.Consume(TokenKind.DoubleColon, "Expected '::'");
        string variantName = tokens.Consume(TokenKind.Identifier, "Expected variant name after '::'").Lexeme;
        if (tokens.Match(TokenKind.LParen))
        {
            var args = ParsingHelpers.ParseDelimitedSeparatedList(
                tokens,
                TokenKind.RParen,
                "Expected ')'",
                t => ParseExpression(t, statements));
            return new ContextualVariantExpr(variantName, PositionalArgs: args).WithLine(line);
        }

        if (tokens.Check(TokenKind.LBrace) && LooksLikeStructInitializerBlock(tokens))
        {
            var fields = ParseObjectInitializerFields(tokens, statements);
            return new ContextualVariantExpr(variantName, NamedFields: fields).WithLine(line);
        }

        return new ContextualVariantExpr(variantName).WithLine(line);
    }

    private static bool LooksLikeStructInitializerBlock(ITokenStream tokens)
    {
        int offset = 1;
        while (tokens.Peek(offset).Kind == TokenKind.NewLine)
            offset++;
        if (tokens.Peek(offset).Kind == TokenKind.RBrace)
            return true;

        return tokens.Peek(offset).Kind == TokenKind.Identifier
            && tokens.Peek(offset + 1).Kind == TokenKind.Equals;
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
            TokenKind.DoubleColon => ParseVariantPattern(tokens, statements, typeName: null, ns: null),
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
        if (tokens.Peek().Lexeme == "_" && tokens.Peek(1).Kind is not (TokenKind.DoubleColon or TokenKind.Dot))
        {
            tokens.Advance();
            return new WildcardPattern();
        }

        string? ns = ParsingHelpers.ParseOptionalNamespacePrefix(tokens);
        string name = tokens.Consume(TokenKind.Identifier, "Expected identifier or variant").Lexeme;
        if (tokens.Check(TokenKind.DoubleColon) || tokens.Check(TokenKind.Dot))
            return ParseVariantPattern(tokens, statements, name, ns);

        if (ns is not null)
            throw new ParseException($"Expected '::' or '.' after qualified type '{ns}/{name}' in pattern", tokens.Peek());

        return new BindingPattern(name);
    }

    private VariantPattern ParseVariantPattern(ITokenStream tokens, IStatementParser statements, string? typeName, string? ns)
    {
        if (tokens.Peek().Kind is TokenKind.DoubleColon or TokenKind.Dot)
            tokens.Advance();

        string variantName = tokens.Consume(TokenKind.Identifier, "Expected variant name").Lexeme;
        if (tokens.Match(TokenKind.LParen))
        {
            var args = ParsingHelpers.ParseDelimitedSeparatedList(
                tokens,
                TokenKind.RParen,
                "Expected ')'",
                t => ParsePattern(t, statements));
            return new VariantPattern(typeName, ns, variantName, PositionalArgs: args);
        }

        if (tokens.Check(TokenKind.LBrace))
        {
            tokens.Advance();
            var fields = new List<FieldPattern>();
            bool hasRest = false;
            tokens.SkipNewLines();
            while (!tokens.Check(TokenKind.RBrace) && !tokens.Check(TokenKind.EndOfFile))
            {
                if (tokens.Match(TokenKind.Range))
                {
                    hasRest = true;
                    tokens.SkipNewLines();
                    tokens.Match(TokenKind.Comma);
                    tokens.SkipNewLines();
                    break;
                }

                string fieldName = tokens.Consume(TokenKind.Identifier, "Expected field name in pattern").Lexeme;
                Pattern fieldPat = tokens.Match(TokenKind.Equals)
                    ? ParsePattern(tokens, statements)
                    : new BindingPattern(fieldName);
                fields.Add(new FieldPattern(fieldName, fieldPat));

                if (!tokens.Match(TokenKind.Comma) && !tokens.Match(TokenKind.Semicolon))
                {
                    tokens.SkipNewLines();
                    if (!tokens.Check(TokenKind.RBrace))
                        throw new ParseException("Expected ',', newline, or '}' in struct pattern", tokens.Peek());
                }
                else
                {
                    tokens.SkipNewLines();
                }
            }
            tokens.Consume(TokenKind.RBrace, "Expected '}'");
            return new VariantPattern(typeName, ns, variantName, FieldArgs: fields, HasRest: hasRest);
        }

        return new VariantPattern(typeName, ns, variantName);
    }

    private bool LooksLikeExtendedIsPattern(ITokenStream tokens)
    {
        var first = tokens.Peek();
        if (first.Kind is TokenKind.DoubleColon or TokenKind.CharLiteral or TokenKind.IntLiteral or TokenKind.DoubleLiteral or TokenKind.StringStart or TokenKind.Minus or TokenKind.KwTrue or TokenKind.KwFalse)
            return true;

        int offset = 0;
        if (first.Kind == TokenKind.Identifier)
        {
            while (tokens.Peek(offset).Kind == TokenKind.Identifier && tokens.Peek(offset + 1).Kind == TokenKind.Slash)
                offset += 2;
            if (tokens.Peek(offset).Kind == TokenKind.Identifier)
            {
                offset++;
                if (tokens.Peek(offset).Kind is TokenKind.DoubleColon)
                    return true;
                if (tokens.Peek(offset).Kind == TokenKind.Dot && tokens.Peek(offset + 1).Kind == TokenKind.Identifier)
                {
                    offset += 2;
                    return tokens.Peek(offset).Kind is TokenKind.LParen or TokenKind.LBrace or TokenKind.Pipe;
                }
                return tokens.Peek(offset).Kind == TokenKind.Pipe;
            }
        }
        return false;
    }
}
