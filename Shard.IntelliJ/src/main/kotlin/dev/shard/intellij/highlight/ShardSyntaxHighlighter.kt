package dev.shard.intellij.highlight

import com.intellij.lexer.Lexer
import com.intellij.openapi.editor.colors.TextAttributesKey
import com.intellij.openapi.fileTypes.SyntaxHighlighterBase
import com.intellij.psi.TokenType
import com.intellij.psi.tree.IElementType
import dev.shard.intellij.lexer.ShardHighlightingLexer
import dev.shard.intellij.lexer.ShardTokenTypes

class ShardSyntaxHighlighter : SyntaxHighlighterBase() {

    override fun getHighlightingLexer(): Lexer = ShardHighlightingLexer()

    override fun getTokenHighlights(tokenType: IElementType): Array<TextAttributesKey> =
        HIGHLIGHT_MAP[tokenType] ?: TextAttributesKey.EMPTY_ARRAY

    companion object {
        private val HIGHLIGHT_MAP: Map<IElementType, Array<TextAttributesKey>> = buildMap {
            fun assign(key: TextAttributesKey, vararg types: IElementType) {
                val array = arrayOf(key)
                for (type in types) {
                    put(type, array)
                }
            }

            assign(ShardTextAttributes.KEYWORD, *ShardTokenTypes.KEYWORDS.types)
            assign(ShardTextAttributes.PRIMITIVE_TYPE, ShardTokenTypes.PRIMITIVE_TYPE)
            assign(ShardTextAttributes.IDENTIFIER, ShardTokenTypes.IDENTIFIER)
            assign(ShardTextAttributes.NUMBER, ShardTokenTypes.INT_LITERAL, ShardTokenTypes.DOUBLE_LITERAL)
            assign(
                ShardTextAttributes.STRING,
                ShardTokenTypes.STRING_START,
                ShardTokenTypes.STRING_TEXT,
                ShardTokenTypes.STRING_END,
                ShardTokenTypes.CHAR_LITERAL,
            )
            assign(ShardTextAttributes.VALID_STRING_ESCAPE, ShardTokenTypes.VALID_STRING_ESCAPE)
            assign(
                ShardTextAttributes.INTERPOLATION_BRACES,
                ShardTokenTypes.INTERPOLATION_START,
                ShardTokenTypes.INTERPOLATION_END,
            )
            assign(ShardTextAttributes.LINE_COMMENT, ShardTokenTypes.LINE_COMMENT)
            assign(ShardTextAttributes.BLOCK_COMMENT, ShardTokenTypes.BLOCK_COMMENT)
            assign(ShardTextAttributes.OPERATOR, *ShardTokenTypes.OPERATORS_SET.types)
            assign(ShardTextAttributes.BRACES, ShardTokenTypes.LBRACE, ShardTokenTypes.RBRACE)
            assign(ShardTextAttributes.PARENTHESES, ShardTokenTypes.LPAREN, ShardTokenTypes.RPAREN)
            assign(ShardTextAttributes.BRACKETS, ShardTokenTypes.LBRACKET, ShardTokenTypes.RBRACKET)
            assign(ShardTextAttributes.DOT, ShardTokenTypes.DOT)
            assign(ShardTextAttributes.COMMA, ShardTokenTypes.COMMA)
            assign(ShardTextAttributes.SEMICOLON, ShardTokenTypes.SEMICOLON)
            assign(ShardTextAttributes.BAD_CHARACTER, TokenType.BAD_CHARACTER)
        }
    }
}
