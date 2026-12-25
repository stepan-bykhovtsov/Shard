package dev.shard.intellij.lexer

import com.intellij.lexer.LexerBase
import com.intellij.psi.TokenType
import com.intellij.psi.tree.IElementType

private data class ScanResult(
    val tokenType: IElementType,
    val tokenEnd: Int,
    val nextState: LexerState,
)

class ShardLexer(
    private val splitStringEscapes: Boolean = false,
) : LexerBase() {

    private var buffer: CharSequence = ""
    private var endOffset: Int = 0
    private var tokenStart: Int = 0
    private var tokenEnd: Int = 0
    private var tokenType: IElementType? = null
    private var currentState: LexerState = LexerState.Normal
    private var nextState: LexerState = LexerState.Normal

    override fun start(buffer: CharSequence, startOffset: Int, endOffset: Int, initialState: Int) {
        this.buffer = buffer
        this.endOffset = endOffset
        this.tokenStart = startOffset
        this.tokenEnd = startOffset
        this.currentState = LexerState.decode(initialState)
        this.nextState = this.currentState
        locateToken()
    }

    override fun getState(): Int = currentState.encode()

    override fun getTokenType(): IElementType? = tokenType

    override fun getTokenStart(): Int = tokenStart

    override fun getTokenEnd(): Int = tokenEnd

    override fun advance() {
        tokenStart = tokenEnd
        currentState = nextState
        locateToken()
    }

    override fun getBufferSequence(): CharSequence = buffer

    override fun getBufferEnd(): Int = endOffset

    private fun locateToken() {
        if (tokenStart >= endOffset) {
            tokenType = null
            tokenEnd = tokenStart
            nextState = currentState
            return
        }

        val result = when {
            currentState.inBlockComment -> scanInsideBlockComment(buffer, tokenStart, endOffset, currentState)
            currentState.inStringText -> scanInsideString(buffer, tokenStart, endOffset, currentState, splitStringEscapes)
            else -> scanOutsideString(buffer, tokenStart, endOffset, currentState)
        }

        tokenType = result.tokenType
        tokenEnd = result.tokenEnd
        nextState = result.nextState
    }
}

private fun scanInsideString(
    buffer: CharSequence,
    start: Int,
    endOffset: Int,
    state: LexerState,
    splitEscapes: Boolean,
): ScanResult {
    val first = buffer[start]
    if (state.inTripleString) {
        if (matchesAt(buffer, start, endOffset, "\"\"\"")) {
            val afterRun = scanWhile(buffer, start, endOffset) { it == '"' }
            val runLen = afterRun - start
            return if (runLen > 3) {
                ScanResult(ShardTokenTypes.STRING_TEXT, afterRun - 3, state)
            } else {
                ScanResult(ShardTokenTypes.STRING_END, start + 3, state.exitString())
            }
        }
    } else if (first == '"') {
        return ScanResult(ShardTokenTypes.STRING_END, start + 1, state.exitString())
    }
    if (!state.inRawString) {
        if (first == '{') {
            return ScanResult(ShardTokenTypes.INTERPOLATION_START, start + 1, state.enterInterpolation())
        }
        if (first == '\\') {
            if (isRecognizedEscape(buffer, start, endOffset)) {
                if (splitEscapes) {
                    return ScanResult(ShardTokenTypes.VALID_STRING_ESCAPE, start + 2, state)
                }
            } else {
                val badEnd = if (start + 1 < endOffset) start + 2 else start + 1
                return ScanResult(TokenType.BAD_CHARACTER, badEnd, state)
            }
        }
    }
    val textEnd = findStringTextEnd(buffer, start, endOffset, state, splitEscapes)
    return ScanResult(ShardTokenTypes.STRING_TEXT, textEnd, state)
}

private fun findStringTextEnd(
    buffer: CharSequence,
    start: Int,
    endOffset: Int,
    state: LexerState,
    splitEscapes: Boolean,
): Int {
    var pos = start
    while (pos < endOffset) {
        val c = buffer[pos]
        if (state.inTripleString) {
            if (matchesAt(buffer, pos, endOffset, "\"\"\"")) break
        } else if (c == '"') {
            break
        }
        if (!state.inRawString) {
            if (c == '{') break
            if (c == '\\') {
                val recognized = isRecognizedEscape(buffer, pos, endOffset)
                if (splitEscapes || !recognized) break
                pos += 2
                continue
            }
        }
        pos++
    }
    return pos
}

private fun isRecognizedEscape(buffer: CharSequence, pos: Int, endOffset: Int): Boolean =
    buffer[pos] == '\\' &&
        pos + 1 < endOffset &&
        buffer[pos + 1] in ShardTokenTypes.RECOGNIZED_STRING_ESCAPES

private fun scanOutsideString(
    buffer: CharSequence,
    start: Int,
    endOffset: Int,
    state: LexerState,
): ScanResult {
    val c = buffer[start]
    return when {
        isShardWhitespace(c) -> scanWhitespace(buffer, start, endOffset, state)
        c == '/' && start + 1 < endOffset && buffer[start + 1] == '/' -> scanLineComment(buffer, start, endOffset, state.resetImportState())
        c == '/' && start + 1 < endOffset && buffer[start + 1] == '*' && !state.inImportPath ->
            scanBlockCommentSegment(buffer, start + 2, endOffset, state.enterBlockComment())
        c == 'r' && start + 1 < endOffset && buffer[start + 1] == '"' -> {
            val isTriple = matchesAt(buffer, start + 1, endOffset, "\"\"\"")
            val len = if (isTriple) 4 else 2
            ScanResult(ShardTokenTypes.STRING_START, start + len, state.resetImportState().enterString(isRaw = true, isTriple = isTriple))
        }
        c == '"' -> {
            val isTriple = matchesAt(buffer, start, endOffset, "\"\"\"")
            val len = if (isTriple) 3 else 1
            ScanResult(ShardTokenTypes.STRING_START, start + len, state.resetImportState().enterString(isRaw = false, isTriple = isTriple))
        }
        c == '\'' -> scanCharLiteral(buffer, start, endOffset, state.resetImportState())
        c == '{' -> state.resetImportState().openBrace().let { (type, next) -> ScanResult(type, start + 1, next) }
        c == '}' -> state.resetImportState().closeBrace().let { (type, next) -> ScanResult(type, start + 1, next) }
        c.isDigit() -> scanNumber(buffer, start, endOffset, state.resetImportState())
        isIdentifierStart(c) -> scanIdentifierOrKeyword(buffer, start, endOffset, state)
        else -> scanOperatorOrBadCharacter(buffer, start, endOffset, state)
    }
}

private fun scanWhitespace(
    buffer: CharSequence,
    start: Int,
    endOffset: Int,
    state: LexerState,
): ScanResult {
    var pos = start
    var hasLineBreak = false
    while (pos < endOffset && isShardWhitespace(buffer[pos])) {
        if (isLineBreak(buffer[pos])) hasLineBreak = true
        pos++
    }
    val nextState = if (hasLineBreak || state.inImportPath) state.resetImportState() else state
    return ScanResult(TokenType.WHITE_SPACE, pos, nextState)
}

private fun scanCharLiteral(
    buffer: CharSequence,
    start: Int,
    endOffset: Int,
    state: LexerState,
): ScanResult {
    var pos = start + 1
    if (pos >= endOffset || isLineBreak(buffer[pos])) {
        return ScanResult(TokenType.BAD_CHARACTER, pos, state)
    }
    if (buffer[pos] == '\'') {
        return ScanResult(TokenType.BAD_CHARACTER, pos + 1, state)
    }
    if (buffer[pos] == '\\') {
        pos++
        if (pos >= endOffset || isLineBreak(buffer[pos])) {
            return ScanResult(TokenType.BAD_CHARACTER, pos, state)
        }
        if (buffer[pos] !in ShardTokenTypes.RECOGNIZED_CHAR_ESCAPES) {
            pos++
            if (pos < endOffset && buffer[pos] == '\'') {
                pos++
            } else {
                while (pos < endOffset && buffer[pos] != '\'' && !isLineBreak(buffer[pos])) {
                    pos++
                }
                if (pos < endOffset && buffer[pos] == '\'') {
                    pos++
                }
            }
            return ScanResult(TokenType.BAD_CHARACTER, pos, state)
        }
    }
    pos++
    if (pos < endOffset && buffer[pos] == '\'') {
        return ScanResult(ShardTokenTypes.CHAR_LITERAL, pos + 1, state)
    }
    while (pos < endOffset && buffer[pos] != '\'' && !isLineBreak(buffer[pos])) {
        pos++
    }
    if (pos < endOffset && buffer[pos] == '\'') {
        pos++
    }
    return ScanResult(TokenType.BAD_CHARACTER, pos, state)
}

private fun scanInsideBlockComment(
    buffer: CharSequence,
    start: Int,
    endOffset: Int,
    state: LexerState,
): ScanResult {
    if (isLineBreak(buffer[start])) {
        return ScanResult(TokenType.WHITE_SPACE, scanWhile(buffer, start, endOffset, ::isLineBreak), state)
    }
    return scanBlockCommentSegment(buffer, start, endOffset, state)
}

private fun scanBlockCommentSegment(
    buffer: CharSequence,
    scanFrom: Int,
    endOffset: Int,
    blockCommentState: LexerState,
): ScanResult {
    var pos = scanFrom
    while (pos < endOffset) {
        val ch = buffer[pos]
        if (ch == '*' && pos + 1 < endOffset && buffer[pos + 1] == '/') {
            return ScanResult(ShardTokenTypes.BLOCK_COMMENT, pos + 2, blockCommentState.exitBlockComment())
        }
        if (isLineBreak(ch)) {
            return ScanResult(ShardTokenTypes.BLOCK_COMMENT, pos, blockCommentState)
        }
        pos++
    }
    return ScanResult(ShardTokenTypes.BLOCK_COMMENT, endOffset, blockCommentState)
}

private fun scanLineComment(
    buffer: CharSequence,
    start: Int,
    endOffset: Int,
    state: LexerState,
): ScanResult {
    val commentEnd = scanWhile(buffer, start + 2, endOffset) { it != '\n' }
    return ScanResult(ShardTokenTypes.LINE_COMMENT, commentEnd, state)
}

private fun scanNumber(
    buffer: CharSequence,
    start: Int,
    endOffset: Int,
    state: LexerState,
): ScanResult {
    val intEnd = scanWhile(buffer, start, endOffset, Char::isDigit)
    if (intEnd + 1 < endOffset && buffer[intEnd] == '.' && buffer[intEnd + 1].isDigit()) {
        val doubleEnd = scanWhile(buffer, intEnd + 1, endOffset, Char::isDigit)
        return ScanResult(ShardTokenTypes.DOUBLE_LITERAL, doubleEnd, state)
    }
    return ScanResult(ShardTokenTypes.INT_LITERAL, intEnd, state)
}

private fun scanIdentifierOrKeyword(
    buffer: CharSequence,
    start: Int,
    endOffset: Int,
    state: LexerState,
): ScanResult {
    val identEnd = scanWhile(buffer, start + 1, endOffset, ::isIdentifierPart)
    val lexeme = buffer.subSequence(start, identEnd).toString()
    val tokenType = ShardTokenTypes.KEYWORD_MAP[lexeme] ?: ShardTokenTypes.IDENTIFIER
    val nextState = when {
        tokenType == ShardTokenTypes.KW_IMPORT && state.interpolationDepths.isEmpty() -> LexerState.ExpectingImportPath
        tokenType == ShardTokenTypes.IDENTIFIER && (state.expectingImportPath || state.inImportPath) -> LexerState.InImportPath
        else -> state.resetImportState()
    }
    return ScanResult(tokenType, identEnd, nextState)
}

private fun scanOperatorOrBadCharacter(
    buffer: CharSequence,
    start: Int,
    endOffset: Int,
    state: LexerState,
): ScanResult {
    val matched = ShardTokenTypes.OPERATORS.firstOrNull { (lexeme, _) ->
        matchesAt(buffer, start, endOffset, lexeme)
    }
    return if (matched != null) {
        val nextState = if (matched.second == ShardTokenTypes.SLASH && state.inImportPath) {
            LexerState.InImportPath
        } else {
            state.resetImportState()
        }
        ScanResult(matched.second, start + matched.first.length, nextState)
    } else {
        ScanResult(TokenType.BAD_CHARACTER, start + 1, state.resetImportState())
    }
}

private fun matchesAt(
    buffer: CharSequence,
    offset: Int,
    endOffset: Int,
    target: String,
): Boolean {
    if (offset + target.length > endOffset) return false
    for (i in target.indices) {
        if (buffer[offset + i] != target[i]) return false
    }
    return true
}

private inline fun scanWhile(
    buffer: CharSequence,
    start: Int,
    endOffset: Int,
    predicate: (Char) -> Boolean,
): Int {
    var pos = start
    while (pos < endOffset && predicate(buffer[pos])) {
        pos++
    }
    return pos
}

private fun isLineBreak(c: Char): Boolean = c == '\r' || c == '\n'

private fun isShardWhitespace(c: Char): Boolean = c == ' ' || c == '\t' || isLineBreak(c)

private fun isIdentifierStart(c: Char): Boolean = c.isLetter() || c == '_'

private fun isIdentifierPart(c: Char): Boolean = c.isLetterOrDigit() || c == '_'
