package dev.shard.intellij.formatter

import com.intellij.formatting.Alignment
import com.intellij.formatting.Block
import com.intellij.formatting.ChildAttributes
import com.intellij.formatting.FormattingContext
import com.intellij.formatting.FormattingModel
import com.intellij.formatting.FormattingModelBuilder
import com.intellij.formatting.FormattingModelProvider
import com.intellij.formatting.Indent
import com.intellij.formatting.Spacing
import com.intellij.formatting.SpacingBuilder
import com.intellij.lang.ASTNode
import com.intellij.openapi.util.TextRange
import com.intellij.psi.TokenType
import com.intellij.psi.codeStyle.CodeStyleSettings
import com.intellij.psi.formatter.common.AbstractBlock
import com.intellij.psi.tree.IElementType
import com.intellij.psi.tree.TokenSet
import dev.shard.intellij.ShardLanguage
import dev.shard.intellij.lexer.ShardTokenTypes

class ShardFormattingModelBuilder : FormattingModelBuilder {

    override fun createModel(formattingContext: FormattingContext): FormattingModel {
        val file = formattingContext.containingFile
        val settings = formattingContext.codeStyleSettings
        val spacingBuilder = createSpacingBuilder(settings)
        val rootBlock = ShardRootBlock(file.node, spacingBuilder)
        return FormattingModelProvider.createFormattingModelForPsiFile(file, rootBlock, settings)
    }
}

private val DELIMITER_PAIRS: Map<IElementType, IElementType> = mapOf(
    ShardTokenTypes.LBRACE to ShardTokenTypes.RBRACE,
    ShardTokenTypes.LPAREN to ShardTokenTypes.RPAREN,
    ShardTokenTypes.LBRACKET to ShardTokenTypes.RBRACKET,
    ShardTokenTypes.INTERPOLATION_START to ShardTokenTypes.INTERPOLATION_END,
)

private val CONTROL_KEYWORDS = TokenSet.create(
    ShardTokenTypes.KW_IF,
    ShardTokenTypes.KW_WHILE,
    ShardTokenTypes.KW_FOR,
)

private val BINARY_SPACED_OPERATORS = TokenSet.create(
    ShardTokenTypes.ARROW,
    ShardTokenTypes.EQUALS,
    ShardTokenTypes.PLUS_EQUALS,
    ShardTokenTypes.MINUS_EQUALS,
    ShardTokenTypes.EQUALS_EQUALS_EQUALS,
    ShardTokenTypes.BANG_EQUALS_EQUALS,
    ShardTokenTypes.EQUALS_EQUALS,
    ShardTokenTypes.BANG_EQUALS,
    ShardTokenTypes.LESS_EQUALS,
    ShardTokenTypes.GREATER_EQUALS,
    ShardTokenTypes.AND_AND,
    ShardTokenTypes.OR_OR,
    ShardTokenTypes.ELVIS,
    ShardTokenTypes.KW_OR,
    ShardTokenTypes.KW_IS,
    ShardTokenTypes.KW_AS,
    ShardTokenTypes.KW_WITH,
    ShardTokenTypes.KW_USES,
)

private val DECLARATION_KEYWORDS = TokenSet.create(
    ShardTokenTypes.KW_IMPORT,
    ShardTokenTypes.KW_FUN,
    ShardTokenTypes.KW_VAL,
    ShardTokenTypes.KW_VAR,
    ShardTokenTypes.KW_MUT,
    ShardTokenTypes.KW_ERROR,
    ShardTokenTypes.KW_INTERFACE,
    ShardTokenTypes.KW_LIBRARY,
    ShardTokenTypes.KW_DATA,
    ShardTokenTypes.KW_USE,
    ShardTokenTypes.KW_REVOKE,
    ShardTokenTypes.KW_SELECT,
    ShardTokenTypes.KW_BY,
    ShardTokenTypes.KW_IN,
    ShardTokenTypes.KW_NOT,
    ShardTokenTypes.KW_TEST,
)

private val POSTFIX_NO_SPACE_BEFORE = TokenSet.create(
    ShardTokenTypes.COMMA,
    ShardTokenTypes.SEMICOLON,
    ShardTokenTypes.QUESTION,
    ShardTokenTypes.PLUS_PLUS,
    ShardTokenTypes.MINUS_MINUS,
)

private fun createSpacingBuilder(settings: CodeStyleSettings): SpacingBuilder =
    SpacingBuilder(settings, ShardLanguage)
        .between(CONTROL_KEYWORDS, ShardTokenTypes.LPAREN).spaces(1)
        .between(ShardTokenTypes.IDENTIFIER, ShardTokenTypes.LPAREN).spaces(0)
        .after(ShardTokenTypes.LPAREN).spaces(0)
        .before(ShardTokenTypes.RPAREN).spaces(0)
        .after(ShardTokenTypes.LBRACKET).spaces(0)
        .before(ShardTokenTypes.RBRACKET).spaces(0)
        .before(POSTFIX_NO_SPACE_BEFORE).spaces(0)
        .after(ShardTokenTypes.COMMA).spaces(1)
        .after(ShardTokenTypes.SEMICOLON).spaces(1)
        .around(ShardTokenTypes.DOT).spaces(0)
        .around(ShardTokenTypes.DOUBLE_COLON).spaces(0)
        .around(ShardTokenTypes.HASH).spaces(0)
        .before(ShardTokenTypes.LBRACE).spaces(1)
        .around(BINARY_SPACED_OPERATORS).spaces(1)
        .after(DECLARATION_KEYWORDS).spaces(1)
        .after(ShardTokenTypes.STRING_START).spaces(0)
        .before(ShardTokenTypes.STRING_END).spaces(0)
        .after(ShardTokenTypes.INTERPOLATION_START).spaces(0)
        .before(ShardTokenTypes.INTERPOLATION_END).spaces(0)

private class TokenCursor(private val nodes: List<ASTNode>) {
    var index: Int = 0

    fun hasNext(): Boolean = index < nodes.size

    fun peek(): ASTNode = nodes[index]

    fun next(): ASTNode = nodes[index++]
}

private fun collectNonWhitespaceTokens(rootNode: ASTNode): List<ASTNode> = buildList {
    fun visit(node: ASTNode) {
        val firstChild = node.firstChildNode
        if (firstChild == null) {
            if (node.elementType != TokenType.WHITE_SPACE && node.textLength > 0) {
                add(node)
            }
            return
        }
        var child: ASTNode? = firstChild
        while (child != null) {
            visit(child)
            child = child.treeNext
        }
    }
    visit(rootNode)
}

private fun buildBlocks(
    cursor: TokenCursor,
    childIndent: Indent,
    stopTokens: Set<IElementType>,
    fileEndOffset: Int,
    spacingBuilder: SpacingBuilder,
): List<Block> = buildList {
    while (cursor.hasNext()) {
        val nextType = cursor.peek().elementType
        if (nextType in stopTokens) break

        val token = cursor.next()
        val closingType = DELIMITER_PAIRS[token.elementType]
        if (closingType != null) {
            add(buildGroupBlock(token, closingType, cursor, childIndent, stopTokens, fileEndOffset, spacingBuilder))
        } else {
            add(ShardLeafBlock(token, childIndent))
        }
    }
}

private fun buildGroupBlock(
    openNode: ASTNode,
    closingType: IElementType,
    cursor: TokenCursor,
    outerIndent: Indent,
    outerStops: Set<IElementType>,
    fileEndOffset: Int,
    spacingBuilder: SpacingBuilder,
): ShardGroupBlock {
    val innerIndent = if (openNode.elementType == ShardTokenTypes.INTERPOLATION_START) {
        Indent.getNoneIndent()
    } else {
        Indent.getNormalIndent()
    }
    val innerBlocks = buildBlocks(cursor, innerIndent, outerStops + closingType, fileEndOffset, spacingBuilder)
    val closeNode = if (cursor.hasNext() && cursor.peek().elementType == closingType) {
        cursor.next()
    } else {
        null
    }
    val children = buildList {
        add(ShardLeafBlock(openNode, Indent.getNoneIndent()))
        addAll(innerBlocks)
        if (closeNode != null) {
            add(ShardLeafBlock(closeNode, Indent.getNoneIndent()))
        }
    }
    val rangeEnd = if (closeNode == null && !cursor.hasNext()) {
        maxOf(fileEndOffset, children.last().textRange.endOffset)
    } else {
        children.last().textRange.endOffset
    }
    return ShardGroupBlock(
        openNode = openNode,
        closeNode = closeNode,
        children = children,
        groupIndent = outerIndent,
        innerIndent = innerIndent,
        rangeEnd = rangeEnd,
        spacingBuilder = spacingBuilder,
    )
}

private fun spacingBetween(
    parent: Block,
    parentType: IElementType,
    child1: Block?,
    child2: Block,
    spacingBuilder: SpacingBuilder,
): Spacing? {
    val leftType = boundaryLeftType(child1) ?: return null
    val rightType = boundaryRightType(child2) ?: return null
    return spacingBuilder.getSpacing(parent, parentType, leftType, rightType)
}

private fun boundaryLeftType(block: Block?): IElementType? = when (block) {
    is ShardGroupBlock -> block.closingTokenType
    is AbstractBlock -> block.node.elementType
    else -> null
}

private fun boundaryRightType(block: Block?): IElementType? = when (block) {
    is ShardGroupBlock -> block.openingTokenType
    is AbstractBlock -> block.node.elementType
    else -> null
}

private class ShardRootBlock(
    fileNode: ASTNode,
    private val spacingBuilder: SpacingBuilder,
) : AbstractBlock(fileNode, null, null) {

    private val children: List<Block> by lazy {
        val tokens = collectNonWhitespaceTokens(myNode)
        buildBlocks(TokenCursor(tokens), Indent.getNoneIndent(), emptySet(), myNode.textRange.endOffset, spacingBuilder)
    }

    override fun buildChildren(): List<Block> = children

    override fun getIndent(): Indent = Indent.getNoneIndent()

    override fun getSpacing(child1: Block?, child2: Block): Spacing? =
        spacingBetween(this, myNode.elementType, child1, child2, spacingBuilder)

    override fun getChildAttributes(newChildIndex: Int): ChildAttributes =
        ChildAttributes(Indent.getNoneIndent(), null)

    override fun isLeaf(): Boolean = children.isEmpty()
}

private class ShardGroupBlock(
    openNode: ASTNode,
    private val closeNode: ASTNode?,
    private val children: List<Block>,
    private val groupIndent: Indent,
    private val innerIndent: Indent,
    rangeEnd: Int,
    private val spacingBuilder: SpacingBuilder,
) : AbstractBlock(openNode, null, null) {

    val openingTokenType: IElementType = openNode.elementType
    val closingTokenType: IElementType = closeNode?.elementType ?: openNode.elementType

    private val range: TextRange = TextRange(
        children.first().textRange.startOffset,
        rangeEnd,
    )

    override fun getTextRange(): TextRange = range

    override fun buildChildren(): List<Block> = children

    override fun getIndent(): Indent = groupIndent

    override fun getSpacing(child1: Block?, child2: Block): Spacing? =
        spacingBetween(this, openingTokenType, child1, child2, spacingBuilder)

    override fun getChildAttributes(newChildIndex: Int): ChildAttributes {
        val insideBounds = newChildIndex > 0 && (closeNode == null || newChildIndex < children.size)
        return ChildAttributes(if (insideBounds) innerIndent else Indent.getNoneIndent(), null)
    }

    override fun isIncomplete(): Boolean = closeNode == null

    override fun isLeaf(): Boolean = false
}

private class ShardLeafBlock(
    node: ASTNode,
    private val leafIndent: Indent,
) : AbstractBlock(node, null, null) {

    override fun buildChildren(): List<Block> = EMPTY

    override fun getIndent(): Indent = leafIndent

    override fun getSpacing(child1: Block?, child2: Block): Spacing? = null

    override fun isLeaf(): Boolean = true
}
