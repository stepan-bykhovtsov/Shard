using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Statements;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Expressions;

/// <summary>
/// Classifies and validates <see cref="OrElseExpr"/> handlers (<c>or error</c>, variant wrap,
/// <c>or return</c>, fallback value/block, <c>or null</c>, and <c>or panic</c>), recording the
/// single-source-of-truth <see cref="OrElseResolution"/> on <see cref="SymbolTable"/>.
/// </summary>
internal sealed class OrElseAnalyzer(ISymbolTable symbols, ExpressionTypeAnalyzer expressions)
{
    public ShardType Analyze(OrElseExpr orElse, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var targetType = expressions.AnalyzeExpr(orElse.Target, scope, diagnostics);
        if (targetType is ShardType.UnknownType)
        {
            expressions.AnalyzeExpr(orElse.Handler, scope.CreateChild(), diagnostics);
            return ShardType.Unknown;
        }

        if (targetType is not ShardType.ErrorUnionType union)
        {
            diagnostics.Error($"Operator 'or' requires an error union ('T or E') on the left side, got '{targetType.DisplayName}'.");
            return targetType;
        }

        var handlerScope = scope.CreateChild();
        handlerScope.ErrorVarType = ShardType.ErrorType(union.ErrorTypeName);

        var (resolution, resultType) = ClassifyHandler(orElse.Handler, union, handlerScope, diagnostics);
        (symbols as SymbolTable)?.RecordOrElseResolution(orElse, resolution);
        return resultType;
    }

    private (OrElseResolution Resolution, ShardType ResultType) ClassifyHandler(
        Expr handler,
        ShardType.ErrorUnionType union,
        SemanticScope handlerScope,
        IDiagnosticSink diagnostics)
    {
        if (handler is NullLiteralExpr nullExpr)
            return HandleToNull(nullExpr, union, diagnostics);

        if (handler is ReturnExpr retExpr)
            return HandleEarlyReturn(retExpr, union, handlerScope, diagnostics);

        if (IsPanicCall(handler))
            return HandlePanic((CallExpr)handler, union, handlerScope, diagnostics);

        if (handler is ErrorVarExpr errVar)
            return HandleDirectPropagate(errVar, union, handlerScope, diagnostics);

        if (TryHandleVariantWrap(handler, union, handlerScope, diagnostics, out var wrapResult))
            return wrapResult;

        return HandleFallback(handler, union, handlerScope, diagnostics);
    }

    private (OrElseResolution, ShardType) HandleToNull(
        NullLiteralExpr nullExpr,
        ShardType.ErrorUnionType union,
        IDiagnosticSink diagnostics)
    {
        (symbols as SymbolTable)?.RecordExprType(nullExpr, ShardType.Null);
        if (union.ValueType is ShardType.VoidType)
            diagnostics.Error("Cannot convert 'void or E' to nullable with 'or null'.");

        var nullableType = union.ValueType.AsNullable();
        return (new OrElseResolution(OrElseResolutionKind.ToNull, nullableType, union.ErrorTypeName), nullableType);
    }

    private (OrElseResolution, ShardType) HandleEarlyReturn(
        ReturnExpr retExpr,
        ShardType.ErrorUnionType union,
        SemanticScope handlerScope,
        IDiagnosticSink diagnostics)
    {
        var retType = ReturnValidator.AnalyzeReturnValue(
            retExpr.Value,
            handlerScope.CurrentFunctionReturnType,
            expressions,
            symbols,
            handlerScope,
            diagnostics);
        (symbols as SymbolTable)?.RecordExprType(retExpr, retType);

        return (new OrElseResolution(OrElseResolutionKind.EarlyReturn, union.ValueType, union.ErrorTypeName), union.ValueType);
    }

    private (OrElseResolution, ShardType) HandlePanic(
        CallExpr panicCall,
        ShardType.ErrorUnionType union,
        SemanticScope handlerScope,
        IDiagnosticSink diagnostics)
    {
        expressions.AnalyzeExpr(panicCall, handlerScope, diagnostics);
        return (new OrElseResolution(OrElseResolutionKind.Panic, union.ValueType, union.ErrorTypeName), union.ValueType);
    }

    private (OrElseResolution, ShardType) HandleDirectPropagate(
        ErrorVarExpr errVar,
        ShardType.ErrorUnionType union,
        SemanticScope handlerScope,
        IDiagnosticSink diagnostics)
    {
        expressions.AnalyzeExpr(errVar, handlerScope, diagnostics);
        string? fnErrName = (handlerScope.CurrentFunctionReturnType as ShardType.ErrorUnionType)?.ErrorTypeName;

        if (fnErrName is null)
            diagnostics.Error($"Cannot propagate error '{union.ErrorTypeName}' with 'or error' because enclosing function does not return an error union.");
        else if (fnErrName != union.ErrorTypeName)
            diagnostics.Error($"Cannot propagate error '{union.ErrorTypeName}' with 'or error'; enclosing function returns error type '{fnErrName}'.");

        return (new OrElseResolution(OrElseResolutionKind.PropagateError, union.ValueType, union.ErrorTypeName, fnErrName), union.ValueType);
    }

    private bool TryHandleVariantWrap(
        Expr handler,
        ShardType.ErrorUnionType union,
        SemanticScope handlerScope,
        IDiagnosticSink diagnostics,
        out (OrElseResolution, ShardType) result)
    {
        string? fnErrName = (handlerScope.CurrentFunctionReturnType as ShardType.ErrorUnionType)?.ErrorTypeName;

        if (fnErrName is not null && ReturnValidator.TryAnalyzeBareVariant(
                handler, fnErrName, expressions, symbols, handlerScope, diagnostics, out var variantType)
            && variantType is not null)
        {
            result = (
                new OrElseResolution(OrElseResolutionKind.WrapVariant, union.ValueType, union.ErrorTypeName, fnErrName, variantType.VariantName),
                union.ValueType);
            return true;
        }

        if (TryHandleNamedErrorAsWrapAttempt(handler, union, fnErrName, handlerScope, diagnostics, out result))
            return true;

        result = default;
        return false;
    }

    private bool TryHandleNamedErrorAsWrapAttempt(
        Expr handler,
        ShardType.ErrorUnionType union,
        string? fnErrName,
        SemanticScope handlerScope,
        IDiagnosticSink diagnostics,
        out (OrElseResolution, ShardType) result)
    {
        if (handler is CallExpr { Callee: IdentifierExpr nameId } call
            && (handlerScope.UnitScope?.ResolveSymbol(null, nameId.Name, SymbolKindFilter.Function) is null && !symbols.Functions.ContainsKey(nameId.Name))
            && !handlerScope.Methods.ContainsKey(nameId.Name))
        {
            string? errKey = handlerScope.UnitScope?.ResolveSymbol(null, nameId.Name, SymbolKindFilter.Error)
                ?? (symbols.Errors.ContainsKey(nameId.Name) ? nameId.Name : null);
            if (errKey is not null && symbols.Errors.ContainsKey(errKey))
            {
                foreach (var arg in call.Arguments)
                    expressions.AnalyzeExpr(arg, handlerScope, diagnostics);

                diagnostics.Error(fnErrName is null
                    ? $"Cannot wrap error variant '{nameId.Name}' because enclosing function does not return an error union."
                    : $"Error type '{fnErrName}' does not contain variant '{nameId.Name}'.");
                result = (new OrElseResolution(OrElseResolutionKind.WrapVariant, union.ValueType, union.ErrorTypeName, fnErrName, nameId.Name), union.ValueType);
                return true;
            }
        }

        result = default;
        return false;
    }

    private (OrElseResolution, ShardType) HandleFallback(
        Expr handler,
        ShardType.ErrorUnionType union,
        SemanticScope handlerScope,
        IDiagnosticSink diagnostics)
    {
        ShardType? expectedFallback = union.ValueType is ShardType.UnknownType or ShardType.VoidType
            ? null
            : union.ValueType;
        var handlerType = expressions.AnalyzeExprWithExpected(handler, expectedFallback, handlerScope, diagnostics);
        string? fnErrName = (handlerScope.CurrentFunctionReturnType as ShardType.ErrorUnionType)?.ErrorTypeName;

        if (handlerType is ShardType.ErrorVariantType ev && !TypeCompatibility.IsAssignable(ev, union.ValueType, symbols))
            return ResolveExplicitErrorValue(ev.ErrorName, ev.VariantName, ev, union, fnErrName, diagnostics);

        if (handlerType is ShardType.ErrorFamilyType ef && !TypeCompatibility.IsAssignable(ef, union.ValueType, symbols))
            return ResolveExplicitErrorValue(ef.Name, null, ef, union, fnErrName, diagnostics);

        if (handlerType is not ShardType.NeverType
            && !TypeCompatibility.IsAssignable(handlerType, union.ValueType, symbols))
        {
            diagnostics.Error($"Fallback type '{handlerType.DisplayName}' in 'or' handler is not compatible with '{union.ValueType.DisplayName}'.");
        }

        return (new OrElseResolution(OrElseResolutionKind.Fallback, union.ValueType, union.ErrorTypeName), union.ValueType);
    }

    private (OrElseResolution, ShardType) ResolveExplicitErrorValue(
        string errName,
        string? variantName,
        ShardType fullType,
        ShardType.ErrorUnionType union,
        string? fnErrName,
        IDiagnosticSink diagnostics)
    {
        if (fnErrName == errName)
        {
            var kind = variantName is not null ? OrElseResolutionKind.WrapVariant : OrElseResolutionKind.PropagateError;
            return (new OrElseResolution(kind, union.ValueType, union.ErrorTypeName, fnErrName, variantName), union.ValueType);
        }

        diagnostics.Error($"Cannot return error '{fullType.DisplayName}' in 'or' handler; enclosing function expects '{fnErrName ?? "<none>"}'.");
        return (new OrElseResolution(OrElseResolutionKind.WrapVariant, union.ValueType, union.ErrorTypeName, fnErrName, variantName), union.ValueType);
    }

    private static bool IsPanicCall(Expr expr) =>
        expr is CallExpr { Callee: IdentifierExpr { Name: "panic" } };
}
