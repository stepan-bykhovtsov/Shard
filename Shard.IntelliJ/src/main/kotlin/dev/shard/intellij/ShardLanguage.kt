package dev.shard.intellij

import com.intellij.lang.Language

object ShardLanguage : Language("Shard") {
    private fun readResolve(): Any = ShardLanguage

    override fun getDisplayName(): String = "Shard"
}
