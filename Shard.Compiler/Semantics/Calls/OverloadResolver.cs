using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Calls;

internal sealed record OverloadMatch(
    FunctionDecl Target,
    IReadOnlyDictionary<string, ShardType> TypeMap,
    IReadOnlyList<ShardType>? InferredTypeArgs);

internal static class OverloadResolver
{
    public static string BuildSignatureKey(
        FunctionDecl fn,
        ISymbolTable symbols,
        IReadOnlyDictionary<string, ShardType>? extraTypeMap = null)
    {
        var posMap = BuildPositionalTypeParamMap(fn.TypeParams);
        string tpPart = "";
        if (fn.TypeParams is { Count: > 0 } tps)
        {
            var constraints = tps.Select(tp => tp.Constraint is null
                ? "_"
                : FormatCanonicalTypeRef(tp.Constraint, symbols, posMap, extraTypeMap));
            tpPart = $"<{string.Join(",", constraints)}>";
        }

        var paramParts = fn.Parameters.Select(p => FormatCanonicalTypeRef(p.Type, symbols, posMap, extraTypeMap));
        return $"{fn.Name}{tpPart}({string.Join(",", paramParts)})";
    }

    public static bool MatchesInterfaceContractForTarget(
        FunctionDecl implMethod,
        FunctionDecl ifaceMethod,
        ShardType ifaceTarget,
        ISymbolTable symbols)
    {
        if (implMethod.Name != ifaceMethod.Name || implMethod.Parameters.Count != ifaceMethod.Parameters.Count)
            return false;

        var ifaceMap = GenericTypeSubstitution.BuildMemberTypeMap(ifaceTarget, symbols, ifaceMethod.Name, ifaceMethod);
        return MatchesInterfaceContract(implMethod, ifaceMethod, ifaceMap, symbols);
    }

    public static bool MatchesInterfaceContractForOptionalTarget(
        FunctionDecl implMethod,
        FunctionDecl ifaceMethod,
        ShardType? ifaceTarget,
        ISymbolTable symbols) =>
        ifaceTarget is not null
            ? MatchesInterfaceContractForTarget(implMethod, ifaceMethod, ifaceTarget, symbols)
            : MatchesInterfaceContract(implMethod, ifaceMethod, null, symbols);

    public static bool MatchesInterfaceContract(
        FunctionDecl implMethod,
        FunctionDecl ifaceMethod,
        IReadOnlyDictionary<string, ShardType>? ifaceMap,
        ISymbolTable symbols)
    {
        if (implMethod.Name != ifaceMethod.Name || implMethod.Parameters.Count != ifaceMethod.Parameters.Count)
            return false;

        int implTpCount = implMethod.TypeParams?.Count ?? 0;
        int ifaceTpCount = ifaceMethod.TypeParams?.Count ?? 0;
        if (implTpCount != ifaceTpCount)
            return false;

        var implPos = BuildPositionalTypeParamMap(implMethod.TypeParams);
        var ifacePos = BuildPositionalTypeParamMap(ifaceMethod.TypeParams);

        for (int i = 0; i < implTpCount; i++)
        {
            var implC = implMethod.TypeParams![i].Constraint;
            var ifaceC = ifaceMethod.TypeParams![i].Constraint;
            if ((implC is null) != (ifaceC is null))
                return false;
            if (implC is not null && ifaceC is not null
                && FormatCanonicalTypeRef(implC, symbols, implPos, null)
                   != FormatCanonicalTypeRef(ifaceC, symbols, ifacePos, ifaceMap))
            {
                return false;
            }
        }

        for (int i = 0; i < implMethod.Parameters.Count; i++)
        {
            var implParam = implMethod.Parameters[i].Type;
            var ifaceParam = ifaceMethod.Parameters[i].Type;

            string implSig = FormatCanonicalTypeRef(implParam, symbols, implPos, null);
            string ifaceSig = FormatCanonicalTypeRef(ifaceParam, symbols, ifacePos, ifaceMap);
            if (implSig == ifaceSig)
                continue;

            // Allow interface parameter `T?` (generic nullable -> ShardOption<T>) to match substituted non-nullable `T`
            if (ifaceParam.IsNullable
                && ifaceParam.TypeArgs.Count == 0
                && !symbols.IsKnownType(symbols.ResolveTypeRefName(ifaceParam))
                && ifaceMap is not null)
            {
                string nonNullIfaceSig = FormatCanonicalTypeRef(ifaceParam with { IsNullable = false }, symbols, ifacePos, ifaceMap);
                if (implSig == nonNullIfaceSig)
                    continue;
            }

            return false;
        }

        return true;
    }

    public static OverloadMatch? TryMatchCandidate(
        FunctionDecl candidate,
        IReadOnlyList<ShardType>? explicitTypeArgs,
        int argumentCount,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        ISymbolTable symbols,
        IReadOnlyDictionary<string, ShardType>? baseTypeMap = null)
    {
        if (argumentCount != candidate.Parameters.Count)
            return null;

        if (!TryBuildCandidateTypeMap(
                candidate.TypeParams,
                explicitTypeArgs,
                candidate.Parameters,
                argTypes,
                baseTypeMap,
                allowPartialDeferred: false,
                scope,
                symbols,
                out var typeMap,
                out var recordedTypeArgs))
        {
            return null;
        }

        for (int i = 0; i < candidate.Parameters.Count; i++)
        {
            var expectedType = SubstituteParameterType(candidate.Parameters[i].Type, typeMap, symbols);
            if (!TypeCompatibility.IsAssignable(argTypes[i], expectedType, symbols))
                return null;
        }

        return new OverloadMatch(candidate, typeMap, recordedTypeArgs);
    }

    public static OverloadMatch? SelectFirstMatchingOverload(
        IReadOnlyList<FunctionDecl> candidates,
        IReadOnlyList<ShardType>? explicitTypeArgs,
        int argumentCount,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        ISymbolTable symbols,
        IReadOnlyDictionary<string, ShardType>? baseTypeMap = null)
    {
        OverloadMatch? bestMatch = null;
        int bestPenalty = int.MaxValue;
        foreach (var candidate in candidates)
        {
            if (TryMatchCandidate(candidate, explicitTypeArgs, argumentCount, argTypes, scope, symbols, baseTypeMap) is not { } match)
                continue;

            int penalty = CountNullabilityMismatches(candidate, argTypes);
            if (penalty == 0)
                return match;

            if (penalty < bestPenalty)
            {
                bestMatch = match;
                bestPenalty = penalty;
            }
        }
        return bestMatch;
    }

    private static int CountNullabilityMismatches(FunctionDecl candidate, IReadOnlyList<ShardType> argTypes)
    {
        if (candidate.TypeParams is not { Count: > 0 } tps)
            return 0;

        var tpNames = tps.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        int mismatches = 0;
        int count = Math.Min(candidate.Parameters.Count, argTypes.Count);
        for (int i = 0; i < count; i++)
        {
            var paramRef = candidate.Parameters[i].Type;
            if (paramRef.Namespace is not null || !tpNames.Contains(paramRef.Name))
                continue;

            bool argIsNullable = argTypes[i] is ShardType.NullType || argTypes[i].IsNullableType;
            if (paramRef.IsNullable != argIsNullable)
                mismatches++;
        }
        return mismatches;
    }

    public static bool CanAcceptDeferredArgs(
        FunctionDecl candidate,
        IReadOnlyList<ShardType>? explicitTypeArgs,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType?> eagerArgTypes,
        SemanticScope scope,
        ISymbolTable symbols,
        IReadOnlyDictionary<string, ShardType>? baseTypeMap = null)
    {
        if (arguments.Count != candidate.Parameters.Count)
            return false;

        if (!TryBuildCandidateTypeMap(
                candidate.TypeParams,
                explicitTypeArgs,
                candidate.Parameters,
                eagerArgTypes,
                baseTypeMap,
                allowPartialDeferred: true,
                scope,
                symbols,
                out var typeMap,
                out _))
        {
            return false;
        }

        for (int i = 0; i < arguments.Count; i++)
        {
            var expectedType = SubstituteParameterType(candidate.Parameters[i].Type, typeMap, symbols);
            if (eagerArgTypes[i] is { } argType)
            {
                if (!TypeCompatibility.IsAssignable(argType, expectedType, symbols))
                    return false;
                continue;
            }

            if (!IsDeferredArgCompatible(arguments[i], expectedType, symbols))
                return false;
        }

        return true;
    }

    private static bool TryBuildCandidateTypeMap(
        IReadOnlyList<TypeParameter>? typeParams,
        IReadOnlyList<ShardType>? explicitTypeArgs,
        IReadOnlyList<Parameter> parameters,
        IReadOnlyList<ShardType?> argTypes,
        IReadOnlyDictionary<string, ShardType>? baseTypeMap,
        bool allowPartialDeferred,
        SemanticScope scope,
        ISymbolTable symbols,
        out Dictionary<string, ShardType> typeMap,
        out List<ShardType>? recordedTypeArgs)
    {
        var map = baseTypeMap is not null ? new Dictionary<string, ShardType>(baseTypeMap) : new Dictionary<string, ShardType>();
        typeMap = map;
        recordedTypeArgs = null;

        if (typeParams is not { Count: > 0 } tp)
            return explicitTypeArgs is not { Count: > 0 };

        if (explicitTypeArgs is not null)
        {
            if (explicitTypeArgs.Count != tp.Count)
                return false;

            for (int i = 0; i < tp.Count; i++)
                map[tp[i].Name] = explicitTypeArgs[i];

            if (!ValidateConstraintsWithBaseMap(tp, explicitTypeArgs, map, symbols, scope))
                return false;

            recordedTypeArgs = [.. explicitTypeArgs];
            return true;
        }

        var tpSet = tp.Select(t => t.Name).ToHashSet();
        int count = Math.Min(parameters.Count, argTypes.Count);
        for (int i = 0; i < count; i++)
        {
            if (argTypes[i] is { } argType)
                GenericTypeSubstitution.MatchTypeRef(parameters[i].Type, argType, tpSet, map);
        }

        GenericTypeSubstitution.InferTypeArgsFromConstraints(tp, tpSet, map, symbols, scope);

        if (allowPartialDeferred)
            return true;

        if (tp.Any(p => !map.ContainsKey(p.Name)))
            return false;

        recordedTypeArgs = tp.Select(p => map[p.Name]).ToList();
        return ValidateConstraintsWithBaseMap(tp, recordedTypeArgs, map, symbols, scope);
    }

    private static ShardType SubstituteParameterType(
        TypeRef paramType,
        IReadOnlyDictionary<string, ShardType> typeMap,
        ISymbolTable symbols)
    {
        var expectedType = ShardType.FromTypeRef(paramType, symbols);
        return typeMap.Count > 0 ? GenericTypeSubstitution.Substitute(expectedType, typeMap) : expectedType;
    }

    private static bool IsDeferredArgCompatible(Expr arg, ShardType expectedType, ISymbolTable symbols) => arg switch
    {
        LambdaExpr lambda => expectedType.AsNonNullable() is ShardType.FunctionType fnType
            && fnType.ParamTypes.Count == lambda.Parameters.Count,
        ArrayLiteralExpr { Elements.Count: 0 } => expectedType.AsNonNullable() is ShardType.NamedType { Name: var colName, TypeArgs: [var elemType] }
            && elemType is not ShardType.UnknownType
            && (symbols.IsRawArrayName(colName)
                || colName == symbols.FindBuiltinInterfaceKey("List")
                || colName == symbols.FindBuiltinInterfaceKey("Collection")
                || colName == symbols.FindBuiltinInterfaceKey("Iterable")),
        _ => true
    };

    public static void CheckOverloadDuplicateAndShadowing(
        IReadOnlyList<FunctionDecl> earlierOverloads,
        FunctionDecl candidate,
        string ownerDisplay,
        ISymbolTable symbols,
        SemanticScope? baseScope,
        IDiagnosticSink? diagnostics,
        out bool isDuplicateSignature)
    {
        isDuplicateSignature = false;
        string candidateSig = BuildSignatureKey(candidate, symbols);

        foreach (var earlier in earlierOverloads)
        {
            if (BuildSignatureKey(earlier, symbols) == candidateSig)
            {
                isDuplicateSignature = true;
                diagnostics?.Error($"Duplicate overload '{FormatCallableSignature(candidate)}' in {ownerDisplay}.");
                return;
            }
        }

        if (diagnostics is null)
            return;

        var testScope = baseScope?.CreateChild() ?? new SemanticScope(new CapabilityContainer());
        testScope.AddTypeParams(candidate.TypeParams);
        var synthArgs = candidate.Parameters.Select(p => ShardType.FromTypeRef(p.Type, symbols)).ToList();

        foreach (var earlier in earlierOverloads)
        {
            if (TryMatchCandidate(earlier, explicitTypeArgs: null, synthArgs.Count, synthArgs, testScope, symbols) is not null)
            {
                if (CountNullabilityMismatches(earlier, synthArgs) > CountNullabilityMismatches(candidate, synthArgs))
                    continue;

                int earlierTp = earlier.TypeParams?.Count ?? 0;
                int candTp = candidate.TypeParams?.Count ?? 0;
                string scopeNote = earlierTp == candTp
                    ? "is unreachable because it is shadowed by earlier overload"
                    : "is shadowed for inferred calls by earlier overload";
                diagnostics.Warning($"Overload '{FormatCallableSignature(candidate)}' in {ownerDisplay} {scopeNote} '{FormatCallableSignature(earlier)}'.");
                return;
            }
        }
    }

    public static string FormatCallableSignature(FunctionDecl fn)
    {
        string tp = fn.TypeParams is { Count: > 0 }
            ? $"<{string.Join(", ", fn.TypeParams.Select(t => t.Constraint is null ? t.Name : $"{t.Name}: {FormatRawTypeRef(t.Constraint)}"))}>"
            : "";
        string ps = string.Join(", ", fn.Parameters.Select(p => FormatRawTypeRef(p.Type)));
        return $"{fn.Name}{tp}({ps})";
    }

    private static bool ValidateConstraintsWithBaseMap(
        IReadOnlyList<TypeParameter> typeParams,
        IReadOnlyList<ShardType> typeArgs,
        IReadOnlyDictionary<string, ShardType> typeMap,
        ISymbolTable symbols,
        SemanticScope scope)
    {
        int count = Math.Min(typeParams.Count, typeArgs.Count);
        for (int i = 0; i < count; i++)
        {
            if (typeParams[i].Constraint is not { } constraintRef)
                continue;

            var constraintType = ShardType.FromTypeRef(constraintRef, symbols);
            if (typeMap.Count > 0)
                constraintType = GenericTypeSubstitution.Substitute(constraintType, typeMap);

            var actualArg = typeArgs[i];
            if (actualArg is ShardType.NamedType argNamed
                && scope.LookupTypeParam(argNamed.Name) is { Constraint: { } argConstraintRef })
            {
                actualArg = ShardType.FromTypeRef(argConstraintRef, symbols);
            }

            if (!TypeCompatibility.IsAssignable(actualArg, constraintType, symbols))
                return false;
        }
        return true;
    }

    private static Dictionary<string, int> BuildPositionalTypeParamMap(IReadOnlyList<TypeParameter>? typeParams)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        if (typeParams is null)
            return map;
        for (int i = 0; i < typeParams.Count; i++)
            map[typeParams[i].Name] = i;
        return map;
    }

    private static string FormatCanonicalTypeRef(
        TypeRef typeRef,
        ISymbolTable symbols,
        IReadOnlyDictionary<string, int> posMap,
        IReadOnlyDictionary<string, ShardType>? extraTypeMap)
    {
        string prefix = typeRef.IsMutable ? "mut " : "";
        string suffix = typeRef.IsNullable ? "?" : "";
        string err = typeRef.ErrorType is not null
            ? $" or {FormatCanonicalTypeRef(typeRef.ErrorType, symbols, posMap, extraTypeMap)}"
            : "";

        if (typeRef.IsFunctionType)
        {
            string ps = string.Join(",", typeRef.FunctionParamTypes!.Select(p => FormatCanonicalTypeRef(p, symbols, posMap, extraTypeMap)));
            string ret = FormatCanonicalTypeRef(typeRef.FunctionReturnType!, symbols, posMap, extraTypeMap);
            return $"{prefix}({ps})->{ret}{suffix}{err}";
        }

        string core;
        if (typeRef.Namespace is null && posMap.TryGetValue(typeRef.Name, out int pos))
        {
            core = $"${pos}";
        }
        else if (typeRef.Namespace is null
            && extraTypeMap is not null
            && extraTypeMap.TryGetValue(typeRef.Name, out var sub))
        {
            var effective = sub;
            if (typeRef.IsMutable) effective = effective.AsMutable();
            if (typeRef.IsNullable) effective = effective.AsNullable();
            string subStr = FormatCanonicalShardType(effective, posMap, extraTypeMap);
            return $"{subStr}{err}";
        }
        else
        {
            core = symbols.ResolveTypeRefName(typeRef);
        }

        if (typeRef.TypeArgs.Count > 0)
        {
            var args = typeRef.TypeArgs.OfType<TypeRefArg>().Select(a => FormatCanonicalTypeRef(a.Type, symbols, posMap, extraTypeMap));
            core = $"{core}<{string.Join(",", args)}>";
        }

        return $"{prefix}{core}{suffix}{err}";
    }

    private static string FormatCanonicalShardType(
        ShardType type,
        IReadOnlyDictionary<string, int> posMap,
        IReadOnlyDictionary<string, ShardType>? extraTypeMap) => type switch
    {
        ShardType.NamedType n =>
            $"{(n.IsMutable ? "mut " : "")}{(posMap.TryGetValue(n.Name, out int pos) ? $"${pos}" : n.Name)}{(n.TypeArgs is { Count: > 0 } args ? $"<{string.Join(",", args.Select(a => FormatCanonicalShardType(a, posMap, extraTypeMap)))}>" : "")}{(n.IsNullable ? "?" : "")}",
        ShardType.ImplType i =>
            $"{(i.IsMutable ? "mut " : "")}{i.ImplName}:{i.InterfaceName}{(i.TypeArgs is { Count: > 0 } args ? $"<{string.Join(",", args.Select(a => FormatCanonicalShardType(a, posMap, extraTypeMap)))}>" : "")}{(i.IsNullable ? "?" : "")}",
        ShardType.ErrorUnionType u => $"{FormatCanonicalShardType(u.ValueType, posMap, extraTypeMap)} or {u.ErrorTypeName}",
        ShardType.FunctionType f =>
            $"({string.Join(",", f.ParamTypes.Select(p => FormatCanonicalShardType(p, posMap, extraTypeMap)))})->{FormatCanonicalShardType(f.ReturnType, posMap, extraTypeMap)}{(f.IsNullable ? "?" : "")}",
        _ => type.DisplayName
    };

    private static string FormatRawTypeRef(TypeRef t)
    {
        if (t.IsFunctionType)
            return $"({string.Join(", ", t.FunctionParamTypes!.Select(FormatRawTypeRef))}) -> {FormatRawTypeRef(t.FunctionReturnType!)}";
        string mut = t.IsMutable ? "mut " : "";
        string args = t.TypeArgs.Count > 0
            ? $"<{string.Join(", ", t.TypeArgs.OfType<TypeRefArg>().Select(a => FormatRawTypeRef(a.Type)))}>"
            : "";
        string n = t.IsNullable ? "?" : "";
        string e = t.ErrorType is not null ? $" or {FormatRawTypeRef(t.ErrorType)}" : "";
        return $"{mut}{t.Name}{args}{n}{e}";
    }
}
