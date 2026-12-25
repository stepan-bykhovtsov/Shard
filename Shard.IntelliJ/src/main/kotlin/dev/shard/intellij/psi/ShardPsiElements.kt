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

interface ShardFieldContainer : PsiElement {
    val fields: List<ShardFieldDecl>
}

open class ShardVariableDeclElement(node: ASTNode) : ShardPsiElement(node), ShardVariableDeclaration {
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

private fun findContextualInnerKeyword(decl: ShardPsiElement): PsiElement? {
    val firstChild = decl.firstChild ?: return null
    if (firstChild.node.elementType != ShardTokenTypes.IDENTIFIER || firstChild.text != "inner") {
        return null
    }
    var sibling = firstChild.nextSibling
    while (sibling != null) {
        when (sibling.node.elementType) {
            ShardTokenTypes.KW_MUT,
            ShardTokenTypes.KW_VAL,
            ShardTokenTypes.KW_VAR,
            ShardElementTypes.TYPE_REF,
            ShardTokenTypes.IDENTIFIER -> return firstChild
            ShardTokenTypes.EQUALS -> return null
        }
        sibling = sibling.nextSibling
    }
    return null
}

fun createShardPsiElement(node: ASTNode): PsiElement = when (node.elementType) {
    ShardElementTypes.IMPORT_DECL -> ShardImportDecl(node)
    ShardElementTypes.IMPORT_ITEM -> ShardImportItem(node)
    ShardElementTypes.INTERFACE_DECL -> ShardInterfaceDecl(node)
    ShardElementTypes.LIBRARY_DECL -> ShardLibraryDecl(node)
    ShardElementTypes.DATA_DECL -> ShardDataDecl(node)
    ShardElementTypes.ENUM_DECL -> ShardEnumDecl(node)
    ShardElementTypes.ENUM_VARIANT -> ShardEnumVariant(node)
    ShardElementTypes.UNION_DECL -> ShardUnionDecl(node)
    ShardElementTypes.UNION_VARIANT -> ShardUnionVariant(node)
    ShardElementTypes.TYPEALIAS_DECL -> ShardTypeAliasDecl(node)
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
    ShardElementTypes.USELIB_STMT -> ShardUselibStmt(node)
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
    ShardElementTypes.MATCH_EXPR -> ShardMatchExpr(node)
    ShardElementTypes.MATCH_ARM -> ShardMatchArm(node)
    ShardElementTypes.SELECT_EXPR -> ShardSelectExpr(node)
    ShardElementTypes.SELECT_ARM -> ShardSelectArm(node)
    ShardElementTypes.PATTERN -> ShardPattern(node)
    ShardElementTypes.CONTEXTUAL_VARIANT_EXPR -> ShardContextualVariantExpr(node)
    ShardElementTypes.PAREN_EXPR -> ShardParenExpr(node)
    else -> ASTWrapperPsiElement(node)
}
