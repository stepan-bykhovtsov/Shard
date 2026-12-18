package dev.shard.intellij.formatter

import com.intellij.formatting.Block
import com.intellij.formatting.ChildAttributes
import com.intellij.formatting.Indent
import com.intellij.formatting.Spacing
import com.intellij.formatting.SpacingBuilder
import com.intellij.lang.ASTNode
import com.intellij.openapi.util.TextRange
import com.intellij.psi.TokenType
import com.intellij.psi.formatter.common.AbstractBlock
import com.intellij.psi.tree.IElementType
import dev.shard.intellij.lexer.ShardTokenTypes

internal val DELIMITER_PAIRS: Map<IElementType, IElementType> = mapOf(
    ShardTokenTypes.LBRACE to ShardTokenTypes.RBRACE,
    ShardTokenTypes.LPAREN to ShardTokenTypes.RPAREN,
    ShardTokenTypes.LBRACKET to ShardTokenTypes.RBRACKET,
    ShardTokenTypes.INTERPOLATION_START to ShardTokenTypes.INTERPOLATION_END,
)

internal class ShardRootBlock(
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

private class TokenCursor(private val nodes: List<ASTNode>) {
    private var index: Int = 0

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
        if (cursor.peek().elementType in stopTokens) break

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
    val leftType = boundaryTokenType(child1, useClosingForGroup = true) ?: return null
    val rightType = boundaryTokenType(child2, useClosingForGroup = false) ?: return null
    return spacingBuilder.getSpacing(parent, parentType, leftType, rightType)
}

private fun boundaryTokenType(block: Block?, useClosingForGroup: Boolean): IElementType? = when (block) {
    is ShardGroupBlock -> if (useClosingForGroup) block.closingTokenType else block.openingTokenType
    is AbstractBlock -> block.node.elementType
    else -> null
}
