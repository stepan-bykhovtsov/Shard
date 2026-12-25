package dev.shard.intellij.psi

import com.intellij.lang.ASTNode
import com.intellij.psi.PsiElement
import dev.shard.intellij.lexer.ShardTokenTypes

class ShardBlock(node: ASTNode) : ShardPsiElement(node)

class ShardIfStmt(node: ASTNode) : ShardPsiElement(node)

class ShardWhileStmt(node: ASTNode) : ShardPsiElement(node)

class ShardForStmt(node: ASTNode) : ShardPsiElement(node) {
    val loopVariable: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)

    val initVarDecl: ShardVarDeclStmt?
        get() = childPsi()
}

class ShardVarDeclStmt(node: ASTNode) : ShardVariableDeclElement(node)

class ShardUseStmt(node: ASTNode) : ShardPsiElement(node), ShardFieldContainer {
    val functions: List<ShardFunDecl>
        get() = childrenPsi()

    override val fields: List<ShardFieldDecl>
        get() = childrenPsi()
}

class ShardRevokeStmt(node: ASTNode) : ShardPsiElement(node) {
    val targetIdentifier: PsiElement?
        get() = childByToken(ShardTokenTypes.IDENTIFIER)
}

class ShardUselibStmt(node: ASTNode) : ShardPsiElement(node)
class ShardReturnStmt(node: ASTNode) : ShardPsiElement(node)
class ShardBreakStmt(node: ASTNode) : ShardPsiElement(node)
class ShardContinueStmt(node: ASTNode) : ShardPsiElement(node)
class ShardEllipsisStmt(node: ASTNode) : ShardPsiElement(node)
class ShardAssignStmt(node: ASTNode) : ShardPsiElement(node)
class ShardExprStmt(node: ASTNode) : ShardPsiElement(node)
class ShardTestStmt(node: ASTNode) : ShardPsiElement(node)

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
class ShardIfExpr(node: ASTNode) : ShardPsiElement(node)
class ShardMatchExpr(node: ASTNode) : ShardPsiElement(node)
class ShardMatchArm(node: ASTNode) : ShardPsiElement(node)
class ShardSelectExpr(node: ASTNode) : ShardPsiElement(node)
class ShardSelectArm(node: ASTNode) : ShardPsiElement(node)
class ShardPattern(node: ASTNode) : ShardPsiElement(node)
class ShardContextualVariantExpr(node: ASTNode) : ShardPsiElement(node)
class ShardParenExpr(node: ASTNode) : ShardPsiElement(node)
