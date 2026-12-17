package dev.shard.intellij.formatter

import com.intellij.application.options.CodeStyleAbstractConfigurable
import com.intellij.application.options.CodeStyleAbstractPanel
import com.intellij.application.options.TabbedLanguageCodeStylePanel
import com.intellij.lang.Language
import com.intellij.psi.codeStyle.CodeStyleConfigurable
import com.intellij.psi.codeStyle.CodeStyleSettings
import com.intellij.psi.codeStyle.CodeStyleSettingsProvider
import dev.shard.intellij.ShardLanguage

class ShardCodeStyleSettingsProvider : CodeStyleSettingsProvider() {

    override fun getLanguage(): Language = ShardLanguage

    override fun getConfigurableDisplayName(): String = ShardLanguage.displayName

    override fun createConfigurable(
        settings: CodeStyleSettings,
        modelSettings: CodeStyleSettings,
    ): CodeStyleConfigurable = object : CodeStyleAbstractConfigurable(
        settings,
        modelSettings,
        configurableDisplayName,
    ) {
        override fun createPanel(settings: CodeStyleSettings): CodeStyleAbstractPanel =
            ShardCodeStyleMainPanel(currentSettings, settings)
    }

    private class ShardCodeStyleMainPanel(
        currentSettings: CodeStyleSettings,
        settings: CodeStyleSettings,
    ) : TabbedLanguageCodeStylePanel(ShardLanguage, currentSettings, settings) {
        override fun initTabs(settings: CodeStyleSettings) {
            addIndentOptionsTab(settings)
        }
    }
}
