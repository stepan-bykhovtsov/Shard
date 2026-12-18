using Shard.Compiler.Ast;

namespace Shard.Compiler.Parsing;

public sealed class StatementParser : IStatementParser
{
    private readonly ITypeRefParser _typeParser;
    private readonly IExpressionParser _exprParser;
    private readonly Lazy<IDeclarationParser> _declParser;

    public StatementParser(ITypeRefParser typeParser, IExpressionParser exprParser)
        : this(
            typeParser,
            exprParser,
            static () => throw new InvalidOperationException("Declaration parser is required to parse anonymous 'use' implementation blocks."))
    {
    }

    public StatementParser(ITypeRefParser typeParser, IExpressionParser exprParser, IDeclarationParser declParser)
        : this(typeParser, exprParser, () => declParser ?? throw new ArgumentNullException(nameof(declParser)))
    {
    }

    public StatementParser(ITypeRefParser typeParser, IExpressionParser exprParser, Func<IDeclarationParser> declParserProvider)
    {
        ArgumentNullException.ThrowIfNull(typeParser);
        ArgumentNullException.ThrowIfNull(exprParser);
        ArgumentNullException.ThrowIfNull(declParserProvider);

        _typeParser = typeParser;
        _exprParser = exprParser;
        _declParser = new Lazy<IDeclarationParser>(declParserProvider);
    }

    public BlockStmt ParseBlock(ITokenStream tokens) =>
        new(ParsingHelpers.ParseBraceBlock(tokens, ParseStatement));

    public Stmt ParseStatement(ITokenStream tokens) =>
        tokens.Peek().Kind switch
        {
            TokenKind.LBrace => ParseBlock(tokens),
            TokenKind.KwIf => ParseIfStmt(tokens),
            TokenKind.KwWhile => ParseWhileStmt(tokens),
            TokenKind.KwFor => ParseForStmt(tokens),
            TokenKind.KwUse => ParseUseStmt(tokens),
            TokenKind.KwFun => ParseLocalFunctionStmt(tokens, isMutable: false),
            TokenKind.KwMut when tokens.Peek(1).Kind == TokenKind.KwFun => ParseLocalFunctionStmt(tokens, isMutable: true),
            TokenKind.KwTest => new TestStmt(ParseTestNode(tokens)),
            TokenKind.Ellipsis or TokenKind.KwRevoke or TokenKind.KwSelect or TokenKind.KwReturn or TokenKind.KwBreak or TokenKind.KwContinue
                => ParseTerminatedDirectiveOrJump(tokens),
            _ => ParseTerminatedSimpleStatement(tokens)
        };

    private LocalFunctionStmt ParseLocalFunctionStmt(ITokenStream tokens, bool isMutable)
    {
        if (isMutable)
            tokens.Advance(); // consume 'mut' so DeclarationParser reports error with Previous()
        return new LocalFunctionStmt(_declParser.Value.ParseFunctionDecl(tokens, FunctionContext.Local, isMutable));
    }

    public TestNode ParseTestNode(ITokenStream tokens)
    {
        var testToken = tokens.Consume(TokenKind.KwTest, "Expected 'test'");

        if (tokens.Check(TokenKind.LBrace))
            throw new ParseException("Block test requires a name", tokens.Peek());

        if (tokens.Check(TokenKind.StringStart) && IsNamedTestAfterString(tokens))
        {
            var nameExpr = _exprParser.ParseExpression(tokens, this, allowTrailingLambda: false);
            if (tokens.Check(TokenKind.LBrace))
                return new TestNode(new LiteralTestName(nameExpr), ParseBlock(tokens), testToken.Span);

            var bodyExpr = _exprParser.ParseExpression(tokens, this);
            tokens.ExpectEndOfStatement();
            return new TestNode(new LiteralTestName(nameExpr), new ExprStmt(bodyExpr), testToken.Span);
        }

        var firstToken = tokens.Peek();
        var expr = _exprParser.ParseExpression(tokens, this);
        var lastToken = tokens.Previous();
        tokens.ExpectEndOfStatement();

        string normalized = ParsingHelpers.NormalizeTestSourceName(tokens.SliceSource(firstToken, lastToken));
        return new TestNode(new SourceTestName(normalized), new ExprStmt(expr), testToken.Span);
    }

    private static bool IsNamedTestAfterString(ITokenStream tokens)
    {
        int offset = 0;
        int stringDepth = 0;
        while (true)
        {
            var kind = tokens.Peek(offset).Kind;
            if (kind == TokenKind.EndOfFile)
                return false;

            if (kind == TokenKind.StringStart)
                stringDepth++;
            else if (kind == TokenKind.StringEnd)
            {
                stringDepth--;
                if (stringDepth == 0)
                {
                    offset++;
                    break;
                }
            }
            offset++;
        }

        var afterKind = tokens.Peek(offset).Kind;
        if (afterKind == TokenKind.LBrace)
            return true;

        return !IsTestStringContinuationOrTerminator(afterKind);
    }

    private static bool IsTestStringContinuationOrTerminator(TokenKind kind) => kind is
        TokenKind.NewLine or TokenKind.Semicolon or TokenKind.RBrace or TokenKind.EndOfFile
        or TokenKind.Dot or TokenKind.DoubleColon or TokenKind.LParen or TokenKind.LBracket
        or TokenKind.Elvis or TokenKind.KwOr or TokenKind.KwIs or TokenKind.KwAs or TokenKind.Range
        or TokenKind.Plus or TokenKind.Minus or TokenKind.Star or TokenKind.Slash or TokenKind.Percent
        or TokenKind.EqualsEquals or TokenKind.EqualsEqualsEquals or TokenKind.BangEquals or TokenKind.BangEqualsEquals
        or TokenKind.Less or TokenKind.LessEquals or TokenKind.Greater or TokenKind.GreaterEquals
        or TokenKind.AndAnd or TokenKind.OrOr or TokenKind.PlusPlus or TokenKind.MinusMinus
        or TokenKind.BangBang or TokenKind.Equals or TokenKind.PlusEquals or TokenKind.MinusEquals;

    public VarDeclStmt ParseValVarDecl(ITokenStream tokens) =>
        ParseValVarDecl(tokens, isInner: false);

    public List<MemberDecl> ParseMemberBlock(ITokenStream tokens) =>
        _declParser.Value.ParseMemberBlock(tokens);

    private VarDeclStmt ParseValVarDecl(ITokenStream tokens, bool isInner)
    {
        bool isMutPrefix = tokens.Match(TokenKind.KwMut);
        bool isVar = tokens.Advance().Kind == TokenKind.KwVar;
        TypeRef? explicitType = null;
        string name;

        if (tokens.Peek(0).Kind == TokenKind.Identifier && tokens.Peek(1).Kind == TokenKind.Equals)
        {
            name = tokens.Advance().Lexeme;
        }
        else
        {
            explicitType = _typeParser.ParseTypeRef(tokens);
            if (isMutPrefix)
            {
                if (explicitType.IsMutable)
                    throw new ParseException("Duplicate 'mut' modifier on variable declaration", tokens.Previous());
                explicitType = explicitType with { IsMutable = true };
            }
            name = tokens.Consume(TokenKind.Identifier, "Expected variable name").Lexeme;
        }

        return new VarDeclStmt(
            isVar,
            explicitType,
            name,
            ParsingHelpers.ParseOptionalInitializer(tokens, t => _exprParser.ParseExpression(t, this)),
            isMutPrefix || (explicitType?.IsMutable ?? false),
            isInner);
    }

    private Stmt ParseTerminatedDirectiveOrJump(ITokenStream tokens)
    {
        Stmt stmt = tokens.Advance().Kind switch
        {
            TokenKind.Ellipsis => new PlaceholderStmt(),
            TokenKind.KwRevoke => ParseRevokeStmt(tokens),
            TokenKind.KwSelect => ParseSelectStmt(tokens),
            TokenKind.KwReturn => new ReturnStmt(tokens.IsStatementTerminator() ? null : _exprParser.ParseExpression(tokens, this)),
            TokenKind.KwBreak => new BreakStmt(),
            TokenKind.KwContinue => new ContinueStmt(),
            var kind => throw new InvalidOperationException($"Unexpected statement token: {kind}")
        };
        tokens.ExpectEndOfStatement();
        return stmt;
    }

    private Stmt ParseTerminatedSimpleStatement(ITokenStream tokens)
    {
        var simple = ParseSimpleStatement(tokens);
        tokens.ExpectEndOfStatement();
        return simple;
    }

    private Stmt ParseSimpleStatement(ITokenStream tokens)
    {
        bool isInner = false;
        if (ParsingHelpers.IsInnerModifier(tokens))
        {
            tokens.Advance();
            isInner = true;
        }

        if (tokens.Check(TokenKind.KwVal)
            || tokens.Check(TokenKind.KwVar)
            || (tokens.Check(TokenKind.KwMut) && tokens.Peek(1).Kind is TokenKind.KwVal or TokenKind.KwVar))
        {
            return ParseValVarDecl(tokens, isInner);
        }

        if (isInner || IsTypedVarDeclStart(tokens))
        {
            var type = _typeParser.ParseTypeRef(tokens);
            string name = tokens.Consume(TokenKind.Identifier, "Expected variable name").Lexeme;
            return new VarDeclStmt(
                false,
                type,
                name,
                ParsingHelpers.ParseOptionalInitializer(tokens, t => _exprParser.ParseExpression(t, this)),
                type.IsMutable,
                isInner);
        }

        var expr = _exprParser.ParseExpression(tokens, this);
        if (tokens.Match(TokenKind.Equals) || tokens.Match(TokenKind.PlusEquals) || tokens.Match(TokenKind.MinusEquals))
        {
            string op = tokens.Previous().Lexeme;
            tokens.SkipNewLines();
            return new AssignStmt(expr, op, _exprParser.ParseExpression(tokens, this));
        }

        return new ExprStmt(expr);
    }

    private RevokeStmt ParseRevokeStmt(ITokenStream tokens)
    {
        var targetType = _typeParser.ParsePrimaryTypeRef(tokens);
        return new RevokeStmt(targetType.Name, targetType);
    }

    private SelectStmt ParseSelectStmt(ITokenStream tokens) =>
        new(_exprParser.ParseExpression(tokens, this, allowTrailingLambda: false));

    private UseStmt ParseUseStmt(ITokenStream tokens)
    {
        tokens.Advance();
        Expr target;
        int lookahead = 0;
        if (ParsingHelpers.TrySkipQualifiedName(tokens, ref lookahead)
            && tokens.Peek(lookahead).Kind == TokenKind.Less
            && ParsingHelpers.TryFindClosingGenericBracket(tokens, lookahead, out int closingOffset)
            && tokens.Peek(closingOffset + 1).Kind == TokenKind.LBrace)
        {
            string? ns = ParsingHelpers.LooksLikeQualifiedPrefix(tokens)
                ? ParsingHelpers.ParseNamespacePrefix(tokens)
                : null;
            string name = tokens.Advance().Lexeme;
            tokens.Advance(); // '<'
            var typeArgs = _typeParser.ParseTypeArgs(tokens);
            target = new GenericRefExpr(name, typeArgs, ns);
        }
        else
        {
            target = _exprParser.ParseExpression(tokens, this, allowTrailingLambda: false);
        }
        List<MemberDecl>? anonMembers = null;

        if (tokens.Check(TokenKind.LBrace))
            anonMembers = _declParser.Value.ParseMemberBlock(tokens);
        else
            tokens.ExpectEndOfStatement();

        return new UseStmt(target, anonMembers);
    }

    private Expr ParseParenthesizedCondition(ITokenStream tokens, string keyword)
    {
        tokens.Advance();
        tokens.Consume(TokenKind.LParen, $"Expected '(' after '{keyword}'");
        tokens.SkipNewLines();
        var cond = _exprParser.ParseExpression(tokens, this);
        ConsumeClosingParenAndSkipNewLines(tokens);
        return cond;
    }

    private IfStmt ParseIfStmt(ITokenStream tokens)
    {
        var cond = ParseParenthesizedCondition(tokens, "if");
        var thenBranch = ParseStatement(tokens);
        Stmt? elseBranch = ParsingHelpers.TryConsumeClauseKeyword(tokens, TokenKind.KwElse)
            ? ParseElseBranch(tokens)
            : null;
        return new IfStmt(cond, thenBranch, elseBranch);
    }

    private Stmt ParseElseBranch(ITokenStream tokens)
    {
        tokens.SkipNewLines();
        return ParseStatement(tokens);
    }

    private WhileStmt ParseWhileStmt(ITokenStream tokens) =>
        new(ParseParenthesizedCondition(tokens, "while"), ParseStatement(tokens));

    private Stmt ParseForStmt(ITokenStream tokens)
    {
        tokens.Advance();
        tokens.Consume(TokenKind.LParen, "Expected '(' after 'for'");
        tokens.SkipNewLines();

        return HasSemicolonInsideParens(tokens)
            ? ParseCStyleForStmt(tokens)
            : ParseForInOrRangeStmt(tokens);
    }

    private ForLoopStmt ParseCStyleForStmt(ITokenStream tokens)
    {
        Stmt? init = tokens.Check(TokenKind.Semicolon) ? null : ParseSimpleStatement(tokens);
        tokens.Consume(TokenKind.Semicolon, "Expected ';'");
        tokens.SkipNewLines();

        Expr? cond = tokens.Check(TokenKind.Semicolon) ? null : _exprParser.ParseExpression(tokens, this);
        tokens.Consume(TokenKind.Semicolon, "Expected ';'");
        tokens.SkipNewLines();

        Stmt? step = tokens.Check(TokenKind.RParen) ? null : ParseSimpleStatement(tokens);
        ConsumeClosingParenAndSkipNewLines(tokens);
        return new ForLoopStmt(init, cond, step, ParseStatement(tokens));
    }

    private Stmt ParseForInOrRangeStmt(ITokenStream tokens)
    {
        if (tokens.Check(TokenKind.KwVal)
            && tokens.Peek(1).Kind == TokenKind.Identifier
            && tokens.Peek(2).Kind == TokenKind.KwIn)
        {
            tokens.Advance();
        }

        string varName = tokens.Consume(TokenKind.Identifier, "Expected loop variable name").Lexeme;
        if (tokens.Match(TokenKind.KwIn))
        {
            var collection = _exprParser.ParseExpression(tokens, this);
            ConsumeClosingParenAndSkipNewLines(tokens);
            return new ForInStmt(varName, collection, ParseStatement(tokens));
        }

        tokens.Consume(TokenKind.Equals, "Expected '=' or 'in'");
        tokens.SkipNewLines();
        var range = _exprParser.ParseExpression(tokens, this);
        ConsumeClosingParenAndSkipNewLines(tokens);
        return new ForStmt(varName, range, ParseStatement(tokens));
    }

    private static void ConsumeClosingParenAndSkipNewLines(ITokenStream tokens)
    {
        tokens.SkipNewLines();
        tokens.Consume(TokenKind.RParen, "Expected ')'");
        tokens.SkipNewLines();
    }

    private static bool HasSemicolonInsideParens(ITokenStream tokens)
    {
        int i = 0;
        int depth = 0;
        while (true)
        {
            var k = tokens.Peek(i).Kind;
            if (k == TokenKind.EndOfFile) return false;
            if (k == TokenKind.LParen) depth++;
            else if (k == TokenKind.RParen)
            {
                if (depth == 0) return false;
                depth--;
            }
            else if (k == TokenKind.Semicolon && depth == 0)
            {
                return true;
            }
            i++;
        }
    }

    private static bool IsTypedVarDeclStart(ITokenStream tokens)
    {
        int offset = 0;
        if (!TrySkipPrimaryTypeRef(tokens, ref offset))
            return false;

        if (tokens.Peek(offset).Kind == TokenKind.KwOr)
        {
            offset++;
            if (!TrySkipPrimaryTypeRef(tokens, ref offset))
                return false;
        }

        return tokens.Peek(offset).Kind == TokenKind.Identifier;
    }

    private static bool TrySkipPrimaryTypeRef(ITokenStream tokens, ref int offset)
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
                return TrySkipPrimaryTypeRef(tokens, ref offset);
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
}
