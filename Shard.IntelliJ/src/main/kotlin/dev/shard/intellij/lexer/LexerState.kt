package dev.shard.intellij.lexer

import com.intellij.psi.tree.IElementType

/**
 * Immutable lexical mode representing string, block-comment, and nested interpolation brace-depth state.
 * Encoding fits into 13 non-negative bits so IntelliJ's incremental lexer stores and restores states deterministically.
 */
sealed interface LexerState {
    val inStringText: Boolean
    val inBlockComment: Boolean
    val interpolationDepths: List<Int>

    data object Normal : LexerState {
        override val inStringText: Boolean get() = false
        override val inBlockComment: Boolean get() = false
        override val interpolationDepths: List<Int> get() = emptyList()
    }

    data class InString(override val interpolationDepths: List<Int> = emptyList()) : LexerState {
        override val inStringText: Boolean get() = true
        override val inBlockComment: Boolean get() = false
    }

    data class InBlockComment(override val interpolationDepths: List<Int> = emptyList()) : LexerState {
        override val inStringText: Boolean get() = false
        override val inBlockComment: Boolean get() = true
    }

    data class InInterpolation(override val interpolationDepths: List<Int>) : LexerState {
        init {
            require(interpolationDepths.isNotEmpty()) {
                "InInterpolation requires at least one interpolation brace-depth frame"
            }
        }

        override val inStringText: Boolean get() = false
        override val inBlockComment: Boolean get() = false
    }

    fun enterString(): LexerState = InString(interpolationDepths)

    fun exitString(): LexerState = codeStateFor(interpolationDepths)

    fun enterBlockComment(): LexerState = InBlockComment(interpolationDepths)

    fun exitBlockComment(): LexerState = codeStateFor(interpolationDepths)

    fun enterInterpolation(): LexerState = InInterpolation(interpolationDepths + 0)

    fun openBrace(): Pair<IElementType, LexerState> {
        if (interpolationDepths.isEmpty()) return ShardTokenTypes.LBRACE to this
        val updated = interpolationDepths.dropLast(1) + (interpolationDepths.last() + 1)
        return ShardTokenTypes.LBRACE to InInterpolation(updated)
    }

    fun closeBrace(): Pair<IElementType, LexerState> {
        if (interpolationDepths.isEmpty()) return ShardTokenTypes.RBRACE to this
        val topDepth = interpolationDepths.last()
        if (topDepth == 0) {
            return ShardTokenTypes.INTERPOLATION_END to InString(interpolationDepths.dropLast(1))
        }
        val updated = interpolationDepths.dropLast(1) + (topDepth - 1)
        return ShardTokenTypes.RBRACE to InInterpolation(updated)
    }

    fun encode(): Int {
        val modeBits = when {
            inStringText -> MODE_STRING
            inBlockComment -> MODE_BLOCK_COMMENT
            else -> MODE_CODE
        }
        val count = interpolationDepths.size.coerceAtMost(MAX_ENCODED_FRAMES)
        var encoded = modeBits or (count shl MODE_BITS)
        for (i in 0 until count) {
            val depth = interpolationDepths[i].coerceIn(0, MAX_ENCODED_DEPTH)
            encoded = encoded or (depth shl (HEADER_BITS + i * BITS_PER_DEPTH))
        }
        return encoded
    }

    companion object {
        private const val MODE_CODE = 0
        private const val MODE_STRING = 1
        private const val MODE_BLOCK_COMMENT = 2
        private const val MODE_MASK = 0b11
        private const val MODE_BITS = 2
        private const val COUNT_MASK = 0b11
        private const val HEADER_BITS = 4
        private const val MAX_ENCODED_FRAMES = 3
        private const val BITS_PER_DEPTH = 3
        private const val MAX_ENCODED_DEPTH = (1 shl BITS_PER_DEPTH) - 1

        private fun codeStateFor(depths: List<Int>): LexerState =
            if (depths.isEmpty()) Normal else InInterpolation(depths)

        fun decode(encoded: Int): LexerState {
            if (encoded <= 0) return Normal
            val mode = encoded and MODE_MASK
            val count = (encoded ushr MODE_BITS) and COUNT_MASK
            val depths = List(count) { i ->
                (encoded ushr (HEADER_BITS + i * BITS_PER_DEPTH)) and MAX_ENCODED_DEPTH
            }
            return when (mode) {
                MODE_STRING -> InString(depths)
                MODE_BLOCK_COMMENT -> InBlockComment(depths)
                else -> codeStateFor(depths)
            }
        }
    }
}
