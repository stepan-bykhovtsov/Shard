package dev.shard.intellij.formatter

import com.intellij.application.options.IndentOptionsEditor
import com.intellij.application.options.SmartIndentOptionsEditor
import com.intellij.lang.Language
import com.intellij.psi.codeStyle.CodeStyleSettingsCustomizable
import com.intellij.psi.codeStyle.CommonCodeStyleSettings
import com.intellij.psi.codeStyle.LanguageCodeStyleSettingsProvider
import dev.shard.intellij.ShardLanguage

class ShardLanguageCodeStyleSettingsProvider : LanguageCodeStyleSettingsProvider() {

    override fun getLanguage(): Language = ShardLanguage

    override fun customizeDefaults(
        commonSettings: CommonCodeStyleSettings,
        indentOptions: CommonCodeStyleSettings.IndentOptions,
    ) {
        indentOptions.INDENT_SIZE = DEFAULT_INDENT_SIZE
        indentOptions.TAB_SIZE = DEFAULT_TAB_SIZE
        indentOptions.CONTINUATION_INDENT_SIZE = DEFAULT_CONTINUATION_INDENT_SIZE
        indentOptions.USE_TAB_CHARACTER = false
    }

    override fun getIndentOptionsEditor(): IndentOptionsEditor = SmartIndentOptionsEditor()

    override fun customizeSettings(
        consumer: CodeStyleSettingsCustomizable,
        settingsType: SettingsType,
    ) {
        if (settingsType == SettingsType.INDENT_SETTINGS) {
            consumer.showStandardOptions(
                "INDENT_SIZE",
                "TAB_SIZE",
                "CONTINUATION_INDENT_SIZE",
                "USE_TAB_CHARACTER",
                "KEEP_INDENTS_ON_EMPTY_LINES",
            )
        }
    }

    override fun getCodeSample(settingsType: SettingsType): String = CODE_SAMPLE

    companion object {
        const val DEFAULT_INDENT_SIZE = 4
        const val DEFAULT_TAB_SIZE = 4
        const val DEFAULT_CONTINUATION_INDENT_SIZE = 8

        private val CODE_SAMPLE = """
            /*
             * Shard code style preview
             */
            error IoError {
                NotFound(string path)
                UnexpectedEnd
            }

            fun readPort(string path, string? fallback) with FileSystemRead -> int or IoError {
                val raw = readFile(path) or error
                val items = [
                    1,
                    2,
                    3
                ]
                if (raw is not null && items[0] > 0) {
                    return parseInt(raw) or 8080
                }
                val label = fallback ?: "default"
                return 0
            }
        """.trimIndent()
    }
}
