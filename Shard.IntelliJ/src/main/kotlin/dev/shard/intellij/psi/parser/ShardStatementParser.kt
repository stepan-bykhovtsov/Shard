package dev.shard.intellij.psi.parser

import com.intellij.psi.tree.IElementType
import dev.shard.intellij.lexer.ShardTokenTypes
import dev.shard.intellij.psi.ShardElementTypes

internal class ShardStatementParser(private val session: ShardParserSession) {

    private val ctx = session.ctx
    private val lookahead = session.lookahead
    private val types = session.types

    fun parseBlock() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.LBRACE, "Expected '{'")
        ctx.parseStatementSequenceUntilRBrace("Unexpected token in block") {
            parseStatement()
        }
        mark.done(ShardElementTypes.BLOCK)
    }

    fun parseStatement() {
        when (ctx.tokenType) {
            ShardTokenTypes.LBRACE -> parseBlock()
            ShardTokenTypes.KW_IF -> parseIfStmt()
            ShardTokenTypes.KW_WHILE -> parseWhileStmt()
            ShardTokenTypes.KW_FOR -> parseForStmt()
            ShardTokenTypes.KW_USE -> parseUseStmt(allowAnonymousImpl = true)
            ShardTokenTypes.KW_REVOKE -> parseRevokeStmt()
            ShardTokenTypes.KW_SELECT -> parseSelectStmt()
            ShardTokenTypes.KW_RETURN -> parseReturnStmt()
            ShardTokenTypes.KW_BREAK -> parseSimpleStmt(ShardElementTypes.BREAK_STMT)
            ShardTokenTypes.KW_CONTINUE -> parseSimpleStmt(ShardElementTypes.CONTINUE_STMT)
            ShardTokenTypes.ELLIPSIS -> parseSimpleStmt(ShardElementTypes.ELLIPSIS_STMT)
            ShardTokenTypes.KW_FUN -> session.declarations.parseFunDecl()
            ShardTokenTypes.KW_TEST -> parseTestStmt()
            ShardTokenTypes.KW_VAL, ShardTokenTypes.KW_VAR -> parseVarDeclStmt()
            ShardTokenTypes.KW_MUT -> {
                if (ctx.lookAhead(1) == ShardTokenTypes.KW_FUN) {
                    ctx.error("Local function cannot be declared 'mut'")
                    session.declarations.parseFunDecl()
                } else {
                    parseVarDeclStmt()
                }
            }
            ShardTokenTypes.SEMICOLON -> ctx.advance()
            else -> {
                if (lookahead.isInnerModifierInStmtAhead() || lookahead.looksLikeTypedVarDecl()) {
                    parseVarDeclStmt()
                } else {
                    parseAssignOrExprStmt()
                }
            }
        }
    }

    private fun parseIfStmt() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.KW_IF, "Expected 'if'")
        parseParenthesizedCondition()
        parseOptionalBodyStatement()
        if (ctx.tokenType == ShardTokenTypes.KW_ELSE) {
            ctx.advance()
            parseOptionalBodyStatement()
        }
        mark.done(ShardElementTypes.IF_STMT)
    }

    private fun parseWhileStmt() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.KW_WHILE, "Expected 'while'")
        parseParenthesizedCondition()
        parseOptionalBodyStatement()
        mark.done(ShardElementTypes.WHILE_STMT)
    }

    private fun parseParenthesizedCondition() {
        ctx.expect(ShardTokenTypes.LPAREN, "Expected '('")
        if (ctx.tokenType != ShardTokenTypes.RPAREN && !ctx.eof()) {
            session.expressions.parseExpr()
        }
        ctx.expect(ShardTokenTypes.RPAREN, "Expected ')'")
    }

    private fun parseOptionalBodyStatement() {
        if (!ctx.eof() && ctx.tokenType != ShardTokenTypes.RBRACE) {
            parseStatement()
        }
    }

    fun parseTestStmt() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.KW_TEST, "Expected 'test'")

        if (ctx.tokenType == ShardTokenTypes.LBRACE) {
            ctx.error("Block test requires a name")
            parseBlock()
            mark.done(ShardElementTypes.TEST_STMT)
            return
        }

        if (ctx.tokenType == ShardTokenTypes.STRING_START) {
            val probe = ctx.mark()
            session.expressions.parseStringExpr()
            val afterType = ctx.tokenType
            val afterNewline = ctx.hasNewlineBeforeCurrent()
            if (!afterNewline && afterType == ShardTokenTypes.LBRACE) {
                probe.drop()
                parseBlock()
                mark.done(ShardElementTypes.TEST_STMT)
                return
            }
            probe.rollbackTo()
        }

        parseOptionalBodyStatement()
        mark.done(ShardElementTypes.TEST_STMT)
    }

    private fun parseForStmt() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.KW_FOR, "Expected 'for'")
        if (ctx.tokenType != ShardTokenTypes.LPAREN) {
            ctx.error("Expected '('")
            mark.done(ShardElementTypes.FOR_STMT)
            return
        }
        ctx.advance()

        when (lookahead.detectForHeaderKind()) {
            ForHeaderKind.C_STYLE -> parseCStyleForHeader()
            ForHeaderKind.FOR_IN -> parseForInHeader()
            ForHeaderKind.RANGE -> parseRangeForHeader()
            ForHeaderKind.OTHER -> {
                if (ctx.tokenType != ShardTokenTypes.RPAREN && !ctx.eof()) {
                    session.expressions.parseExpr()
                }
            }
        }

        while (!ctx.eof() && ctx.tokenType != ShardTokenTypes.RPAREN && ctx.tokenType != ShardTokenTypes.LBRACE) {
            ctx.error("Unexpected token in for header")
            ctx.advance()
        }
        ctx.expect(ShardTokenTypes.RPAREN, "Expected ')'")
        parseOptionalBodyStatement()
        mark.done(ShardElementTypes.FOR_STMT)
    }

    private fun parseCStyleForHeader() {
        if (ctx.tokenType != ShardTokenTypes.SEMICOLON) {
            parseForInitOrStep()
        }
        ctx.expect(ShardTokenTypes.SEMICOLON, "Expected ';'")
        if (ctx.tokenType != ShardTokenTypes.SEMICOLON && ctx.tokenType != ShardTokenTypes.RPAREN) {
            session.expressions.parseExpr()
        }
        ctx.expect(ShardTokenTypes.SEMICOLON, "Expected ';'")
        if (ctx.tokenType != ShardTokenTypes.RPAREN && !ctx.eof()) {
            parseForInitOrStep()
        }
    }

    private fun parseForInHeader() {
        if (ctx.tokenType == ShardTokenTypes.KW_VAL || ctx.tokenType == ShardTokenTypes.KW_VAR) {
            ctx.advance()
        }
        ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected loop variable")
        ctx.expect(ShardTokenTypes.KW_IN, "Expected 'in'")
        if (ctx.tokenType != ShardTokenTypes.RPAREN && !ctx.eof()) {
            session.expressions.parseExpr()
        }
    }

    private fun parseRangeForHeader() {
        ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected loop variable")
        ctx.expect(ShardTokenTypes.EQUALS, "Expected '='")
        if (ctx.tokenType != ShardTokenTypes.RPAREN && !ctx.eof()) {
            session.expressions.parseExpr()
        }
    }

    private fun parseForInitOrStep() {
        when (ctx.tokenType) {
            ShardTokenTypes.KW_VAL, ShardTokenTypes.KW_VAR, ShardTokenTypes.KW_MUT -> parseVarDeclStmt()
            else -> {
                if (lookahead.isInnerModifierInStmtAhead() || lookahead.looksLikeTypedVarDecl()) {
                    parseVarDeclStmt()
                } else {
                    parseAssignOrExprStmt()
                }
            }
        }
    }

    private fun parseVarDeclStmt() {
        session.declarations.parseTypedBinding(
            elementType = ShardElementTypes.VAR_DECL_STMT,
            isInnerAhead = lookahead::isInnerModifierInStmtAhead,
            missingNameMessage = "Expected variable name",
            requireInitExpr = true,
        )
    }

    fun parseTopLevelUseStmt() {
        parseUseStmt(allowAnonymousImpl = false)
    }

    private fun parseUseStmt(allowAnonymousImpl: Boolean) {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.KW_USE, "Expected 'use'")
        if (lookahead.looksLikeUseInterfaceImpl()) {
            if (!allowAnonymousImpl) {
                ctx.error("Anonymous implementation blocks are not allowed in top-level 'use'; specify a library name")
            }
            types.parseTypeRef(allowOrUnion = false)
            ctx.parseMemberBlock { session.declarations.parseLibraryOrImplMember() }
        } else if (!ctx.isAtStatementTerminator()) {
            session.expressions.parseExpr()
        } else {
            val missingMsg = if (allowAnonymousImpl) {
                "Expected expression or interface implementation"
            } else {
                "Expected library name in top-level 'use'"
            }
            ctx.error(missingMsg)
        }
        mark.done(ShardElementTypes.USE_STMT)
    }

    private fun parseRevokeStmt() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.KW_REVOKE, "Expected 'revoke'")
        types.parseTypeRef(allowOrUnion = false)
        mark.done(ShardElementTypes.REVOKE_STMT)
    }

    private fun parseSelectStmt() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.KW_SELECT, "Expected 'select'")
        if (!ctx.isAtStatementTerminator()) {
            session.expressions.parseExpr()
        } else {
            ctx.error("Expected library selection")
        }
        mark.done(ShardElementTypes.SELECT_STMT)
    }

    private fun parseReturnStmt() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.KW_RETURN, "Expected 'return'")
        if (!ctx.hasNewlineBeforeCurrent() && !ctx.isAtStatementTerminator()) {
            session.expressions.parseExpr()
        }
        mark.done(ShardElementTypes.RETURN_STMT)
    }

    private fun parseSimpleStmt(elementType: IElementType) {
        val mark = ctx.mark()
        ctx.advance()
        mark.done(elementType)
    }

    private fun parseAssignOrExprStmt() {
        val mark = ctx.mark()
        session.expressions.parseExpr()
        val op = ctx.tokenType
        if (op == ShardTokenTypes.EQUALS || op == ShardTokenTypes.PLUS_EQUALS || op == ShardTokenTypes.MINUS_EQUALS) {
            ctx.advance()
            if (!ctx.isAtStatementTerminator()) {
                session.expressions.parseExpr()
            } else {
                ctx.error("Expected expression")
            }
            mark.done(ShardElementTypes.ASSIGN_STMT)
        } else {
            mark.done(ShardElementTypes.EXPR_STMT)
        }
    }
}
