package dev.shard.intellij.psi

import com.intellij.extapi.psi.ASTWrapperPsiElement
import com.intellij.lang.ASTNode
import com.intellij.lang.ParserDefinition
import com.intellij.lang.PsiParser
import com.intellij.lexer.Lexer
import com.intellij.openapi.project.Project
import com.intellij.psi.FileViewProvider
import com.intellij.psi.PsiElement
import com.intellij.psi.PsiFile
import com.intellij.psi.tree.IFileElementType
import com.intellij.psi.tree.TokenSet
import dev.shard.intellij.ShardLanguage
import dev.shard.intellij.lexer.ShardLexer
import dev.shard.intellij.lexer.ShardTokenTypes

class ShardParserDefinition : ParserDefinition {

    override fun createLexer(project: Project?): Lexer = ShardLexer()

    override fun createParser(project: Project?): PsiParser = PsiParser { root, builder ->
        val rootMarker = builder.mark()
        while (!builder.eof()) {
            builder.advanceLexer()
        }
        rootMarker.done(root)
        builder.treeBuilt
    }

    override fun getFileNodeType(): IFileElementType = FILE

    override fun getCommentTokens(): TokenSet = ShardTokenTypes.COMMENTS

    override fun getStringLiteralElements(): TokenSet = ShardTokenTypes.STRINGS

    override fun createElement(node: ASTNode): PsiElement = ASTWrapperPsiElement(node)

    override fun createFile(viewProvider: FileViewProvider): PsiFile = ShardFile(viewProvider)

    companion object {
        val FILE: IFileElementType = IFileElementType(ShardLanguage)
    }
}
