package dev.shard.intellij.psi.parser

import com.intellij.lang.PsiBuilder
import com.intellij.psi.TokenType
import com.intellij.psi.tree.IElementType
import com.intellij.psi.tree.TokenSet
import dev.shard.intellij.lexer.ShardTokenTypes

internal class ShardParserContext(val builder: PsiBuilder) {

    val tokenType: IElementType?
        get() = builder.tokenType

    val tokenText: String?
        get() = builder.tokenText

    val currentOffset: Int
        get() = builder.currentOffset

    fun eof(): Boolean = builder.eof()

    fun advance() = builder.advanceLexer()

    fun lookAhead(steps: Int): IElementType? = builder.lookAhead(steps)

    fun mark(): PsiBuilder.Marker = builder.mark()

    fun error(message: String) = builder.error(message)

    fun expect(expectedType: IElementType, message: String): Boolean {
        if (tokenType == expectedType) {
            advance()
            return true
        }
        error(message)
        return false
    }

    fun isAtStatementTerminator(): Boolean =
        eof() || tokenType == ShardTokenTypes.RBRACE || tokenType == ShardTokenTypes.SEMICOLON

    fun hasNewlineBeforeCurrent(): Boolean {
        if (eof()) return true
        var step = -1
        while (true) {
            val raw = builder.rawLookup(step) ?: return false
            if (raw == TokenType.WHITE_SPACE) {
                val start = builder.rawTokenTypeStart(step)
                val end = if (step == -1) currentOffset else builder.rawTokenTypeStart(step + 1)
                val text = builder.originalText
                val limit = end.coerceAtMost(text.length)
                for (i in start until limit) {
                    if (text[i] == '\n' || text[i] == '\r') return true
                }
                step--
            } else if (raw in ShardTokenTypes.COMMENTS) {
                step--
            } else {
                return false
            }
        }
    }

    fun looksLikeNamespacePrefix(): Boolean {
        if (tokenType != ShardTokenTypes.IDENTIFIER) return false
        var offset = 1
        while (lookAhead(offset) == ShardTokenTypes.SLASH &&
            lookAhead(offset + 1) == ShardTokenTypes.IDENTIFIER
        ) {
            offset += 2
        }
        return lookAhead(offset) == ShardTokenTypes.HASH
    }

    fun consumeOptionalNamespacePrefix(): Boolean {
        if (!looksLikeNamespacePrefix()) return false
        advance()
        while (tokenType == ShardTokenTypes.SLASH) {
            advance()
            expect(ShardTokenTypes.IDENTIFIER, "Expected namespace segment")
        }
        expect(ShardTokenTypes.HASH, "Expected '#'")
        return true
    }

    fun parseCommaSeparated(parseItem: () -> Unit) {
        while (!eof()) {
            parseItem()
            if (tokenType == ShardTokenTypes.COMMA) {
                advance()
            } else {
                break
            }
        }
    }

    fun parseMemberBlock(parseMember: () -> Unit) {
        expect(ShardTokenTypes.LBRACE, "Expected '{'")
        while (!eof() && tokenType != ShardTokenTypes.RBRACE) {
            val before = currentOffset
            parseMember()
            if (currentOffset == before) {
                error("Unexpected token")
                advance()
            }
        }
        expect(ShardTokenTypes.RBRACE, "Expected '}'")
    }

    fun parseStatementSequenceUntilRBrace(unexpectedMessage: String, parseStatement: () -> Unit) {
        while (!eof() && tokenType != ShardTokenTypes.RBRACE) {
            val before = currentOffset
            if (tokenType == ShardTokenTypes.SEMICOLON) {
                advance()
                continue
            }
            parseStatement()
            if (currentOffset == before) {
                error(unexpectedMessage)
                advance()
            }
        }
        expect(ShardTokenTypes.RBRACE, "Expected '}'")
    }

    fun parseDelimitedList(
        openToken: IElementType,
        openError: String,
        closeToken: IElementType,
        closeError: String,
        itemError: String,
        skipLeadingSeparators: TokenSet = TokenSet.EMPTY,
        breakOnMissingComma: Boolean = false,
        stopTokens: TokenSet = TokenSet.EMPTY,
        parseItem: () -> Unit,
    ) {
        expect(openToken, openError)
        while (!eof() && tokenType != closeToken) {
            val before = currentOffset
            if (tokenType in skipLeadingSeparators) {
                advance()
                continue
            }
            parseItem()
            if (tokenType == ShardTokenTypes.COMMA) {
                advance()
            } else if (tokenType != closeToken) {
                if (tokenType in stopTokens) {
                    error(closeError)
                    break
                }
                if (breakOnMissingComma) {
                    break
                }
            }
            if (currentOffset == before) {
                error(itemError)
                advance()
            }
        }
        expect(closeToken, closeError)
    }

    companion object {
        val COMMA_ONLY: TokenSet = TokenSet.create(ShardTokenTypes.COMMA)
        val COMMA_OR_SEMICOLON: TokenSet = TokenSet.create(ShardTokenTypes.COMMA, ShardTokenTypes.SEMICOLON)
    }
}
