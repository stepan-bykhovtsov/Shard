package dev.shard.intellij.psi

import com.intellij.lang.ASTNode
import com.intellij.psi.PsiElement
import dev.shard.intellij.lexer.ShardTokenTypes

class ShardImportDecl(node: ASTNode) : ShardPsiElement(node) {
    val items: List<ShardImportItem>
        get() = childrenPsi()
}

class ShardImportItem(node: ASTNode) : ShardPsiElement(node)

class ShardInterfaceDecl(node: ASTNode) : ShardPsiElement(node), ShardNamedElement, ShardFieldContainer {
    val isLibrary: Boolean
        get() = childByToken(ShardTokenTypes.KW_LIBRARY) != null

    override val nameIdentifier: PsiElement?
        get() {
            val ifaceKw = childByToken(ShardTokenTypes.KW_INTERFACE) ?: return null
            var cur = ifaceKw.nextSibling
            while (cur != null) {
                if (cur.node.elementType == ShardTokenTypes.IDENTIFIER) return cur
                if (cur.node.elementType == ShardTokenTypes.LBRACE || cur.node.elementType == ShardTokenTypes.COLON) break
                cur = cur.nextSibling
            }
            return null
        }

    val functions: List<ShardFunDecl>
        get() = childrenPsi()

    override val fields: List<ShardFieldDecl>
        get() = childrenPsi()
}

class ShardLibraryDecl(node: ASTNode) : ShardPsiElement(node), ShardNamedElement, ShardFieldContainer {
    override val nameIdentifier: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)

    val functions: List<ShardFunDecl>
        get() = childrenPsi()

    override val fields: List<ShardFieldDecl>
        get() = childrenPsi()

    val byClauses: List<ShardByClause>
        get() = childrenPsi()
}

class ShardDataDecl(node: ASTNode) : ShardPsiElement(node), ShardNamedElement, ShardFieldContainer {
    override val nameIdentifier: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)

    override val fields: List<ShardFieldDecl>
        get() = childrenPsi()
}

class ShardEnumDecl(node: ASTNode) : ShardPsiElement(node), ShardNamedElement {
    override val nameIdentifier: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)

    val variants: List<ShardEnumVariant>
        get() = childrenPsi()
}

class ShardEnumVariant(node: ASTNode) : ShardPsiElement(node), ShardNamedElement {
    override val nameIdentifier: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)
}

class ShardUnionDecl(node: ASTNode) : ShardPsiElement(node), ShardNamedElement {
    override val nameIdentifier: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)

    val variants: List<ShardUnionVariant>
        get() = childrenPsi()
}

class ShardUnionVariant(node: ASTNode) : ShardPsiElement(node), ShardNamedElement {
    override val nameIdentifier: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)
}

class ShardTypeAliasDecl(node: ASTNode) : ShardPsiElement(node), ShardNamedElement {
    override val nameIdentifier: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)
}

class ShardErrorDecl(node: ASTNode) : ShardPsiElement(node), ShardNamedElement {
    override val nameIdentifier: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)

    val variants: List<ShardErrorVariant>
        get() = childrenPsi()
}

class ShardErrorVariant(node: ASTNode) : ShardPsiElement(node), ShardNamedElement {
    override val nameIdentifier: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)

    val paramList: ShardParamList?
        get() = childPsi()
}

class ShardImplDecl(node: ASTNode) : ShardPsiElement(node), ShardFieldContainer {
    val implNameIdentifier: PsiElement?
        get() = childrenByToken(ShardTokenTypes.IDENTIFIER).getOrNull(0)

    val interfaceNameIdentifier: PsiElement?
        get() = childrenByToken(ShardTokenTypes.IDENTIFIER).getOrNull(1)

    val paramList: ShardParamList?
        get() = childPsi()

    val usesClauses: List<ShardUsesClause>
        get() = childrenPsi()

    val functions: List<ShardFunDecl>
        get() = childrenPsi()

    override val fields: List<ShardFieldDecl>
        get() = childrenPsi()

    val byClauses: List<ShardByClause>
        get() = childrenPsi()

    val assignFields: List<ShardAssignFieldDecl>
        get() = childrenPsi()
}

class ShardFunDecl(node: ASTNode) : ShardPsiElement(node), ShardNamedElement {
    val isMutable: Boolean
        get() = childByToken(ShardTokenTypes.KW_MUT) != null

    override val nameIdentifier: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)

    val paramList: ShardParamList?
        get() = childPsi()

    val withClauses: List<ShardWithClause>
        get() = childrenPsi()

    val returnType: ShardTypeRef?
        get() = childPsi()

    val body: PsiElement?
        get() = childPsi<ShardBlock>() ?: childrenPsi<ShardPsiElement>().lastOrNull {
            it !is ShardParamList && it !is ShardWithClause && it !is ShardTypeRef && it !is ShardTypeParamList
        }
}

class ShardFieldDecl(node: ASTNode) : ShardVariableDeclElement(node)

class ShardAssignFieldDecl(node: ASTNode) : ShardPsiElement(node), ShardNamedElement {
    override val nameIdentifier: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)
}

class ShardByClause(node: ASTNode) : ShardPsiElement(node) {
    val interfaceIdentifier: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)
}

class ShardTypeParamList(node: ASTNode) : ShardPsiElement(node) {
    val typeParams: List<ShardTypeParam>
        get() = childrenPsi()
}

class ShardTypeParam(node: ASTNode) : ShardPsiElement(node), ShardNamedElement {
    override val nameIdentifier: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)
}

class ShardParamList(node: ASTNode) : ShardPsiElement(node) {
    val params: List<ShardParam>
        get() = childrenPsi()
}

class ShardParam(node: ASTNode) : ShardPsiElement(node), ShardNamedElement {
    val typeRef: ShardTypeRef?
        get() = childPsi()

    val isMutable: Boolean
        get() = childByToken(ShardTokenTypes.KW_MUT) != null || typeRef?.isMutable == true

    override val nameIdentifier: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)
}

class ShardWithClause(node: ASTNode) : ShardPsiElement(node) {
    val capabilities: List<ShardCapabilitySpec>
        get() = childrenPsi()
}

class ShardUsesClause(node: ASTNode) : ShardPsiElement(node) {
    val innerKeyword: PsiElement?
        get() {
            val firstIdent = childByToken(ShardTokenTypes.IDENTIFIER) ?: return null
            val usesKw = childByToken(ShardTokenTypes.KW_USES) ?: return null
            return if (firstIdent.text == "inner" && firstIdent.textRange.endOffset <= usesKw.textRange.startOffset) {
                firstIdent
            } else {
                null
            }
        }

    val capabilities: List<ShardCapabilitySpec>
        get() = childrenPsi()
}

class ShardCapabilitySpec(node: ASTNode) : ShardPsiElement(node) {
    val innerKeyword: PsiElement?
        get() {
            val firstIdent = childByToken(ShardTokenTypes.IDENTIFIER) ?: return null
            if (firstIdent.text != "inner") return null
            val typeStart = childByToken(ShardTokenTypes.KW_MUT)?.textRange?.startOffset
                ?: typeRef?.textRange?.startOffset
                ?: return null
            return if (firstIdent.textRange.endOffset <= typeStart) firstIdent else null
        }

    val typeRef: ShardTypeRef?
        get() = childPsi()

    val isMutable: Boolean
        get() = childByToken(ShardTokenTypes.KW_MUT) != null || typeRef?.isMutable == true

    val aliasIdentifier: PsiElement?
        get() {
            val inner = innerKeyword
            val typeEnd = typeRef?.textRange?.endOffset ?: return null
            return childrenByToken(ShardTokenTypes.IDENTIFIER).firstOrNull {
                it !== inner && it.textRange.startOffset >= typeEnd
            }
        }
}

class ShardTypeRef(node: ASTNode) : ShardPsiElement(node) {
    val isMutable: Boolean
        get() = childByToken(ShardTokenTypes.KW_MUT) != null

    val typeArgList: ShardTypeArgList?
        get() = childPsi()

    val functionType: ShardFunctionType?
        get() = childPsi()
}

class ShardTypeArgList(node: ASTNode) : ShardPsiElement(node) {
    val typeArgs: List<ShardTypeRef>
        get() = childrenPsi()
}

class ShardFunctionType(node: ASTNode) : ShardPsiElement(node) {
    val typeRefs: List<ShardTypeRef>
        get() = childrenPsi()
}
