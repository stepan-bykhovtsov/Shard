using Shard.Compiler.Ast;
using Shard.Compiler.Parsing.Structure;

namespace Shard.Compiler.Parsing.Expressions;

public sealed partial class ExpressionParser
{
    private SelectExpr ParseSelectExpr(ITokenStream tokens, IStatementParser statements)
    {
        int line = tokens.Peek().Span.Line;
        tokens.Consume(TokenKind.KwSelect, "Expected 'select'");
        var arms = ParsingHelpers.ParseBraceBlock(tokens, t => ParseSelectArm(t, statements));
        if (arms.Count == 0)
            throw new ParseException("'select' requires at least one arm", tokens.Previous());
        return new SelectExpr(arms).WithLine(line);
    }

    private SelectArm ParseSelectArm(ITokenStream tokens, IStatementParser statements)
    {
        var startToken = tokens.Peek();
        int line = startToken.Span.Line;

        if (tokens.Match(TokenKind.KwElse))
        {
            var (bodyExpr, bodyStmt) = ParseSelectArmArrowAndBody(tokens, statements);
            return new SelectElseArm(bodyExpr, bodyStmt).WithLine(line);
        }

        if (tokens.Check(TokenKind.Identifier)
            && tokens.Peek().Lexeme == "cancelled"
            && PeekNextNonNewLineAfterCurrent(tokens).Kind == TokenKind.Arrow)
        {
            tokens.Advance();
            var (bodyExpr, bodyStmt) = ParseSelectArmArrowAndBody(tokens, statements);
            return new SelectCancelledArm(bodyExpr, bodyStmt).WithLine(line);
        }

        if (tokens.Check(TokenKind.Identifier)
            && tokens.Peek().Lexeme == "after"
            && tokens.Peek(1).Kind == TokenKind.LParen)
        {
            tokens.Advance();
            tokens.Advance();
            tokens.SkipNewLines();
            var durationExpr = ParseExpression(tokens, statements);
            tokens.SkipNewLines();
            tokens.Consume(TokenKind.RParen, "Expected ')' after 'after(...)' duration");
            var (bodyExpr, bodyStmt) = ParseSelectArmArrowAndBody(tokens, statements);
            return new SelectAfterArm(durationExpr, bodyExpr, bodyStmt).WithLine(line);
        }

        if (LooksLikeSelectRecvBinding(tokens))
        {
            bool isMutable = tokens.Match(TokenKind.KwMut);
            bool hasVal = tokens.Match(TokenKind.KwVal);
            TypeRef? explicitType = null;
            string bindingName;
            if (tokens.Check(TokenKind.Identifier) && tokens.Peek(1).Kind == TokenKind.Equals)
            {
                bindingName = tokens.Advance().Lexeme;
            }
            else if (hasVal || isMutable)
            {
                explicitType = typeParser.ParseTypeRef(tokens);
                bindingName = tokens.Consume(TokenKind.Identifier, "Expected binding name in select receive arm").Lexeme;
            }
            else
            {
                throw new ParseException("Expected binding name in select receive arm", tokens.Peek());
            }

            tokens.Consume(TokenKind.Equals, "Expected '=' in select receive arm");
            tokens.SkipNewLines();
            var rhs = ParseExpression(tokens, statements);
            if (rhs is not CallExpr { Callee: MemberAccessExpr { MemberName: "recv" } ma, Arguments.Count: 0 })
                throw new ParseException("Expected '<channel>.recv()' on right-hand side of select receive arm", startToken);

            var (bodyExpr, bodyStmt) = ParseSelectArmArrowAndBody(tokens, statements);
            return new SelectRecvArm(bindingName, isMutable, explicitType, ma.Target, bodyExpr, bodyStmt).WithLine(line);
        }

        var opExpr = ParseExpression(tokens, statements);
        if (opExpr is CallExpr { Callee: MemberAccessExpr { MemberName: "send" } sendMa, Arguments.Count: 1 } sendCall)
        {
            var (bodyExpr, bodyStmt) = ParseSelectArmArrowAndBody(tokens, statements);
            return new SelectSendArm(sendMa.Target, sendCall.Arguments[0], bodyExpr, bodyStmt).WithLine(line);
        }

        if (opExpr is CallExpr { Callee: MemberAccessExpr { MemberName: "recv" } recvMa, Arguments.Count: 0 })
        {
            var (bodyExpr, bodyStmt) = ParseSelectArmArrowAndBody(tokens, statements);
            return new SelectRecvArm(null, false, null, recvMa.Target, bodyExpr, bodyStmt).WithLine(line);
        }

        throw new ParseException("Expected '<ch>.recv()', '<ch>.send(v)', 'after(duration)', 'cancelled', or 'else' in select arm", startToken);
    }

    private static Token PeekNextNonNewLineAfterCurrent(ITokenStream tokens)
    {
        int offset = 1;
        while (tokens.Peek(offset).Kind == TokenKind.NewLine)
            offset++;
        return tokens.Peek(offset);
    }

    private static bool LooksLikeSelectRecvBinding(ITokenStream tokens)
    {
        var k = tokens.Peek().Kind;
        return k is TokenKind.KwVal or TokenKind.KwMut;
    }

    private (Expr? BodyExpr, Stmt? BodyStmt) ParseSelectArmArrowAndBody(ITokenStream tokens, IStatementParser statements)
    {
        tokens.SkipNewLines();
        tokens.Consume(TokenKind.Arrow, "Expected '->' in select arm");
        tokens.SkipNewLines();

        Expr? bodyExpr = null;
        Stmt? bodyStmt = null;
        bool prevInMatchArm = _inMatchArm;
        _inMatchArm = true;
        try
        {
            switch (tokens.Peek().Kind)
            {
                case TokenKind.KwBreak:
                    tokens.Advance();
                    bodyStmt = new BreakStmt();
                    break;
                case TokenKind.KwContinue:
                    tokens.Advance();
                    bodyStmt = new ContinueStmt();
                    break;
                case TokenKind.KwReturn:
                    tokens.Advance();
                    bodyStmt = new ReturnStmt(tokens.IsExprTerminator() ? null : ParseExpression(tokens, statements));
                    break;
                default:
                    bodyExpr = ParseMatchArmBody(tokens, statements);
                    break;
            }
        }
        finally
        {
            _inMatchArm = prevInMatchArm;
        }

        ExpectMatchArmSeparator(tokens);
        return (bodyExpr, bodyStmt);
    }
}
