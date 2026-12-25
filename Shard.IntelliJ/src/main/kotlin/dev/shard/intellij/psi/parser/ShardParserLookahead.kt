package dev.shard.intellij.psi.parser

import dev.shard.intellij.lexer.ShardTokenTypes

internal enum class ForHeaderKind {
    C_STYLE,
    FOR_IN,
    RANGE,
    OTHER,
}

internal class ShardParserLookahead(private val ctx: ShardParserContext) {

    fun isContextualInner(): Boolean =
        ctx.tokenType == ShardTokenTypes.IDENTIFIER && ctx.tokenText == "inner"

    fun isUsesClauseStart(): Boolean =
        ctx.tokenType == ShardTokenTypes.KW_USES ||
            (isContextualInner() && ctx.lookAhead(1) == ShardTokenTypes.KW_USES)

    fun isInnerModifierInDeclAhead(): Boolean {
        if (!isContextualInner()) return false
        val next = ctx.lookAhead(1)
        return next == ShardTokenTypes.KW_MUT ||
            next == ShardTokenTypes.KW_VAL ||
            next == ShardTokenTypes.KW_VAR ||
            next == ShardTokenTypes.IDENTIFIER ||
            next == ShardTokenTypes.LPAREN
    }

    fun isInnerModifierInStmtAhead(): Boolean {
        if (!isContextualInner()) return false
        val next = ctx.lookAhead(1)
        if (next == ShardTokenTypes.KW_MUT || next == ShardTokenTypes.KW_VAL || next == ShardTokenTypes.KW_VAR) {
            return true
        }
        val mark = ctx.mark()
        ctx.advance()
        val ok = tryConsumeTypeRefForLookahead() &&
            ctx.tokenType == ShardTokenTypes.IDENTIFIER &&
            !ctx.hasNewlineBeforeCurrent()
        mark.rollbackTo()
        return ok
    }

    fun looksLikeAnonImplMemberBlock(): Boolean {
        if (ctx.tokenType != ShardTokenTypes.LBRACE) return false
        val mark = ctx.mark()
        ctx.advance()
        var depth = 1
        var atLineStart = true
        while (!ctx.eof() && depth > 0) {
            val tt = ctx.tokenType
            when (tt) {
                ShardTokenTypes.LBRACE -> {
                    depth++
                    atLineStart = false
                    ctx.advance()
                }
                ShardTokenTypes.RBRACE -> {
                    depth--
                    atLineStart = false
                    ctx.advance()
                }
                else -> {
                    if (depth == 1) {
                        if (tt == ShardTokenTypes.SEMICOLON || ctx.hasNewlineBeforeCurrent()) {
                            atLineStart = true
                        }
                        if (atLineStart) {
                            if (isAnonImplMemberStarter(tt)) {
                                mark.rollbackTo()
                                return true
                            }
                            atLineStart = false
                        }
                    }
                    ctx.advance()
                }
            }
        }
        mark.rollbackTo()
        return false
    }

    private fun isAnonImplMemberStarter(tt: com.intellij.psi.tree.IElementType?): Boolean =
        tt == ShardTokenTypes.KW_FUN ||
            (tt == ShardTokenTypes.KW_MUT && ctx.lookAhead(1) == ShardTokenTypes.KW_FUN) ||
            tt == ShardTokenTypes.KW_BY ||
            (tt == ShardTokenTypes.IDENTIFIER && ctx.lookAhead(1) == ShardTokenTypes.KW_BY)

    fun looksLikeImplDecl(): Boolean {
        if (ctx.tokenType != ShardTokenTypes.IDENTIFIER) return false
        val mark = ctx.mark()
        ctx.advance()
        if (ctx.tokenType == ShardTokenTypes.LESS && !skipBalancedAngles(allowColon = true)) {
            mark.rollbackTo()
            return false
        }
        val ok = ctx.tokenType == ShardTokenTypes.COLON && ctx.lookAhead(1) == ShardTokenTypes.IDENTIFIER
        mark.rollbackTo()
        return ok
    }

    fun looksLikeTypedVarDecl(): Boolean {
        if (ctx.tokenType != ShardTokenTypes.IDENTIFIER && ctx.tokenType != ShardTokenTypes.LPAREN) {
            return false
        }
        val mark = ctx.mark()
        var ok = tryConsumeTypeRefForLookahead() &&
            ctx.tokenType == ShardTokenTypes.IDENTIFIER &&
            !ctx.hasNewlineBeforeCurrent()
        if (ok) {
            ctx.advance()
            ok = ctx.isAtStatementTerminator() ||
                ctx.tokenType == ShardTokenTypes.EQUALS ||
                ctx.hasNewlineBeforeCurrent()
        }
        mark.rollbackTo()
        return ok
    }

    fun hasTypeBeforeVarName(): Boolean {
        val mark = ctx.mark()
        val ok = tryConsumeTypeRefForLookahead() &&
            ctx.tokenType == ShardTokenTypes.IDENTIFIER &&
            !ctx.hasNewlineBeforeCurrent()
        mark.rollbackTo()
        return ok
    }

    fun looksLikeDelegateBy(): Boolean =
        looksLikeQualifiedTypeHeadThen { ctx.tokenType == ShardTokenTypes.KW_BY }

    fun looksLikeUseInterfaceImpl(): Boolean =
        looksLikeQualifiedTypeHeadThen {
            ctx.tokenType == ShardTokenTypes.LBRACE && !ctx.hasNewlineBeforeCurrent()
        }

    private inline fun looksLikeQualifiedTypeHeadThen(predicate: () -> Boolean): Boolean {
        if (ctx.tokenType != ShardTokenTypes.IDENTIFIER) return false
        val mark = ctx.mark()
        ctx.consumeOptionalNamespacePrefix()
        if (ctx.tokenType != ShardTokenTypes.IDENTIFIER) {
            mark.rollbackTo()
            return false
        }
        ctx.advance()
        if (ctx.tokenType == ShardTokenTypes.LESS && !skipBalancedAngles(allowColon = false)) {
            mark.rollbackTo()
            return false
        }
        val ok = predicate()
        mark.rollbackTo()
        return ok
    }

    fun looksLikeFunctionTypeAfterParen(): Boolean {
        if (ctx.tokenType != ShardTokenTypes.LPAREN) return false
        val mark = ctx.mark()
        var depth = 0
        while (!ctx.eof()) {
            when (ctx.tokenType) {
                ShardTokenTypes.LPAREN -> depth++
                ShardTokenTypes.RPAREN -> {
                    depth--
                    if (depth == 0) {
                        ctx.advance()
                        val isFn = ctx.tokenType == ShardTokenTypes.ARROW
                        mark.rollbackTo()
                        return isFn
                    }
                }
                ShardTokenTypes.LBRACE, ShardTokenTypes.RBRACE, ShardTokenTypes.SEMICOLON -> {
                    mark.rollbackTo()
                    return false
                }
            }
            ctx.advance()
        }
        mark.rollbackTo()
        return false
    }

    private fun tryConsumeTypeRefForLookahead(): Boolean {
        if (!tryConsumePrimaryTypeRefForLookahead()) return false
        while (ctx.tokenType == ShardTokenTypes.KW_OR) {
            ctx.advance()
            if (!tryConsumePrimaryTypeRefForLookahead()) return false
        }
        return true
    }

    private fun tryConsumePrimaryTypeRefForLookahead(): Boolean {
        if (ctx.tokenType == ShardTokenTypes.LPAREN) {
            if (!tryConsumeParenTypeRefForLookahead()) return false
            if (ctx.tokenType == ShardTokenTypes.QUESTION) ctx.advance()
            return true
        }
        if (ctx.tokenType == ShardTokenTypes.KW_MUT) {
            ctx.advance()
        }
        ctx.consumeOptionalNamespacePrefix()
        if (ctx.tokenType != ShardTokenTypes.IDENTIFIER) return false
        ctx.advance()
        if (ctx.tokenType == ShardTokenTypes.LESS && !skipBalancedAngles(allowColon = false)) {
            return false
        }
        if (ctx.tokenType == ShardTokenTypes.COLON) {
            ctx.advance()
            if (ctx.tokenType != ShardTokenTypes.IDENTIFIER) return false
            ctx.advance()
            if (ctx.tokenType == ShardTokenTypes.LESS && !skipBalancedAngles(allowColon = false)) {
                return false
            }
        }
        if (ctx.tokenType == ShardTokenTypes.QUESTION) {
            ctx.advance()
        }
        return true
    }

    private fun tryConsumeParenTypeRefForLookahead(): Boolean {
        ctx.advance() // '('
        if (ctx.tokenType == ShardTokenTypes.RPAREN) {
            ctx.advance()
            if (ctx.tokenType != ShardTokenTypes.ARROW) return false
            ctx.advance()
            return tryConsumePrimaryTypeRefForLookahead()
        }
        if (!tryConsumeTypeRefForLookahead()) return false
        if (ctx.tokenType == ShardTokenTypes.COMMA) {
            while (ctx.tokenType == ShardTokenTypes.COMMA) {
                ctx.advance()
                if (!tryConsumeTypeRefForLookahead()) return false
            }
            if (ctx.tokenType != ShardTokenTypes.RPAREN) return false
            ctx.advance()
            if (ctx.tokenType != ShardTokenTypes.ARROW) return false
            ctx.advance()
            return tryConsumePrimaryTypeRefForLookahead()
        }
        if (ctx.tokenType != ShardTokenTypes.RPAREN) return false
        ctx.advance()
        if (ctx.tokenType == ShardTokenTypes.ARROW) {
            ctx.advance()
            return tryConsumePrimaryTypeRefForLookahead()
        }
        return true
    }

    private fun tryConsumeTypeArgForLookahead(): Boolean {
        if (ctx.tokenType == ShardTokenTypes.INT_LITERAL) {
            ctx.advance()
            return true
        }
        return tryConsumeTypeRefForLookahead()
    }

    fun skipBalancedAngles(allowColon: Boolean): Boolean {
        if (ctx.tokenType != ShardTokenTypes.LESS) return false
        val mark = ctx.mark()
        if (!allowColon) {
            ctx.advance()
            while (!ctx.eof()) {
                if (!tryConsumeTypeArgForLookahead()) {
                    mark.rollbackTo()
                    return false
                }
                when (ctx.tokenType) {
                    ShardTokenTypes.COMMA -> ctx.advance()
                    ShardTokenTypes.GREATER -> {
                        ctx.advance()
                        mark.drop()
                        return true
                    }
                    else -> {
                        mark.rollbackTo()
                        return false
                    }
                }
            }
            mark.rollbackTo()
            return false
        }
        var depth = 0
        while (!ctx.eof()) {
            when (ctx.tokenType) {
                ShardTokenTypes.LESS -> depth++
                ShardTokenTypes.GREATER -> {
                    depth--
                    if (depth == 0) {
                        ctx.advance()
                        mark.drop()
                        return true
                    }
                }
                ShardTokenTypes.COLON,
                ShardTokenTypes.INT_LITERAL,
                ShardTokenTypes.IDENTIFIER,
                ShardTokenTypes.SLASH,
                ShardTokenTypes.HASH,
                ShardTokenTypes.COMMA,
                ShardTokenTypes.QUESTION,
                ShardTokenTypes.KW_MUT,
                ShardTokenTypes.KW_OR,
                ShardTokenTypes.LPAREN,
                ShardTokenTypes.RPAREN,
                ShardTokenTypes.ARROW -> Unit
                else -> {
                    mark.rollbackTo()
                    return false
                }
            }
            ctx.advance()
        }
        mark.rollbackTo()
        return false
    }

    fun looksLikeTypeArgListForExpr(): Boolean {
        if (ctx.tokenType != ShardTokenTypes.LESS) return false
        val mark = ctx.mark()
        val closed = skipBalancedAngles(allowColon = false)
        val next = ctx.tokenType
        val ok = closed && (
            next == ShardTokenTypes.COLON ||
                next == ShardTokenTypes.LPAREN ||
                next == ShardTokenTypes.DOUBLE_COLON ||
                next == ShardTokenTypes.DOT ||
                next == ShardTokenTypes.LBRACE
            )
        mark.rollbackTo()
        return ok
    }

    fun hasLambdaParamsArrow(): Boolean {
        val mark = ctx.mark()
        val hasParen = ctx.tokenType == ShardTokenTypes.LPAREN
        if (hasParen) ctx.advance()

        val ok = when {
            ctx.tokenType == ShardTokenTypes.ARROW && !hasParen -> true
            hasParen && ctx.tokenType == ShardTokenTypes.RPAREN -> {
                ctx.advance()
                ctx.tokenType == ShardTokenTypes.ARROW
            }
            else -> tryConsumeLambdaParamsForLookahead(hasParen) && ctx.tokenType == ShardTokenTypes.ARROW
        }
        mark.rollbackTo()
        return ok
    }

    private fun tryConsumeLambdaParamsForLookahead(hasParen: Boolean): Boolean {
        while (!ctx.eof()) {
            val before = ctx.currentOffset
            if (hasTypeBeforeVarName()) {
                tryConsumeTypeRefForLookahead()
            }
            if (ctx.tokenType != ShardTokenTypes.IDENTIFIER) return false
            ctx.advance()
            if (ctx.tokenType == ShardTokenTypes.COMMA) {
                ctx.advance()
            } else {
                break
            }
            if (ctx.currentOffset == before) return false
        }
        if (hasParen) {
            if (ctx.tokenType != ShardTokenTypes.RPAREN) return false
            ctx.advance()
        }
        return true
    }

    fun detectForHeaderKind(): ForHeaderKind {
        val mark = ctx.mark()
        var parenDepth = 0
        var hasIn = false
        var isRange = false
        var first = true
        while (!ctx.eof()) {
            val tt = ctx.tokenType
            if (parenDepth == 0) {
                if (tt == ShardTokenTypes.RPAREN || tt == ShardTokenTypes.LBRACE) break
                if (tt == ShardTokenTypes.SEMICOLON) {
                    mark.rollbackTo()
                    return ForHeaderKind.C_STYLE
                }
                if (tt == ShardTokenTypes.KW_IN) hasIn = true
                if (first && tt == ShardTokenTypes.IDENTIFIER && ctx.lookAhead(1) == ShardTokenTypes.EQUALS) {
                    isRange = true
                }
                first = false
            }
            if (tt == ShardTokenTypes.LPAREN) parenDepth++
            if (tt == ShardTokenTypes.RPAREN) parenDepth--
            ctx.advance()
        }
        mark.rollbackTo()
        return when {
            hasIn -> ForHeaderKind.FOR_IN
            isRange -> ForHeaderKind.RANGE
            else -> ForHeaderKind.OTHER
        }
    }
}
