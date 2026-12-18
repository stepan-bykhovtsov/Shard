package dev.shard.intellij.lexer

import com.intellij.lexer.LexerBase
import com.intellij.psi.TokenType
import com.intellij.psi.tree.IElementType

/**
 * Highlighting lexer wrapping [ShardLexer] with string escape splitting and
 * contextual primitive type recognition (excluding member access names like `obj.string`).
 */
class ShardHighlightingLexer : LexerBase() {

    private val delegate = ShardLexer(splitStringEscapes = true)
    private var prevWasMemberAccess: Boolean = false

    override fun start(buffer: CharSequence, startOffset: Int, endOffset: Int, initialState: Int) {
        prevWasMemberAccess = (initialState and 1) != 0
        delegate.start(buffer, startOffset, endOffset, initialState ushr 1)
    }

    override fun getState(): Int =
        (delegate.state shl 1) or (if (prevWasMemberAccess) 1 else 0)

    override fun getTokenType(): IElementType? {
        val raw = delegate.tokenType ?: return null
        if (raw == ShardTokenTypes.IDENTIFIER &&
            !prevWasMemberAccess &&
            delegate.tokenText in ShardTokenTypes.PRIMITIVE_TYPES
        ) {
            return ShardTokenTypes.PRIMITIVE_TYPE
        }
        return raw
    }

    override fun getTokenStart(): Int = delegate.tokenStart

    override fun getTokenEnd(): Int = delegate.tokenEnd

    override fun advance() {
        val raw = delegate.tokenType
        if (raw != null && raw != TokenType.WHITE_SPACE && raw !in ShardTokenTypes.COMMENTS) {
            prevWasMemberAccess = raw == ShardTokenTypes.DOT || raw == ShardTokenTypes.DOUBLE_COLON || raw == ShardTokenTypes.HASH
        }
        delegate.advance()
    }

    override fun getBufferSequence(): CharSequence = delegate.bufferSequence

    override fun getBufferEnd(): Int = delegate.bufferEnd
}
