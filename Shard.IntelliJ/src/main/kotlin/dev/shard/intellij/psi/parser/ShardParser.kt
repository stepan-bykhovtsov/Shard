package dev.shard.intellij.psi.parser

import com.intellij.lang.ASTNode
import com.intellij.lang.PsiBuilder
import com.intellij.lang.PsiParser
import com.intellij.psi.tree.IElementType

class ShardParser : PsiParser {

    override fun parse(root: IElementType, builder: PsiBuilder): ASTNode {
        val rootMarker = builder.mark()
        ShardParserSession(builder).declarations.parseFile()
        rootMarker.done(root)
        return builder.treeBuilt
    }
}

internal class ShardParserSession(builder: PsiBuilder) {
    val ctx = ShardParserContext(builder)
    val lookahead = ShardParserLookahead(ctx)
    val types = ShardTypeParser(this)
    val declarations = ShardDeclarationParser(this)
    val statements = ShardStatementParser(this)
    val expressions = ShardExpressionParser(this)
}
