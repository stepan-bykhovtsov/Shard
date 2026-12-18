using Shard.Compiler.Ast;
using Shard.Compiler.Parsing;
using Shard.Compiler.Parsing.Structure;

namespace Shard.Compiler.Parsing.Expressions;

internal sealed class LambdaAndAnonImplParser(ITypeRefParser typeParser)
{
    public LambdaExpr ParseLambdaExpr(ITokenStream tokens, IStatementParser statements)
    {
        tokens.Consume(TokenKind.LBrace, "Expected '{'");
        tokens.SkipNewLines();

        var (parameters, paramTypes) = ParseLambdaParameters(tokens);
        var body = ParsingHelpers.ParseUntilClosingBrace(tokens, statements.ParseStatement);
        return new LambdaExpr(parameters, body, paramTypes);
    }

    public AnonImplExpr ParseAnonImplPostfix(ITokenStream tokens, IStatementParser statements, Expr target)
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

    public static bool IsAnonImplBlockStart(ITokenStream tokens, Expr target, bool allowTrailingLambda) =>
        allowTrailingLambda
        && target is IdentifierExpr or QualifiedRefExpr or GenericRefExpr
        && LooksLikeAnonImplMemberBlock(tokens);

    public static bool LooksLikeArrowLambdaAtBrace(ITokenStream tokens)
    {
        int offset = 1;
        while (tokens.Peek(offset).Kind == TokenKind.NewLine)
            offset++;
        if (tokens.Peek(offset).Kind == TokenKind.Arrow)
            return true;

        return LooksLikeLambdaParameters(tokens, offset);
    }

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

            if (kind is TokenKind.LBrace or TokenKind.RBrace)
            {
                depth += kind == TokenKind.LBrace ? 1 : -1;
                atLineStart = false;
                i++;
                continue;
            }

            if (depth == 1 && !CheckTopLevelAnonMemberToken(tokens, i, kind, ref atLineStart, out bool isMember))
                return isMember;

            i++;
        }

        return false;
    }

    private static bool CheckTopLevelAnonMemberToken(
        ITokenStream tokens,
        int index,
        TokenKind kind,
        ref bool atLineStart,
        out bool isMember)
    {
        isMember = false;
        if (kind is TokenKind.NewLine or TokenKind.Semicolon)
        {
            atLineStart = true;
            return true;
        }

        if (!atLineStart)
            return true;

        if (IsAnonImplMemberStart(tokens, index))
        {
            isMember = true;
            return false;
        }

        atLineStart = false;
        return true;
    }

    private static bool IsAnonImplMemberStart(ITokenStream tokens, int index)
    {
        var kind = tokens.Peek(index).Kind;
        return kind == TokenKind.KwFun
            || (kind == TokenKind.KwMut && tokens.Peek(index + 1).Kind == TokenKind.KwFun)
            || kind == TokenKind.KwBy
            || (kind == TokenKind.Identifier && tokens.Peek(index + 1).Kind == TokenKind.KwBy);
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
        return ParsingHelpers.TrySkipTypeRef(tokens, ref offset)
            && tokens.Peek(offset).Kind == TokenKind.Identifier;
    }

    private static bool LooksLikeLambdaParameters(ITokenStream tokens, int offset = 0)
    {
        while (true)
        {
            if (!TryAdvanceLambdaParameter(tokens, ref offset))
                return false;

            if (tokens.Peek(offset).Kind != TokenKind.Comma)
                break;

            offset++;
        }

        return tokens.Peek(offset).Kind == TokenKind.Arrow;
    }

    private static bool TryAdvanceLambdaParameter(ITokenStream tokens, ref int offset)
    {
        int saved = offset;
        if (ParsingHelpers.TrySkipTypeRef(tokens, ref offset) && tokens.Peek(offset).Kind == TokenKind.Identifier)
        {
            offset++;
            return true;
        }

        offset = saved;
        if (tokens.Peek(offset).Kind != TokenKind.Identifier)
            return false;

        offset++;
        return true;
    }
}
