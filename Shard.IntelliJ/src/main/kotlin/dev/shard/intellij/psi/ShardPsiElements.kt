package dev.shard.intellij.psi

import com.intellij.extapi.psi.ASTWrapperPsiElement
import com.intellij.lang.ASTNode
import com.intellij.psi.PsiElement
import com.intellij.psi.tree.IElementType
import com.intellij.psi.tree.TokenSet
import com.intellij.psi.util.PsiTreeUtil
import dev.shard.intellij.lexer.ShardTokenTypes

open class ShardPsiElement(node: ASTNode) : ASTWrapperPsiElement(node) {

    protected fun childByToken(type: IElementType): PsiElement? =
        node.findChildByType(type)?.psi

    protected fun childrenByToken(type: IElementType): List<PsiElement> =
        node.getChildren(TokenSet.create(type)).map { it.psi }

    protected inline fun <reified T : PsiElement> childPsi(): T? =
        PsiTreeUtil.getChildOfType(this, T::class.java)

    protected inline fun <reified T : PsiElement> childrenPsi(): List<T> =
        PsiTreeUtil.getChildrenOfTypeAsList(this, T::class.java)
}

interface ShardNamedElement : PsiElement {
    val nameIdentifier: PsiElement?
}

interface ShardVariableDeclaration : ShardNamedElement {
    val isMutable: Boolean
}

class ShardImportDecl(node: ASTNode) : ShardPsiElement(node) {
    val items: List<ShardImportItem>
        get() = childrenPsi()
}

class ShardImportItem(node: ASTNode) : ShardPsiElement(node)

class ShardInterfaceDecl(node: ASTNode) : ShardPsiElement(node), ShardNamedElement {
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

    val fields: List<ShardFieldDecl>
        get() = childrenPsi()
}

class ShardLibraryDecl(node: ASTNode) : ShardPsiElement(node), ShardNamedElement {
    override val nameIdentifier: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)

    val functions: List<ShardFunDecl>
        get() = childrenPsi()

    val fields: List<ShardFieldDecl>
        get() = childrenPsi()

    val byClauses: List<ShardByClause>
        get() = childrenPsi()
}

class ShardDataDecl(node: ASTNode) : ShardPsiElement(node), ShardNamedElement {
    override val nameIdentifier: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)

    val fields: List<ShardFieldDecl>
        get() = childrenPsi()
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

class ShardImplDecl(node: ASTNode) : ShardPsiElement(node) {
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

    val fields: List<ShardFieldDecl>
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

class ShardFieldDecl(node: ASTNode) : ShardPsiElement(node), ShardVariableDeclaration {
    val innerKeyword: PsiElement?
        get() = findContextualInnerKeyword(this)

    override val isMutable: Boolean
        get() = childByToken(ShardTokenTypes.KW_MUT) != null ||
            childByToken(ShardTokenTypes.KW_VAR) != null ||
            typeRef?.isMutable == true

    val typeRef: ShardTypeRef?
        get() = childPsi()

    override val nameIdentifier: PsiElement?
        get() {
            val inner = innerKeyword
            return childrenByToken(ShardTokenTypes.IDENTIFIER).firstOrNull { it !== inner }
        }
}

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

class ShardBlock(node: ASTNode) : ShardPsiElement(node)

class ShardIfStmt(node: ASTNode) : ShardPsiElement(node)

class ShardIfExpr(node: ASTNode) : ShardPsiElement(node)

class ShardWhileStmt(node: ASTNode) : ShardPsiElement(node)

class ShardForStmt(node: ASTNode) : ShardPsiElement(node) {
    val loopVariable: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)

    val initVarDecl: ShardVarDeclStmt?
        get() = childPsi()
}

class ShardVarDeclStmt(node: ASTNode) : ShardPsiElement(node), ShardVariableDeclaration {
    val innerKeyword: PsiElement?
        get() = findContextualInnerKeyword(this)

    override val isMutable: Boolean
        get() = childByToken(ShardTokenTypes.KW_MUT) != null ||
            childByToken(ShardTokenTypes.KW_VAR) != null ||
            typeRef?.isMutable == true

    val typeRef: ShardTypeRef?
        get() = childPsi()

    override val nameIdentifier: PsiElement?
        get() {
            val inner = innerKeyword
            return childrenByToken(ShardTokenTypes.IDENTIFIER).firstOrNull { it !== inner }
        }
}

class ShardUseStmt(node: ASTNode) : ShardPsiElement(node) {
    val functions: List<ShardFunDecl>
        get() = childrenPsi()

    val fields: List<ShardFieldDecl>
        get() = childrenPsi()
}

class ShardRevokeStmt(node: ASTNode) : ShardPsiElement(node) {
    val targetIdentifier: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)
}

class ShardSelectStmt(node: ASTNode) : ShardPsiElement(node)

class ShardReturnStmt(node: ASTNode) : ShardPsiElement(node)
class ShardBreakStmt(node: ASTNode) : ShardPsiElement(node)
class ShardContinueStmt(node: ASTNode) : ShardPsiElement(node)
class ShardEllipsisStmt(node: ASTNode) : ShardPsiElement(node)
class ShardAssignStmt(node: ASTNode) : ShardPsiElement(node)
class ShardExprStmt(node: ASTNode) : ShardPsiElement(node)

class ShardLiteralExpr(node: ASTNode) : ShardPsiElement(node)
class ShardStringExpr(node: ASTNode) : ShardPsiElement(node)
class ShardStringInterpolation(node: ASTNode) : ShardPsiElement(node)

class ShardRefExpr(node: ASTNode) : ShardPsiElement(node) {
    val hasQualifier: Boolean
        get() = childByToken(ShardTokenTypes.HASH) != null

    val identifier: PsiElement?
        get() = childrenByToken(ShardTokenTypes.IDENTIFIER).lastOrNull()

    val referenceName: String?
        get() = identifier?.text
}

class ShardArrayExpr(node: ASTNode) : ShardPsiElement(node)

class ShardImplExpr(node: ASTNode) : ShardPsiElement(node) {
    val implIdentifier: PsiElement?
        get() = childrenByToken(ShardTokenTypes.IDENTIFIER).getOrNull(0)

    val interfaceIdentifier: PsiElement?
        get() = childrenByToken(ShardTokenTypes.IDENTIFIER).getOrNull(1)
}

class ShardMemberExpr(node: ASTNode) : ShardPsiElement(node) {
    val receiver: PsiElement?
        get() = firstChild

    val memberIdentifier: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)

    val isStaticAccess: Boolean
        get() = childByToken(ShardTokenTypes.DOUBLE_COLON) != null
}

class ShardStructInitExpr(node: ASTNode) : ShardPsiElement(node) {
    val fieldInits: List<ShardFieldInit>
        get() = childrenPsi()
}

class ShardFieldInit(node: ASTNode) : ShardPsiElement(node) {
    val fieldNameIdentifier: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)
}

class ShardCallExpr(node: ASTNode) : ShardPsiElement(node) {
    val callee: PsiElement?
        get() = firstChild

    val argList: ShardArgList?
        get() = childPsi()

    val trailingLambda: ShardLambdaExpr?
        get() = childPsi()
}

class ShardArgList(node: ASTNode) : ShardPsiElement(node)

class ShardLambdaExpr(node: ASTNode) : ShardPsiElement(node) {
    val params: List<ShardLambdaParam>
        get() = childrenPsi()
}

class ShardLambdaParam(node: ASTNode) : ShardPsiElement(node), ShardNamedElement {
    val typeRef: ShardTypeRef?
        get() = childPsi()

    override val nameIdentifier: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)
}

class ShardIndexExpr(node: ASTNode) : ShardPsiElement(node)
class ShardPostfixExpr(node: ASTNode) : ShardPsiElement(node)
class ShardUnaryExpr(node: ASTNode) : ShardPsiElement(node)
class ShardBinaryExpr(node: ASTNode) : ShardPsiElement(node)
class ShardIsExpr(node: ASTNode) : ShardPsiElement(node)
class ShardAsExpr(node: ASTNode) : ShardPsiElement(node)
class ShardOrExpr(node: ASTNode) : ShardPsiElement(node)
class ShardParenExpr(node: ASTNode) : ShardPsiElement(node)

private fun findContextualInnerKeyword(decl: ShardPsiElement): PsiElement? {
    val firstChild = decl.firstChild ?: return null
    if (firstChild.node.elementType != ShardTokenTypes.IDENTIFIER || firstChild.text != "inner") {
        return null
    }
    var sibling = firstChild.nextSibling
    while (sibling != null) {
        val type = sibling.node.elementType
        if (type == ShardTokenTypes.KW_MUT ||
            type == ShardTokenTypes.KW_VAL ||
            type == ShardTokenTypes.KW_VAR ||
            type == ShardElementTypes.TYPE_REF ||
            type == ShardTokenTypes.IDENTIFIER
        ) {
            return firstChild
        }
        if (type == ShardTokenTypes.EQUALS) {
            return null
        }
        sibling = sibling.nextSibling
    }
    return null
}

class ShardTestStmt(node: ASTNode) : ShardPsiElement(node)

fun createShardPsiElement(node: ASTNode): PsiElement = when (node.elementType) {
    ShardElementTypes.IMPORT_DECL -> ShardImportDecl(node)
    ShardElementTypes.IMPORT_ITEM -> ShardImportItem(node)
    ShardElementTypes.INTERFACE_DECL -> ShardInterfaceDecl(node)
    ShardElementTypes.LIBRARY_DECL -> ShardLibraryDecl(node)
    ShardElementTypes.DATA_DECL -> ShardDataDecl(node)
    ShardElementTypes.ERROR_DECL -> ShardErrorDecl(node)
    ShardElementTypes.ERROR_VARIANT -> ShardErrorVariant(node)
    ShardElementTypes.IMPL_DECL -> ShardImplDecl(node)
    ShardElementTypes.FUN_DECL -> ShardFunDecl(node)
    ShardElementTypes.FIELD_DECL -> ShardFieldDecl(node)
    ShardElementTypes.ASSIGN_FIELD_DECL -> ShardAssignFieldDecl(node)
    ShardElementTypes.BY_CLAUSE -> ShardByClause(node)
    ShardElementTypes.TYPE_PARAM_LIST -> ShardTypeParamList(node)
    ShardElementTypes.TYPE_PARAM -> ShardTypeParam(node)
    ShardElementTypes.PARAM_LIST -> ShardParamList(node)
    ShardElementTypes.PARAM -> ShardParam(node)
    ShardElementTypes.WITH_CLAUSE -> ShardWithClause(node)
    ShardElementTypes.USES_CLAUSE -> ShardUsesClause(node)
    ShardElementTypes.CAPABILITY_SPEC -> ShardCapabilitySpec(node)
    ShardElementTypes.TYPE_REF -> ShardTypeRef(node)
    ShardElementTypes.TYPE_ARG_LIST -> ShardTypeArgList(node)
    ShardElementTypes.FUNCTION_TYPE -> ShardFunctionType(node)
    ShardElementTypes.BLOCK -> ShardBlock(node)
    ShardElementTypes.IF_STMT -> ShardIfStmt(node)
    ShardElementTypes.WHILE_STMT -> ShardWhileStmt(node)
    ShardElementTypes.FOR_STMT -> ShardForStmt(node)
    ShardElementTypes.VAR_DECL_STMT -> ShardVarDeclStmt(node)
    ShardElementTypes.USE_STMT -> ShardUseStmt(node)
    ShardElementTypes.REVOKE_STMT -> ShardRevokeStmt(node)
    ShardElementTypes.SELECT_STMT -> ShardSelectStmt(node)
    ShardElementTypes.RETURN_STMT -> ShardReturnStmt(node)
    ShardElementTypes.BREAK_STMT -> ShardBreakStmt(node)
    ShardElementTypes.CONTINUE_STMT -> ShardContinueStmt(node)
    ShardElementTypes.ELLIPSIS_STMT -> ShardEllipsisStmt(node)
    ShardElementTypes.ASSIGN_STMT -> ShardAssignStmt(node)
    ShardElementTypes.EXPR_STMT -> ShardExprStmt(node)
    ShardElementTypes.TEST_STMT -> ShardTestStmt(node)
    ShardElementTypes.LITERAL_EXPR -> ShardLiteralExpr(node)
    ShardElementTypes.STRING_EXPR -> ShardStringExpr(node)
    ShardElementTypes.STRING_INTERPOLATION -> ShardStringInterpolation(node)
    ShardElementTypes.REF_EXPR -> ShardRefExpr(node)
    ShardElementTypes.ARRAY_EXPR -> ShardArrayExpr(node)
    ShardElementTypes.IMPL_EXPR -> ShardImplExpr(node)
    ShardElementTypes.MEMBER_EXPR -> ShardMemberExpr(node)
    ShardElementTypes.STRUCT_INIT_EXPR -> ShardStructInitExpr(node)
    ShardElementTypes.FIELD_INIT -> ShardFieldInit(node)
    ShardElementTypes.CALL_EXPR -> ShardCallExpr(node)
    ShardElementTypes.ARG_LIST -> ShardArgList(node)
    ShardElementTypes.LAMBDA_EXPR -> ShardLambdaExpr(node)
    ShardElementTypes.LAMBDA_PARAM -> ShardLambdaParam(node)
    ShardElementTypes.INDEX_EXPR -> ShardIndexExpr(node)
    ShardElementTypes.POSTFIX_EXPR -> ShardPostfixExpr(node)
    ShardElementTypes.UNARY_EXPR -> ShardUnaryExpr(node)
    ShardElementTypes.BINARY_EXPR -> ShardBinaryExpr(node)
    ShardElementTypes.IS_EXPR -> ShardIsExpr(node)
    ShardElementTypes.AS_EXPR -> ShardAsExpr(node)
    ShardElementTypes.OR_EXPR -> ShardOrExpr(node)
    ShardElementTypes.IF_EXPR -> ShardIfExpr(node)
    ShardElementTypes.PAREN_EXPR -> ShardParenExpr(node)
    ShardElementTypes.PAREN_EXPR -> ShardParenExpr(node)
    else -> ASTWrapperPsiElement(node)
}
