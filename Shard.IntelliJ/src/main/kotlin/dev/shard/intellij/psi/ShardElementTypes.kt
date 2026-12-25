package dev.shard.intellij.psi

import com.intellij.psi.tree.IElementType
import dev.shard.intellij.ShardLanguage

class ShardElementType(debugName: String) : IElementType(debugName, ShardLanguage) {
    override fun toString(): String = "ShardElementType.${super.toString()}"
}

object ShardElementTypes {
    // Declarations & clauses
    @JvmField val IMPORT_DECL = ShardElementType("IMPORT_DECL")
    @JvmField val IMPORT_ITEM = ShardElementType("IMPORT_ITEM")
    @JvmField val INTERFACE_DECL = ShardElementType("INTERFACE_DECL")
    @JvmField val LIBRARY_DECL = ShardElementType("LIBRARY_DECL")
    @JvmField val DATA_DECL = ShardElementType("DATA_DECL")
    @JvmField val ENUM_DECL = ShardElementType("ENUM_DECL")
    @JvmField val ENUM_VARIANT = ShardElementType("ENUM_VARIANT")
    @JvmField val UNION_DECL = ShardElementType("UNION_DECL")
    @JvmField val UNION_VARIANT = ShardElementType("UNION_VARIANT")
    @JvmField val TYPEALIAS_DECL = ShardElementType("TYPEALIAS_DECL")
    @JvmField val ERROR_DECL = ShardElementType("ERROR_DECL")
    @JvmField val ERROR_VARIANT = ShardElementType("ERROR_VARIANT")
    @JvmField val IMPL_DECL = ShardElementType("IMPL_DECL")
    @JvmField val FUN_DECL = ShardElementType("FUN_DECL")
    @JvmField val FIELD_DECL = ShardElementType("FIELD_DECL")
    @JvmField val ASSIGN_FIELD_DECL = ShardElementType("ASSIGN_FIELD_DECL")
    @JvmField val BY_CLAUSE = ShardElementType("BY_CLAUSE")
    @JvmField val TYPE_PARAM_LIST = ShardElementType("TYPE_PARAM_LIST")
    @JvmField val TYPE_PARAM = ShardElementType("TYPE_PARAM")
    @JvmField val PARAM_LIST = ShardElementType("PARAM_LIST")
    @JvmField val PARAM = ShardElementType("PARAM")
    @JvmField val WITH_CLAUSE = ShardElementType("WITH_CLAUSE")
    @JvmField val USES_CLAUSE = ShardElementType("USES_CLAUSE")
    @JvmField val CAPABILITY_SPEC = ShardElementType("CAPABILITY_SPEC")

    // Type references
    @JvmField val TYPE_REF = ShardElementType("TYPE_REF")
    @JvmField val TYPE_ARG_LIST = ShardElementType("TYPE_ARG_LIST")
    @JvmField val FUNCTION_TYPE = ShardElementType("FUNCTION_TYPE")

    // Statements
    @JvmField val BLOCK = ShardElementType("BLOCK")
    @JvmField val IF_STMT = ShardElementType("IF_STMT")
    @JvmField val WHILE_STMT = ShardElementType("WHILE_STMT")
    @JvmField val FOR_STMT = ShardElementType("FOR_STMT")
    @JvmField val VAR_DECL_STMT = ShardElementType("VAR_DECL_STMT")
    @JvmField val USE_STMT = ShardElementType("USE_STMT")
    @JvmField val REVOKE_STMT = ShardElementType("REVOKE_STMT")
    @JvmField val USELIB_STMT = ShardElementType("USELIB_STMT")
    @JvmField val RETURN_STMT = ShardElementType("RETURN_STMT")
    @JvmField val BREAK_STMT = ShardElementType("BREAK_STMT")
    @JvmField val CONTINUE_STMT = ShardElementType("CONTINUE_STMT")
    @JvmField val ELLIPSIS_STMT = ShardElementType("ELLIPSIS_STMT")
    @JvmField val ASSIGN_STMT = ShardElementType("ASSIGN_STMT")
    @JvmField val EXPR_STMT = ShardElementType("EXPR_STMT")
    @JvmField val TEST_STMT = ShardElementType("TEST_STMT")

    // Expressions
    @JvmField val LITERAL_EXPR = ShardElementType("LITERAL_EXPR")
    @JvmField val STRING_EXPR = ShardElementType("STRING_EXPR")
    @JvmField val STRING_INTERPOLATION = ShardElementType("STRING_INTERPOLATION")
    @JvmField val REF_EXPR = ShardElementType("REF_EXPR")
    @JvmField val ARRAY_EXPR = ShardElementType("ARRAY_EXPR")
    @JvmField val IMPL_EXPR = ShardElementType("IMPL_EXPR")
    @JvmField val MEMBER_EXPR = ShardElementType("MEMBER_EXPR")
    @JvmField val STRUCT_INIT_EXPR = ShardElementType("STRUCT_INIT_EXPR")
    @JvmField val FIELD_INIT = ShardElementType("FIELD_INIT")
    @JvmField val CALL_EXPR = ShardElementType("CALL_EXPR")
    @JvmField val ARG_LIST = ShardElementType("ARG_LIST")
    @JvmField val LAMBDA_EXPR = ShardElementType("LAMBDA_EXPR")
    @JvmField val LAMBDA_PARAM = ShardElementType("LAMBDA_PARAM")
    @JvmField val INDEX_EXPR = ShardElementType("INDEX_EXPR")
    @JvmField val POSTFIX_EXPR = ShardElementType("POSTFIX_EXPR")
    @JvmField val UNARY_EXPR = ShardElementType("UNARY_EXPR")
    @JvmField val BINARY_EXPR = ShardElementType("BINARY_EXPR")
    @JvmField val IS_EXPR = ShardElementType("IS_EXPR")
    @JvmField val AS_EXPR = ShardElementType("AS_EXPR")
    @JvmField val OR_EXPR = ShardElementType("OR_EXPR")
    @JvmField val IF_EXPR = ShardElementType("IF_EXPR")
    @JvmField val MATCH_EXPR = ShardElementType("MATCH_EXPR")
    @JvmField val MATCH_ARM = ShardElementType("MATCH_ARM")
    @JvmField val SELECT_EXPR = ShardElementType("SELECT_EXPR")
    @JvmField val SELECT_ARM = ShardElementType("SELECT_ARM")
    @JvmField val PATTERN = ShardElementType("PATTERN")
    @JvmField val CONTEXTUAL_VARIANT_EXPR = ShardElementType("CONTEXTUAL_VARIANT_EXPR")
    @JvmField val PAREN_EXPR = ShardElementType("PAREN_EXPR")
}
