package dev.shard.intellij.highlight

import com.intellij.openapi.editor.DefaultLanguageHighlighterColors
import com.intellij.openapi.editor.HighlighterColors
import com.intellij.openapi.editor.colors.TextAttributesKey
import com.intellij.openapi.editor.colors.TextAttributesKey.createTextAttributesKey

object ShardTextAttributes {
    @JvmField val KEYWORD: TextAttributesKey =
        createTextAttributesKey("SHARD_KEYWORD", DefaultLanguageHighlighterColors.KEYWORD)

    @JvmField val PRIMITIVE_TYPE: TextAttributesKey =
        createTextAttributesKey("SHARD_PRIMITIVE_TYPE", DefaultLanguageHighlighterColors.PREDEFINED_SYMBOL)

    @JvmField val IDENTIFIER: TextAttributesKey =
        createTextAttributesKey("SHARD_IDENTIFIER", DefaultLanguageHighlighterColors.IDENTIFIER)

    @JvmField val FUNCTION_DECLARATION: TextAttributesKey =
        createTextAttributesKey("SHARD_FUNCTION_DECLARATION", DefaultLanguageHighlighterColors.FUNCTION_DECLARATION)

    @JvmField val FUNCTION_CALL: TextAttributesKey =
        createTextAttributesKey("SHARD_FUNCTION_CALL", DefaultLanguageHighlighterColors.FUNCTION_CALL)

    @JvmField val LOCAL_VARIABLE: TextAttributesKey =
        createTextAttributesKey("SHARD_LOCAL_VARIABLE", DefaultLanguageHighlighterColors.LOCAL_VARIABLE)

    @JvmField val MUTABLE_VARIABLE: TextAttributesKey =
        createTextAttributesKey("SHARD_MUTABLE_VARIABLE", DefaultLanguageHighlighterColors.REASSIGNED_LOCAL_VARIABLE)

    @JvmField val PARAMETER: TextAttributesKey =
        createTextAttributesKey("SHARD_PARAMETER", DefaultLanguageHighlighterColors.PARAMETER)

    @JvmField val FIELD: TextAttributesKey =
        createTextAttributesKey("SHARD_FIELD", DefaultLanguageHighlighterColors.INSTANCE_FIELD)

    @JvmField val NUMBER: TextAttributesKey =
        createTextAttributesKey("SHARD_NUMBER", DefaultLanguageHighlighterColors.NUMBER)

    @JvmField val STRING: TextAttributesKey =
        createTextAttributesKey("SHARD_STRING", DefaultLanguageHighlighterColors.STRING)

    @JvmField val VALID_STRING_ESCAPE: TextAttributesKey =
        createTextAttributesKey("SHARD_VALID_STRING_ESCAPE", DefaultLanguageHighlighterColors.VALID_STRING_ESCAPE)

    @JvmField val INTERPOLATION_BRACES: TextAttributesKey =
        createTextAttributesKey("SHARD_INTERPOLATION_BRACES", DefaultLanguageHighlighterColors.VALID_STRING_ESCAPE)

    @JvmField val LINE_COMMENT: TextAttributesKey =
        createTextAttributesKey("SHARD_LINE_COMMENT", DefaultLanguageHighlighterColors.LINE_COMMENT)

    @JvmField val BLOCK_COMMENT: TextAttributesKey =
        createTextAttributesKey("SHARD_BLOCK_COMMENT", DefaultLanguageHighlighterColors.BLOCK_COMMENT)

    @JvmField val OPERATOR: TextAttributesKey =
        createTextAttributesKey("SHARD_OPERATOR", DefaultLanguageHighlighterColors.OPERATION_SIGN)

    @JvmField val BRACES: TextAttributesKey =
        createTextAttributesKey("SHARD_BRACES", DefaultLanguageHighlighterColors.BRACES)

    @JvmField val PARENTHESES: TextAttributesKey =
        createTextAttributesKey("SHARD_PARENTHESES", DefaultLanguageHighlighterColors.PARENTHESES)

    @JvmField val BRACKETS: TextAttributesKey =
        createTextAttributesKey("SHARD_BRACKETS", DefaultLanguageHighlighterColors.BRACKETS)

    @JvmField val DOT: TextAttributesKey =
        createTextAttributesKey("SHARD_DOT", DefaultLanguageHighlighterColors.DOT)

    @JvmField val COMMA: TextAttributesKey =
        createTextAttributesKey("SHARD_COMMA", DefaultLanguageHighlighterColors.COMMA)

    @JvmField val SEMICOLON: TextAttributesKey =
        createTextAttributesKey("SHARD_SEMICOLON", DefaultLanguageHighlighterColors.SEMICOLON)

    @JvmField val BAD_CHARACTER: TextAttributesKey =
        createTextAttributesKey("SHARD_BAD_CHARACTER", HighlighterColors.BAD_CHARACTER)
}
