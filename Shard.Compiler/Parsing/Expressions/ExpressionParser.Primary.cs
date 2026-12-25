using System.Globalization;
using Shard.Compiler.Ast;
using Shard.Compiler.Parsing;
using Shard.Compiler.Parsing.Structure;

namespace Shard.Compiler.Parsing.Expressions;

public sealed partial class ExpressionParser
{
    private Expr ParsePrimary(ITokenStream tokens, IStatementParser statements)
    {
        if (TryParseLiteralPrimary(tokens, statements) is { } literal)
            return literal;

        return tokens.Peek().Kind switch
        {
            TokenKind.KwReturn => ParseReturnExpr(tokens, statements),
            TokenKind.KwIf => ParseIfExpr(tokens, statements),
            TokenKind.KwMatch => ParseMatchExpr(tokens, statements),
            TokenKind.KwSelect => ParseSelectExpr(tokens, statements),
            TokenKind.Dot => ParseContextualVariantExpr(tokens, statements),
            TokenKind.KwError => ConsumeErrorVar(tokens),
            TokenKind.KwThis => ConsumeThisExpr(tokens),
            TokenKind.Identifier => ParseIdentifierOrQualifiedPrimary(tokens),
            TokenKind.LParen => ParseParenthesizedExpr(tokens, statements),
            TokenKind.LBracket => ParseArrayLiteral(tokens, statements),
            TokenKind.LBrace => _lambdaParser.ParseLambdaExpr(tokens, statements),
            _ => throw new ParseException("Unexpected token in expression", tokens.Peek())
        };
    }

    private Expr? TryParseLiteralPrimary(ITokenStream tokens, IStatementParser statements) =>
        tokens.Peek().Kind switch
        {
            TokenKind.IntLiteral => ParsingHelpers.ParseIntLiteralExpr(tokens.Advance()),
            TokenKind.DoubleLiteral => ParseDoubleLiteral(tokens.Advance()),
            TokenKind.CharLiteral => new CharLiteralExpr(tokens.Advance().Lexeme[0]),
            TokenKind.KwTrue => ConsumeBoolLiteral(tokens, true),
            TokenKind.KwFalse => ConsumeBoolLiteral(tokens, false),
            TokenKind.KwNull => ConsumeNullLiteral(tokens),
            TokenKind.StringStart => ConsumeAndParseString(tokens, statements),
            _ => null
        };

    private static DoubleLiteralExpr ParseDoubleLiteral(Token token)
    {
        if (!double.TryParse(token.Lexeme, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double value)
            || !double.IsFinite(value))
        {
            throw new ParseException($"Double literal '{token.Lexeme}' is out of range", token);
        }

        return new DoubleLiteralExpr(value);
    }

    private static BoolLiteralExpr ConsumeBoolLiteral(ITokenStream tokens, bool value)
    {
        tokens.Advance();
        return new BoolLiteralExpr(value);
    }

    private static NullLiteralExpr ConsumeNullLiteral(ITokenStream tokens)
    {
        tokens.Advance();
        return new NullLiteralExpr();
    }

    private Expr ConsumeAndParseString(ITokenStream tokens, IStatementParser statements)
    {
        tokens.Advance();
        return ParseStringLiteralOrInterpolated(tokens, statements);
    }

    private static ErrorVarExpr ConsumeErrorVar(ITokenStream tokens)
    {
        tokens.Advance();
        return new ErrorVarExpr();
    }

    private static ThisExpr ConsumeThisExpr(ITokenStream tokens)
    {
        tokens.Advance();
        return new ThisExpr();
    }

    private InterpolatedPart ParseStringPart(ITokenStream tokens, IStatementParser statements)
    {
        if (tokens.Match(TokenKind.StringText))
            return new TextPart(tokens.Previous().Lexeme);

        if (tokens.Match(TokenKind.InterpolationStart))
        {
            var expr = ParseExpression(tokens, statements);
            tokens.Consume(TokenKind.InterpolationEnd, "Expected '}' after interpolation expression");
            return new ExprPart(expr);
        }

        throw new ParseException("Unexpected token inside string", tokens.Peek());
    }

    private static Expr BuildStringExpr(List<InterpolatedPart> parts)
    {
        if (parts.Count == 0)
            return new StringLiteralExpr("");
        if (parts.Count == 1 && parts[0] is TextPart text)
            return new StringLiteralExpr(text.Text);

        return new InterpolatedStringExpr(parts);
    }

    private ReturnExpr ParseReturnExpr(ITokenStream tokens, IStatementParser statements)
    {
        tokens.Advance();
        Expr? val = tokens.IsExprTerminator() ? null : ParseExpression(tokens, statements);
        return new ReturnExpr(val);
    }

    private IfExpr ParseIfExpr(ITokenStream tokens, IStatementParser statements)
    {
        tokens.Advance();
        tokens.Consume(TokenKind.LParen, "Expected '(' after 'if'");
        tokens.SkipNewLines();
        var cond = ParseExpression(tokens, statements);
        tokens.SkipNewLines();
        tokens.Consume(TokenKind.RParen, "Expected ')' after 'if' condition");
        tokens.SkipNewLines();
        var thenBranch = ParseIfExprBranch(tokens, statements);
        tokens.SkipNewLines();
        tokens.Consume(TokenKind.KwElse, "Expected 'else' in 'if' expression");
        tokens.SkipNewLines();
        var elseBranch = ParseIfExprBranch(tokens, statements);
        return new IfExpr(cond, thenBranch, elseBranch);
    }

    private Expr ParseIfExprBranch(ITokenStream tokens, IStatementParser statements)
    {
        if (!tokens.Check(TokenKind.LBrace))
            return ParseExpression(tokens, statements);

        return LambdaAndAnonImplParser.LooksLikeArrowLambdaAtBrace(tokens)
            ? _lambdaParser.ParseLambdaExpr(tokens, statements)
            : ParseBlockExpr(tokens, statements);
    }

    private Expr ParseParenthesizedExpr(ITokenStream tokens, IStatementParser statements)
    {
        tokens.Advance();
        tokens.SkipNewLines();
        var inner = ParseExpression(tokens, statements);
        tokens.SkipNewLines();
        tokens.Consume(TokenKind.RParen, "Expected ')'");
        return inner;
    }

    private Expr ParseIdentifierOrQualifiedPrimary(ITokenStream tokens)
    {
        string? ns = ParsingHelpers.ParseOptionalNamespacePrefix(tokens);
        string name = tokens.Consume(TokenKind.Identifier, "Expected identifier").Lexeme;
        return ParseIdentifierPrimary(tokens, name, ns);
    }

    private Expr ParseIdentifierPrimary(ITokenStream tokens, string name, string? ns = null)
    {
        if (tokens.Match(TokenKind.Colon))
            return new ImplRefExpr(name, typeParser.ParsePrimaryTypeRef(tokens), Namespace: ns);

        if (LooksLikeGenericArgs(tokens))
        {
            tokens.Advance();
            var typeArgs = typeParser.ParseTypeArgs(tokens);
            if (tokens.Match(TokenKind.Colon))
                return new ImplRefExpr(name, typeParser.ParsePrimaryTypeRef(tokens), typeArgs, Namespace: ns);
            return new GenericRefExpr(name, typeArgs, ns);
        }

        return ns is not null ? new QualifiedRefExpr(ns, name) : new IdentifierExpr(name);
    }

    private ArrayLiteralExpr ParseArrayLiteral(ITokenStream tokens, IStatementParser statements)
    {
        tokens.Advance();
        var elements = ParsingHelpers.ParseDelimitedSeparatedList(
            tokens,
            TokenKind.RBracket,
            "Expected ']'",
            t => ParseExpression(t, statements));
        return new ArrayLiteralExpr(elements);
    }

    private List<(string Field, Expr Value)> ParseObjectInitializerFields(ITokenStream tokens, IStatementParser statements)
    {
        tokens.Consume(TokenKind.LBrace, "Expected '{'");
        return ParsingHelpers.ParseDelimitedSeparatedList(
            tokens,
            TokenKind.RBrace,
            "Expected '}'",
            t => ParseObjectInitializerField(t, statements));
    }

    private (string Field, Expr Value) ParseObjectInitializerField(ITokenStream tokens, IStatementParser statements)
    {
        string fieldName = tokens.Consume(TokenKind.Identifier, "Expected field name").Lexeme;
        tokens.Consume(TokenKind.Equals, "Expected '='");
        tokens.SkipNewLines();
        return (fieldName, ParseExpression(tokens, statements));
    }
}
