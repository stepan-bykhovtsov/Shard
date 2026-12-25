using Shard.Compiler.Ast;
using Shard.Compiler.Parsing;
using Shard.Compiler.Parsing.Structure;

namespace Shard.Compiler.Parsing.Expressions;

public sealed partial class ExpressionParser(
    IOperatorPrecedenceTable precedence,
    ITypeRefParser typeParser) : IExpressionParser
{
    private const int AsPrecedence = 85;
    private const int IsPrecedence = 40;
    private const int OrElsePrecedence = 5;

    private readonly LambdaAndAnonImplParser _lambdaParser = new(typeParser);
    private bool _inMatchArm;

    public Expr ParseExpression(
        ITokenStream tokens,
        IStatementParser statements,
        int minPrecedence = 0,
        bool allowTrailingLambda = true)
    {
        int line = tokens.Peek().Span.Line;
        Expr left = ParseUnary(tokens, statements, allowTrailingLambda).WithLine(line);
        while (true)
        {
            int infixLine = tokens.PeekSkippingNewLines().Span.Line;
            if (!TryParseInfixStep(tokens, statements, left, minPrecedence, allowTrailingLambda, out var next))
                break;
            left = next.WithLine(infixLine);
        }

        return left;
    }

    public Expr ParseStringLiteralOrInterpolated(ITokenStream tokens, IStatementParser statements)
    {
        var parts = new List<InterpolatedPart>();
        while (!tokens.Check(TokenKind.StringEnd) && !tokens.Check(TokenKind.EndOfFile))
            parts.Add(ParseStringPart(tokens, statements));

        tokens.Consume(TokenKind.StringEnd, "Expected closing '\"'");
        return BuildStringExpr(parts);
    }

    private bool TryParseInfixStep(
        ITokenStream tokens,
        IStatementParser statements,
        Expr left,
        int minPrecedence,
        bool allowTrailingLambda,
        out Expr next)
    {
        SkipNewLinesBeforeLogicalContinuation(tokens);

        return tokens.Peek().Kind switch
        {
            TokenKind.KwAs => TryParseAsExpr(tokens, left, minPrecedence, out next),
            TokenKind.KwIs => TryParseIsExpr(tokens, statements, left, minPrecedence, allowTrailingLambda, out next),
            TokenKind.KwOr => TryParseOrElseExpr(tokens, statements, left, minPrecedence, allowTrailingLambda, out next),
            _ => TryParseBinaryOperator(tokens, statements, left, minPrecedence, allowTrailingLambda, out next)
        };
    }

    private static void SkipNewLinesBeforeLogicalContinuation(ITokenStream tokens)
    {
        if (tokens.Check(TokenKind.NewLine) && tokens.PeekSkippingNewLines().Kind is
            TokenKind.Elvis or TokenKind.AndAnd or TokenKind.OrOr or TokenKind.KwOr)
        {
            tokens.SkipNewLines();
        }
    }

    private bool TryParseAsExpr(ITokenStream tokens, Expr left, int minPrecedence, out Expr next)
    {
        if (AsPrecedence <= minPrecedence)
        {
            next = left;
            return false;
        }

        tokens.Advance();
        next = new AsExpr(left, typeParser.ParsePrimaryTypeRef(tokens));
        return true;
    }

    private bool TryParseOrElseExpr(
        ITokenStream tokens,
        IStatementParser statements,
        Expr left,
        int minPrecedence,
        bool allowTrailingLambda,
        out Expr next)
    {
        if (OrElsePrecedence <= minPrecedence)
        {
            next = left;
            return false;
        }

        tokens.Advance();
        tokens.SkipNewLines();
        var handler = tokens.Check(TokenKind.LBrace)
            ? ParseBlockExpr(tokens, statements)
            : ParseExpression(tokens, statements, OrElsePrecedence, allowTrailingLambda);
        next = new OrElseExpr(left, handler);
        return true;
    }

    private static BlockExpr ParseBlockExpr(ITokenStream tokens, IStatementParser statements)
    {
        var parsed = ParsingHelpers.ParseBraceBlock(tokens, statements.ParseStatement);
        if (parsed.Count > 0 && parsed[^1] is ExprStmt lastExpr)
        {
            parsed.RemoveAt(parsed.Count - 1);
            return new BlockExpr(parsed, lastExpr.Expression);
        }

        return new BlockExpr(parsed, null);
    }

    private bool TryParseIsExpr(
        ITokenStream tokens,
        IStatementParser statements,
        Expr left,
        int minPrecedence,
        bool allowTrailingLambda,
        out Expr next)
    {
        if (IsPrecedence <= minPrecedence)
        {
            next = left;
            return false;
        }

        tokens.Advance();
        bool negated = tokens.Match(TokenKind.KwNot);
        if (LooksLikeExtendedIsPattern(tokens))
        {
            var pattern = ParsePattern(tokens, statements);
            next = new IsExpr(left, negated, new NullLiteralExpr()) { MatchPattern = pattern };
            return true;
        }
        var right = ParseUnary(tokens, statements, allowTrailingLambda);
        next = new IsExpr(left, negated, right);
        return true;
    }

    private bool TryParseBinaryOperator(
        ITokenStream tokens,
        IStatementParser statements,
        Expr left,
        int minPrecedence,
        bool allowTrailingLambda,
        out Expr next)
    {
        int prec = precedence.GetBinaryPrecedence(tokens.Peek().Kind);
        if (prec <= minPrecedence)
        {
            next = left;
            return false;
        }

        var opToken = tokens.Advance();
        tokens.SkipNewLines();

        int nextMinPrec = precedence.IsRightAssociative(opToken.Kind) ? prec - 1 : prec;
        var rightExpr = ParseExpression(tokens, statements, nextMinPrec, allowTrailingLambda);
        next = new BinaryExpr(left, opToken.Lexeme, rightExpr);
        return true;
    }

    private Expr ParseUnary(ITokenStream tokens, IStatementParser statements, bool allowTrailingLambda)
    {
        if (tokens.Match(TokenKind.Bang) || tokens.Match(TokenKind.Minus))
        {
            string op = tokens.Previous().Lexeme;
            return new UnaryExpr(op, ParseUnary(tokens, statements, allowTrailingLambda));
        }

        return ParsePostfix(tokens, statements, allowTrailingLambda);
    }

    private Expr ParsePostfix(ITokenStream tokens, IStatementParser statements, bool allowTrailingLambda)
    {
        var firstTok = tokens.Peek();
        int primaryLine = firstTok.Span.Line;
        int primaryCol = firstTok.Span.Column;
        Expr expr = ParsePrimary(tokens, statements).WithLine(primaryLine);

        while (true)
        {
            if (tokens.Check(TokenKind.NewLine)
                && tokens.PeekSkippingNewLines().Kind == TokenKind.Dot
                && CanContinueDotAcrossNewline(tokens, expr, primaryCol))
                tokens.SkipNewLines();

            int stepLine = tokens.Peek().Span.Line;
            var next = TryParsePostfixStep(tokens, statements, expr, allowTrailingLambda);
            if (next is null)
                return expr;

            expr = next.WithLine(stepLine);
        }
    }

    private Expr? TryParsePostfixStep(ITokenStream tokens, IStatementParser statements, Expr expr, bool allowTrailingLambda) =>
        tokens.Peek().Kind switch
        {
            TokenKind.Dot => ParseMemberAccess(tokens, expr),
            TokenKind.DoubleColon => ParseDoubleColonPostfix(tokens, statements, expr),
            TokenKind.LParen => ParseCallPostfix(tokens, statements, expr),
            TokenKind.LBracket => ParseIndexPostfix(tokens, statements, expr),
            TokenKind.LBrace when LambdaAndAnonImplParser.IsAnonImplBlockStart(tokens, expr, allowTrailingLambda)
                => _lambdaParser.ParseAnonImplPostfix(tokens, statements, expr),
            TokenKind.LBrace when allowTrailingLambda => ParseTrailingLambdaPostfix(tokens, statements, expr),
            TokenKind.PlusPlus or TokenKind.MinusMinus or TokenKind.Bang
                => new PostfixUnaryExpr(expr, tokens.Advance().Lexeme),
            _ => null
        };

    private MemberAccessExpr ParseMemberAccess(ITokenStream tokens, Expr target)
    {
        tokens.Advance();
        string member = tokens.Consume(TokenKind.Identifier, "Expected member name").Lexeme;
        List<TypeArg>? typeArgs = null;
        if (tokens.Check(TokenKind.Less) && LooksLikeGenericArgs(tokens))
        {
            tokens.Advance();
            typeArgs = typeParser.ParseTypeArgs(tokens);
        }
        return new MemberAccessExpr(target, member, typeArgs);
    }

    private Expr ParseDoubleColonPostfix(ITokenStream tokens, IStatementParser statements, Expr target)
    {
        tokens.Advance();
        if (tokens.Check(TokenKind.LBrace))
            return new TypedObjectInitExpr(target, ParseObjectInitializerFields(tokens, statements));

        string member = tokens.Consume(TokenKind.Identifier, "Expected static member name").Lexeme;
        List<TypeArg>? typeArgs = null;
        if (tokens.Check(TokenKind.Less) && LooksLikeGenericArgs(tokens))
        {
            tokens.Advance();
            typeArgs = typeParser.ParseTypeArgs(tokens);
        }

        var sa = new StaticAccessExpr(target, member, typeArgs);
        return sa;
    }

    private CallExpr ParseCallPostfix(ITokenStream tokens, IStatementParser statements, Expr target)
    {
        tokens.Advance();
        var (args, argExprs) = ParseCallArgumentsWithSources(tokens, statements);
        return new CallExpr(target, args) { ArgumentExpressions = argExprs };
    }

    private IndexExpr ParseIndexPostfix(ITokenStream tokens, IStatementParser statements, Expr target)
    {
        tokens.Advance();
        var index = ParseExpression(tokens, statements);
        tokens.Consume(TokenKind.RBracket, "Expected ']'");
        return new IndexExpr(target, index);
    }

    private CallExpr ParseTrailingLambdaPostfix(ITokenStream tokens, IStatementParser statements, Expr target)
    {
        var firstToken = tokens.Peek();
        var lambda = _lambdaParser.ParseLambdaExpr(tokens, statements);
        var lastToken = tokens.Previous();
        string lambdaSrc = ParsingHelpers.NormalizeTestSourceName(tokens.SliceSource(firstToken, lastToken));
        if (target is CallExpr call)
        {
            IReadOnlyList<string>? argExprs = call.ArgumentExpressions is not null
                ? [.. call.ArgumentExpressions, lambdaSrc]
                : [.. call.Arguments.Select(_ => ""), lambdaSrc];
            return new CallExpr(call.Callee, [.. call.Arguments, lambda]) { ArgumentExpressions = argExprs };
        }

        return new CallExpr(target, [lambda]) { ArgumentExpressions = [lambdaSrc] };
    }

    private (List<Expr> Args, List<string> ArgExpressions) ParseCallArgumentsWithSources(ITokenStream tokens, IStatementParser statements)
    {
        var argExprs = new List<string>();
        var args = ParsingHelpers.ParseDelimitedSeparatedList(
            tokens,
            TokenKind.RParen,
            "Expected ')'",
            t =>
            {
                t.SkipNewLines();
                var firstToken = t.Peek();
                var expr = ParseExpression(t, statements);
                var lastToken = t.Previous();
                argExprs.Add(ParsingHelpers.NormalizeTestSourceName(t.SliceSource(firstToken, lastToken)));
                return expr;
            });
        return (args, argExprs);
    }

    private static bool LooksLikeGenericArgs(ITokenStream tokens) =>
        ParsingHelpers.TryFindClosingGenericBracket(tokens, 0, out int closingOffset)
        && tokens.Peek(closingOffset + 1).Kind is TokenKind.LParen or TokenKind.DoubleColon or TokenKind.Colon or TokenKind.Dot or TokenKind.LBrace;
}
