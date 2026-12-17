package dev.shard.intellij.editor

import com.intellij.psi.TokenType
import dev.shard.intellij.ShardFileType
import dev.shard.intellij.ShardIcons
import dev.shard.intellij.ShardLanguage
import dev.shard.intellij.lexer.ShardTokenTypes
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertNotNull
import org.junit.jupiter.api.Assertions.assertNull
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test

class ShardEditorSupportTest {

    @Test
    fun `language, file type, and icon metadata are properly configured`() {
        assertEquals("Shard", ShardLanguage.id)
        assertEquals("Shard", ShardLanguage.displayName)
        assertEquals("Shard", ShardFileType.name)
        assertEquals("shard", ShardFileType.defaultExtension)
        assertEquals(ShardLanguage, ShardFileType.language)
        assertNotNull(ShardIcons.FILE)
        assertEquals(ShardIcons.FILE, ShardFileType.icon)
    }

    @Test
    fun `commenter defines line and block comment prefixes`() {
        val commenter = ShardCommenter()
        assertEquals("//", commenter.lineCommentPrefix)
        assertEquals("/*", commenter.blockCommentPrefix)
        assertEquals("*/", commenter.blockCommentSuffix)
        assertNull(commenter.commentedBlockCommentPrefix)
        assertNull(commenter.commentedBlockCommentSuffix)
    }

    @Test
    fun `brace matcher pairs braces, parens, brackets, and interpolation braces`() {
        val matcher = ShardBraceMatcher()
        val pairs = matcher.pairs.toList()

        assertTrue(pairs.any { it.leftBraceType == ShardTokenTypes.LBRACE && it.rightBraceType == ShardTokenTypes.RBRACE && it.isStructural })
        assertTrue(pairs.any { it.leftBraceType == ShardTokenTypes.LPAREN && it.rightBraceType == ShardTokenTypes.RPAREN })
        assertTrue(pairs.any { it.leftBraceType == ShardTokenTypes.LBRACKET && it.rightBraceType == ShardTokenTypes.RBRACKET })
        assertTrue(pairs.any { it.leftBraceType == ShardTokenTypes.INTERPOLATION_START && it.rightBraceType == ShardTokenTypes.INTERPOLATION_END && !it.isStructural })

        assertTrue(matcher.isPairedBracesAllowedBeforeType(ShardTokenTypes.LBRACE, null))
        assertTrue(matcher.isPairedBracesAllowedBeforeType(ShardTokenTypes.LPAREN, TokenType.WHITE_SPACE))
        assertTrue(matcher.isPairedBracesAllowedBeforeType(ShardTokenTypes.LPAREN, ShardTokenTypes.RPAREN))
        assertFalse(matcher.isPairedBracesAllowedBeforeType(ShardTokenTypes.LPAREN, ShardTokenTypes.IDENTIFIER))
    }
}
