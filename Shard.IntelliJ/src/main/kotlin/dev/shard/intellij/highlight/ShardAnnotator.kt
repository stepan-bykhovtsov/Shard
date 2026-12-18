package dev.shard.intellij.highlight

import com.intellij.lang.annotation.AnnotationHolder
import com.intellij.lang.annotation.Annotator
import com.intellij.lang.annotation.HighlightSeverity
import com.intellij.openapi.editor.colors.TextAttributesKey
import com.intellij.psi.PsiElement
import com.intellij.psi.util.PsiTreeUtil
import dev.shard.intellij.psi.ShardAssignFieldDecl
import dev.shard.intellij.psi.ShardBlock
import dev.shard.intellij.psi.ShardCallExpr
import dev.shard.intellij.psi.ShardCapabilitySpec
import dev.shard.intellij.psi.ShardDataDecl
import dev.shard.intellij.psi.ShardFieldDecl
import dev.shard.intellij.psi.ShardFile
import dev.shard.intellij.psi.ShardForStmt
import dev.shard.intellij.psi.ShardFunDecl
import dev.shard.intellij.psi.ShardImplDecl
import dev.shard.intellij.psi.ShardInterfaceDecl
import dev.shard.intellij.psi.ShardLambdaExpr
import dev.shard.intellij.psi.ShardLambdaParam
import dev.shard.intellij.psi.ShardLibraryDecl
import dev.shard.intellij.psi.ShardMemberExpr
import dev.shard.intellij.psi.ShardParam
import dev.shard.intellij.psi.ShardRefExpr
import dev.shard.intellij.psi.ShardUseStmt
import dev.shard.intellij.psi.ShardUsesClause
import dev.shard.intellij.psi.ShardVarDeclStmt
import dev.shard.intellij.psi.ShardWithClause

class ShardAnnotator : Annotator {

    override fun annotate(element: PsiElement, holder: AnnotationHolder) {
        when (element) {
            is ShardFunDecl -> {
                element.nameIdentifier?.let { applyKey(holder, it, ShardTextAttributes.FUNCTION_DECLARATION) }
            }
            is ShardCallExpr -> annotateCall(element, holder)
            is ShardParam -> {
                element.nameIdentifier?.let { applyKey(holder, it, ShardTextAttributes.PARAMETER) }
            }
            is ShardLambdaParam -> {
                element.nameIdentifier?.let { applyKey(holder, it, ShardTextAttributes.PARAMETER) }
            }
            is ShardCapabilitySpec -> {
                element.innerKeyword?.let { applyKey(holder, it, ShardTextAttributes.KEYWORD) }
                val key = when (element.parent) {
                    is ShardWithClause -> ShardTextAttributes.PARAMETER
                    is ShardUsesClause -> ShardTextAttributes.FIELD
                    else -> null
                }
                if (key != null) {
                    element.aliasIdentifier?.let { applyKey(holder, it, key) }
                }
            }
            is ShardUsesClause -> {
                element.innerKeyword?.let { applyKey(holder, it, ShardTextAttributes.KEYWORD) }
            }
            is ShardFieldDecl -> {
                element.innerKeyword?.let { applyKey(holder, it, ShardTextAttributes.KEYWORD) }
                element.nameIdentifier?.let { applyKey(holder, it, ShardTextAttributes.FIELD) }
            }
            is ShardAssignFieldDecl -> {
                element.nameIdentifier?.let { applyKey(holder, it, ShardTextAttributes.FIELD) }
            }
            is ShardVarDeclStmt -> {
                element.innerKeyword?.let { applyKey(holder, it, ShardTextAttributes.KEYWORD) }
                val key = variableKey(element.isMutable)
                element.nameIdentifier?.let { applyKey(holder, it, key) }
            }
            is ShardForStmt -> {
                element.loopVariable?.let { applyKey(holder, it, ShardTextAttributes.LOCAL_VARIABLE) }
            }
            is ShardRefExpr -> annotateRefExpr(element, holder)
        }
    }

    private fun annotateCall(call: ShardCallExpr, holder: AnnotationHolder) {
        val target = when (val callee = call.callee) {
            is ShardRefExpr -> callee.identifier
            is ShardMemberExpr -> callee.memberIdentifier
            else -> null
        } ?: return
        applyKey(holder, target, ShardTextAttributes.FUNCTION_CALL)
    }

    private fun annotateRefExpr(ref: ShardRefExpr, holder: AnnotationHolder) {
        if (ref.hasQualifier) {
            return
        }
        val parent = ref.parent
        if (parent is ShardCallExpr && parent.callee === ref) {
            return
        }
        val identifier = ref.identifier ?: return
        val name = ref.referenceName ?: return
        val resolvedKey = resolveReferenceKey(ref, name, ref.textRange.startOffset) ?: return
        applyKey(holder, identifier, resolvedKey)
    }

    private fun resolveReferenceKey(
        origin: PsiElement,
        name: String,
        refOffset: Int,
    ): TextAttributesKey? {
        var scope: PsiElement? = origin.parent
        while (scope != null) {
            when (scope) {
                is ShardBlock -> {
                    resolveVarDeclsBefore(scope, name, refOffset)?.let { return it }
                }
                is ShardLambdaExpr -> {
                    for (param in scope.params) {
                        if (param.nameIdentifier?.text == name && param.textRange.endOffset <= refOffset) {
                            return ShardTextAttributes.PARAMETER
                        }
                    }
                    resolveVarDeclsBefore(scope, name, refOffset)?.let { return it }
                }
                is ShardForStmt -> {
                    val loopVar = scope.loopVariable
                    if (loopVar != null && loopVar.text == name && loopVar.textRange.endOffset <= refOffset) {
                        return ShardTextAttributes.LOCAL_VARIABLE
                    }
                    val initDecl = scope.initVarDecl
                    if (initDecl != null &&
                        initDecl.nameIdentifier?.text == name &&
                        initDecl.textRange.endOffset <= refOffset
                    ) {
                        return variableKey(initDecl.isMutable)
                    }
                }
                is ShardFunDecl -> {
                    scope.paramList?.params?.forEach { param ->
                        if (param.nameIdentifier?.text == name) {
                            return ShardTextAttributes.PARAMETER
                        }
                    }
                    scope.withClauses.forEach { clause ->
                        clause.capabilities.forEach { cap ->
                            if (cap.aliasIdentifier?.text == name) {
                                return ShardTextAttributes.PARAMETER
                            }
                        }
                    }
                }
                is ShardImplDecl -> {
                    scope.paramList?.params?.forEach { param ->
                        if (param.nameIdentifier?.text == name) {
                            return ShardTextAttributes.PARAMETER
                        }
                    }
                    scope.usesClauses.forEach { clause ->
                        clause.capabilities.forEach { cap ->
                            if (cap.aliasIdentifier?.text == name) {
                                return ShardTextAttributes.FIELD
                            }
                        }
                    }
                    if (hasFieldNamed(scope.fields, name)) {
                        return ShardTextAttributes.FIELD
                    }
                }
                is ShardUseStmt -> {
                    if (hasFieldNamed(scope.fields, name)) {
                        return ShardTextAttributes.FIELD
                    }
                }
                is ShardLibraryDecl -> {
                    if (hasFieldNamed(scope.fields, name)) {
                        return ShardTextAttributes.FIELD
                    }
                }
                is ShardDataDecl -> {
                    if (hasFieldNamed(scope.fields, name)) {
                        return ShardTextAttributes.FIELD
                    }
                }
                is ShardInterfaceDecl -> {
                    if (hasFieldNamed(scope.fields, name)) {
                        return ShardTextAttributes.FIELD
                    }
                }
                is ShardFile -> {
                    resolveVarDeclsBefore(scope, name, refOffset)?.let { return it }
                    val fields = PsiTreeUtil.getChildrenOfTypeAsList(scope, ShardFieldDecl::class.java)
                    if (hasFieldNamed(fields, name)) {
                        return ShardTextAttributes.FIELD
                    }
                }
            }
            scope = scope.parent
        }
        return null
    }

    private fun resolveVarDeclsBefore(
        container: PsiElement,
        name: String,
        refOffset: Int,
    ): TextAttributesKey? {
        val decls = PsiTreeUtil.getChildrenOfTypeAsList(container, ShardVarDeclStmt::class.java)
        var result: TextAttributesKey? = null
        for (decl in decls) {
            if (decl.textRange.endOffset <= refOffset && decl.nameIdentifier?.text == name) {
                result = variableKey(decl.isMutable)
            }
        }
        return result
    }

    private fun hasFieldNamed(fields: List<ShardFieldDecl>, name: String): Boolean =
        fields.any { it.nameIdentifier?.text == name }

    private fun variableKey(isMutable: Boolean): TextAttributesKey =
        if (isMutable) ShardTextAttributes.MUTABLE_VARIABLE else ShardTextAttributes.LOCAL_VARIABLE

    private fun applyKey(holder: AnnotationHolder, element: PsiElement, key: TextAttributesKey) {
        holder.newSilentAnnotation(HighlightSeverity.INFORMATION)
            .range(element)
            .textAttributes(key)
            .create()
    }
}
