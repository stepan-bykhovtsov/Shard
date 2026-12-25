package dev.shard.intellij.lexer

import com.intellij.lexer.Lexer
import com.intellij.psi.TokenType
import com.intellij.psi.tree.IElementType
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test

class ShardLexerBehaviorTest {

    private data class LexedToken(val type: IElementType, val text: String, val start: Int, val end: Int)

    private fun tokenize(input: String, lexer: Lexer = ShardLexer()): List<LexedToken> {
        lexer.start(input)
        val result = mutableListOf<LexedToken>()
        var expectedStart = 0
        while (lexer.tokenType != null) {
            val type = lexer.tokenType!!
            val start = lexer.tokenStart
            val end = lexer.tokenEnd
            assertEquals(expectedStart, start, "Non-contiguous token start at $start for input: $input")
            assertTrue(end > start, "Zero-length or negative token [$start, $end) of type $type")
            result.add(LexedToken(type, input.substring(start, end), start, end))
            expectedStart = end
            lexer.advance()
        }
        assertEquals(input.length, expectedStart, "Lexer did not reach end of input: $input")
        return result
    }

    private fun nonWhitespaceTypes(input: String): List<IElementType> =
        tokenize(input).filter { it.type != TokenType.WHITE_SPACE }.map { it.type }

    @Test
    fun `empty input produces zero tokens`() {
        assertEquals(emptyList<LexedToken>(), tokenize(""))
    }

    @Test
    fun `whitespace and newlines produce contiguous white space tokens`() {
        val tokens = tokenize(" \t\r\nval x = 1\n\n")
        assertEquals(TokenType.WHITE_SPACE, tokens.first().type)
        assertEquals(" \t\r\n", tokens.first().text)
        assertEquals(TokenType.WHITE_SPACE, tokens.last().type)
        assertEquals("\n\n", tokens.last().text)
    }

    @Test
    fun `line comments stop before newline and include trailing text`() {
        val tokens = tokenize("// comment\nval a = 1 // trailing")
        assertEquals(
            listOf(
                ShardTokenTypes.LINE_COMMENT,
                TokenType.WHITE_SPACE,
                ShardTokenTypes.KW_VAL,
                ShardTokenTypes.IDENTIFIER,
                ShardTokenTypes.EQUALS,
                ShardTokenTypes.INT_LITERAL,
                ShardTokenTypes.LINE_COMMENT,
            ),
            tokens.filterIndexed { idx, t -> idx == 1 || t.type != TokenType.WHITE_SPACE }.map { it.type },
        )
        assertEquals("// comment", tokens[0].text)
        assertEquals("// trailing", tokens.last().text)
    }

    @Test
    fun `all shard keywords and identifiers are distinguished`() {
        val input = "as interface library data fun uses with use revoke uselib by val var mut " +
            "for while in if else return break continue is not null true false this error or select custom_id1 _priv fun2 panic error2"

        val expected = listOf(
            ShardTokenTypes.KW_AS,
            ShardTokenTypes.KW_INTERFACE,
            ShardTokenTypes.KW_LIBRARY,
            ShardTokenTypes.KW_DATA,
            ShardTokenTypes.KW_FUN,
            ShardTokenTypes.KW_USES,
            ShardTokenTypes.KW_WITH,
            ShardTokenTypes.KW_USE,
            ShardTokenTypes.KW_REVOKE,
            ShardTokenTypes.KW_USELIB,
            ShardTokenTypes.KW_BY,
            ShardTokenTypes.KW_VAL,
            ShardTokenTypes.KW_VAR,
            ShardTokenTypes.KW_MUT,
            ShardTokenTypes.KW_FOR,
            ShardTokenTypes.KW_WHILE,
            ShardTokenTypes.KW_IN,
            ShardTokenTypes.KW_IF,
            ShardTokenTypes.KW_ELSE,
            ShardTokenTypes.KW_RETURN,
            ShardTokenTypes.KW_BREAK,
            ShardTokenTypes.KW_CONTINUE,
            ShardTokenTypes.KW_IS,
            ShardTokenTypes.KW_NOT,
            ShardTokenTypes.KW_NULL,
            ShardTokenTypes.KW_TRUE,
            ShardTokenTypes.KW_FALSE,
            ShardTokenTypes.KW_THIS,
            ShardTokenTypes.KW_ERROR,
            ShardTokenTypes.KW_OR,
            ShardTokenTypes.KW_SELECT,
            ShardTokenTypes.IDENTIFIER,
            ShardTokenTypes.IDENTIFIER,
            ShardTokenTypes.IDENTIFIER,
            ShardTokenTypes.IDENTIFIER,
            ShardTokenTypes.IDENTIFIER,
        )

        assertEquals(expected, nonWhitespaceTypes(input))
    }

    @Test
    fun `char literals are tokenized and malformed char literals become bad characters`() {
        val valid = nonWhitespaceTypes("'a' '\\n' '\\'' '\\b' '\\f'")
        assertEquals(
            listOf(
                ShardTokenTypes.CHAR_LITERAL,
                ShardTokenTypes.CHAR_LITERAL,
                ShardTokenTypes.CHAR_LITERAL,
                ShardTokenTypes.CHAR_LITERAL,
                ShardTokenTypes.CHAR_LITERAL,
            ),
            valid,
        )

        val invalid = nonWhitespaceTypes("'' 'ab' '\\q' 'x")
        assertEquals(
            listOf(
                TokenType.BAD_CHARACTER,
                TokenType.BAD_CHARACTER,
                TokenType.BAD_CHARACTER,
                TokenType.BAD_CHARACTER,
            ),
            invalid,
        )
    }

    @Test
    fun `single-line, non-nested, and string-containing block comments are tokenized cleanly`() {
        val singleLine = tokenize("val a = /* inline */ 1")
        assertEquals(
            listOf(
                ShardTokenTypes.KW_VAL to "val",
                ShardTokenTypes.IDENTIFIER to "a",
                ShardTokenTypes.EQUALS to "=",
                ShardTokenTypes.BLOCK_COMMENT to "/* inline */",
                ShardTokenTypes.INT_LITERAL to "1",
            ),
            singleLine.filter { it.type != TokenType.WHITE_SPACE }.map { it.type to it.text },
        )

        val nonNested = tokenize("/* a /* b */ c")
        assertEquals(
            listOf(
                ShardTokenTypes.BLOCK_COMMENT to "/* a /* b */",
                TokenType.WHITE_SPACE to " ",
                ShardTokenTypes.IDENTIFIER to "c",
            ),
            nonNested.map { it.type to it.text },
        )

        val stringInsideComment = tokenize("/* \"not a string */ x")
        assertEquals(
            listOf(
                ShardTokenTypes.BLOCK_COMMENT to "/* \"not a string */",
                TokenType.WHITE_SPACE to " ",
                ShardTokenTypes.IDENTIFIER to "x",
            ),
            stringInsideComment.map { it.type to it.text },
        )

        val commentInsideString = tokenize("\"/* not a comment */\"")
        assertEquals(
            listOf(
                ShardTokenTypes.STRING_START to "\"",
                ShardTokenTypes.STRING_TEXT to "/* not a comment */",
                ShardTokenTypes.STRING_END to "\"",
            ),
            commentInsideString.map { it.type to it.text },
        )
    }

    @Test
    fun `multi-line and unterminated block comments enter InBlockComment state and recover cleanly`() {
        val multiline = "/* line 1\n * line 2\n */\nval x = 1"
        val lexer = ShardLexer()
        lexer.start(multiline)
        val tokensWithStates = mutableListOf<Triple<IElementType, String, LexerState>>()
        while (lexer.tokenType != null) {
            tokensWithStates.add(
                Triple(
                    lexer.tokenType!!,
                    multiline.substring(lexer.tokenStart, lexer.tokenEnd),
                    LexerState.decode(lexer.state),
                ),
            )
            lexer.advance()
        }

        assertEquals(
            listOf(
                Triple(ShardTokenTypes.BLOCK_COMMENT, "/* line 1", LexerState.Normal),
                Triple(TokenType.WHITE_SPACE, "\n", LexerState.InBlockComment()),
                Triple(ShardTokenTypes.BLOCK_COMMENT, " * line 2", LexerState.InBlockComment()),
                Triple(TokenType.WHITE_SPACE, "\n", LexerState.InBlockComment()),
                Triple(ShardTokenTypes.BLOCK_COMMENT, " */", LexerState.InBlockComment()),
                Triple(TokenType.WHITE_SPACE, "\n", LexerState.Normal),
                Triple(ShardTokenTypes.KW_VAL, "val", LexerState.Normal),
                Triple(TokenType.WHITE_SPACE, " ", LexerState.Normal),
                Triple(ShardTokenTypes.IDENTIFIER, "x", LexerState.Normal),
                Triple(TokenType.WHITE_SPACE, " ", LexerState.Normal),
                Triple(ShardTokenTypes.EQUALS, "=", LexerState.Normal),
                Triple(TokenType.WHITE_SPACE, " ", LexerState.Normal),
                Triple(ShardTokenTypes.INT_LITERAL, "1", LexerState.Normal),
            ),
            tokensWithStates,
        )

        val unterminated = tokenize("/* unclosed\nstill comment")
        assertEquals(
            listOf(
                ShardTokenTypes.BLOCK_COMMENT to "/* unclosed",
                TokenType.WHITE_SPACE to "\n",
                ShardTokenTypes.BLOCK_COMMENT to "still comment",
            ),
            unterminated.map { it.type to it.text },
        )

        assertEquals(
            listOf(ShardTokenTypes.BLOCK_COMMENT to "/**/"),
            tokenize("/**/").map { it.type to it.text },
        )
        assertEquals(
            listOf(ShardTokenTypes.BLOCK_COMMENT to "/*/"),
            tokenize("/*/").map { it.type to it.text },
        )
    }

    @Test
    fun `lexer state round-trips InBlockComment across interpolation depths`() {
        val states = listOf(
            LexerState.Normal,
            LexerState.InBlockComment(),
            LexerState.InBlockComment(listOf(0)),
            LexerState.InBlockComment(listOf(1, 2)),
            LexerState.InString(listOf(0)),
            LexerState.InInterpolation(listOf(0, 1)),
        )
        for (state in states) {
            assertEquals(state, LexerState.decode(state.encode()))
        }
    }

    @Test
    fun `numbers distinguish ints, doubles, ranges, and trailing dots`() {
        val tokens = tokenize("42 3.14 1..5 1.foo 9.").filter { it.type != TokenType.WHITE_SPACE }

        assertEquals(
            listOf(
                ShardTokenTypes.INT_LITERAL to "42",
                ShardTokenTypes.DOUBLE_LITERAL to "3.14",
                ShardTokenTypes.INT_LITERAL to "1",
                ShardTokenTypes.RANGE to "..",
                ShardTokenTypes.INT_LITERAL to "5",
                ShardTokenTypes.INT_LITERAL to "1",
                ShardTokenTypes.DOT to ".",
                ShardTokenTypes.IDENTIFIER to "foo",
                ShardTokenTypes.INT_LITERAL to "9",
                ShardTokenTypes.DOT to ".",
            ),
            tokens.map { it.type to it.text },
        )
    }

    @Test
    fun `all operators and punctuation match longest token first`() {
        val input = "... .. . :: : ?: ? -> -- -= - ++ += + == = != ! <= < >= > && || ( ) [ ] { } ; , * / %"
        val expected = listOf(
            ShardTokenTypes.ELLIPSIS,
            ShardTokenTypes.RANGE,
            ShardTokenTypes.DOT,
            ShardTokenTypes.DOUBLE_COLON,
            ShardTokenTypes.COLON,
            ShardTokenTypes.ELVIS,
            ShardTokenTypes.QUESTION,
            ShardTokenTypes.ARROW,
            ShardTokenTypes.MINUS_MINUS,
            ShardTokenTypes.MINUS_EQUALS,
            ShardTokenTypes.MINUS,
            ShardTokenTypes.PLUS_PLUS,
            ShardTokenTypes.PLUS_EQUALS,
            ShardTokenTypes.PLUS,
            ShardTokenTypes.EQUALS_EQUALS,
            ShardTokenTypes.EQUALS,
            ShardTokenTypes.BANG_EQUALS,
            ShardTokenTypes.BANG,
            ShardTokenTypes.LESS_EQUALS,
            ShardTokenTypes.LESS,
            ShardTokenTypes.GREATER_EQUALS,
            ShardTokenTypes.GREATER,
            ShardTokenTypes.AND_AND,
            ShardTokenTypes.OR_OR,
            ShardTokenTypes.LPAREN,
            ShardTokenTypes.RPAREN,
            ShardTokenTypes.LBRACKET,
            ShardTokenTypes.RBRACKET,
            ShardTokenTypes.LBRACE,
            ShardTokenTypes.RBRACE,
            ShardTokenTypes.SEMICOLON,
            ShardTokenTypes.COMMA,
            ShardTokenTypes.STAR,
            ShardTokenTypes.SLASH,
            ShardTokenTypes.PERCENT,
        )
        assertEquals(expected, nonWhitespaceTypes(input))
    }

    @Test
    fun `empty and escaped strings are tokenized accurately`() {
        assertEquals(
            listOf(ShardTokenTypes.STRING_START, ShardTokenTypes.STRING_END),
            nonWhitespaceTypes("\"\""),
        )

        val escaped = tokenize("\"a\\nb\\\"c\\\\d\\{e\"")
        assertEquals(
            listOf(
                ShardTokenTypes.STRING_START to "\"",
                ShardTokenTypes.STRING_TEXT to "a\\nb\\\"c\\\\d\\{e",
                ShardTokenTypes.STRING_END to "\"",
            ),
            escaped.map { it.type to it.text },
        )
    }

    @Test
    fun `string interpolation with nested braces balances interpolation and regular braces`() {
        val tokens = tokenize("\"a\\n{foo { x -> x + 1 }}b\"")
        assertEquals(
            listOf(
                ShardTokenTypes.STRING_START to "\"",
                ShardTokenTypes.STRING_TEXT to "a\\n",
                ShardTokenTypes.INTERPOLATION_START to "{",
                ShardTokenTypes.IDENTIFIER to "foo",
                TokenType.WHITE_SPACE to " ",
                ShardTokenTypes.LBRACE to "{",
                TokenType.WHITE_SPACE to " ",
                ShardTokenTypes.IDENTIFIER to "x",
                TokenType.WHITE_SPACE to " ",
                ShardTokenTypes.ARROW to "->",
                TokenType.WHITE_SPACE to " ",
                ShardTokenTypes.IDENTIFIER to "x",
                TokenType.WHITE_SPACE to " ",
                ShardTokenTypes.PLUS to "+",
                TokenType.WHITE_SPACE to " ",
                ShardTokenTypes.INT_LITERAL to "1",
                TokenType.WHITE_SPACE to " ",
                ShardTokenTypes.RBRACE to "}",
                ShardTokenTypes.INTERPOLATION_END to "}",
                ShardTokenTypes.STRING_TEXT to "b",
                ShardTokenTypes.STRING_END to "\"",
            ),
            tokens.map { it.type to it.text },
        )
    }

    @Test
    fun `nested string interpolation inside interpolation preserves outer string state`() {
        val tokens = tokenize("\"outer {\"inner {x}\"} end\"")
        assertEquals(
            listOf(
                ShardTokenTypes.STRING_START to "\"",
                ShardTokenTypes.STRING_TEXT to "outer ",
                ShardTokenTypes.INTERPOLATION_START to "{",
                ShardTokenTypes.STRING_START to "\"",
                ShardTokenTypes.STRING_TEXT to "inner ",
                ShardTokenTypes.INTERPOLATION_START to "{",
                ShardTokenTypes.IDENTIFIER to "x",
                ShardTokenTypes.INTERPOLATION_END to "}",
                ShardTokenTypes.STRING_END to "\"",
                ShardTokenTypes.INTERPOLATION_END to "}",
                ShardTokenTypes.STRING_TEXT to " end",
                ShardTokenTypes.STRING_END to "\"",
            ),
            tokens.map { it.type to it.text },
        )
    }

    @Test
    fun `unterminated strings, trailing backslashes, and bad characters never crash`() {
        val unterminated = tokenize("\"abc\\")
        assertEquals(
            listOf(
                ShardTokenTypes.STRING_START to "\"",
                ShardTokenTypes.STRING_TEXT to "abc",
                TokenType.BAD_CHARACTER to "\\",
            ),
            unterminated.map { it.type to it.text },
        )

        val badEscape = tokenize("\"a\\qb\\f\\b\"")
        assertEquals(
            listOf(
                ShardTokenTypes.STRING_START to "\"",
                ShardTokenTypes.STRING_TEXT to "a",
                TokenType.BAD_CHARACTER to "\\q",
                ShardTokenTypes.STRING_TEXT to "b\\f\\b",
                ShardTokenTypes.STRING_END to "\"",
            ),
            badEscape.map { it.type to it.text },
        )

        val unterminatedInterp = tokenize("\"hi {name")
        assertEquals(
            listOf(
                ShardTokenTypes.STRING_START to "\"",
                ShardTokenTypes.STRING_TEXT to "hi ",
                ShardTokenTypes.INTERPOLATION_START to "{",
                ShardTokenTypes.IDENTIFIER to "name",
            ),
            unterminatedInterp.map { it.type to it.text },
        )

        val badChars = nonWhitespaceTypes("@ $ ~ & |")
        assertEquals(
            listOf(
                TokenType.BAD_CHARACTER,
                TokenType.BAD_CHARACTER,
                TokenType.BAD_CHARACTER,
                TokenType.BAD_CHARACTER,
                ShardTokenTypes.PIPE,
            ),
            badChars,
        )
    }

    @Test
    fun `incremental re-lexing from every saved state matches full lexing`() {
        val sample = """
            // capability demo
            /* multi-line
               block comment */
            fun greet(string name) with ConsoleOutput out -> void or IoError {
                val msg = "outer {"inner { /* inline */ name + "!"}"} {foo {
                    /* interp comment
                       second line */
                    x -> x + 1
                }} done"
                out.writeLine(msg) or error
            }
        """.trimIndent()

        val fullLexer = ShardLexer()
        fullLexer.start(sample)
        val fullTokens = mutableListOf<Triple<IElementType, Int, Int>>()
        val statesBeforeToken = mutableListOf<Int>()
        while (fullLexer.tokenType != null) {
            statesBeforeToken.add(fullLexer.state)
            fullTokens.add(Triple(fullLexer.tokenType!!, fullLexer.tokenStart, fullLexer.tokenEnd))
            fullLexer.advance()
        }

        assertTrue(
            statesBeforeToken.any { LexerState.decode(it) is LexerState.InBlockComment },
            "Sample should exercise incremental re-lexing from InBlockComment state",
        )

        val incrementalLexer = ShardLexer()
        for (i in fullTokens.indices) {
            val startOffset = fullTokens[i].second
            val savedState = statesBeforeToken[i]
            incrementalLexer.start(sample, startOffset, sample.length, savedState)
            val resumed = mutableListOf<Triple<IElementType, Int, Int>>()
            while (incrementalLexer.tokenType != null) {
                resumed.add(Triple(incrementalLexer.tokenType!!, incrementalLexer.tokenStart, incrementalLexer.tokenEnd))
                incrementalLexer.advance()
            }
            assertEquals(
                fullTokens.subList(i, fullTokens.size),
                resumed,
                "Incremental lexing diverged starting at token #$i (${fullTokens[i]}) with state=$savedState",
            )
        }
    }

    @Test
    fun `identity operators === and !== take precedence over == and !=`() {
        assertEquals(
            listOf(
                ShardTokenTypes.IDENTIFIER,
                ShardTokenTypes.EQUALS_EQUALS_EQUALS,
                ShardTokenTypes.IDENTIFIER,
                ShardTokenTypes.AND_AND,
                ShardTokenTypes.IDENTIFIER,
                ShardTokenTypes.BANG_EQUALS_EQUALS,
                ShardTokenTypes.IDENTIFIER,
            ),
            nonWhitespaceTypes("a === b && a !== b"),
        )
    }

    @Test
    fun `bang unwrap operator lexes individually and keeps precedence separate from !=`() {
        assertEquals(
            listOf(
                ShardTokenTypes.IDENTIFIER,
                ShardTokenTypes.BANG,
                ShardTokenTypes.IDENTIFIER,
                ShardTokenTypes.BANG,
                ShardTokenTypes.BANG,
                ShardTokenTypes.IDENTIFIER,
                ShardTokenTypes.BANG_EQUALS,
                ShardTokenTypes.KW_NULL,
            ),
            nonWhitespaceTypes("x! y!! z != null"),
        )
    }

    @Test
    fun `import wildcard and hash tokens lex cleanly including incremental states`() {
        val sample = """
            import /* header */ std/*
            import std/collections/*
            import std/collections/list as stdlist
            val x = stdlist#Lists::empty<int>() /* real comment */
        """.trimIndent()

        assertEquals(
            listOf(
                ShardTokenTypes.KW_IMPORT,
                ShardTokenTypes.BLOCK_COMMENT,
                ShardTokenTypes.IDENTIFIER,
                ShardTokenTypes.SLASH,
                ShardTokenTypes.STAR,
                ShardTokenTypes.KW_IMPORT,
                ShardTokenTypes.IDENTIFIER,
                ShardTokenTypes.SLASH,
                ShardTokenTypes.IDENTIFIER,
                ShardTokenTypes.SLASH,
                ShardTokenTypes.STAR,
                ShardTokenTypes.KW_IMPORT,
                ShardTokenTypes.IDENTIFIER,
                ShardTokenTypes.SLASH,
                ShardTokenTypes.IDENTIFIER,
                ShardTokenTypes.SLASH,
                ShardTokenTypes.IDENTIFIER,
                ShardTokenTypes.KW_AS,
                ShardTokenTypes.IDENTIFIER,
                ShardTokenTypes.KW_VAL,
                ShardTokenTypes.IDENTIFIER,
                ShardTokenTypes.EQUALS,
                ShardTokenTypes.IDENTIFIER,
                ShardTokenTypes.HASH,
                ShardTokenTypes.IDENTIFIER,
                ShardTokenTypes.DOUBLE_COLON,
                ShardTokenTypes.IDENTIFIER,
                ShardTokenTypes.LESS,
                ShardTokenTypes.IDENTIFIER,
                ShardTokenTypes.GREATER,
                ShardTokenTypes.LPAREN,
                ShardTokenTypes.RPAREN,
                ShardTokenTypes.BLOCK_COMMENT,
            ),
            nonWhitespaceTypes(sample),
        )

        val fullLexer = ShardLexer()
        fullLexer.start(sample)
        val fullTokens = mutableListOf<Triple<IElementType, Int, Int>>()
        val statesBeforeToken = mutableListOf<Int>()
        while (fullLexer.tokenType != null) {
            statesBeforeToken.add(fullLexer.state)
            fullTokens.add(Triple(fullLexer.tokenType!!, fullLexer.tokenStart, fullLexer.tokenEnd))
            fullLexer.advance()
        }

        val incrementalLexer = ShardLexer()
        for (i in fullTokens.indices) {
            incrementalLexer.start(sample, fullTokens[i].second, sample.length, statesBeforeToken[i])
            val resumed = mutableListOf<Triple<IElementType, Int, Int>>()
            while (incrementalLexer.tokenType != null) {
                resumed.add(Triple(incrementalLexer.tokenType!!, incrementalLexer.tokenStart, incrementalLexer.tokenEnd))
                incrementalLexer.advance()
            }
            assertEquals(fullTokens.subList(i, fullTokens.size), resumed)
        }
    }

    @Test
    fun `wave B keywords, pipe, raw strings, and multiline interpolated strings tokenize and round-trip incrementally`() {
        val sample = "enum union typealias match | r\"C:\\a\\{b}\" \"\"\"hi \"q\" { \"in\" }\nend\"\"\" r\"\"\"{\"k\":1}\n\"\"\""
        val types = nonWhitespaceTypes(sample)
        assertTrue(ShardTokenTypes.KW_ENUM in types)
        assertTrue(ShardTokenTypes.KW_UNION in types)
        assertTrue(ShardTokenTypes.KW_TYPEALIAS in types)
        assertTrue(ShardTokenTypes.KW_MATCH in types)
        assertTrue(ShardTokenTypes.PIPE in types)
        assertTrue(ShardTokenTypes.INTERPOLATION_START in types)

        val fullLexer = ShardLexer()
        fullLexer.start(sample)
        val fullTokens = mutableListOf<Triple<IElementType, Int, Int>>()
        val statesBeforeToken = mutableListOf<Int>()
        while (fullLexer.tokenType != null) {
            statesBeforeToken.add(fullLexer.state)
            fullTokens.add(Triple(fullLexer.tokenType!!, fullLexer.tokenStart, fullLexer.tokenEnd))
            fullLexer.advance()
        }

        val incrementalLexer = ShardLexer()
        for (i in fullTokens.indices) {
            incrementalLexer.start(sample, fullTokens[i].second, sample.length, statesBeforeToken[i])
            val resumed = mutableListOf<Triple<IElementType, Int, Int>>()
            while (incrementalLexer.tokenType != null) {
                resumed.add(Triple(incrementalLexer.tokenType!!, incrementalLexer.tokenStart, incrementalLexer.tokenEnd))
                incrementalLexer.advance()
            }
            assertEquals(fullTokens.subList(i, fullTokens.size), resumed)
        }
    }
}
