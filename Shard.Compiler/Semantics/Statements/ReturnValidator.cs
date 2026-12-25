using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Expressions;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Statements;

/// <summary>
/// Shared return validation and bare error-variant resolution for <see cref="ReturnStmt"/>,
/// <see cref="ReturnExpr"/>, <see cref="ExpressionBody"/>, and <see cref="OrElseExpr"/>.
/// </summary>
internal static class ReturnValidator
{
    public static ShardType AnalyzeReturnValue(
        Expr? value,
        ShardType? expectedReturn,
        ExpressionTypeAnalyzer expressions,
        ISymbolTable symbols,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        if (value is null)
        {
            ValidateBareReturn(expectedReturn, diagnostics);
            return ShardType.Never;
        }

        if (expectedReturn is ShardType.ErrorUnionType union
            && TryAnalyzeBareVariant(value, union.ErrorTypeName, expressions, symbols, scope, diagnostics, out _))
        {
            return ShardType.Never;
        }

        var expectedForExpr = value is ContextualVariantExpr or CallExpr { Callee: MemberAccessExpr { MemberName: "scope" } }
            ? expectedReturn
            : (expectedReturn is ShardType.ErrorUnionType errUnion
                ? errUnion.ValueType
                : expectedReturn);
        var valueType = expressions.AnalyzeExprWithExpected(value, expectedForExpr, scope, diagnostics);
        if (expectedReturn is not null
            && expectedReturn is not ShardType.VoidType
            && !TypeCompatibility.IsReturnCompatible(valueType, expectedReturn, symbols))
        {
            diagnostics.Error($"Cannot return value of type '{valueType.DisplayName}' from function returning '{expectedReturn.DisplayName}'.");
        }

        return ShardType.Never;
    }

    public static bool TryAnalyzeBareVariant(
        Expr expr,
        string errorTypeName,
        ExpressionTypeAnalyzer expressions,
        ISymbolTable symbols,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        out ShardType.ErrorVariantType? variantType)
    {
        variantType = null;
        if (!symbols.Errors.TryGetValue(errorTypeName, out var errorDecl))
            return false;

        return expr switch
        {
            CallExpr { Callee: IdentifierExpr varId } call
                => TryResolveCalledVariant(call, varId, errorDecl, expressions, symbols, scope, diagnostics, out variantType),
            IdentifierExpr bareId
                => TryResolveZeroFieldVariant(bareId, errorDecl, symbols, scope, diagnostics, out variantType),
            _ => false
        };
    }

    public static void ValidateArguments(
        string targetDisplay,
        IReadOnlyList<Parameter> parameters,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argumentTypes,
        ISymbolTable symbols,
        IDiagnosticSink diagnostics,
        IReadOnlyDictionary<string, ShardType>? typeMap = null)
    {
        if (arguments.Count != parameters.Count)
        {
            diagnostics.Error($"{targetDisplay} expects {parameters.Count} argument(s), got {arguments.Count}.");
            return;
        }

        for (int i = 0; i < parameters.Count; i++)
        {
            var expectedType = ShardType.FromTypeRef(parameters[i].Type, symbols);
            if (typeMap is { Count: > 0 })
                expectedType = GenericTypeSubstitution.Substitute(expectedType, typeMap);
            if (!TypeCompatibility.IsAssignable(argumentTypes[i], expectedType, symbols))
                diagnostics.Error($"Argument {i + 1} of {targetDisplay} expects '{expectedType.DisplayName}', got '{argumentTypes[i].DisplayName}'.");
        }
    }

    private static void ValidateBareReturn(ShardType? expectedReturn, IDiagnosticSink diagnostics)
    {
        if (expectedReturn is null or ShardType.VoidType or ShardType.ErrorUnionType { ValueType: ShardType.VoidType })
            return;

        diagnostics.Error($"Function returning '{expectedReturn.DisplayName}' must return a value.");
    }

    private static bool TryResolveCalledVariant(
        CallExpr call,
        IdentifierExpr varId,
        ErrorDecl errorDecl,
        ExpressionTypeAnalyzer expressions,
        ISymbolTable symbols,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        out ShardType.ErrorVariantType? variantType)
    {
        variantType = null;
        if (scope.LookupLocalShardType(varId.Name) is not null)
            return false;

        var variant = errorDecl.Variants.FirstOrDefault(v => v.Name == varId.Name);
        if (variant is null)
            return false;

        var argTypes = call.Arguments.Select(a => expressions.AnalyzeExpr(a, scope, diagnostics)).ToList();
        if (variant.Fields.Count == 0)
            diagnostics.Error($"Error variant '{errorDecl.Name}.{variant.Name}' takes no fields and cannot be called.");
        else
            ValidateArguments($"error variant '{errorDecl.Name}.{variant.Name}'", variant.Fields, call.Arguments, argTypes, symbols, diagnostics);

        variantType = new ShardType.ErrorVariantType(errorDeclNameOrKey(errorDecl, symbols), variant.Name);
        (symbols as SymbolTable)?.RecordExprType(call, variantType);
        return true;
    }

    private static bool TryResolveZeroFieldVariant(
        IdentifierExpr bareId,
        ErrorDecl errorDecl,
        ISymbolTable symbols,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        out ShardType.ErrorVariantType? variantType)
    {
        variantType = null;
        if (scope.LookupLocalShardType(bareId.Name) is not null)
            return false;

        var variant = errorDecl.Variants.FirstOrDefault(v => v.Name == bareId.Name);
        if (variant is null)
            return false;

        if (variant.Fields.Count > 0)
            diagnostics.Error($"Error variant '{errorDecl.Name}.{variant.Name}' requires {variant.Fields.Count} argument(s).");

        variantType = new ShardType.ErrorVariantType(errorDeclNameOrKey(errorDecl, symbols), variant.Name);
        (symbols as SymbolTable)?.RecordExprType(bareId, variantType);
        return true;
    }

    private static string errorDeclNameOrKey(ErrorDecl errorDecl, ISymbolTable symbols)
    {
        string key = symbols.GetCanonicalKey(errorDecl);
        return string.IsNullOrEmpty(key) ? errorDecl.Name : key;
    }
}
