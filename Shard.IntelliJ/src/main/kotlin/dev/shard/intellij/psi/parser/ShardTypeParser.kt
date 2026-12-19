package dev.shard.intellij.psi.parser

import com.intellij.psi.tree.TokenSet
import dev.shard.intellij.lexer.ShardTokenTypes
import dev.shard.intellij.psi.ShardElementTypes

internal class ShardTypeParser(private val session: ShardParserSession) {

    private val ctx = session.ctx
    private val lookahead = session.lookahead

    fun parseTypeParamList() {
        val mark = ctx.mark()
        ctx.parseDelimitedList(
            openToken = ShardTokenTypes.LESS,
            openError = "Expected '<'",
            closeToken = ShardTokenTypes.GREATER,
            closeError = "Expected '>'",
            itemError = "Expected type parameter",
            stopTokens = TYPE_PARAM_STOP_TOKENS,
        ) {
            parseTypeParam()
        }
        mark.done(ShardElementTypes.TYPE_PARAM_LIST)
    }

    private fun parseTypeParam() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected type parameter name")
        if (ctx.tokenType == ShardTokenTypes.COLON) {
            ctx.advance()
            parseTypeRef(allowOrUnion = false)
        }
        mark.done(ShardElementTypes.TYPE_PARAM)
    }

    fun parseTypeArgList() {
        val mark = ctx.mark()
        ctx.parseDelimitedList(
            openToken = ShardTokenTypes.LESS,
            openError = "Expected '<'",
            closeToken = ShardTokenTypes.GREATER,
            closeError = "Expected '>'",
            itemError = "Expected type argument",
            breakOnMissingComma = true,
        ) {
            parseTypeRef(allowOrUnion = true)
        }
        mark.done(ShardElementTypes.TYPE_ARG_LIST)
    }

    fun parseTypeRefList() {
        ctx.parseCommaSeparated { parseTypeRef(allowOrUnion = false) }
    }

    // [mut] Ident[<TypeArg, ...>][?] | FunctionType[?] | PrimaryType or ErrorType
    fun parseTypeRef(allowOrUnion: Boolean) {
        val mark = ctx.mark()
        parsePrimaryTypeRef()
        if (allowOrUnion && ctx.tokenType == ShardTokenTypes.KW_OR) {
            ctx.advance()
            parseTypeRef(allowOrUnion = true)
        }
        mark.done(ShardElementTypes.TYPE_REF)
    }

    private fun parsePrimaryTypeRef() {
        if (ctx.tokenType == ShardTokenTypes.LPAREN) {
            if (lookahead.looksLikeFunctionTypeAfterParen()) {
                parseFunctionType()
            } else {
                ctx.advance()
                parseTypeRef(allowOrUnion = true)
                ctx.expect(ShardTokenTypes.RPAREN, "Expected ')'")
            }
            if (ctx.tokenType == ShardTokenTypes.QUESTION) {
                ctx.advance()
            }
            return
        }

        if (ctx.tokenType == ShardTokenTypes.KW_MUT) {
            ctx.advance()
        }
        ctx.consumeOptionalNamespacePrefix()
        ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected type name")
        if (ctx.tokenType == ShardTokenTypes.LESS) {
            parseTypeArgList()
        }
        if (ctx.tokenType == ShardTokenTypes.COLON) {
            ctx.advance()
            ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected interface name after ':'")
            if (ctx.tokenType == ShardTokenTypes.LESS) {
                parseTypeArgList()
            }
        }
        if (ctx.tokenType == ShardTokenTypes.QUESTION) {
            ctx.advance()
        }
    }

    private fun parseFunctionType() {
        val mark = ctx.mark()
        ctx.parseDelimitedList(
            openToken = ShardTokenTypes.LPAREN,
            openError = "Expected '('",
            closeToken = ShardTokenTypes.RPAREN,
            closeError = "Expected ')'",
            itemError = "Expected parameter type",
            breakOnMissingComma = true,
        ) {
            parseTypeRef(allowOrUnion = true)
        }
        ctx.expect(ShardTokenTypes.ARROW, "Expected '->'")
        parseTypeRef(allowOrUnion = true)
        mark.done(ShardElementTypes.FUNCTION_TYPE)
    }

    private companion object {
        val TYPE_PARAM_STOP_TOKENS = TokenSet.create(
            ShardTokenTypes.LBRACE,
            ShardTokenTypes.LPAREN,
            ShardTokenTypes.RBRACE,
        )
    }
}
