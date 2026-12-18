using System.Globalization;
using Shard.Compiler.Ast;

namespace Shard.Compiler.Parsing;

public sealed class ExpressionParser(
    IOperatorPrecedenceTable precedence,
    ITypeRefParser typeParser) : IExpressionParser
{
    private const int AsPrecedence = 85;
    private const int IsPrecedence = 40;
    private const int OrElsePrecedence = 5;

    public Expr ParseExpression(
        ITokenStream tokens,
        IStatementParser statements,
        int minPrecedence = 0,
        bool allowTrailingLambda = true)
    {
        Expr left = ParseUnary(tokens, statements, allowTrailingLambda);
        while (TryParseInfixStep(tokens, statements, left, minPrecedence, allowTrailingLambda, out var next))
            left = next;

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
        Expr expr = ParsePrimary(tokens, statements);

        while (true)
        {
            if (tokens.Check(TokenKind.NewLine) && tokens.PeekSkippingNewLines().Kind == TokenKind.Dot)
                tokens.SkipNewLines();

            var next = TryParsePostfixStep(tokens, statements, expr, allowTrailingLambda);
            if (next is null)
                return expr;

            expr = next;
        }
    }

    private Expr? TryParsePostfixStep(ITokenStream tokens, IStatementParser statements, Expr expr, bool allowTrailingLambda) =>
        tokens.Peek().Kind switch
        {
            TokenKind.Dot => ParseMemberAccess(tokens, expr),
            TokenKind.DoubleColon => ParseDoubleColonPostfix(tokens, statements, expr),
            TokenKind.LParen => ParseCallPostfix(tokens, statements, expr),
            TokenKind.LBracket => ParseIndexPostfix(tokens, statements, expr),
            TokenKind.LBrace when IsAnonImplBlockStart(tokens, expr, allowTrailingLambda) => ParseAnonImplPostfix(tokens, statements, expr),
            TokenKind.LBrace when allowTrailingLambda => ParseTrailingLambdaPostfix(tokens, statements, expr),
            TokenKind.PlusPlus or TokenKind.MinusMinus or TokenKind.Bang or TokenKind.BangBang
                => new PostfixUnaryExpr(expr, tokens.Advance().Lexeme),
            _ => null
        };

    private static MemberAccessExpr ParseMemberAccess(ITokenStream tokens, Expr target)
    {
        tokens.Advance();
        string member = tokens.Consume(TokenKind.Identifier, "Expected member name").Lexeme;
        return new MemberAccessExpr(target, member);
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

        return new StaticAccessExpr(target, member, typeArgs);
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

    private AnonImplExpr ParseAnonImplPostfix(ITokenStream tokens, IStatementParser statements, Expr target)
    {
        var ifaceType = target switch
        {
            IdentifierExpr id => new TypeRef(id.Name, []),
            QualifiedRefExpr qr => new TypeRef(qr.Name, [], Namespace: qr.Namespace),
            GenericRefExpr gen => new TypeRef(gen.Name, gen.TypeArgs, Namespace: gen.Namespace),
            _ => throw new InvalidOperationException($"Invalid anonymous implementation target '{target}'.")
        };
        return new AnonImplExpr(ifaceType, statements.ParseMemberBlock(tokens));
    }

    private static bool IsAnonImplBlockStart(ITokenStream tokens, Expr target, bool allowTrailingLambda) =>
        allowTrailingLambda && target is IdentifierExpr or QualifiedRefExpr or GenericRefExpr && LooksLikeAnonImplMemberBlock(tokens);

    private static bool LooksLikeAnonImplMemberBlock(ITokenStream tokens)
    {
        if (tokens.Peek(0).Kind != TokenKind.LBrace)
            return false;

        int i = 1;
        int depth = 1;
        bool atLineStart = true;
        while (depth > 0)
        {
            var kind = tokens.Peek(i).Kind;
            if (kind == TokenKind.EndOfFile)
                return false;

            if (kind == TokenKind.LBrace)
            {
                depth++;
                atLineStart = false;
                i++;
                continue;
            }

            if (kind == TokenKind.RBrace)
            {
                depth--;
                atLineStart = false;
                i++;
                continue;
            }

            if (depth == 1)
            {
                if (kind is TokenKind.NewLine or TokenKind.Semicolon)
                {
                    atLineStart = true;
                    i++;
                    continue;
                }

                if (atLineStart)
                {
                    if (kind == TokenKind.KwFun
                        || (kind == TokenKind.KwMut && tokens.Peek(i + 1).Kind == TokenKind.KwFun)
                        || kind == TokenKind.KwBy
                        || (kind == TokenKind.Identifier && tokens.Peek(i + 1).Kind == TokenKind.KwBy))
                    {
                        return true;
                    }
                    atLineStart = false;
                }
            }

            i++;
        }

        return false;
    }

    private CallExpr ParseTrailingLambdaPostfix(ITokenStream tokens, IStatementParser statements, Expr target)
    {
        var firstToken = tokens.Peek();
        var lambda = ParseLambdaExpr(tokens, statements);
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

    private Expr ParsePrimary(ITokenStream tokens, IStatementParser statements)
    {
        var literal = TryParseLiteralPrimary(tokens, statements);
        if (literal is not null)
            return literal;

        return tokens.Peek().Kind switch
        {
            TokenKind.KwReturn => ParseReturnExpr(tokens, statements),
            TokenKind.KwIf => ParseIfExpr(tokens, statements),
            TokenKind.KwError => ConsumeErrorVar(tokens),
            TokenKind.Identifier => ParseIdentifierOrQualifiedPrimary(tokens),
            TokenKind.LParen => ParseParenthesizedExpr(tokens, statements),
            TokenKind.LBracket => ParseArrayLiteral(tokens, statements),
            TokenKind.LBrace => ParseLambdaExpr(tokens, statements),
            _ => throw new ParseException("Unexpected token in expression", tokens.Peek())
        };
    }

    private Expr? TryParseLiteralPrimary(ITokenStream tokens, IStatementParser statements) =>
        tokens.Peek().Kind switch
        {
            TokenKind.IntLiteral => new IntLiteralExpr(ParsingHelpers.ParseIntLiteral(tokens.Advance(), "Integer literal")),
            TokenKind.DoubleLiteral => ParseDoubleLiteral(tokens.Advance()),
            TokenKind.CharLiteral => ParseCharLiteral(tokens.Advance()),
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

    private static CharLiteralExpr ParseCharLiteral(Token token) =>
        new(token.Lexeme[0]);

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
        if (tokens.Check(TokenKind.LBrace))
            return LooksLikeArrowLambdaAtBrace(tokens)
                ? ParseLambdaExpr(tokens, statements)
                : ParseBlockExpr(tokens, statements);

        return ParseExpression(tokens, statements);
    }

    private static bool LooksLikeArrowLambdaAtBrace(ITokenStream tokens)
    {
        int offset = 1;
        while (tokens.Peek(offset).Kind == TokenKind.NewLine)
            offset++;
        if (tokens.Peek(offset).Kind == TokenKind.Arrow)
            return true;
        return LooksLikeLambdaParameters(tokens, offset);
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
        string? ns = ParsingHelpers.LooksLikeQualifiedPrefix(tokens)
            ? ParsingHelpers.ParseNamespacePrefix(tokens)
            : null;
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
        var val = ParseExpression(tokens, statements);
        return (fieldName, val);
    }

    private LambdaExpr ParseLambdaExpr(ITokenStream tokens, IStatementParser statements)
    {
        tokens.Consume(TokenKind.LBrace, "Expected '{'");
        tokens.SkipNewLines();

        var (parameters, paramTypes) = ParseLambdaParameters(tokens);
        var body = ParsingHelpers.ParseUntilClosingBrace(tokens, statements.ParseStatement);
        return new LambdaExpr(parameters, body, paramTypes);
    }

    private (List<string> Names, List<TypeRef?>? Types) ParseLambdaParameters(ITokenStream tokens)
    {
        if (tokens.Match(TokenKind.Arrow))
        {
            tokens.SkipNewLines();
            return ([], null);
        }

        if (!LooksLikeLambdaParameters(tokens))
            return ([], null);

        var names = new List<string>();
        var types = new List<TypeRef?>();
        bool hasAnyExplicitType = false;

        do
        {
            if (IsTypedLambdaParamStart(tokens))
            {
                var paramType = typeParser.ParseTypeRef(tokens);
                string paramName = tokens.Consume(TokenKind.Identifier, "Expected lambda parameter name").Lexeme;
                names.Add(paramName);
                types.Add(paramType);
                hasAnyExplicitType = true;
            }
            else
            {
                names.Add(tokens.Consume(TokenKind.Identifier, "Expected lambda parameter").Lexeme);
                types.Add(null);
            }
        } while (tokens.Match(TokenKind.Comma));

        tokens.Consume(TokenKind.Arrow, "Expected '->'");
        tokens.SkipNewLines();
        return (names, hasAnyExplicitType ? types : null);
    }

    private static bool IsTypedLambdaParamStart(ITokenStream tokens)
    {
        int offset = 0;
        if (!TrySkipLambdaTypeRef(tokens, ref offset))
            return false;
        return tokens.Peek(offset).Kind == TokenKind.Identifier;
    }

    private static bool LooksLikeLambdaParameters(ITokenStream tokens, int offset = 0)
    {
        while (true)
        {
            int saved = offset;
            if (TrySkipLambdaTypeRef(tokens, ref offset) && tokens.Peek(offset).Kind == TokenKind.Identifier)
            {
                offset++;
            }
            else
            {
                offset = saved;
                if (tokens.Peek(offset).Kind == TokenKind.Identifier)
                    offset++;
                else
                    return false;
            }

            if (tokens.Peek(offset).Kind == TokenKind.Comma)
            {
                offset++;
                continue;
            }
            break;
        }
        return tokens.Peek(offset).Kind == TokenKind.Arrow;
    }

    private static bool TrySkipLambdaTypeRef(ITokenStream tokens, ref int offset)
    {
        if (!TrySkipLambdaPrimaryType(tokens, ref offset))
            return false;
        if (tokens.Peek(offset).Kind == TokenKind.KwOr)
        {
            offset++;
            return TrySkipLambdaPrimaryType(tokens, ref offset);
        }
        return true;
    }

    private static bool TrySkipLambdaPrimaryType(ITokenStream tokens, ref int offset)
    {
        if (tokens.Peek(offset).Kind == TokenKind.LParen)
        {
            int depth = 1;
            offset++;
            while (depth > 0)
            {
                var k = tokens.Peek(offset).Kind;
                if (k == TokenKind.EndOfFile) return false;
                if (k == TokenKind.LParen) depth++;
                else if (k == TokenKind.RParen) depth--;
                offset++;
            }
            if (tokens.Peek(offset).Kind == TokenKind.Arrow)
            {
                offset++;
                return TrySkipLambdaPrimaryType(tokens, ref offset);
            }
            if (tokens.Peek(offset).Kind == TokenKind.Question)
                offset++;
            return true;
        }

        if (tokens.Peek(offset).Kind == TokenKind.KwMut)
            offset++;
        if (!ParsingHelpers.TrySkipQualifiedName(tokens, ref offset))
            return false;
        if (tokens.Peek(offset).Kind == TokenKind.Less)
        {
            if (!ParsingHelpers.TryFindClosingGenericBracket(tokens, offset, out int closingOffset))
                return false;
            offset = closingOffset + 1;
        }
        if (tokens.Peek(offset).Kind == TokenKind.Question)
            offset++;
        return true;
    }

    private static bool LooksLikeGenericArgs(ITokenStream tokens) =>
        ParsingHelpers.TryFindClosingGenericBracket(tokens, 0, out int closingOffset)
        && tokens.Peek(closingOffset + 1).Kind is TokenKind.LParen or TokenKind.DoubleColon or TokenKind.Colon or TokenKind.Dot or TokenKind.LBrace;
}
