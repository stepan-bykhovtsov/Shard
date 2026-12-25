package dev.shard.intellij.psi.parser

import com.intellij.lang.PsiBuilder
import com.intellij.psi.tree.TokenSet
import dev.shard.intellij.lexer.ShardTokenTypes
import dev.shard.intellij.psi.ShardElementTypes

internal class ShardExpressionParser(private val session: ShardParserSession) {

    private val ctx = session.ctx
    private val lookahead = session.lookahead
    private val types = session.types

    // Lowest precedence = `or`
    fun parseExpr() {
        parseOrExpr()
    }

    private fun parseOrExpr() {
        var mark = ctx.mark()
        parseLogicalOrExpr()
        while (ctx.tokenType == ShardTokenTypes.KW_OR) {
            ctx.advance()
            when {
                ctx.tokenType == ShardTokenTypes.LBRACE -> parseLambdaExpr()
                !ctx.isAtStatementTerminator() -> parseLogicalOrExpr()
                else -> ctx.error("Expected error handler")
            }
            mark.done(ShardElementTypes.OR_EXPR)
            mark = mark.precede()
        }
        mark.drop()
    }

    private fun parseLogicalOrExpr() {
        parseBinaryChain(UPPER_BINARY_LEVELS, 0) { parseComparisonExpr() }
    }

    private fun parseElvisExpr() {
        parseBinaryChain(LOWER_BINARY_LEVELS, 0) { parseUnaryExpr() }
    }

    private fun parseBinaryChain(levels: List<TokenSet>, index: Int, parseLeaf: () -> Unit) {
        if (index >= levels.size) {
            parseLeaf()
            return
        }
        val operators = levels[index]
        var mark = ctx.mark()
        parseBinaryChain(levels, index + 1, parseLeaf)
        while (ctx.tokenType in operators) {
            ctx.advance()
            parseBinaryChain(levels, index + 1, parseLeaf)
            mark.done(ShardElementTypes.BINARY_EXPR)
            mark = mark.precede()
        }
        mark.drop()
    }

    private fun parseComparisonExpr() {
        var mark = ctx.mark()
        parseElvisExpr()
        while (true) {
            when (ctx.tokenType) {
                in COMPARISON_OPS -> {
                    ctx.advance()
                    parseElvisExpr()
                    mark.done(ShardElementTypes.BINARY_EXPR)
                    mark = mark.precede()
                }
                ShardTokenTypes.KW_IS -> {
                    parseIsSuffix()
                    mark.done(ShardElementTypes.IS_EXPR)
                    mark = mark.precede()
                }
                ShardTokenTypes.KW_AS -> {
                    ctx.advance()
                    types.parseTypeRef(allowOrUnion = false)
                    mark.done(ShardElementTypes.AS_EXPR)
                    mark = mark.precede()
                }
                else -> break
            }
        }
        mark.drop()
    }

    private fun parseIsSuffix() {
        ctx.advance()
        if (ctx.tokenType == ShardTokenTypes.KW_NOT) {
            ctx.advance()
        }
        if (ctx.tokenType == ShardTokenTypes.KW_NULL) {
            val litMark = ctx.mark()
            ctx.advance()
            litMark.done(ShardElementTypes.LITERAL_EXPR)
        } else if (looksLikeExtendedIsPattern()) {
            parsePattern()
        } else {
            types.parseTypeRef(allowOrUnion = false)
        }
    }

    private fun looksLikeExtendedIsPattern(): Boolean = when (ctx.tokenType) {
        ShardTokenTypes.DOT,
        ShardTokenTypes.INT_LITERAL,
        ShardTokenTypes.DOUBLE_LITERAL,
        ShardTokenTypes.CHAR_LITERAL,
        ShardTokenTypes.STRING_START,
        ShardTokenTypes.KW_TRUE,
        ShardTokenTypes.KW_FALSE,
        ShardTokenTypes.MINUS,
        ShardTokenTypes.LPAREN -> true
        ShardTokenTypes.IDENTIFIER -> {
            var i = 1
            while (ctx.lookAhead(i) == ShardTokenTypes.HASH || ctx.lookAhead(i) == ShardTokenTypes.DOT || ctx.lookAhead(i) == ShardTokenTypes.IDENTIFIER) {
                i++
            }
            val next = ctx.lookAhead(i)
            next == ShardTokenTypes.LPAREN || next == ShardTokenTypes.PIPE || next == ShardTokenTypes.KW_AS
        }
        else -> false
    }

    private fun parseUnaryExpr() {
        if (ctx.tokenType == ShardTokenTypes.BANG || ctx.tokenType == ShardTokenTypes.MINUS) {
            val mark = ctx.mark()
            ctx.advance()
            parseUnaryExpr()
            mark.done(ShardElementTypes.UNARY_EXPR)
        } else {
            parsePostfixExpr()
        }
    }

    private fun parsePostfixExpr() {
        var mark = ctx.mark()
        parsePrimaryExpr()
        while (true) {
            mark = when (ctx.tokenType) {
                ShardTokenTypes.DOT -> {
                    if (ctx.hasNewlineBeforeCurrent() && (inMatchArm || looksLikeNextLineVariantPattern())) break
                    advancePostfix(mark) {
                        ctx.advance()
                        ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected member name")
                        if (ctx.tokenType == ShardTokenTypes.LESS && lookahead.looksLikeTypeArgListForExpr()) {
                            types.parseTypeArgList()
                        }
                        ShardElementTypes.MEMBER_EXPR
                    }
                }
                ShardTokenTypes.DOUBLE_COLON -> {
                    if (ctx.hasNewlineBeforeCurrent()) break
                    parseStaticMemberOrStructInit(mark)
                }
                ShardTokenTypes.LPAREN -> {
                    if (ctx.hasNewlineBeforeCurrent()) break
                    advancePostfix(mark) {
                        parseArgList()
                        if (ctx.tokenType == ShardTokenTypes.LBRACE && !ctx.hasNewlineBeforeCurrent()) {
                            parseLambdaExpr()
                        }
                        ShardElementTypes.CALL_EXPR
                    }
                }
                ShardTokenTypes.LBRACE -> {
                    if (ctx.hasNewlineBeforeCurrent()) break
                    advancePostfix(mark) { parseTrailingBracePostfix() }
                }
                ShardTokenTypes.LBRACKET -> advancePostfix(mark) {
                    parseIndexPostfix()
                    ShardElementTypes.INDEX_EXPR
                }
                in POSTFIX_UNARY_OPS -> advancePostfix(mark) {
                    ctx.advance()
                    ShardElementTypes.POSTFIX_EXPR
                }
                else -> break
            }
        }
        mark.drop()
    }

    private inline fun advancePostfix(
        mark: PsiBuilder.Marker,
        build: () -> com.intellij.psi.tree.IElementType,
    ): PsiBuilder.Marker {
        mark.done(build())
        return mark.precede()
    }

    private fun parseStaticMemberOrStructInit(mark: PsiBuilder.Marker): PsiBuilder.Marker =
        advancePostfix(mark) {
            ctx.advance()
            if (ctx.tokenType == ShardTokenTypes.LBRACE) {
                parseStructInitBody()
                ShardElementTypes.STRUCT_INIT_EXPR
            } else {
                ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected static member name")
                if (ctx.tokenType == ShardTokenTypes.LESS && lookahead.looksLikeTypeArgListForExpr()) {
                    types.parseTypeArgList()
                }
                ShardElementTypes.MEMBER_EXPR
            }
        }

    private fun parseTrailingBracePostfix(): com.intellij.psi.tree.IElementType =
        if (lookahead.looksLikeAnonImplMemberBlock()) {
            ctx.parseMemberBlock { session.declarations.parseLibraryOrImplMember() }
            ShardElementTypes.IMPL_EXPR
        } else {
            parseLambdaExpr()
            ShardElementTypes.CALL_EXPR
        }

    private fun parseIndexPostfix() {
        ctx.advance()
        if (ctx.tokenType != ShardTokenTypes.RBRACKET && !ctx.eof()) {
            parseExpr()
        }
        ctx.expect(ShardTokenTypes.RBRACKET, "Expected ']'")
    }

    private fun parseArgList() {
        val mark = ctx.mark()
        ctx.parseDelimitedList(
            openToken = ShardTokenTypes.LPAREN,
            openError = "Expected '('",
            closeToken = ShardTokenTypes.RPAREN,
            closeError = "Expected ')'",
            itemError = "Expected argument",
            skipLeadingSeparators = ShardParserContext.COMMA_ONLY,
            stopTokens = RBRACE_OR_SEMICOLON,
        ) {
            parseExpr()
        }
        mark.done(ShardElementTypes.ARG_LIST)
    }

    private fun parseStructInitBody() {
        ctx.parseDelimitedList(
            openToken = ShardTokenTypes.LBRACE,
            openError = "Expected '{'",
            closeToken = ShardTokenTypes.RBRACE,
            closeError = "Expected '}'",
            itemError = "Expected field initializer",
            skipLeadingSeparators = ShardParserContext.COMMA_OR_SEMICOLON,
        ) {
            val fieldMark = ctx.mark()
            ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected field name")
            ctx.expect(ShardTokenTypes.EQUALS, "Expected '='")
            if (!ctx.eof() && ctx.tokenType != ShardTokenTypes.RBRACE && ctx.tokenType != ShardTokenTypes.COMMA) {
                parseExpr()
            }
            fieldMark.done(ShardElementTypes.FIELD_INIT)
        }
    }

    private fun parsePrimaryExpr() {
        when (ctx.tokenType) {
            in LITERAL_TOKENS -> {
                val mark = ctx.mark()
                ctx.advance()
                mark.done(ShardElementTypes.LITERAL_EXPR)
            }
            ShardTokenTypes.STRING_START -> parseStringExpr()
            ShardTokenTypes.LBRACKET -> parseArrayExpr()
            ShardTokenTypes.LPAREN -> parseParenExpr()
            ShardTokenTypes.LBRACE -> parseLambdaExpr()
            ShardTokenTypes.KW_IF -> parseIfExpr()
            ShardTokenTypes.KW_MATCH -> parseMatchExpr()
            ShardTokenTypes.KW_SELECT -> parseSelectExpr()
            ShardTokenTypes.DOT -> parseContextualVariantExpr()
            ShardTokenTypes.IDENTIFIER -> parseIdentifierOrImplExpr()
            else -> {
                ctx.error("Expected expression")
                if (!ctx.eof() && ctx.tokenType !in PRIMARY_RECOVERY_STOPS) {
                    ctx.advance()
                }
            }
        }
    }

    private fun parseIfExpr() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.KW_IF, "Expected 'if'")
        ctx.expect(ShardTokenTypes.LPAREN, "Expected '('")
        parseExpr()
        ctx.expect(ShardTokenTypes.RPAREN, "Expected ')'")
        parseIfExprBranch()
        ctx.expect(ShardTokenTypes.KW_ELSE, "Expected 'else' in 'if' expression")
        parseIfExprBranch()
        mark.done(ShardElementTypes.IF_EXPR)
    }

    private fun parseIfExprBranch() {
        if (ctx.tokenType == ShardTokenTypes.LBRACE) {
            parseLambdaExpr()
        } else {
            parseExpr()
        }
    }

    private fun parseContextualVariantExpr() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.DOT, "Expected '.'")
        ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected variant name")
        if (ctx.tokenType == ShardTokenTypes.LPAREN && !ctx.hasNewlineBeforeCurrent()) {
            parseArgList()
        }
        mark.done(ShardElementTypes.CONTEXTUAL_VARIANT_EXPR)
    }

    private fun parseMatchExpr() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.KW_MATCH, "Expected 'match'")
        ctx.parseDelimitedList(
            openToken = ShardTokenTypes.LPAREN,
            openError = "Expected '('",
            closeToken = ShardTokenTypes.RPAREN,
            closeError = "Expected ')'",
            itemError = "Expected match scrutinee",
            skipLeadingSeparators = ShardParserContext.COMMA_ONLY,
        ) {
            parseExpr()
        }
        ctx.parseMemberBlock {
            if (ctx.tokenType == ShardTokenTypes.COMMA || ctx.tokenType == ShardTokenTypes.SEMICOLON) {
                ctx.advance()
            } else {
                parseMatchArm()
                if (ctx.tokenType == ShardTokenTypes.COMMA) ctx.advance()
            }
        }
        mark.done(ShardElementTypes.MATCH_EXPR)
    }

    private fun parseSelectExpr() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.KW_SELECT, "Expected 'select'")
        ctx.parseMemberBlock {
            if (ctx.tokenType == ShardTokenTypes.COMMA || ctx.tokenType == ShardTokenTypes.SEMICOLON) {
                ctx.advance()
            } else {
                parseSelectArm()
                if (ctx.tokenType == ShardTokenTypes.COMMA || ctx.tokenType == ShardTokenTypes.SEMICOLON) {
                    ctx.advance()
                }
            }
        }
        mark.done(ShardElementTypes.SELECT_EXPR)
    }

    private fun parseSelectArm() {
        val mark = ctx.mark()
        when {
            ctx.tokenType == ShardTokenTypes.KW_ELSE -> ctx.advance()
            ctx.tokenType == ShardTokenTypes.IDENTIFIER && ctx.builder.tokenText == "cancelled" && ctx.lookAhead(1) == ShardTokenTypes.ARROW -> {
                ctx.advance()
            }
            ctx.tokenType == ShardTokenTypes.IDENTIFIER && ctx.builder.tokenText == "after" && ctx.lookAhead(1) == ShardTokenTypes.LPAREN -> {
                ctx.advance()
                ctx.parseDelimitedList(
                    openToken = ShardTokenTypes.LPAREN,
                    openError = "Expected '('",
                    closeToken = ShardTokenTypes.RPAREN,
                    closeError = "Expected ')'",
                    itemError = "Expected duration expression",
                    skipLeadingSeparators = ShardParserContext.COMMA_ONLY,
                ) {
                    parseExpr()
                }
            }
            ctx.tokenType == ShardTokenTypes.KW_VAL || ctx.tokenType == ShardTokenTypes.KW_MUT -> {
                if (ctx.tokenType == ShardTokenTypes.KW_MUT) ctx.advance()
                val hasVal = ctx.tokenType == ShardTokenTypes.KW_VAL
                if (hasVal) ctx.advance()
                if (!(ctx.tokenType == ShardTokenTypes.IDENTIFIER && ctx.lookAhead(1) == ShardTokenTypes.EQUALS)) {
                    types.parseTypeRef(allowOrUnion = false)
                }
                ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected binding name in select receive arm")
                ctx.expect(ShardTokenTypes.EQUALS, "Expected '=' in select receive arm")
                parseExpr()
            }
            else -> parseExpr()
        }
        ctx.expect(ShardTokenTypes.ARROW, "Expected '->'")
        val prevInMatchArm = inMatchArm
        inMatchArm = true
        try {
            when (ctx.tokenType) {
                ShardTokenTypes.KW_BREAK -> {
                    val m = ctx.mark()
                    ctx.advance()
                    m.done(ShardElementTypes.BREAK_STMT)
                }
                ShardTokenTypes.KW_CONTINUE -> {
                    val m = ctx.mark()
                    ctx.advance()
                    m.done(ShardElementTypes.CONTINUE_STMT)
                }
                ShardTokenTypes.KW_RETURN -> {
                    val retMark = ctx.mark()
                    ctx.advance()
                    if (!ctx.isAtStatementTerminator() && ctx.tokenType != ShardTokenTypes.COMMA && ctx.tokenType != ShardTokenTypes.RBRACE) {
                        parseExpr()
                    }
                    retMark.done(ShardElementTypes.RETURN_STMT)
                }
                ShardTokenTypes.LBRACE -> parseLambdaExpr()
                else -> parseExpr()
            }
        } finally {
            inMatchArm = prevInMatchArm
        }
        mark.done(ShardElementTypes.SELECT_ARM)
    }

    private var inMatchArm: Boolean = false

    private fun looksLikeNextLineVariantPattern(): Boolean {
        var i = 1
        if (ctx.lookAhead(i) != ShardTokenTypes.IDENTIFIER) return false
        i++
        if (ctx.lookAhead(i) == ShardTokenTypes.LPAREN) {
            var depth = 1
            i++
            while (depth > 0 && ctx.lookAhead(i) != null) {
                when (ctx.lookAhead(i)) {
                    ShardTokenTypes.LPAREN -> depth++
                    ShardTokenTypes.RPAREN -> depth--
                }
                i++
            }
        }
        if (ctx.lookAhead(i) == ShardTokenTypes.KW_AS && ctx.lookAhead(i + 1) == ShardTokenTypes.IDENTIFIER) {
            i += 2
        }
        val next = ctx.lookAhead(i)
        return next == ShardTokenTypes.ARROW || next == ShardTokenTypes.PIPE || next == ShardTokenTypes.KW_IF
    }

    private fun parseMatchArm() {
        val mark = ctx.mark()
        parsePattern()
        if (ctx.tokenType == ShardTokenTypes.KW_IF) {
            ctx.advance()
            parseExpr()
        }
        ctx.expect(ShardTokenTypes.ARROW, "Expected '->'")
        val prevInMatchArm = inMatchArm
        inMatchArm = true
        try {
            if (ctx.tokenType == ShardTokenTypes.KW_RETURN) {
                val retMark = ctx.mark()
                ctx.advance()
                if (!ctx.isAtStatementTerminator() && ctx.tokenType != ShardTokenTypes.COMMA && ctx.tokenType != ShardTokenTypes.RBRACE) {
                    parseExpr()
                }
                retMark.done(ShardElementTypes.RETURN_STMT)
            } else if (ctx.tokenType == ShardTokenTypes.LBRACE) {
                parseLambdaExpr()
            } else {
                parseExpr()
            }
        } finally {
            inMatchArm = prevInMatchArm
        }
        mark.done(ShardElementTypes.MATCH_ARM)
    }

    private fun parsePattern() {
        val mark = ctx.mark()
        parseSinglePattern()
        while (ctx.tokenType == ShardTokenTypes.PIPE) {
            ctx.advance()
            parseSinglePattern()
        }
        mark.done(ShardElementTypes.PATTERN)
    }

    private fun parseSinglePattern() {
        when (ctx.tokenType) {
            ShardTokenTypes.KW_ELSE -> ctx.advance()
            ShardTokenTypes.DOT -> {
                ctx.advance()
                ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected variant name")
                parsePatternVariantPayload()
            }
            ShardTokenTypes.LPAREN -> {
                ctx.parseDelimitedList(
                    openToken = ShardTokenTypes.LPAREN,
                    openError = "Expected '('",
                    closeToken = ShardTokenTypes.RPAREN,
                    closeError = "Expected ')'",
                    itemError = "Expected pattern",
                    skipLeadingSeparators = ShardParserContext.COMMA_ONLY,
                ) {
                    parsePattern()
                }
            }
            ShardTokenTypes.KW_TRUE,
            ShardTokenTypes.KW_FALSE,
            ShardTokenTypes.KW_NULL,
            ShardTokenTypes.STRING_START -> parsePrimaryOrRangePattern()
            ShardTokenTypes.MINUS,
            ShardTokenTypes.INT_LITERAL,
            ShardTokenTypes.DOUBLE_LITERAL,
            ShardTokenTypes.CHAR_LITERAL -> parsePrimaryOrRangePattern()
            ShardTokenTypes.IDENTIFIER -> {
                ctx.consumeOptionalNamespacePrefix()
                ctx.advance()
                if (ctx.tokenType == ShardTokenTypes.DOT) {
                    ctx.advance()
                    ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected variant name")
                    parsePatternVariantPayload()
                }
            }
            else -> {
                ctx.error("Expected pattern")
                if (!ctx.eof() && ctx.tokenType != ShardTokenTypes.ARROW && ctx.tokenType != ShardTokenTypes.RBRACE) {
                    ctx.advance()
                }
            }
        }
    }

    private fun parsePrimaryOrRangePattern() {
        if (ctx.tokenType == ShardTokenTypes.MINUS) ctx.advance()
        if (ctx.tokenType == ShardTokenTypes.STRING_START) parseStringExpr() else ctx.advance()
        if (ctx.tokenType == ShardTokenTypes.RANGE) {
            ctx.advance()
            if (ctx.tokenType == ShardTokenTypes.MINUS) ctx.advance()
            if (ctx.tokenType == ShardTokenTypes.STRING_START) parseStringExpr() else ctx.advance()
        }
    }

    private fun parsePatternVariantPayload() {
        if (ctx.tokenType == ShardTokenTypes.LPAREN && !ctx.hasNewlineBeforeCurrent()) {
            ctx.parseDelimitedList(
                openToken = ShardTokenTypes.LPAREN,
                openError = "Expected '('",
                closeToken = ShardTokenTypes.RPAREN,
                closeError = "Expected ')'",
                itemError = "Expected pattern argument",
                skipLeadingSeparators = ShardParserContext.COMMA_ONLY,
            ) {
                parsePattern()
            }
        }
        if (ctx.tokenType == ShardTokenTypes.KW_AS && !ctx.hasNewlineBeforeCurrent()) {
            ctx.advance()
            ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected alias name after 'as'")
        }
    }

    private fun parseIdentifierOrImplExpr() {
        val mark = ctx.mark()
        ctx.consumeOptionalNamespacePrefix()
        ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected identifier")
        if (ctx.tokenType == ShardTokenTypes.LESS && lookahead.looksLikeTypeArgListForExpr()) {
            types.parseTypeArgList()
        }
        if (ctx.tokenType == ShardTokenTypes.COLON && ctx.lookAhead(1) == ShardTokenTypes.IDENTIFIER) {
            ctx.advance()
            ctx.consumeOptionalNamespacePrefix()
            ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected interface name")
            if (ctx.tokenType == ShardTokenTypes.LESS && lookahead.looksLikeTypeArgListForExpr()) {
                types.parseTypeArgList()
            }
            mark.done(ShardElementTypes.IMPL_EXPR)
        } else {
            mark.done(ShardElementTypes.REF_EXPR)
        }
    }

    fun parseStringExpr() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.STRING_START, "Expected '\"'")
        while (!ctx.eof()) {
            val before = ctx.currentOffset
            when (ctx.tokenType) {
                ShardTokenTypes.STRING_TEXT, ShardTokenTypes.VALID_STRING_ESCAPE -> ctx.advance()
                ShardTokenTypes.INTERPOLATION_START -> parseStringInterpolation()
                ShardTokenTypes.STRING_END -> {
                    ctx.advance()
                    mark.done(ShardElementTypes.STRING_EXPR)
                    return
                }
                else -> {
                    ctx.error("Unexpected token in string")
                    ctx.advance()
                }
            }
            if (ctx.currentOffset == before) {
                ctx.advance()
            }
        }
        ctx.error("Unterminated string literal")
        mark.done(ShardElementTypes.STRING_EXPR)
    }

    private fun parseStringInterpolation() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.INTERPOLATION_START, "Expected '{'")
        if (ctx.tokenType != ShardTokenTypes.INTERPOLATION_END &&
            ctx.tokenType != ShardTokenTypes.STRING_END &&
            !ctx.eof()
        ) {
            parseExpr()
        }
        while (!ctx.eof() &&
            ctx.tokenType != ShardTokenTypes.INTERPOLATION_END &&
            ctx.tokenType != ShardTokenTypes.STRING_END
        ) {
            val before = ctx.currentOffset
            ctx.error("Expected '}'")
            ctx.advance()
            if (ctx.currentOffset == before) break
        }
        ctx.expect(ShardTokenTypes.INTERPOLATION_END, "Expected '}'")
        mark.done(ShardElementTypes.STRING_INTERPOLATION)
    }

    private fun parseArrayExpr() {
        val mark = ctx.mark()
        ctx.parseDelimitedList(
            openToken = ShardTokenTypes.LBRACKET,
            openError = "Expected '['",
            closeToken = ShardTokenTypes.RBRACKET,
            closeError = "Expected ']'",
            itemError = "Expected array element",
            skipLeadingSeparators = ShardParserContext.COMMA_ONLY,
            stopTokens = RBRACE_OR_SEMICOLON,
        ) {
            parseExpr()
        }
        mark.done(ShardElementTypes.ARRAY_EXPR)
    }

    private fun parseParenExpr() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.LPAREN, "Expected '('")
        if (ctx.tokenType != ShardTokenTypes.RPAREN && !ctx.eof()) {
            parseExpr()
        }
        ctx.expect(ShardTokenTypes.RPAREN, "Expected ')'")
        mark.done(ShardElementTypes.PAREN_EXPR)
    }

    private fun parseLambdaExpr() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.LBRACE, "Expected '{'")
        if (lookahead.hasLambdaParamsArrow()) {
            if (ctx.tokenType == ShardTokenTypes.LPAREN) {
                ctx.advance()
                parseLambdaParams()
                ctx.expect(ShardTokenTypes.RPAREN, "Expected ')'")
            } else {
                parseLambdaParams()
            }
            ctx.expect(ShardTokenTypes.ARROW, "Expected '->'")
        }
        ctx.parseStatementSequenceUntilRBrace("Unexpected token in lambda") {
            session.statements.parseStatement()
        }
        mark.done(ShardElementTypes.LAMBDA_EXPR)
    }

    private fun parseLambdaParams() {
        while (!ctx.eof() &&
            ctx.tokenType != ShardTokenTypes.ARROW &&
            ctx.tokenType != ShardTokenTypes.RPAREN
        ) {
            val before = ctx.currentOffset
            val paramMark = ctx.mark()
            if (lookahead.hasTypeBeforeVarName()) {
                types.parseTypeRef(allowOrUnion = true)
            }
            ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected lambda parameter name")
            paramMark.done(ShardElementTypes.LAMBDA_PARAM)
            if (ctx.tokenType == ShardTokenTypes.COMMA) {
                ctx.advance()
            } else {
                break
            }
            if (ctx.currentOffset == before) break
        }
    }

    private companion object {
        val UPPER_BINARY_LEVELS = listOf(
            TokenSet.create(ShardTokenTypes.OR_OR),
            TokenSet.create(ShardTokenTypes.AND_AND),
            TokenSet.create(
                ShardTokenTypes.EQUALS_EQUALS,
                ShardTokenTypes.BANG_EQUALS,
                ShardTokenTypes.EQUALS_EQUALS_EQUALS,
                ShardTokenTypes.BANG_EQUALS_EQUALS,
            ),
        )

        val LOWER_BINARY_LEVELS = listOf(
            TokenSet.create(ShardTokenTypes.ELVIS),
            TokenSet.create(ShardTokenTypes.RANGE),
            TokenSet.create(ShardTokenTypes.PLUS, ShardTokenTypes.MINUS),
            TokenSet.create(ShardTokenTypes.STAR, ShardTokenTypes.SLASH, ShardTokenTypes.PERCENT),
        )

        val COMPARISON_OPS = TokenSet.create(
            ShardTokenTypes.LESS,
            ShardTokenTypes.LESS_EQUALS,
            ShardTokenTypes.GREATER,
            ShardTokenTypes.GREATER_EQUALS,
        )

        val POSTFIX_UNARY_OPS = TokenSet.create(
            ShardTokenTypes.PLUS_PLUS,
            ShardTokenTypes.MINUS_MINUS,
            ShardTokenTypes.BANG,
        )

        val LITERAL_TOKENS = TokenSet.create(
            ShardTokenTypes.INT_LITERAL,
            ShardTokenTypes.DOUBLE_LITERAL,
            ShardTokenTypes.CHAR_LITERAL,
            ShardTokenTypes.KW_TRUE,
            ShardTokenTypes.KW_FALSE,
            ShardTokenTypes.KW_THIS,
            ShardTokenTypes.KW_NULL,
            ShardTokenTypes.KW_ERROR,
        )

        val PRIMARY_RECOVERY_STOPS = TokenSet.create(
            ShardTokenTypes.RPAREN,
            ShardTokenTypes.RBRACKET,
            ShardTokenTypes.RBRACE,
            ShardTokenTypes.COMMA,
            ShardTokenTypes.SEMICOLON,
        )

        val RBRACE_OR_SEMICOLON = TokenSet.create(ShardTokenTypes.RBRACE, ShardTokenTypes.SEMICOLON)
    }
}
