package dev.shard.intellij.lexer

import com.intellij.psi.tree.IElementType

/**
 * Immutable lexical mode representing string (regular, raw, triple-quoted), block-comment,
 * and nested interpolation brace-depth state.
 * Encoding fits into 20 non-negative bits so IntelliJ's incremental lexer stores and restores states deterministically.
 */
sealed interface LexerState {
    val inStringText: Boolean
    val inRawString: Boolean
    val inTripleString: Boolean
    val inBlockComment: Boolean
    val expectingImportPath: Boolean
    val inImportPath: Boolean
    val interpolationDepths: List<Int>
    val parentTripleMask: Int

    data object Normal : LexerState {
        override val inStringText: Boolean get() = false
        override val inRawString: Boolean get() = false
        override val inTripleString: Boolean get() = false
        override val inBlockComment: Boolean get() = false
        override val expectingImportPath: Boolean get() = false
        override val inImportPath: Boolean get() = false
        override val interpolationDepths: List<Int> get() = emptyList()
        override val parentTripleMask: Int get() = 0
    }

    data object ExpectingImportPath : LexerState {
        override val inStringText: Boolean get() = false
        override val inRawString: Boolean get() = false
        override val inTripleString: Boolean get() = false
        override val inBlockComment: Boolean get() = false
        override val expectingImportPath: Boolean get() = true
        override val inImportPath: Boolean get() = false
        override val interpolationDepths: List<Int> get() = emptyList()
        override val parentTripleMask: Int get() = 0
    }

    data object InImportPath : LexerState {
        override val inStringText: Boolean get() = false
        override val inRawString: Boolean get() = false
        override val inTripleString: Boolean get() = false
        override val inBlockComment: Boolean get() = false
        override val expectingImportPath: Boolean get() = false
        override val inImportPath: Boolean get() = true
        override val interpolationDepths: List<Int> get() = emptyList()
        override val parentTripleMask: Int get() = 0
    }

    data class InString(
        override val interpolationDepths: List<Int> = emptyList(),
        override val inRawString: Boolean = false,
        override val inTripleString: Boolean = false,
        override val parentTripleMask: Int = 0,
    ) : LexerState {
        override val inStringText: Boolean get() = true
        override val inBlockComment: Boolean get() = false
        override val expectingImportPath: Boolean get() = false
        override val inImportPath: Boolean get() = false
    }

    data class InBlockComment(
        override val interpolationDepths: List<Int> = emptyList(),
        val resumeExpectingImport: Boolean = false,
        override val parentTripleMask: Int = 0,
    ) : LexerState {
        override val inStringText: Boolean get() = false
        override val inRawString: Boolean get() = false
        override val inTripleString: Boolean get() = false
        override val inBlockComment: Boolean get() = true
        override val expectingImportPath: Boolean get() = false
        override val inImportPath: Boolean get() = false
    }

    data class InInterpolation(
        override val interpolationDepths: List<Int>,
        override val parentTripleMask: Int = 0,
    ) : LexerState {
        init {
            require(interpolationDepths.isNotEmpty()) {
                "InInterpolation requires at least one interpolation brace-depth frame"
            }
        }

        override val inStringText: Boolean get() = false
        override val inRawString: Boolean get() = false
        override val inTripleString: Boolean get() = false
        override val inBlockComment: Boolean get() = false
        override val expectingImportPath: Boolean get() = false
        override val inImportPath: Boolean get() = false
    }

    fun enterString(isRaw: Boolean = false, isTriple: Boolean = false): LexerState =
        InString(interpolationDepths, inRawString = isRaw, inTripleString = isTriple, parentTripleMask = parentTripleMask)

    fun exitString(): LexerState = codeStateFor(interpolationDepths, parentTripleMask)

    fun enterBlockComment(): LexerState =
        InBlockComment(interpolationDepths, resumeExpectingImport = expectingImportPath, parentTripleMask = parentTripleMask)

    fun exitBlockComment(): LexerState =
        if (interpolationDepths.isEmpty() && this is InBlockComment && resumeExpectingImport) ExpectingImportPath
        else codeStateFor(interpolationDepths, parentTripleMask)

    fun enterInterpolation(): LexerState =
        InInterpolation(
            interpolationDepths + 0,
            ((parentTripleMask shl 1) or (if (inTripleString) 1 else 0)) and TRIPLE_MASK,
        )

    fun resetImportState(): LexerState =
        if (interpolationDepths.isEmpty()) Normal else this

    fun openBrace(): Pair<IElementType, LexerState> {
        if (interpolationDepths.isEmpty()) return ShardTokenTypes.LBRACE to Normal
        val updated = interpolationDepths.dropLast(1) + (interpolationDepths.last() + 1)
        return ShardTokenTypes.LBRACE to InInterpolation(updated, parentTripleMask)
    }

    fun closeBrace(): Pair<IElementType, LexerState> {
        if (interpolationDepths.isEmpty()) return ShardTokenTypes.RBRACE to Normal
        val topDepth = interpolationDepths.last()
        if (topDepth == 0) {
            val resumeTriple = (parentTripleMask and 1) != 0
            return ShardTokenTypes.INTERPOLATION_END to InString(
                interpolationDepths.dropLast(1),
                inRawString = false,
                inTripleString = resumeTriple,
                parentTripleMask = parentTripleMask ushr 1,
            )
        }
        val updated = interpolationDepths.dropLast(1) + (topDepth - 1)
        return ShardTokenTypes.RBRACE to InInterpolation(updated, parentTripleMask)
    }

    fun encode(): Int {
        val modeBits = when {
            inStringText -> MODE_STRING
            inBlockComment -> MODE_BLOCK_COMMENT
            else -> MODE_CODE
        }
        val importBits = when {
            expectingImportPath -> IMPORT_EXPECTING
            inImportPath -> IMPORT_IN_PATH
            this is InBlockComment && resumeExpectingImport -> IMPORT_EXPECTING
            else -> IMPORT_NONE
        }
        val count = interpolationDepths.size.coerceAtMost(MAX_ENCODED_FRAMES)
        var encoded = modeBits or (count shl MODE_BITS) or (importBits shl IMPORT_SHIFT)
        for (i in 0 until count) {
            val depth = interpolationDepths[i].coerceIn(0, MAX_ENCODED_DEPTH)
            encoded = encoded or (depth shl (HEADER_BITS + i * BITS_PER_DEPTH))
        }
        if (inRawString) encoded = encoded or (1 shl RAW_BIT)
        if (inTripleString) encoded = encoded or (1 shl TRIPLE_BIT)
        encoded = encoded or ((parentTripleMask and TRIPLE_MASK) shl TRIPLE_MASK_SHIFT)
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
        private const val IMPORT_SHIFT = HEADER_BITS + MAX_ENCODED_FRAMES * BITS_PER_DEPTH
        private const val IMPORT_NONE = 0
        private const val IMPORT_EXPECTING = 1
        private const val IMPORT_IN_PATH = 2
        private const val IMPORT_MASK = 0b11
        private const val RAW_BIT = IMPORT_SHIFT + 2
        private const val TRIPLE_BIT = RAW_BIT + 1
        private const val TRIPLE_MASK_SHIFT = TRIPLE_BIT + 1
        private const val TRIPLE_MASK = 0b111

        private fun codeStateFor(depths: List<Int>, tripleMask: Int): LexerState =
            if (depths.isEmpty()) Normal else InInterpolation(depths, tripleMask)

        fun decode(encoded: Int): LexerState {
            if (encoded <= 0) return Normal
            val mode = encoded and MODE_MASK
            val count = (encoded ushr MODE_BITS) and COUNT_MASK
            val importBits = (encoded ushr IMPORT_SHIFT) and IMPORT_MASK
            val isRaw = ((encoded ushr RAW_BIT) and 1) != 0
            val isTriple = ((encoded ushr TRIPLE_BIT) and 1) != 0
            val tripleMask = (encoded ushr TRIPLE_MASK_SHIFT) and TRIPLE_MASK
            val depths = List(count) { i ->
                (encoded ushr (HEADER_BITS + i * BITS_PER_DEPTH)) and MAX_ENCODED_DEPTH
            }
            return when (mode) {
                MODE_STRING -> InString(depths, inRawString = isRaw, inTripleString = isTriple, parentTripleMask = tripleMask)
                MODE_BLOCK_COMMENT -> InBlockComment(depths, resumeExpectingImport = importBits == IMPORT_EXPECTING, parentTripleMask = tripleMask)
                else -> if (depths.isEmpty()) {
                    when (importBits) {
                        IMPORT_EXPECTING -> ExpectingImportPath
                        IMPORT_IN_PATH -> InImportPath
                        else -> Normal
                    }
                } else {
                    InInterpolation(depths, tripleMask)
                }
            }
        }
    }
}
