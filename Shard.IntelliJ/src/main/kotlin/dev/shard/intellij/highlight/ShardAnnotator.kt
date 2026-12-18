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
import dev.shard.intellij.psi.ShardFieldContainer
import dev.shard.intellij.psi.ShardFieldDecl
import dev.shard.intellij.psi.ShardFile
import dev.shard.intellij.psi.ShardForStmt
import dev.shard.intellij.psi.ShardFunDecl
import dev.shard.intellij.psi.ShardImplDecl
import dev.shard.intellij.psi.ShardLambdaExpr
import dev.shard.intellij.psi.ShardLambdaParam
import dev.shard.intellij.psi.ShardMemberExpr
import dev.shard.intellij.psi.ShardNamedElement
import dev.shard.intellij.psi.ShardParam
import dev.shard.intellij.psi.ShardParamList
import dev.shard.intellij.psi.ShardRefExpr
import dev.shard.intellij.psi.ShardUsesClause
import dev.shard.intellij.psi.ShardVarDeclStmt
import dev.shard.intellij.psi.ShardWithClause

class ShardAnnotator : Annotator {

    override fun annotate(element: PsiElement, holder: AnnotationHolder) {
        when (element) {
            is ShardFunDecl -> applyKeyIfPresent(holder, element.nameIdentifier, ShardTextAttributes.FUNCTION_DECLARATION)
            is ShardCallExpr -> annotateCall(element, holder)
            is ShardParam, is ShardLambdaParam -> {
                applyKeyIfPresent(holder, (element as ShardNamedElement).nameIdentifier, ShardTextAttributes.PARAMETER)
            }
            is ShardCapabilitySpec -> annotateCapabilitySpec(element, holder)
            is ShardUsesClause -> applyKeyIfPresent(holder, element.innerKeyword, ShardTextAttributes.KEYWORD)
            is ShardFieldDecl -> {
                applyKeyIfPresent(holder, element.innerKeyword, ShardTextAttributes.KEYWORD)
                applyKeyIfPresent(holder, element.nameIdentifier, ShardTextAttributes.FIELD)
            }
            is ShardAssignFieldDecl -> applyKeyIfPresent(holder, element.nameIdentifier, ShardTextAttributes.FIELD)
            is ShardVarDeclStmt -> {
                applyKeyIfPresent(holder, element.innerKeyword, ShardTextAttributes.KEYWORD)
                applyKeyIfPresent(holder, element.nameIdentifier, variableKey(element.isMutable))
            }
            is ShardForStmt -> applyKeyIfPresent(holder, element.loopVariable, ShardTextAttributes.LOCAL_VARIABLE)
            is ShardRefExpr -> annotateRefExpr(element, holder)
        }
    }

    private fun annotateCapabilitySpec(spec: ShardCapabilitySpec, holder: AnnotationHolder) {
        applyKeyIfPresent(holder, spec.innerKeyword, ShardTextAttributes.KEYWORD)
        val key = when (spec.parent) {
            is ShardWithClause -> ShardTextAttributes.PARAMETER
            is ShardUsesClause -> ShardTextAttributes.FIELD
            else -> return
        }
        applyKeyIfPresent(holder, spec.aliasIdentifier, key)
    }

    private fun annotateCall(call: ShardCallExpr, holder: AnnotationHolder) {
        val target = when (val callee = call.callee) {
            is ShardRefExpr -> callee.identifier
            is ShardMemberExpr -> callee.memberIdentifier
            else -> null
        }
        applyKeyIfPresent(holder, target, ShardTextAttributes.FUNCTION_CALL)
    }

    private fun annotateRefExpr(ref: ShardRefExpr, holder: AnnotationHolder) {
        if (ref.hasQualifier) return
        val parent = ref.parent
        if (parent is ShardCallExpr && parent.callee === ref) return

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
            val resolved = when (scope) {
                is ShardBlock -> resolveVarDeclsBefore(scope, name, refOffset)
                is ShardLambdaExpr -> resolveInLambda(scope, name, refOffset)
                is ShardForStmt -> resolveInForStmt(scope, name, refOffset)
                is ShardFunDecl -> resolveInFunDecl(scope, name)
                is ShardImplDecl -> resolveInImplDecl(scope, name)
                is ShardFieldContainer -> if (hasFieldNamed(scope.fields, name)) ShardTextAttributes.FIELD else null
                is ShardFile -> resolveInFile(scope, name, refOffset)
                else -> null
            }
            if (resolved != null) return resolved
            scope = scope.parent
        }
        return null
    }

    private fun resolveInLambda(scope: ShardLambdaExpr, name: String, refOffset: Int): TextAttributesKey? {
        val hasParam = scope.params.any {
            it.nameIdentifier?.text == name && it.textRange.endOffset <= refOffset
        }
        if (hasParam) return ShardTextAttributes.PARAMETER
        return resolveVarDeclsBefore(scope, name, refOffset)
    }

    private fun resolveInForStmt(scope: ShardForStmt, name: String, refOffset: Int): TextAttributesKey? {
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
        return null
    }

    private fun resolveInFunDecl(scope: ShardFunDecl, name: String): TextAttributesKey? {
        if (hasParamNamed(scope.paramList, name) || hasCapabilityAlias(scope.withClauses.flatMap { it.capabilities }, name)) {
            return ShardTextAttributes.PARAMETER
        }
        return null
    }

    private fun resolveInImplDecl(scope: ShardImplDecl, name: String): TextAttributesKey? {
        if (hasParamNamed(scope.paramList, name)) return ShardTextAttributes.PARAMETER
        if (hasCapabilityAlias(scope.usesClauses.flatMap { it.capabilities }, name) || hasFieldNamed(scope.fields, name)) {
            return ShardTextAttributes.FIELD
        }
        return null
    }

    private fun resolveInFile(scope: ShardFile, name: String, refOffset: Int): TextAttributesKey? {
        resolveVarDeclsBefore(scope, name, refOffset)?.let { return it }
        val fields = PsiTreeUtil.getChildrenOfTypeAsList(scope, ShardFieldDecl::class.java)
        return if (hasFieldNamed(fields, name)) ShardTextAttributes.FIELD else null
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

    private fun hasParamNamed(paramList: ShardParamList?, name: String): Boolean =
        paramList?.params?.any { it.nameIdentifier?.text == name } == true

    private fun hasCapabilityAlias(capabilities: List<ShardCapabilitySpec>, name: String): Boolean =
        capabilities.any { it.aliasIdentifier?.text == name }

    private fun hasFieldNamed(fields: List<ShardFieldDecl>, name: String): Boolean =
        fields.any { it.nameIdentifier?.text == name }

    private fun variableKey(isMutable: Boolean): TextAttributesKey =
        if (isMutable) ShardTextAttributes.MUTABLE_VARIABLE else ShardTextAttributes.LOCAL_VARIABLE

    private fun applyKeyIfPresent(holder: AnnotationHolder, element: PsiElement?, key: TextAttributesKey) {
        if (element != null) {
            applyKey(holder, element, key)
        }
    }

    private fun applyKey(holder: AnnotationHolder, element: PsiElement, key: TextAttributesKey) {
        holder.newSilentAnnotation(HighlightSeverity.INFORMATION)
            .range(element)
            .textAttributes(key)
            .create()
    }
}
