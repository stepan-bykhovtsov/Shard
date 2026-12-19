package dev.shard.intellij.highlight

import com.intellij.psi.TokenType
import dev.shard.intellij.lexer.ShardHighlightingLexer
import dev.shard.intellij.lexer.ShardTokenTypes
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test

class ShardHighlightingTest {

    private fun highlightLex(input: String): List<Pair<com.intellij.psi.tree.IElementType, String>> {
        val lexer = ShardHighlightingLexer()
        lexer.start(input)
        val tokens = mutableListOf<Pair<com.intellij.psi.tree.IElementType, String>>()
        var expectedStart = 0
        while (lexer.tokenType != null) {
            assertEquals(expectedStart, lexer.tokenStart)
            assertTrue(lexer.tokenEnd > lexer.tokenStart)
            tokens.add(lexer.tokenType!! to input.substring(lexer.tokenStart, lexer.tokenEnd))
            expectedStart = lexer.tokenEnd
            lexer.advance()
        }
        assertEquals(input.length, expectedStart)
        return tokens
    }

    @Test
    fun `highlighting lexer splits recognized string escapes from string text`() {
        val tokens = highlightLex("\"hello\\n\\t\\r\\b\\f\\\"\\\\\\{world\\q\"")
        assertEquals(
            listOf(
                ShardTokenTypes.STRING_START to "\"",
                ShardTokenTypes.STRING_TEXT to "hello",
                ShardTokenTypes.VALID_STRING_ESCAPE to "\\n",
                ShardTokenTypes.VALID_STRING_ESCAPE to "\\t",
                ShardTokenTypes.VALID_STRING_ESCAPE to "\\r",
                ShardTokenTypes.VALID_STRING_ESCAPE to "\\b",
                ShardTokenTypes.VALID_STRING_ESCAPE to "\\f",
                ShardTokenTypes.VALID_STRING_ESCAPE to "\\\"",
                ShardTokenTypes.VALID_STRING_ESCAPE to "\\\\",
                ShardTokenTypes.VALID_STRING_ESCAPE to "\\{",
                ShardTokenTypes.STRING_TEXT to "world",
                TokenType.BAD_CHARACTER to "\\q",
                ShardTokenTypes.STRING_END to "\"",
            ),
            tokens,
        )
    }

    @Test
    fun `highlighting lexer promotes primitive type names except after member access`() {
        val tokens = highlightLex("fun f(int a, double b, string? c, bool d, char e) -> void { obj.string }")
            .filter { it.first != TokenType.WHITE_SPACE }

        assertEquals(
            listOf(
                ShardTokenTypes.KW_FUN to "fun",
                ShardTokenTypes.IDENTIFIER to "f",
                ShardTokenTypes.LPAREN to "(",
                ShardTokenTypes.PRIMITIVE_TYPE to "int",
                ShardTokenTypes.IDENTIFIER to "a",
                ShardTokenTypes.COMMA to ",",
                ShardTokenTypes.PRIMITIVE_TYPE to "double",
                ShardTokenTypes.IDENTIFIER to "b",
                ShardTokenTypes.COMMA to ",",
                ShardTokenTypes.PRIMITIVE_TYPE to "string",
                ShardTokenTypes.QUESTION to "?",
                ShardTokenTypes.IDENTIFIER to "c",
                ShardTokenTypes.COMMA to ",",
                ShardTokenTypes.PRIMITIVE_TYPE to "bool",
                ShardTokenTypes.IDENTIFIER to "d",
                ShardTokenTypes.COMMA to ",",
                ShardTokenTypes.PRIMITIVE_TYPE to "char",
                ShardTokenTypes.IDENTIFIER to "e",
                ShardTokenTypes.RPAREN to ")",
                ShardTokenTypes.ARROW to "->",
                ShardTokenTypes.PRIMITIVE_TYPE to "void",
                ShardTokenTypes.LBRACE to "{",
                ShardTokenTypes.IDENTIFIER to "obj",
                ShardTokenTypes.DOT to ".",
                ShardTokenTypes.IDENTIFIER to "string",
                ShardTokenTypes.RBRACE to "}",
            ),
            tokens,
        )
    }

    @Test
    fun `syntax highlighter maps every token category to non-empty attributes and leaves whitespace empty`() {
        val highlighter = ShardSyntaxHighlighter()

        assertEquals(0, highlighter.getTokenHighlights(TokenType.WHITE_SPACE).size)
        assertTrue(highlighter.getTokenHighlights(TokenType.BAD_CHARACTER).isNotEmpty())

        val allTokens = buildList {
            add(ShardTokenTypes.LINE_COMMENT)
            add(ShardTokenTypes.BLOCK_COMMENT)
            add(ShardTokenTypes.IDENTIFIER)
            add(ShardTokenTypes.PRIMITIVE_TYPE)
            add(ShardTokenTypes.INT_LITERAL)
            add(ShardTokenTypes.DOUBLE_LITERAL)
            add(ShardTokenTypes.CHAR_LITERAL)
            add(ShardTokenTypes.STRING_START)
            add(ShardTokenTypes.STRING_TEXT)
            add(ShardTokenTypes.VALID_STRING_ESCAPE)
            add(ShardTokenTypes.INTERPOLATION_START)
            add(ShardTokenTypes.INTERPOLATION_END)
            add(ShardTokenTypes.STRING_END)
            add(ShardTokenTypes.LBRACE)
            add(ShardTokenTypes.RBRACE)
            add(ShardTokenTypes.LPAREN)
            add(ShardTokenTypes.RPAREN)
            add(ShardTokenTypes.LBRACKET)
            add(ShardTokenTypes.RBRACKET)
            add(ShardTokenTypes.DOT)
            add(ShardTokenTypes.HASH)
            add(ShardTokenTypes.COMMA)
            add(ShardTokenTypes.SEMICOLON)
            addAll(ShardTokenTypes.KEYWORDS.types)
            addAll(ShardTokenTypes.OPERATORS_SET.types)
        }

        for (token in allTokens) {
            assertTrue(
                highlighter.getTokenHighlights(token).isNotEmpty(),
                "Expected non-empty TextAttributesKey array for $token",
            )
        }
    }

    @Test
    fun `highlighting lexer supports incremental re-lexing across escapes and member access`() {
        val sample = """val s = "line\n{obj.string + intValue}" // int"""
        val full = ShardHighlightingLexer()
        full.start(sample)
        val expected = mutableListOf<Triple<com.intellij.psi.tree.IElementType, Int, Int>>()
        val states = mutableListOf<Int>()
        while (full.tokenType != null) {
            states.add(full.state)
            expected.add(Triple(full.tokenType!!, full.tokenStart, full.tokenEnd))
            full.advance()
        }

        val resumedLexer = ShardHighlightingLexer()
        for (i in expected.indices) {
            resumedLexer.start(sample, expected[i].second, sample.length, states[i])
            val actual = mutableListOf<Triple<com.intellij.psi.tree.IElementType, Int, Int>>()
            while (resumedLexer.tokenType != null) {
                actual.add(Triple(resumedLexer.tokenType!!, resumedLexer.tokenStart, resumedLexer.tokenEnd))
                resumedLexer.advance()
            }
            assertEquals(expected.subList(i, expected.size), actual, "Diverged at token #$i")
        }
    }

    @Test
    fun `highlighting lexer preserves member access context across block comments and incremental states`() {
        val tokens = highlightLex("obj./*comment*/string + int")
            .filter { it.first != TokenType.WHITE_SPACE }
        assertEquals(
            listOf(
                ShardTokenTypes.IDENTIFIER to "obj",
                ShardTokenTypes.DOT to ".",
                ShardTokenTypes.BLOCK_COMMENT to "/*comment*/",
                ShardTokenTypes.IDENTIFIER to "string",
                ShardTokenTypes.PLUS to "+",
                ShardTokenTypes.PRIMITIVE_TYPE to "int",
            ),
            tokens,
        )
    }

    @Test
    fun `color settings page demo text showcases error handling and block comments without bad characters`() {
        val page = ShardColorSettingsPage()
        val demoTokens = highlightLex(page.demoText)

        assertTrue(demoTokens.isNotEmpty())
        assertFalse(
            demoTokens.any { it.first == TokenType.BAD_CHARACTER },
            "ColorSettingsPage demoText should not contain BAD_CHARACTER tokens",
        )
        assertTrue(demoTokens.any { it.first == ShardTokenTypes.BLOCK_COMMENT })
        assertTrue(demoTokens.any { it.first == ShardTokenTypes.KW_ERROR })
        assertTrue(demoTokens.any { it.first == ShardTokenTypes.KW_OR })
        assertTrue(demoTokens.any { it.first == ShardTokenTypes.ELVIS })
        assertTrue(page.attributeDescriptors.any { it.displayName == "Block comment" })
        assertTrue(page.highlighter is ShardSyntaxHighlighter)
    }
}
