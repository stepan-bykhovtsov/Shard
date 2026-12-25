using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Expressions;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Calls;

/// <summary>
/// Performs bidirectional type inference and deferred argument analysis (lambdas and empty arrays)
/// for function, method, and constructor call expressions.
/// </summary>
internal sealed class CallInferenceAnalyzer(
    ISymbolTable symbols,
    ExpressionTypeAnalyzer expressions,
    ExpressionAccessAnalyzer access,
    StaticAndObjectInitAnalyzer staticAndObjectInit,
    CallExpressionAnalyzer calls)
{
    public ShardType AnalyzeCallWithExpected(
        CallExpr call,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        if (expectedType is null && !call.Arguments.Any(a => a is LambdaExpr or ArrayLiteralExpr or CallExpr or IfExpr or BlockExpr or MatchExpr or SelectExpr or ContextualVariantExpr or IntLiteralExpr or UnaryExpr { Operator: "-", Operand: IntLiteralExpr }))
        {
            var eagerArgTypes = call.Arguments.Select(a => expressions.AnalyzeExpr(a, scope, diagnostics)).ToList();
            return calls.DispatchCall(call, eagerArgTypes, scope, diagnostics);
        }

        return AnalyzeCallWithInference(call, expectedType, scope, diagnostics);
    }

    private ShardType AnalyzeCallWithInference(
        CallExpr call,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        if (expectedType is not null && call.Callee is StaticAccessExpr staticCallee
            && MatchAndPatternAnalyzer.LooksLikeEnumOrUnionStaticTarget(staticCallee.Target, scope, symbols))
        {
            var argTypesArr = call.Arguments.Select(a => expressions.AnalyzeExpr(a, scope, diagnostics)).ToList();
            if (expressions.MatchAndPatterns.TryAnalyzeEnumOrUnionStaticCall(call, staticCallee, call.Arguments, argTypesArr, expectedType, scope, diagnostics, out var adtRes))
                return adtRes;
            return calls.DispatchCall(call, argTypesArr, scope, diagnostics);
        }

        if (call.Callee is MemberAccessExpr memberCallee
            && scope.LookupLocalShardType((memberCallee.Target as IdentifierExpr)?.Name ?? "") is null
            && MatchAndPatternAnalyzer.LooksLikeEnumOrUnionStaticTarget(memberCallee.Target, scope, symbols))
        {
            var argTypesArr = call.Arguments.Select(a => expressions.AnalyzeExpr(a, scope, diagnostics)).ToList();
            if (expressions.MatchAndPatterns.TryAnalyzeUnionVariantCall(call, memberCallee, call.Arguments, argTypesArr, expectedType, scope, diagnostics, out var uvRes))
                return uvRes;
            return calls.DispatchCall(call, argTypesArr, scope, diagnostics);
        }

        var info = ResolveCallCandidates(call, scope, diagnostics);
        if (info.Candidates.Count == 0 && info.FallbackFnParams is null)
        {
            var eagerFallback = call.Arguments.Select(a => expressions.AnalyzeExpr(a, scope, diagnostics)).ToList();
            return calls.DispatchCall(call, eagerFallback, scope, diagnostics);
        }

        return info.Candidates.Count <= 1
            ? AnalyzeSingleCandidateCall(call, expectedType, info, scope, diagnostics)
            : AnalyzeMultiCandidateCall(call, info, scope, diagnostics);
    }

    private ShardType AnalyzeSingleCandidateCall(
        CallExpr call,
        ShardType? expectedType,
        CallCandidateInfo info,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var single = info.Candidates.Count == 1 ? info.Candidates[0] : null;
        var parameters = single?.Parameters ?? info.FallbackFnParams;
        var typeParams = single?.TypeParams;
        var returnType = single?.ReturnType;
        var baseMap = info.IsMemberCall && single is not null
            ? GenericTypeSubstitution.BuildMemberTypeMap(info.MemberTargetType, symbols, single.Name, single)
            : info.PreTypeMap;

        Dictionary<string, ShardType>? inferredMap = baseMap is not null ? new(baseMap) : null;
        if (info.IsMemberCall && info.PreTypeMap is { Count: > 0 })
        {
            inferredMap ??= new Dictionary<string, ShardType>();
            foreach (var (k, v) in info.PreTypeMap)
                inferredMap[k] = v;
        }
        if (typeParams is { Count: > 0 } && expectedType is not null && returnType is not null)
        {
            inferredMap ??= new Dictionary<string, ShardType>();
            var tpSet = typeParams.Select(t => t.Name).ToHashSet();
            GenericTypeSubstitution.MatchTypeRef(returnType, expectedType, tpSet, inferredMap);
        }

        var argTypes = new ShardType[call.Arguments.Count];
        var unresolvedBeforePass1 = UnresolvedTypeParams(typeParams, inferredMap);
        for (int i = 0; i < call.Arguments.Count; i++)
        {
            if (IsDeferredArg(call.Arguments[i]))
                continue;

            var expectedParam = ResolveExpectedArgType(parameters, i, inferredMap, unresolvedBeforePass1);
            argTypes[i] = expressions.AnalyzeExprWithExpected(call.Arguments[i], expectedParam, scope, diagnostics);
        }

        if (typeParams is { Count: > 0 } && parameters is not null)
            InferRemainingTypeParamsFromPass1(call, typeParams, parameters, argTypes, ref inferredMap, scope);

        var spawnBoundary = ConcurrencyValidator.DetectSpawnBoundary(call, info.MemberTargetType);
        var unresolvedSet = UnresolvedTypeParams(typeParams, inferredMap);
        for (int i = 0; i < call.Arguments.Count; i++)
        {
            if (!IsDeferredArg(call.Arguments[i]))
                continue;

            var expectedParam = ResolveExpectedArgType(parameters, i, inferredMap, unresolvedSet);
            if (call.Arguments[i] is LambdaExpr spawnLambda && spawnBoundary != ImmutBoundaryKind.None)
            {
                argTypes[i] = expressions.AnalyzeLambdaWithBoundary(spawnLambda, expectedParam, scope, diagnostics, spawnBoundary);
                if (spawnBoundary == ImmutBoundaryKind.ThreadSpawn)
                    ConcurrencyValidator.ValidateThreadSpawnLambda(spawnLambda, scope, symbols, diagnostics);
            }
            else
            {
                argTypes[i] = expressions.AnalyzeExprWithExpected(call.Arguments[i], expectedParam, scope, diagnostics);
            }
        }

        return calls.DispatchCall(call, [.. argTypes], scope, diagnostics);
    }

    private void InferRemainingTypeParamsFromPass1(
        CallExpr call,
        IReadOnlyList<TypeParameter> typeParams,
        IReadOnlyList<Parameter> parameters,
        ShardType[] argTypes,
        ref Dictionary<string, ShardType>? inferredMap,
        SemanticScope scope)
    {
        var pass1Params = new List<Parameter>();
        var pass1Args = new List<ShardType>();
        for (int i = 0; i < Math.Min(parameters.Count, call.Arguments.Count); i++)
        {
            if (!IsDeferredArg(call.Arguments[i]))
            {
                pass1Params.Add(parameters[i]);
                pass1Args.Add(argTypes[i]);
            }
        }

        var partial = GenericTypeSubstitution.InferTypeArgs(typeParams, pass1Params, pass1Args, symbols, scope);
        inferredMap ??= new Dictionary<string, ShardType>();
        foreach (var (k, v) in partial)
            inferredMap.TryAdd(k, v);
        GenericTypeSubstitution.InferTypeArgsFromConstraints(typeParams, typeParams.Select(t => t.Name).ToHashSet(), inferredMap, symbols, scope);
    }

    private ShardType AnalyzeMultiCandidateCall(
        CallExpr call,
        CallCandidateInfo info,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var viable = info.Candidates
            .Where(c => c.Parameters.Count == call.Arguments.Count
                && (info.ExplicitTypeArgs is null || (c.TypeParams?.Count ?? 0) == info.ExplicitTypeArgs.Count))
            .ToList();
        if (viable.Count == 0)
            viable = [.. info.Candidates];

        var argTypesArr = new ShardType?[call.Arguments.Count];
        bool hasDeferred = call.Arguments.Any(IsDeferredArg);

        for (int i = 0; i < call.Arguments.Count; i++)
        {
            if (IsDeferredArg(call.Arguments[i]))
                continue;

            var expectedParam = ResolveCommonExpectedArgType(viable, i, info.ExplicitTypeArgs, info.MemberTargetType, info.IsMemberCall);
            argTypesArr[i] = expressions.AnalyzeExprWithExpected(call.Arguments[i], expectedParam, scope, diagnostics);
        }

        if (hasDeferred)
            AnalyzeDeferredOverloadArgs(call, viable, info, argTypesArr, scope, diagnostics);

        return calls.DispatchCall(call, [.. argTypesArr.Select(t => t ?? ShardType.Unknown)], scope, diagnostics);
    }

    private void AnalyzeDeferredOverloadArgs(
        CallExpr call,
        List<FunctionDecl> viable,
        CallCandidateInfo info,
        ShardType?[] argTypesArr,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var chosen = viable.FirstOrDefault(c =>
        {
            var baseMap = info.IsMemberCall
                ? GenericTypeSubstitution.BuildMemberTypeMap(info.MemberTargetType, symbols, c.Name, c)
                : info.PreTypeMap;
            return OverloadResolver.CanAcceptDeferredArgs(c, info.ExplicitTypeArgs, call.Arguments, argTypesArr, scope, symbols, baseMap);
        }) ?? viable[0];

        var chosenBaseMap = info.IsMemberCall
            ? GenericTypeSubstitution.BuildMemberTypeMap(info.MemberTargetType, symbols, chosen.Name, chosen)
            : info.PreTypeMap;
        var inferredMap = chosenBaseMap is not null
            ? new Dictionary<string, ShardType>(chosenBaseMap)
            : new Dictionary<string, ShardType>();

        if (chosen.TypeParams is { Count: > 0 } tp)
        {
            if (info.ExplicitTypeArgs is not null)
            {
                for (int k = 0; k < Math.Min(tp.Count, info.ExplicitTypeArgs.Count); k++)
                    inferredMap[tp[k].Name] = info.ExplicitTypeArgs[k];
            }
            else
            {
                var tpSet = tp.Select(t => t.Name).ToHashSet();
                for (int i = 0; i < call.Arguments.Count; i++)
                {
                    if (argTypesArr[i] is { } at)
                        GenericTypeSubstitution.MatchTypeRef(chosen.Parameters[i].Type, at, tpSet, inferredMap);
                }
                GenericTypeSubstitution.InferTypeArgsFromConstraints(tp, tpSet, inferredMap, symbols, scope);
            }
        }

        var unresolved = UnresolvedTypeParams(chosen.TypeParams, inferredMap);
        for (int i = 0; i < call.Arguments.Count; i++)
        {
            if (!IsDeferredArg(call.Arguments[i]))
                continue;
            var expectedParam = ResolveExpectedArgType(chosen.Parameters, i, inferredMap, unresolved);
            argTypesArr[i] = expressions.AnalyzeExprWithExpected(call.Arguments[i], expectedParam, scope, diagnostics);
        }
    }

    private ShardType? ResolveCommonExpectedArgType(
        IReadOnlyList<FunctionDecl> candidates,
        int argIndex,
        IReadOnlyList<ShardType>? explicitTypeArgs,
        ShardType? memberTargetType,
        bool isMemberCall)
    {
        if (candidates.Count == 0)
            return null;

        if (candidates.Count == 1)
            return ResolveCandidateExpectedArgType(candidates[0], argIndex, explicitTypeArgs, memberTargetType, isMemberCall);

        ShardType? common = null;
        foreach (var candidate in candidates)
        {
            var resolved = ResolveCandidateExpectedArgType(candidate, argIndex, explicitTypeArgs, memberTargetType, isMemberCall);
            if (resolved is null or ShardType.UnknownType)
                return null;
            if (common is null)
                common = resolved;
            else if (!common.Equals(resolved))
                return null;
        }
        return common;
    }

    private ShardType? ResolveCandidateExpectedArgType(
        FunctionDecl candidate,
        int argIndex,
        IReadOnlyList<ShardType>? explicitTypeArgs,
        ShardType? memberTargetType,
        bool isMemberCall)
    {
        if (argIndex >= candidate.Parameters.Count)
            return null;

        var baseMap = isMemberCall
            ? GenericTypeSubstitution.BuildMemberTypeMap(memberTargetType, symbols, candidate.Name, candidate)
            : null;
        var map = baseMap is not null ? new Dictionary<string, ShardType>(baseMap) : new Dictionary<string, ShardType>();
        if (candidate.TypeParams is { Count: > 0 } tp && explicitTypeArgs is not null)
        {
            for (int k = 0; k < Math.Min(tp.Count, explicitTypeArgs.Count); k++)
                map[tp[k].Name] = explicitTypeArgs[k];
        }
        var unresolved = UnresolvedTypeParams(candidate.TypeParams, map);
        return ResolveExpectedArgType(candidate.Parameters, argIndex, map, unresolved);
    }

    private CallCandidateInfo ResolveCallCandidates(CallExpr call, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var candidates = new List<FunctionDecl>();
        Dictionary<string, ShardType>? preTypeMap = null;
        IReadOnlyList<ShardType>? explicitTypeArgs = null;
        IReadOnlyList<Parameter>? fallbackFnParams = null;
        ShardType? memberTargetType = null;
        bool isMemberCall = false;

        switch (call.Callee)
        {
            case IdentifierExpr fnId:
                ResolveIdentifierCallCandidates(fnId, scope, candidates, ref fallbackFnParams);
                break;

            case QualifiedRefExpr qr:
                candidates.AddRange(calls.ResolveTopLevelFunctionOverloads(qr.Namespace, qr.Name, scope, null, out _));
                break;

            case GenericRefExpr genRef:
                ResolveGenericCallCandidates(genRef, scope, candidates, ref explicitTypeArgs, ref preTypeMap);
                break;

            case MemberAccessExpr ma when !access.TryResolveErrorQualifier(ma.Target, scope, out _, out _, out _):
                ResolveMemberCallCandidates(ma, scope, diagnostics, candidates, ref memberTargetType, ref isMemberCall, ref explicitTypeArgs, ref preTypeMap, ref fallbackFnParams);
                break;

            case StaticAccessExpr sa:
                ResolveStaticCallCandidates(sa, scope, diagnostics, candidates, ref explicitTypeArgs, ref preTypeMap);
                break;

            case ImplRefExpr implRef when access.TryResolveImplementationDecl(implRef, scope, out var implDecl) && implDecl is not null:
                fallbackFnParams = implDecl.ConstructorParams;
                break;
        }

        return new CallCandidateInfo(candidates, preTypeMap, explicitTypeArgs, fallbackFnParams, memberTargetType, isMemberCall);
    }

    private void ResolveIdentifierCallCandidates(
        IdentifierExpr fnId,
        SemanticScope scope,
        List<FunctionDecl> candidates,
        ref IReadOnlyList<Parameter>? fallbackFnParams)
    {
        if (scope.LookupLocalFunctions(fnId.Name) is { Count: > 0 } localFns)
        {
            candidates.AddRange(localFns.Select(l => l.Decl));
            return;
        }

        if (scope.GetMethods(fnId.Name) is { Count: > 0 } scopeMethods)
        {
            candidates.AddRange(scopeMethods);
            return;
        }

        var topOverloads = calls.ResolveTopLevelFunctionOverloads(null, fnId.Name, scope, null, out _);
        if (topOverloads.Count > 0)
            candidates.AddRange(topOverloads);
        else if (calls.CollectUsedLibraryMethodOverloads(fnId.Name, scope) is { Count: > 0 } usedOverloads)
            candidates.AddRange(usedOverloads);
        else if (scope.LookupLocalShardType(fnId.Name) is ShardType.FunctionType fnType)
            fallbackFnParams = fnType.ParamTypes.Select((t, idx) => new Parameter(ExpressionTypeAnalyzer.TypeRefFromShardType(t), $"p{idx}")).ToList();
    }

    private void ResolveGenericCallCandidates(
        GenericRefExpr genRef,
        SemanticScope scope,
        List<FunctionDecl> candidates,
        ref IReadOnlyList<ShardType>? explicitTypeArgs,
        ref Dictionary<string, ShardType>? preTypeMap)
    {
        explicitTypeArgs = TypeArgumentHelper.ResolveTypeArgs(genRef.TypeArgs, symbols);
        if (genRef.Namespace is null && scope.LookupLocalFunctions(genRef.Name) is { Count: > 0 } localFns)
            candidates.AddRange(localFns.Select(l => l.Decl));
        else if (genRef.Namespace is null && scope.GetMethods(genRef.Name) is { Count: > 0 } scopeMethods)
            candidates.AddRange(scopeMethods);
        else
        {
            var topOverloads = calls.ResolveTopLevelFunctionOverloads(genRef.Namespace, genRef.Name, scope, null, out _);
            if (topOverloads.Count > 0)
                candidates.AddRange(topOverloads);
            else if (genRef.Namespace is null)
                candidates.AddRange(calls.CollectUsedLibraryMethodOverloads(genRef.Name, scope));
        }

        if (candidates.Count == 1 && candidates[0].TypeParams is { Count: > 0 } tp)
            preTypeMap = GenericTypeSubstitution.BuildTypeMap(tp, explicitTypeArgs);
    }

    private void ResolveMemberCallCandidates(
        MemberAccessExpr ma,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        List<FunctionDecl> candidates,
        ref ShardType? memberTargetType,
        ref bool isMemberCall,
        ref IReadOnlyList<ShardType>? explicitTypeArgs,
        ref Dictionary<string, ShardType>? preTypeMap,
        ref IReadOnlyList<Parameter>? fallbackFnParams)
    {
        if (ma.TypeArgs is { Count: > 0 })
            explicitTypeArgs = TypeArgumentHelper.ResolveTypeArgs(ma.TypeArgs, symbols);

        var targetType = expressions.AnalyzeExpr(ma.Target, scope, diagnostics);
        if (targetType.ToSymbolName() is not string rawTypeName)
            return;

        var (typeName, effectiveTarget) = ExpressionTypeAnalyzer.ResolveEffectiveTarget(targetType, rawTypeName, scope, symbols);
        memberTargetType = effectiveTarget;
        var methodOverloads = symbols.GetMethodOverloads(typeName, ma.MemberName);
        if (methodOverloads.Count > 0)
        {
            isMemberCall = true;
            candidates.AddRange(methodOverloads);
            if (candidates.Count == 1 && candidates[0].TypeParams is { Count: > 0 } tp && explicitTypeArgs is not null)
                preTypeMap = GenericTypeSubstitution.BuildTypeMap(tp, explicitTypeArgs);
            return;
        }

        if (symbols.FindField(typeName, ma.MemberName) is { } field)
        {
            var fType = ShardType.FromTypeRef(field.Type, symbols);
            var memberMap = GenericTypeSubstitution.BuildMemberTypeMap(effectiveTarget, symbols);
            if (memberMap is not null)
                fType = GenericTypeSubstitution.Substitute(fType, memberMap);
            if (fType is ShardType.FunctionType fnFieldType)
                fallbackFnParams = fnFieldType.ParamTypes.Select((t, idx) => new Parameter(ExpressionTypeAnalyzer.TypeRefFromShardType(t), $"p{idx}")).ToList();
        }
    }

    private void ResolveStaticCallCandidates(
        StaticAccessExpr sa,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        List<FunctionDecl> candidates,
        ref IReadOnlyList<ShardType>? explicitTypeArgs,
        ref Dictionary<string, ShardType>? preTypeMap)
    {
        if (sa.TypeArgs is { Count: > 0 })
            explicitTypeArgs = TypeArgumentHelper.ResolveTypeArgs(sa.TypeArgs, symbols);

        if (staticAndObjectInit.TryResolveStaticLibraryTarget(sa.Target, scope, diagnostics, out var lib, out var libIface, out _))
        {
            if (lib is not null)
                candidates.AddRange(symbols.GetLibraryMethodOverloads(lib, sa.MemberName));
            else if (libIface is not null)
                candidates.AddRange(symbols.GetMethodOverloads(symbols.GetCanonicalKey(libIface), sa.MemberName));
        }

        if (candidates.Count == 1 && candidates[0].TypeParams is { Count: > 0 } tp && explicitTypeArgs is not null)
            preTypeMap = GenericTypeSubstitution.BuildTypeMap(tp, explicitTypeArgs);
    }

    private ShardType? ResolveExpectedArgType(
        IReadOnlyList<Parameter>? parameters,
        int index,
        IReadOnlyDictionary<string, ShardType>? inferredMap,
        HashSet<string>? unresolvedSet)
    {
        if (parameters is null || index >= parameters.Count)
            return null;

        var expectedParam = ShardType.FromTypeRef(parameters[index].Type, symbols);
        if (inferredMap is { Count: > 0 })
            expectedParam = GenericTypeSubstitution.Substitute(expectedParam, inferredMap);
        if (unresolvedSet is { Count: > 0 })
            expectedParam = ReplaceUnresolvedWithUnknown(expectedParam, unresolvedSet);
        return expectedParam;
    }

    private static HashSet<string>? UnresolvedTypeParams(
        IReadOnlyList<TypeParameter>? typeParams,
        IReadOnlyDictionary<string, ShardType>? map) =>
        typeParams?.Select(t => t.Name).Where(n => map is null || !map.ContainsKey(n)).ToHashSet();

    private static bool IsDeferredArg(Expr expr) => expr is LambdaExpr or ArrayLiteralExpr { Elements.Count: 0 } or ContextualVariantExpr;

    private static ShardType ReplaceUnresolvedWithUnknown(ShardType type, HashSet<string> unresolvedNames) => type switch
    {
        ShardType.NamedType n when unresolvedNames.Contains(n.Name) => ShardType.Unknown,
        ShardType.NamedType { TypeArgs: { Count: > 0 } args } n
            => n with { TypeArgs = args.Select(a => ReplaceUnresolvedWithUnknown(a, unresolvedNames)).ToList() },
        ShardType.FunctionType f
            => f with
            {
                ParamTypes = f.ParamTypes.Select(p => ReplaceUnresolvedWithUnknown(p, unresolvedNames)).ToList(),
                ReturnType = ReplaceUnresolvedWithUnknown(f.ReturnType, unresolvedNames)
            },
        ShardType.ErrorUnionType u
            => u with { ValueType = ReplaceUnresolvedWithUnknown(u.ValueType, unresolvedNames) },
        _ => type
    };

    private sealed record CallCandidateInfo(
        List<FunctionDecl> Candidates,
        Dictionary<string, ShardType>? PreTypeMap,
        IReadOnlyList<ShardType>? ExplicitTypeArgs,
        IReadOnlyList<Parameter>? FallbackFnParams,
        ShardType? MemberTargetType,
        bool IsMemberCall);
}
