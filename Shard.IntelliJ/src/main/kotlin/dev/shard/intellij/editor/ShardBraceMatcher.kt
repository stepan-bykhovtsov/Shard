package dev.shard.intellij.editor

import com.intellij.lang.BracePair
import com.intellij.lang.PairedBraceMatcher
import com.intellij.psi.PsiFile
import com.intellij.psi.TokenType
import com.intellij.psi.tree.IElementType
import dev.shard.intellij.lexer.ShardTokenTypes

class ShardBraceMatcher : PairedBraceMatcher {

    override fun getPairs(): Array<BracePair> = PAIRS

    override fun isPairedBracesAllowedBeforeType(lbraceType: IElementType, contextType: IElementType?): Boolean =
        contextType == null ||
            contextType == TokenType.WHITE_SPACE ||
            contextType in ALLOWED_BEFORE_TOKENS

    override fun getCodeConstructStart(file: PsiFile, openingBraceOffset: Int): Int = openingBraceOffset

    companion object {
        private val PAIRS = arrayOf(
            BracePair(ShardTokenTypes.LBRACE, ShardTokenTypes.RBRACE, true),
            BracePair(ShardTokenTypes.LPAREN, ShardTokenTypes.RPAREN, false),
            BracePair(ShardTokenTypes.LBRACKET, ShardTokenTypes.RBRACKET, false),
            BracePair(ShardTokenTypes.INTERPOLATION_START, ShardTokenTypes.INTERPOLATION_END, false),
        )

        private val ALLOWED_BEFORE_TOKENS = setOf(
            ShardTokenTypes.RBRACE,
            ShardTokenTypes.RPAREN,
            ShardTokenTypes.RBRACKET,
            ShardTokenTypes.INTERPOLATION_END,
            ShardTokenTypes.COMMA,
            ShardTokenTypes.SEMICOLON,
            ShardTokenTypes.DOT,
            ShardTokenTypes.LINE_COMMENT,
            ShardTokenTypes.BLOCK_COMMENT,
        )
    }
}
