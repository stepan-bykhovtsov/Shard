using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Statements;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Expressions;

/// <summary>
/// Analyzes interpolated strings, <c>error</c> variables, lambdas, <c>return</c>/<c>if</c>/block expressions,
/// and array literals.
/// </summary>
internal sealed class CollectionAndControlExprAnalyzer(
    ISymbolTable symbols,
    ExpressionTypeAnalyzer expressions)
{
    public ShardType AnalyzeInterpolatedString(InterpolatedStringExpr interp, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        foreach (var part in interp.Parts.OfType<ExprPart>())
        {
            var partType = expressions.AnalyzeExpr(part.Expression, scope, diagnostics);
            if (partType is ShardType.ErrorUnionType)
                diagnostics.Error($"Cannot interpolate error union '{partType.DisplayName}' directly; handle the error with 'or' first.");
        }

        return ShardType.Named("string");
    }

    public ShardType AnalyzeErrorVar(SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (scope.ErrorVarType is { } errorType)
            return errorType;

        diagnostics.Error("Implicit 'error' variable can only be used on the right-hand side of an 'or' expression.");
        return ShardType.Unknown;
    }

    public ShardType AnalyzeLambdaWithExpected(
        LambdaExpr lambda,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        ImmutBoundaryKind boundary = ImmutBoundaryKind.None)
    {
        var expectedFn = expectedType?.AsNonNullable() as ShardType.FunctionType;
        if (expectedFn is not null && lambda.Parameters.Count != expectedFn.ParamTypes.Count)
            diagnostics.Error($"Lambda expects {expectedFn.ParamTypes.Count} parameter(s), got {lambda.Parameters.Count}.");

        var lambdaScope = boundary != ImmutBoundaryKind.None
            ? scope.CreateSpawnBoundaryChild(boundary)
            : scope.CreateChild();
        lambdaScope.IsInsideLoop = false;
        if (boundary == ImmutBoundaryKind.None)
            lambdaScope.IsInsideTest = false;
        else if (boundary == ImmutBoundaryKind.ThreadSpawn)
            lambdaScope.IsInsideTest = false;
        var paramTypes = BindLambdaParameters(lambda, expectedFn, lambdaScope, diagnostics);

        var expectedReturn = expectedFn?.ReturnType;
        if (expectedReturn is ShardType.UnknownType)
            expectedReturn = null;
        lambdaScope.CurrentFunctionReturnType = expectedReturn;
        lambdaScope.ErrorVarType = null;

        ShardType? inferredReturn = AnalyzeLambdaBody(lambda, expectedReturn, lambdaScope, diagnostics);
        var resolvedReturn = expectedReturn ?? inferredReturn ?? InferLambdaReturnFromReturns(lambda.Body) ?? ShardType.Void;
        return new ShardType.FunctionType(paramTypes, resolvedReturn);
    }

    private List<ShardType> BindLambdaParameters(
        LambdaExpr lambda,
        ShardType.FunctionType? expectedFn,
        SemanticScope lambdaScope,
        IDiagnosticSink diagnostics)
    {
        var paramTypes = new List<ShardType>(lambda.Parameters.Count);
        for (int i = 0; i < lambda.Parameters.Count; i++)
        {
            ShardType paramType = ShardType.Unknown;
            var explicitParamRef = lambda.ParameterTypes is not null && i < lambda.ParameterTypes.Count
                ? lambda.ParameterTypes[i]
                : null;
            if (explicitParamRef is not null)
            {
                TypeCompatibility.ValidateTypeRef(explicitParamRef, symbols, diagnostics);
                paramType = ShardType.FromTypeRef(explicitParamRef, symbols);
            }
            else if (expectedFn is not null && i < expectedFn.ParamTypes.Count)
            {
                paramType = expectedFn.ParamTypes[i];
            }
            else
            {
                diagnostics.Error($"Cannot infer type for lambda parameter '{lambda.Parameters[i]}'; specify parameter types or a target function type.");
            }

            paramTypes.Add(paramType);
            lambdaScope.SetLocal(lambda.Parameters[i], paramType);
        }
        return paramTypes;
    }

    private ShardType? AnalyzeLambdaBody(
        LambdaExpr lambda,
        ShardType? expectedReturn,
        SemanticScope lambdaScope,
        IDiagnosticSink diagnostics)
    {
        ShardType? inferredReturn = null;
        for (int i = 0; i < lambda.Body.Count; i++)
        {
            var stmt = lambda.Body[i];
            bool isLast = i == lambda.Body.Count - 1;
            if (isLast && stmt is ExprStmt lastExprStmt && expectedReturn is not ShardType.VoidType)
            {
                inferredReturn = expressions.AnalyzeExprWithExpected(lastExprStmt.Expression, expectedReturn, lambdaScope, diagnostics);
                if (expectedReturn is not null && !TypeCompatibility.IsReturnCompatible(inferredReturn, expectedReturn, symbols))
                    diagnostics.Error($"Cannot return value of type '{inferredReturn.DisplayName}' from lambda returning '{expectedReturn.DisplayName}'.");
            }
            else
            {
                expressions.Statements?.AnalyzeStatement(stmt, lambdaScope, diagnostics);
            }
        }

        if (expectedReturn is not null
            && expectedReturn is not ShardType.VoidType
            && expectedReturn is not ShardType.ErrorUnionType { ValueType: ShardType.VoidType }
            && inferredReturn is null
            && (lambda.Body.Count == 0 || !FlowNarrowing.AlwaysExits(lambda.Body[^1], symbols)))
        {
            diagnostics.Error($"Lambda returning '{expectedReturn.DisplayName}' must return a value.");
        }

        return inferredReturn;
    }

    private ShardType? InferLambdaReturnFromReturns(IReadOnlyList<Stmt> body)
    {
        foreach (var stmt in body)
        {
            if (stmt is ReturnStmt ret)
            {
                if (ret.Value is null) return ShardType.Void;
                if (symbols.GetExprType(ret.Value) is { } retType && retType is not ShardType.UnknownType)
                    return retType;
            }
        }
        return null;
    }

    public ShardType AnalyzeReturnExpr(ReturnExpr retExpr, SemanticScope scope, IDiagnosticSink diagnostics) =>
        ReturnValidator.AnalyzeReturnValue(retExpr.Value, scope.CurrentFunctionReturnType, expressions, symbols, scope, diagnostics);

    public ShardType AnalyzeBlockExpr(
        BlockExpr blockExpr,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var blockScope = scope.CreateChild();
        foreach (var stmt in blockExpr.Statements)
            expressions.Statements?.AnalyzeStatement(stmt, blockScope, diagnostics);

        if (blockExpr.ResultExpr is not null)
            return expressions.AnalyzeExprWithExpected(blockExpr.ResultExpr, expectedType, blockScope, diagnostics);

        if (blockExpr.Statements.Count > 0 && FlowNarrowing.AlwaysExits(blockExpr.Statements[^1], symbols))
            return ShardType.Never;

        return ShardType.Void;
    }

    public ShardType AnalyzeIfExpr(
        IfExpr ifExpr,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var condType = expressions.AnalyzeExpr(ifExpr.Condition, scope, diagnostics);
        if (condType is ShardType.ErrorUnionType)
            diagnostics.Error($"Condition in 'if' cannot be an error union '{condType.DisplayName}'; handle the error with 'or' first.");
        else if (condType.IsNullableType)
            diagnostics.Error($"Condition in 'if' cannot be nullable ('{condType.DisplayName}').");

        var narrowings = FlowNarrowing.Collect(ifExpr.Condition, scope, symbols);
        var thenScope = scope.CreateChild();
        FlowNarrowing.Apply(thenScope, narrowings.WhenTrue);
        var thenType = expressions.AnalyzeExprWithExpected(ifExpr.ThenBranch, expectedType, thenScope, diagnostics);

        var elseScope = scope.CreateChild();
        FlowNarrowing.Apply(elseScope, narrowings.WhenFalse);
        var elseType = expressions.AnalyzeExprWithExpected(ifExpr.ElseBranch, expectedType, elseScope, diagnostics);

        if (TypeCompatibility.TryUnifyTypes(thenType, elseType, symbols, out var unified))
            return unified;

        diagnostics.Error($"Incompatible branch types in 'if' expression: '{thenType.DisplayName}' and '{elseType.DisplayName}'.");
        return thenType;
    }

    public ShardType AnalyzeArrayLiteral(
        ArrayLiteralExpr arr,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        string rawArrayName = symbols.FindBuiltinInterfaceKey("RawArray") ?? "RawArray";
        string? listKey = symbols.FindBuiltinInterfaceKey("List");
        bool isRawArrayTarget = false;
        ShardType? expectedElem = null;

        if (expectedType?.AsNonNullable() is { } nonNullExpected)
        {
            if (nonNullExpected is ShardType.NamedType { Name: var expName, TypeArgs: [var expElemType] }
                && symbols.IsRawArrayName(expName))
            {
                isRawArrayTarget = true;
                expectedElem = expElemType;
            }
            else if (listKey is not null)
            {
                expectedElem = ResolveExpectedCollectionElement(nonNullExpected, listKey);
            }
        }

        string targetName = isRawArrayTarget || listKey is null ? rawArrayName : listKey;
        string targetKind = isRawArrayTarget || listKey is null ? "array" : "list";

        if (arr.Elements.Count == 0)
        {
            if (expectedElem is not null && expectedElem is not ShardType.UnknownType)
                return ShardType.Named(targetName, isMutable: true, typeArgs: [expectedElem]);

            diagnostics.Error($"Cannot infer element type of empty {targetKind} literal '[]'; specify an explicit type.");
            return ShardType.Unknown;
        }

        if (expectedElem is not null && expectedElem is not ShardType.UnknownType)
        {
            foreach (var elem in arr.Elements)
            {
                var elemType = expressions.AnalyzeExprWithExpected(elem, expectedElem, scope, diagnostics);
                if (!TypeCompatibility.IsAssignable(elemType, expectedElem, symbols))
                    diagnostics.Error($"Array element of type '{elemType.DisplayName}' cannot be assigned to '{expectedElem.DisplayName}'.");
            }
            return ShardType.Named(targetName, isMutable: true, typeArgs: [expectedElem]);
        }

        ShardType? inferredElem = null;
        foreach (var elem in arr.Elements)
        {
            var elemType = expressions.AnalyzeExpr(elem, scope, diagnostics);
            if (inferredElem is null)
            {
                inferredElem = elemType;
                continue;
            }

            if (TypeCompatibility.TryUnifyTypes(inferredElem, elemType, symbols, out var unified))
            {
                inferredElem = unified;
            }
            else
            {
                diagnostics.Error($"Incompatible element types in array literal: '{inferredElem.DisplayName}' and '{elemType.DisplayName}'.");
                inferredElem = ShardType.Unknown;
            }
        }

        if (inferredElem is null or ShardType.UnknownType or ShardType.NullType)
        {
            if (inferredElem is ShardType.NullType)
                diagnostics.Error($"Cannot infer element type of {targetKind} literal containing only 'null'; specify an explicit type.");
            return ShardType.Unknown;
        }

        return ShardType.Named(targetName, isMutable: true, typeArgs: [inferredElem]);
    }

    private ShardType? ResolveExpectedCollectionElement(ShardType expectedType, string listKey)
    {
        string? collectionKey = symbols.FindBuiltinInterfaceKey("Collection");
        string? iterableKey = symbols.FindBuiltinInterfaceKey("Iterable");
        if (expectedType is ShardType.NamedType { TypeArgs: [var directElem] } named
            && (named.Name == listKey || named.Name == collectionKey || named.Name == iterableKey))
        {
            return directElem;
        }

        var listMatches = GenericTypeSubstitution.FindInterfaceInstantiations(expectedType, listKey, symbols);
        if (listMatches.Count == 1 && listMatches[0].TypeArgs is [var listElem])
            return listElem;

        if (collectionKey is not null)
        {
            var collMatches = GenericTypeSubstitution.FindInterfaceInstantiations(expectedType, collectionKey, symbols);
            if (collMatches.Count == 1 && collMatches[0].TypeArgs is [var collElem])
                return collElem;
        }

        if (iterableKey is not null)
        {
            var iterMatches = GenericTypeSubstitution.FindInterfaceInstantiations(expectedType, iterableKey, symbols);
            if (iterMatches.Count == 1 && iterMatches[0].TypeArgs is [var iterElem])
                return iterElem;
        }

        return null;
    }
}
