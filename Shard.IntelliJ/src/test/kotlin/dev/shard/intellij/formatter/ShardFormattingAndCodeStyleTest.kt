package dev.shard.intellij.formatter

import com.intellij.application.options.CodeStyle
import com.intellij.openapi.command.WriteCommandAction
import com.intellij.psi.codeStyle.CodeStyleManager
import com.intellij.psi.codeStyle.CodeStyleSettings
import com.intellij.psi.codeStyle.LanguageCodeStyleSettingsProvider
import com.intellij.testFramework.fixtures.BasePlatformTestCase
import dev.shard.intellij.ShardFileType
import dev.shard.intellij.ShardLanguage

class ShardFormattingAndCodeStyleTest : BasePlatformTestCase() {

    fun testCodeStyleDefaultsUseFourSpacesAndTabSizeFour() {
        val provider = LanguageCodeStyleSettingsProvider.forLanguage(ShardLanguage)
        assertNotNull("Expected ShardLanguageCodeStyleSettingsProvider to be registered", provider)
        val langSettings = CodeStyle.getSettings(project).getCommonSettings(ShardLanguage)
        val indentOptions = langSettings.indentOptions
        assertNotNull(indentOptions)
        assertEquals(4, indentOptions!!.INDENT_SIZE)
        assertEquals(4, indentOptions.TAB_SIZE)
        assertTrue(
            "Expected CONTINUATION_INDENT_SIZE to be 4 or 8",
            indentOptions.CONTINUATION_INDENT_SIZE == 4 || indentOptions.CONTINUATION_INDENT_SIZE == 8,
        )
        assertFalse(indentOptions.USE_TAB_CHARACTER)

        val sample = provider!!.getCodeSample(LanguageCodeStyleSettingsProvider.SettingsType.INDENT_SETTINGS)
        assertNotNull(sample)
        assertTrue(sample!!.isNotBlank())
        assertTrue(sample.contains("error") && sample.contains("or"))

        val settingsProvider = ShardCodeStyleSettingsProvider()
        assertEquals("Shard", settingsProvider.configurableDisplayName)
        val settings = CodeStyle.createTestSettings()
        assertNotNull(settingsProvider.createConfigurable(settings, settings))
    }

    fun testPsiFileUsesShardLanguageAndIndentOptions() {
        val file = myFixture.configureByText(ShardFileType, "fun main() {\n}\n")
        assertEquals(ShardLanguage, file.language)
        val indentOptions = CodeStyle.getIndentOptions(file)
        assertEquals(4, indentOptions.INDENT_SIZE)
        assertEquals(4, indentOptions.TAB_SIZE)
        assertFalse(indentOptions.USE_TAB_CHARACTER)
    }

    fun testReformatCodeIndentsBracesBracketsParensAndErrorConstructs() {
        val unformatted = """
            /* header comment
               second line */
            error IoError {
            NotFound(string path)
            UnexpectedEnd
            }

            fun readPort(string path) with FileSystemRead -> int or IoError {
            val items = [
            1,
            2
            ]
            if (items[0] > 0) {
            val text = readFile(path) or error
            return text
            }
            return 0
            }
        """.trimIndent()

        val expected = """
            /* header comment
               second line */
            error IoError {
                NotFound(string path)
                UnexpectedEnd
            }

            fun readPort(string path) with FileSystemRead -> int or IoError {
                val items = [
                    1,
                    2
                ]
                if (items[0] > 0) {
                    val text = readFile(path) or error
                    return text
                }
                return 0
            }
        """.trimIndent()

        myFixture.configureByText(ShardFileType, unformatted)
        WriteCommandAction.runWriteCommandAction(project) {
            CodeStyleManager.getInstance(project).reformat(myFixture.file)
        }
        myFixture.checkResult(expected)
    }

    fun testReformatAndEnterRespectUseTabCharacterSetting() {
        val settings: CodeStyleSettings = CodeStyle.getSettings(project)
        val indentOptions = settings.getCommonSettings(ShardLanguage).indentOptions!!
        val oldUseTabs = indentOptions.USE_TAB_CHARACTER
        indentOptions.USE_TAB_CHARACTER = true
        try {
            myFixture.configureByText(
                ShardFileType,
                "fun main() {\nval x = 1\n}",
            )
            WriteCommandAction.runWriteCommandAction(project) {
                CodeStyleManager.getInstance(project).reformat(myFixture.file)
            }
            myFixture.checkResult("fun main() {\n\tval x = 1\n}")

            myFixture.configureByText(
                ShardFileType,
                "fun main() {<caret>\n}",
            )
            myFixture.type('\n')
            myFixture.checkResult("fun main() {\n\t<caret>\n}")
        } finally {
            indentOptions.USE_TAB_CHARACTER = oldUseTabs
        }
    }

    fun testEnterAutoIndentsInsideClosedNestedAndUnclosedBraces() {
        myFixture.configureByText(
            ShardFileType,
            "fun main() {<caret>\n}",
        )
        myFixture.type('\n')
        myFixture.checkResult("fun main() {\n    <caret>\n}")

        myFixture.configureByText(
            ShardFileType,
            "fun main() {\n    if (ok) {<caret>\n    }\n}",
        )
        myFixture.type('\n')
        myFixture.checkResult("fun main() {\n    if (ok) {\n        <caret>\n    }\n}")

        myFixture.configureByText(
            ShardFileType,
            "fun main() {<caret>",
        )
        myFixture.type('\n')
        myFixture.checkResult("fun main() {\n    <caret>\n}")

        myFixture.configureByText(
            ShardFileType,
            "fun main() {\n    val a = 1<caret>",
        )
        myFixture.type('\n')
        myFixture.checkResult("fun main() {\n    val a = 1\n    <caret>")
    }

    fun testBlockCommentActionWrapsSelectionWithShardCommenter() {
        myFixture.configureByText(
            ShardFileType,
            "fun main() {\n    <selection>val x = 1</selection>\n}\n",
        )
        myFixture.performEditorAction("CommentByBlockComment")
        myFixture.checkResult(
            "fun main() {\n    /*val x = 1*/\n}\n",
        )
    }

    fun testReformatPreservesNamespaceImportAndHashQualificationSpacing() {
        val unformatted = """
            import   std/collections/*
            import std/collections/list   as   stdlist

            fun main() {
            val list = stdlist # Lists::empty<int>()
            }
        """.trimIndent()

        val expected = """
            import std/collections/*
            import std/collections/list as stdlist

            fun main() {
                val list = stdlist#Lists::empty<int>()
            }
        """.trimIndent()

        myFixture.configureByText(ShardFileType, unformatted)
        WriteCommandAction.runWriteCommandAction(project) {
            CodeStyleManager.getInstance(project).reformat(myFixture.file)
        }
        myFixture.checkResult(expected)
    }
}
