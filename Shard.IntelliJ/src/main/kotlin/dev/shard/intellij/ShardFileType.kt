package dev.shard.intellij

import com.intellij.openapi.fileTypes.LanguageFileType
import javax.swing.Icon

object ShardFileType : LanguageFileType(ShardLanguage) {
    override fun getName(): String = "Shard"

    override fun getDescription(): String = "Shard language file"

    override fun getDefaultExtension(): String = "shard"

    override fun getIcon(): Icon = ShardIcons.FILE
}
