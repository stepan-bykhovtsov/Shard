package dev.shard.intellij.psi

import com.intellij.extapi.psi.PsiFileBase
import com.intellij.openapi.fileTypes.FileType
import com.intellij.psi.FileViewProvider
import dev.shard.intellij.ShardFileType
import dev.shard.intellij.ShardLanguage

class ShardFile(viewProvider: FileViewProvider) : PsiFileBase(viewProvider, ShardLanguage) {
    override fun getFileType(): FileType = ShardFileType

    override fun toString(): String = "Shard File"
}
