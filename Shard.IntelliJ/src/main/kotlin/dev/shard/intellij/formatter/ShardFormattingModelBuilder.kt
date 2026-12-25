package dev.shard.intellij.formatter

import com.intellij.formatting.FormattingContext
import com.intellij.formatting.FormattingModel
import com.intellij.formatting.FormattingModelBuilder
import com.intellij.formatting.FormattingModelProvider
import com.intellij.formatting.SpacingBuilder
import com.intellij.psi.codeStyle.CodeStyleSettings
import com.intellij.psi.tree.TokenSet
import dev.shard.intellij.ShardLanguage
import dev.shard.intellij.lexer.ShardTokenTypes

class ShardFormattingModelBuilder : FormattingModelBuilder {

    override fun createModel(formattingContext: FormattingContext): FormattingModel {
        val file = formattingContext.containingFile
        val settings = formattingContext.codeStyleSettings
        val spacingBuilder = createSpacingBuilder(settings)
        val rootBlock = ShardRootBlock(file.node, spacingBuilder)
        return FormattingModelProvider.createFormattingModelForPsiFile(file, rootBlock, settings)
    }
}

private val CONTROL_KEYWORDS = TokenSet.create(
    ShardTokenTypes.KW_IF,
    ShardTokenTypes.KW_WHILE,
    ShardTokenTypes.KW_FOR,
)

private val BINARY_SPACED_OPERATORS = TokenSet.create(
    ShardTokenTypes.ARROW,
    ShardTokenTypes.EQUALS,
    ShardTokenTypes.PLUS_EQUALS,
    ShardTokenTypes.MINUS_EQUALS,
    ShardTokenTypes.EQUALS_EQUALS_EQUALS,
    ShardTokenTypes.BANG_EQUALS_EQUALS,
    ShardTokenTypes.EQUALS_EQUALS,
    ShardTokenTypes.BANG_EQUALS,
    ShardTokenTypes.LESS_EQUALS,
    ShardTokenTypes.GREATER_EQUALS,
    ShardTokenTypes.AND_AND,
    ShardTokenTypes.OR_OR,
    ShardTokenTypes.ELVIS,
    ShardTokenTypes.KW_OR,
    ShardTokenTypes.KW_IS,
    ShardTokenTypes.KW_AS,
    ShardTokenTypes.KW_WITH,
    ShardTokenTypes.KW_USES,
)

private val DECLARATION_KEYWORDS = TokenSet.create(
    ShardTokenTypes.KW_IMPORT,
    ShardTokenTypes.KW_FUN,
    ShardTokenTypes.KW_VAL,
    ShardTokenTypes.KW_VAR,
    ShardTokenTypes.KW_MUT,
    ShardTokenTypes.KW_ERROR,
    ShardTokenTypes.KW_INTERFACE,
    ShardTokenTypes.KW_LIBRARY,
    ShardTokenTypes.KW_DATA,
    ShardTokenTypes.KW_USE,
    ShardTokenTypes.KW_REVOKE,
    ShardTokenTypes.KW_USELIB,
    ShardTokenTypes.KW_BY,
    ShardTokenTypes.KW_IN,
    ShardTokenTypes.KW_NOT,
    ShardTokenTypes.KW_TEST,
)

private val POSTFIX_NO_SPACE_BEFORE = TokenSet.create(
    ShardTokenTypes.COMMA,
    ShardTokenTypes.SEMICOLON,
    ShardTokenTypes.QUESTION,
    ShardTokenTypes.PLUS_PLUS,
    ShardTokenTypes.MINUS_MINUS,
)

private fun createSpacingBuilder(settings: CodeStyleSettings): SpacingBuilder =
    SpacingBuilder(settings, ShardLanguage)
        .between(CONTROL_KEYWORDS, ShardTokenTypes.LPAREN).spaces(1)
        .between(ShardTokenTypes.IDENTIFIER, ShardTokenTypes.LPAREN).spaces(0)
        .after(ShardTokenTypes.LPAREN).spaces(0)
        .before(ShardTokenTypes.RPAREN).spaces(0)
        .after(ShardTokenTypes.LBRACKET).spaces(0)
        .before(ShardTokenTypes.RBRACKET).spaces(0)
        .before(POSTFIX_NO_SPACE_BEFORE).spaces(0)
        .after(ShardTokenTypes.COMMA).spaces(1)
        .after(ShardTokenTypes.SEMICOLON).spaces(1)
        .around(ShardTokenTypes.DOT).spaces(0)
        .around(ShardTokenTypes.DOUBLE_COLON).spaces(0)
        .around(ShardTokenTypes.HASH).spaces(0)
        .before(ShardTokenTypes.LBRACE).spaces(1)
        .around(BINARY_SPACED_OPERATORS).spaces(1)
        .after(DECLARATION_KEYWORDS).spaces(1)
        .after(ShardTokenTypes.STRING_START).spaces(0)
        .before(ShardTokenTypes.STRING_END).spaces(0)
        .after(ShardTokenTypes.INTERPOLATION_START).spaces(0)
        .before(ShardTokenTypes.INTERPOLATION_END).spaces(0)
