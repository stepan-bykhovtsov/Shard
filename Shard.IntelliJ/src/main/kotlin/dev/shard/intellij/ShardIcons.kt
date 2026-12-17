package dev.shard.intellij

import com.intellij.openapi.util.IconLoader
import javax.swing.Icon

object ShardIcons {
    @JvmField
    val FILE: Icon = IconLoader.getIcon("/icons/shard.svg", ShardIcons::class.java)
}
