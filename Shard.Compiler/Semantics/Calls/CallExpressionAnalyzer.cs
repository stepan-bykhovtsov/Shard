using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Expressions;
using Shard.Compiler.Semantics.Statements;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Calls;

/// <summary>
/// Resolves function, built-in <c>panic</c>, qualified, generic, implementation constructor,
/// and fallback function-value calls.
/// </summary>
internal sealed class CallExpressionAnalyzer(
    ISymbolTable symbols,
    ExpressionTypeAnalyzer expressions,
    ExpressionAccessAnalyzer access,
    StaticAndObjectInitAnalyzer staticAndObjectInit,
    CapabilityCheckHelper capabilities)
{
    private MemberAndStaticCallAnalyzer? _memberAndStatic;

    internal MemberAndStaticCallAnalyzer MemberAndStatic =>
        _memberAndStatic ??= new MemberAndStaticCallAnalyzer(symbols, expressions, access, staticAndObjectInit, this);

    public ShardType DispatchCall(CallExpr call, List<ShardType> argTypes, SemanticScope scope, IDiagnosticSink diagnostics) =>
        call.Callee switch
        {
            IdentifierExpr { Name: "panic" } fnId when IsBuiltinPanic(fnId.Name, scope) => AnalyzePanicCall(call.Arguments, argTypes, diagnostics),
            IdentifierExpr fnId => AnalyzeIdentifierCall(fnId, call, call.Arguments, argTypes, scope, diagnostics),
            QualifiedRefExpr qr => AnalyzeQualifiedFunctionCall(qr, call, call.Arguments, argTypes, scope, diagnostics),
            GenericRefExpr genRef => AnalyzeGenericFunctionCall(genRef, call, call.Arguments, argTypes, scope, diagnostics),
            MemberAccessExpr ma => MemberAndStatic.AnalyzeMemberCall(call, ma, call.Arguments, argTypes, scope, diagnostics),
            StaticAccessExpr sa => MemberAndStatic.AnalyzeStaticCall(call, sa, call.Arguments, argTypes, scope, diagnostics),
            ImplRefExpr implRef => AnalyzeImplCall(implRef, call.Arguments, argTypes, scope, diagnostics),
            _ => AnalyzeFallbackCall(call.Callee, call.Arguments, argTypes, scope, diagnostics)
        };

    public IReadOnlyList<FunctionDecl> ResolveTopLevelFunctionOverloads(
        string? qualifier,
        string shortName,
        SemanticScope scope,
        IDiagnosticSink? diagnostics,
        out string? resolvedKey)
    {
        if (scope.UnitScope is { } unitScope)
        {
            resolvedKey = unitScope.ResolveSymbol(qualifier, shortName, SymbolKindFilter.Function, diagnostics);
            return resolvedKey is not null ? symbols.GetFunctionOverloads(resolvedKey) : [];
        }

        resolvedKey = qualifier is null ? shortName : ModulePathHelper.CanonicalName(qualifier, shortName);
        return symbols.GetFunctionOverloads(resolvedKey);
    }

    public List<FunctionDecl> CollectUsedLibraryMethodOverloads(string methodName, SemanticScope scope)
    {
        var all = new List<FunctionDecl>();
        if (scope.UnitScope is not { UsedLibraryKeys.Count: > 0 } unitScope)
            return all;

        foreach (var libKey in unitScope.UsedLibraryKeys)
        {
            if (symbols.Libraries.TryGetValue(libKey, out var lib))
                all.AddRange(symbols.GetLibraryMethodOverloads(lib, methodName));
        }
        return all;
    }

    private bool IsBuiltinPanic(string name, SemanticScope scope) =>
        scope.LookupLocalShardType(name) is null
        && scope.LookupLocalFunction(name) is null
        && !scope.Methods.ContainsKey(name)
        && ResolveTopLevelFunctionOverloads(null, name, scope, null, out _).Count == 0;

    private static ShardType AnalyzePanicCall(
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        IDiagnosticSink diagnostics)
    {
        if (arguments.Count != 1)
        {
            diagnostics.Error($"Built-in 'panic' expects 1 argument, got {arguments.Count}.");
            return ShardType.Never;
        }

        if (argTypes[0] is ShardType.VoidType or ShardType.ErrorUnionType)
            diagnostics.Error($"Cannot pass '{argTypes[0].DisplayName}' to 'panic'.");

        return ShardType.Never;
    }

    private ShardType AnalyzeIdentifierCall(
        IdentifierExpr fnId,
        CallExpr call,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        if (TryResolveNamedCall(
                fnId,
                ns: null,
                fnId.Name,
                allowTopLevel: scope.LookupLocalShardType(fnId.Name) is null,
                explicitTypeArgs: null,
                call,
                arguments,
                argTypes,
                scope,
                diagnostics,
                recordTopLevelCanonicalKey: false) is { } resolved)
        {
            return resolved;
        }

        var idType = access.AnalyzeIdentifier(fnId, scope, diagnostics);
        if (idType is ShardType.FunctionType fnType)
        {
            if (fnType.IsNullable)
            {
                diagnostics.Error($"Cannot call nullable function '{fnId.Name}' directly; check for null or unwrap with '?:' first.");
                return ShardType.Unknown;
            }
            ValidateFunctionTypeCall($"function '{fnId.Name}'", fnType, arguments, argTypes, diagnostics);
            return fnType.ReturnType;
        }

        if (idType is not ShardType.UnknownType)
            diagnostics.Error($"Expression '{fnId.Name}' of type '{idType.DisplayName}' is not callable.");

        return ShardType.Unknown;
    }

    private ShardType AnalyzeQualifiedFunctionCall(
        QualifiedRefExpr qr,
        CallExpr call,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var topOverloads = ResolveTopLevelFunctionOverloads(qr.Namespace, qr.Name, scope, diagnostics, out string? fnKey);
        if (topOverloads.Count > 0)
        {
            return SelectAndInvokeOverload(
                topOverloads,
                isMethod: false,
                call,
                explicitTypeArgs: null,
                arguments,
                argTypes,
                scope,
                diagnostics,
                _ =>
                {
                    if (fnKey is not null)
                        (symbols as SymbolTable)?.RecordResolvedExprSymbol(qr, fnKey);
                });
        }

        if (scope.UnitScope is null)
            diagnostics.Error($"Unknown qualified function '{qr.Namespace}#{qr.Name}'.");
        return ShardType.Unknown;
    }

    private ShardType AnalyzeGenericFunctionCall(
        GenericRefExpr genRef,
        CallExpr call,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var resolvedExplicitArgs = TypeArgumentHelper.ResolveTypeArgs(genRef.TypeArgs, symbols, scope, diagnostics);

        if (TryResolveNamedCall(
                genRef,
                genRef.Namespace,
                genRef.Name,
                allowTopLevel: true,
                resolvedExplicitArgs,
                call,
                arguments,
                argTypes,
                scope,
                diagnostics,
                recordTopLevelCanonicalKey: true) is { } resolved)
        {
            return resolved;
        }

        if (genRef.Namespace is null || scope.UnitScope is null)
            diagnostics.Error($"Unknown generic function '{genRef.Name}'.");
        return ShardType.Unknown;
    }

    private ShardType? TryResolveNamedCall(
        Expr calleeExpr,
        string? ns,
        string name,
        bool allowTopLevel,
        IReadOnlyList<ShardType>? explicitTypeArgs,
        CallExpr call,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        bool recordTopLevelCanonicalKey)
    {
        if (ns is null && TryResolveLocalOrMemberCall(calleeExpr, name, explicitTypeArgs, call, arguments, argTypes, scope, diagnostics) is { } localOrMember)
            return localOrMember;

        if (!allowTopLevel)
            return null;

        var topOverloads = ResolveTopLevelFunctionOverloads(ns, name, scope, diagnostics, out string? fnKey);
        if (topOverloads.Count > 0)
        {
            return SelectAndInvokeOverload(
                topOverloads,
                isMethod: false,
                call,
                explicitTypeArgs,
                arguments,
                argTypes,
                scope,
                diagnostics,
                fn => RecordTopLevelSelection(calleeExpr, fn, fnKey, recordTopLevelCanonicalKey, scope));
        }

        if (ns is not null)
            return null;

        var usedOverloads = ResolveUsedLibraryMethodCandidates(name, explicitTypeArgs, arguments.Count, argTypes, scope, diagnostics, out string? usedLibKey);
        if (usedOverloads.Count > 0 && usedLibKey is not null)
        {
            (symbols as SymbolTable)?.RecordResolvedUsedLibraryKey(calleeExpr, usedLibKey);
            return SelectAndInvokeOverload(usedOverloads, isMethod: false, call, explicitTypeArgs, arguments, argTypes, scope, diagnostics);
        }

        return null;
    }

    private ShardType? TryResolveLocalOrMemberCall(
        Expr calleeExpr,
        string name,
        IReadOnlyList<ShardType>? explicitTypeArgs,
        CallExpr call,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        if (scope.LookupLocalFunctions(name) is { Count: > 0 } localFns)
        {
            return SelectAndInvokeOverload(
                localFns.Select(l => l.Decl).ToList(),
                isMethod: false,
                call,
                explicitTypeArgs,
                arguments,
                argTypes,
                scope,
                diagnostics,
                fn =>
                {
                    string csLocal = symbols.GetLocalFunctionCsName(fn)
                        ?? localFns.First(l => ReferenceEquals(l.Decl, fn)).CsName;
                    (symbols as SymbolTable)?.RecordResolvedExprSymbol(calleeExpr, csLocal);
                });
        }

        if (scope.GetMethods(name) is { Count: > 0 } scopeMethods)
            return SelectAndInvokeOverload(scopeMethods, isMethod: true, call, explicitTypeArgs, arguments, argTypes, scope, diagnostics);

        return null;
    }

    private void RecordTopLevelSelection(
        Expr calleeExpr,
        FunctionDecl fn,
        string? fnKey,
        bool recordCanonicalKey,
        SemanticScope scope)
    {
        if (recordCanonicalKey)
        {
            if (scope.UnitScope is not null)
            {
                var resolvedKey = symbols.GetCanonicalKey(fn);
                if (!string.IsNullOrEmpty(resolvedKey))
                    (symbols as SymbolTable)?.RecordResolvedExprSymbol(calleeExpr, resolvedKey);
            }
        }
        else if (fnKey is not null)
        {
            (symbols as SymbolTable)?.RecordResolvedExprSymbol(calleeExpr, fnKey);
        }
    }

    private IReadOnlyList<FunctionDecl> ResolveUsedLibraryMethodCandidates(
        string methodName,
        IReadOnlyList<ShardType>? explicitTypeArgs,
        int argCount,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink? diagnostics,
        out string? libraryKey)
    {
        libraryKey = null;
        if (scope.UnitScope is not { UsedLibraryKeys.Count: > 0 } unitScope)
            return [];

        var libsWithName = new List<(string LibKey, IReadOnlyList<FunctionDecl> Overloads, OverloadMatch? Match)>();
        foreach (var libKey in unitScope.UsedLibraryKeys)
        {
            if (symbols.Libraries.TryGetValue(libKey, out var lib))
            {
                var overloads = symbols.GetLibraryMethodOverloads(lib, methodName);
                if (overloads.Count > 0)
                {
                    var match = OverloadResolver.SelectFirstMatchingOverload(overloads, explicitTypeArgs, argCount, argTypes, scope, symbols);
                    libsWithName.Add((libKey, overloads, match));
                }
            }
        }

        if (libsWithName.Count == 0)
            return [];

        var matchingLibs = libsWithName.Where(l => l.Match is not null).ToList();
        var chosenPool = matchingLibs.Count > 0 ? matchingLibs : libsWithName;
        if (chosenPool.Count > 1)
        {
            string libs = string.Join(", ", chosenPool.Select(m => $"'{m.LibKey}'"));
            diagnostics?.Error($"Ambiguous library function '{methodName}': found in {libs}. Qualify with '<Library>::{methodName}'.");
        }

        libraryKey = chosenPool[0].LibKey;
        return chosenPool[0].Overloads;
    }

    private ShardType SelectAndInvokeOverload(
        IReadOnlyList<FunctionDecl> candidates,
        bool isMethod,
        CallExpr call,
        IReadOnlyList<ShardType>? explicitTypeArgs,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        Action<FunctionDecl>? onSelected = null)
    {
        if (candidates.Count == 1)
        {
            var single = candidates[0];
            onSelected?.Invoke(single);
            (symbols as SymbolTable)?.RecordResolvedCallTarget(call, single);
            return explicitTypeArgs is not null
                ? InvokeGenericResolvedFunction(single, isMethod, call, explicitTypeArgs, arguments, argTypes, scope, diagnostics)
                : InvokeResolvedFunction(single, isMethod, call, arguments, argTypes, scope, diagnostics);
        }

        var match = OverloadResolver.SelectFirstMatchingOverload(candidates, explicitTypeArgs, arguments.Count, argTypes, scope, symbols);
        if (match is null)
        {
            ReportNoMatchingOverload(candidates[0].Name, explicitTypeArgs, argTypes, diagnostics);
            return ShardType.Unknown;
        }

        onSelected?.Invoke(match.Target);
        (symbols as SymbolTable)?.RecordResolvedCallTarget(call, match.Target);
        if (match.InferredTypeArgs is { Count: > 0 } typeArgsList)
            (symbols as SymbolTable)?.RecordCallTypeArgs(call, typeArgsList);

        ValidateScopeMethodMutability(isMethod, match.Target, scope, diagnostics);
        return CompleteInvocation(
            $"Function '{match.Target.Name}'",
            $"function '{match.Target.Name}'",
            match.Target,
            match.TypeMap,
            arguments,
            argTypes,
            scope,
            diagnostics);
    }

    private ShardType InvokeResolvedFunction(
        FunctionDecl fnDecl,
        bool isMethod,
        CallExpr call,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        ValidateScopeMethodMutability(isMethod, fnDecl, scope, diagnostics);
        var typeMap = InferSingleCallableTypeArgs(
            fnDecl,
            argTypes,
            $"function '{fnDecl.Name}'",
            $"Could not infer type arguments for function '{fnDecl.Name}'.",
            scope,
            diagnostics,
            inferred => (symbols as SymbolTable)?.RecordCallTypeArgs(call, inferred));

        return CompleteInvocation(
            $"Function '{fnDecl.Name}'",
            $"function '{fnDecl.Name}'",
            fnDecl,
            typeMap,
            arguments,
            argTypes,
            scope,
            diagnostics);
    }

    private ShardType InvokeGenericResolvedFunction(
        FunctionDecl fnDecl,
        bool isMethod,
        CallExpr call,
        IReadOnlyList<ShardType> resolvedArgs,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        ValidateScopeMethodMutability(isMethod, fnDecl, scope, diagnostics);

        Dictionary<string, ShardType>? typeMap = null;
        if (fnDecl.TypeParams is { Count: > 0 } fnTypeParams)
        {
            typeMap = TypeArgumentHelper.ValidateAndBuildTypeMap(
                fnTypeParams,
                resolvedArgs,
                symbols,
                scope,
                diagnostics,
                $"Function '{fnDecl.Name}'",
                $"function '{fnDecl.Name}'",
                buildMapOnCountMismatch: true);
            if (resolvedArgs.Count == fnTypeParams.Count)
                (symbols as SymbolTable)?.RecordCallTypeArgs(call, resolvedArgs);
        }
        else
        {
            diagnostics.Error($"Function '{fnDecl.Name}' is not generic and cannot accept type arguments.");
        }

        return CompleteInvocation(
            $"Function '{fnDecl.Name}'",
            $"function '{fnDecl.Name}'",
            fnDecl,
            typeMap,
            arguments,
            argTypes,
            scope,
            diagnostics);
    }

    private ShardType AnalyzeImplCall(
        ImplRefExpr implRef,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var implType = access.AnalyzeImplRef(implRef, scope, diagnostics);
        if (access.TryResolveImplementationDecl(implRef, scope, out var implDecl) && implDecl is not null)
        {
            Dictionary<string, ShardType>? typeMap = null;
            if (implDecl.TypeParams is { Count: > 0 } typeParams && implType is ShardType.ImplType { TypeArgs: { Count: > 0 } resolvedArgs })
                typeMap = GenericTypeSubstitution.BuildTypeMap(typeParams, resolvedArgs);

            string key = symbols.GetCanonicalKey(implDecl);
            if (string.IsNullOrEmpty(key))
                key = SymbolTable.ImplKey(implRef.ImplName, symbols.ResolveTypeRefName(implRef.InterfaceType));
            ReturnValidator.ValidateArguments($"implementation '{key}'", implDecl.ConstructorParams, arguments, argTypes, symbols, diagnostics, typeMap);
        }

        return implType;
    }

    private ShardType AnalyzeFallbackCall(
        Expr callee,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var calleeType = expressions.AnalyzeExpr(callee, scope, diagnostics);
        if (calleeType is ShardType.FunctionType fnType)
        {
            if (fnType.IsNullable)
            {
                diagnostics.Error("Cannot call nullable function expression directly.");
                return ShardType.Unknown;
            }
            ValidateFunctionTypeCall("function expression", fnType, arguments, argTypes, diagnostics);
            return fnType.ReturnType;
        }

        if (calleeType is not ShardType.UnknownType)
            diagnostics.Error($"Expression of type '{calleeType.DisplayName}' is not callable.");

        return ShardType.Unknown;
    }

    internal void ValidateFunctionTypeCall(
        string targetDisplay,
        ShardType.FunctionType fnType,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        IDiagnosticSink diagnostics)
    {
        if (arguments.Count != fnType.ParamTypes.Count)
        {
            diagnostics.Error($"{targetDisplay} expects {fnType.ParamTypes.Count} argument(s), got {arguments.Count}.");
            return;
        }

        for (int i = 0; i < fnType.ParamTypes.Count; i++)
        {
            if (!TypeCompatibility.IsAssignable(argTypes[i], fnType.ParamTypes[i], symbols))
                diagnostics.Error($"Argument {i + 1} of {targetDisplay} expects '{fnType.ParamTypes[i].DisplayName}', got '{argTypes[i].DisplayName}'.");
        }
    }

    internal Dictionary<string, ShardType>? InferSingleCallableTypeArgs(
        FunctionDecl callable,
        IReadOnlyList<ShardType> argTypes,
        string constraintOwnerDisplay,
        string missingInferenceMessage,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        Action<IReadOnlyList<ShardType>> recordTypeArgs)
    {
        if (callable.TypeParams is not { Count: > 0 } typeParams)
            return null;

        var typeMap = GenericTypeSubstitution.InferTypeArgs(typeParams, callable.Parameters, argTypes, symbols, scope);
        if (typeMap.Count < typeParams.Count)
        {
            diagnostics.Error(missingInferenceMessage);
            return typeMap;
        }

        var inferredList = typeParams.Select(p => typeMap[p.Name]).ToList();
        GenericTypeSubstitution.ValidateConstraints(typeParams, inferredList, symbols, diagnostics, constraintOwnerDisplay, scope);
        recordTypeArgs(inferredList);
        return typeMap;
    }

    private static void ValidateScopeMethodMutability(
        bool isMethod,
        FunctionDecl target,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        if (isMethod && scope.IsInsideImpl && !scope.IsInsideMutableMethod && target.IsMutable)
        {
            diagnostics.Error(scope.IsInsideTest
                ? $"Cannot call 'mut fun {target.Name}' from 'test' block."
                : scope.IsInsideSpawnBoundary
                    ? $"Cannot call 'mut fun {target.Name}' from 'spawn' block."
                    : $"Cannot call 'mut fun {target.Name}' from non-mut method.");
        }
    }

    internal static void ReportNoMatchingOverload(
        string targetDisplay,
        IReadOnlyList<ShardType>? explicitTypeArgs,
        IReadOnlyList<ShardType> argTypes,
        IDiagnosticSink diagnostics)
    {
        string argsDisplay = string.Join(", ", argTypes.Select(t => t.DisplayName));
        string tpDisplay = explicitTypeArgs is { Count: > 0 }
            ? $"<{string.Join(", ", explicitTypeArgs.Select(t => t.DisplayName))}>"
            : "";
        diagnostics.Error($"No matching overload for '{targetDisplay}{tpDisplay}' with arguments ({argsDisplay}).");
    }

    internal ShardType CompleteInvocation(
        string capOwnerDisplay,
        string argOwnerDisplay,
        FunctionDecl target,
        IReadOnlyDictionary<string, ShardType>? typeMap,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        capabilities.CheckRequiredCapabilities(target.WithCapabilities, scope, capOwnerDisplay, diagnostics, typeMap);
        ReturnValidator.ValidateArguments(argOwnerDisplay, target.Parameters, arguments, argTypes, symbols, diagnostics, typeMap);
        var retType = ShardType.FromTypeRef(target.ReturnType, symbols);
        return typeMap is { Count: > 0 } ? GenericTypeSubstitution.Substitute(retType, typeMap) : retType;
    }
}
