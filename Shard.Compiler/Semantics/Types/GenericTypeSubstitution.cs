using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Compiler.Semantics.Types;

internal static class GenericTypeSubstitution
{
    public static Dictionary<string, ShardType> BuildTypeMap(
        IReadOnlyList<TypeParameter> typeParams,
        IReadOnlyList<ShardType> typeArgs)
    {
        var map = new Dictionary<string, ShardType>();
        int count = Math.Min(typeParams.Count, typeArgs.Count);
        for (int i = 0; i < count; i++)
            map[typeParams[i].Name] = typeArgs[i];
        return map;
    }

    public static void ValidateConstraints(
        IReadOnlyList<TypeParameter> typeParams,
        IReadOnlyList<ShardType> typeArgs,
        ISymbolTable symbols,
        IDiagnosticSink diagnostics,
        string ownerDisplay,
        SemanticScope? scope = null) =>
        CheckConstraints(typeParams, typeArgs, symbols, diagnostics, ownerDisplay, scope);

    public static bool CheckConstraints(
        IReadOnlyList<TypeParameter> typeParams,
        IReadOnlyList<ShardType> typeArgs,
        ISymbolTable symbols,
        IDiagnosticSink? diagnostics = null,
        string ownerDisplay = "",
        SemanticScope? scope = null,
        IReadOnlyDictionary<string, ShardType>? baseTypeMap = null)
    {
        var typeMap = baseTypeMap is not null ? new Dictionary<string, ShardType>(baseTypeMap) : new Dictionary<string, ShardType>();
        int count = Math.Min(typeParams.Count, typeArgs.Count);
        for (int i = 0; i < count; i++)
            typeMap[typeParams[i].Name] = typeArgs[i];
        bool allValid = true;
        for (int i = 0; i < count; i++)
        {
            if (typeParams[i].Constraint is not { } constraintRef)
                continue;

            var constraintType = ShardType.FromTypeRef(constraintRef, symbols);
            if (typeMap.Count > 0)
                constraintType = Substitute(constraintType, typeMap);

            var actualArg = typeArgs[i];
            if (scope is not null
                && actualArg is ShardType.NamedType argNamed
                && scope.LookupTypeParam(argNamed.Name) is { Constraint: { } argConstraintRef })
            {
                actualArg = ShardType.FromTypeRef(argConstraintRef, symbols);
            }

            if (!TypeCompatibility.IsAssignable(actualArg, constraintType, symbols))
            {
                allValid = false;
                diagnostics?.Error($"Type argument '{typeArgs[i].DisplayName}' does not satisfy constraint '{constraintType.DisplayName}' for type parameter '{typeParams[i].Name}' in {ownerDisplay}.");
            }
        }
        return allValid;
    }

    public static ShardType Substitute(ShardType type, IReadOnlyDictionary<string, ShardType> typeMap)
    {
        if (typeMap.Count == 0)
            return type;

        return type switch
        {
            ShardType.NamedType n when typeMap.TryGetValue(n.Name, out var sub)
                => ApplyModifiers(sub, n.Depth, n.IsMutable),
            ShardType.NamedType { TypeArgs: { Count: > 0 } args } n
                => n with { TypeArgs = args.Select(a => Substitute(a, typeMap)).ToList() },
            ShardType.ErrorUnionType u
                => u with { ValueType = Substitute(u.ValueType, typeMap) },
            ShardType.FunctionType f
                => f with
                {
                    ParamTypes = f.ParamTypes.Select(p => Substitute(p, typeMap)).ToList(),
                    ReturnType = Substitute(f.ReturnType, typeMap)
                },
            _ => type
        };
    }

    public static Dictionary<string, ShardType> InferTypeArgs(
        IReadOnlyList<TypeParameter> typeParams,
        IReadOnlyList<Parameter> parameters,
        IReadOnlyList<ShardType> argTypes,
        ISymbolTable? symbols = null,
        SemanticScope? scope = null)
    {
        var paramSet = typeParams.Select(t => t.Name).ToHashSet();
        var map = new Dictionary<string, ShardType>();
        int count = Math.Min(parameters.Count, argTypes.Count);
        for (int i = 0; i < count; i++)
            MatchTypeRef(parameters[i].Type, argTypes[i], paramSet, map);

        if (symbols is not null)
            InferTypeArgsFromConstraints(typeParams, paramSet, map, symbols, scope);

        return map;
    }

    internal static void InferTypeArgsFromConstraints(
        IReadOnlyList<TypeParameter> typeParams,
        HashSet<string> paramSet,
        Dictionary<string, ShardType> map,
        ISymbolTable symbols,
        SemanticScope? scope = null)
    {
        bool progress = true;
        while (progress)
        {
            progress = false;
            foreach (var tp in typeParams)
            {
                if (tp.Constraint is not { } constraintRef || constraintRef.TypeArgs.Count == 0)
                    continue;
                if (!map.TryGetValue(tp.Name, out var boundArg))
                    continue;

                var effectiveArg = ResolveEffectiveConstraintTarget(boundArg, symbols, scope);
                string targetIface = symbols.ResolveTypeRefName(constraintRef);
                var matches = FindInterfaceInstantiations(effectiveArg, targetIface, symbols);
                if (matches.Count != 1)
                    continue;

                int before = map.Count;
                MatchTypeRef(constraintRef, matches[0], paramSet, map);
                if (map.Count > before)
                    progress = true;
            }
        }
    }

    private static ShardType ResolveEffectiveConstraintTarget(ShardType boundArg, ISymbolTable symbols, SemanticScope? scope)
    {
        var current = boundArg.AsNonNullable();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (scope is not null
            && current is ShardType.NamedType argNamed
            && visited.Add(argNamed.Name)
            && scope.LookupTypeParam(argNamed.Name) is { Constraint: { } argConstraintRef })
        {
            current = ShardType.FromTypeRef(argConstraintRef, symbols);
        }
        return current;
    }

    internal static (ShardType.NamedType? InterfaceType, Dictionary<string, ShardType>? ImplMap) ResolveImplInterfaceType(
        ShardType.ImplType impl,
        ISymbolTable symbols)
    {
        if (!symbols.Implementations.TryGetValue(SymbolTable.ImplKey(impl.ImplName, impl.InterfaceName), out var implDecl))
            return (null, null);

        Dictionary<string, ShardType>? implMap = null;
        if (implDecl.TypeParams is { Count: > 0 } implParams && impl.TypeArgs is { Count: > 0 } implArgs)
            implMap = BuildTypeMap(implParams, implArgs);

        var ifaceType = ShardType.FromTypeRef(implDecl.InterfaceType, symbols);
        if (implMap is not null)
            ifaceType = Substitute(ifaceType, implMap);

        return (ifaceType as ShardType.NamedType, implMap);
    }

    internal static List<ShardType.NamedType> FindInterfaceInstantiations(
        ShardType sourceType,
        string targetIfaceName,
        ISymbolTable symbols)
    {
        ShardType.NamedType? startNamed = sourceType.AsNonNullable() switch
        {
            ShardType.NamedType named => named,
            ShardType.ImplType impl => ResolveImplInterfaceType(impl, symbols).InterfaceType,
            _ => null
        };

        if (startNamed is null || !symbols.Interfaces.ContainsKey(startNamed.Name))
            return [];

        var queue = new Queue<ShardType.NamedType>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var matches = new List<ShardType.NamedType>();
        var seenMatchKeys = new HashSet<string>(StringComparer.Ordinal);
        queue.Enqueue(startNamed);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            string currentKey = current.AsReadOnly().ToCapabilityKey();
            if (!visited.Add(currentKey) || !symbols.Interfaces.TryGetValue(current.Name, out var ifaceDecl))
                continue;

            if (current.Name == targetIfaceName && seenMatchKeys.Add(currentKey))
                matches.Add((ShardType.NamedType)current.AsReadOnly());

            Dictionary<string, ShardType>? localMap = null;
            if (ifaceDecl.TypeParams is { Count: > 0 } tp && current.TypeArgs is { Count: > 0 } ca)
                localMap = BuildTypeMap(tp, ca);

            EnqueueBaseInterfaces(ifaceDecl, localMap, symbols, queue);
        }

        return matches;
    }

    private static void EnqueueBaseInterfaces(
        InterfaceDecl ifaceDecl,
        Dictionary<string, ShardType>? localMap,
        ISymbolTable symbols,
        Queue<ShardType.NamedType> queue)
    {
        foreach (var baseRef in ifaceDecl.BaseInterfaces)
        {
            if (ShardType.FromTypeRef(baseRef, symbols) is not ShardType.NamedType baseNamed)
                continue;
            if (localMap is not null)
                baseNamed = (ShardType.NamedType)Substitute(baseNamed, localMap);
            queue.Enqueue(baseNamed);
        }
    }

    private static ShardType ApplyModifiers(ShardType sub, int addedNullableDepth, bool isMutable)
    {
        var result = addedNullableDepth > 0
            ? sub.WithNullableDepth(sub.NullableDepth + addedNullableDepth)
            : sub;
        return isMutable ? result.AsMutable() : result;
    }

    internal static void MatchTypeRef(
        TypeRef paramType,
        ShardType argType,
        HashSet<string> typeParams,
        Dictionary<string, ShardType> map)
    {
        if (argType is ShardType.UnknownType or ShardType.NullType)
            return;

        if (typeParams.Contains(paramType.Name))
        {
            var baseArg = paramType.IsNullable ? argType.UnwrapOptional() : argType;
            map.TryAdd(paramType.Name, baseArg.AsReadOnly());
            return;
        }

        if (argType is ShardType.FunctionType fnArg
            && paramType.IsFunctionType
            && paramType.FunctionParamTypes!.Count == fnArg.ParamTypes.Count)
        {
            for (int i = 0; i < paramType.FunctionParamTypes.Count; i++)
                MatchTypeRef(paramType.FunctionParamTypes[i], fnArg.ParamTypes[i], typeParams, map);
            MatchTypeRef(paramType.FunctionReturnType!, fnArg.ReturnType, typeParams, map);
            return;
        }

        if (argType is ShardType.NamedType { TypeArgs: { Count: > 0 } argTypeArgs }
            && paramType.TypeArgs.Count == argTypeArgs.Count)
        {
            for (int i = 0; i < paramType.TypeArgs.Count; i++)
            {
                if (paramType.TypeArgs[i] is TypeRefArg refArg)
                    MatchTypeRef(refArg.Type, argTypeArgs[i], typeParams, map);
            }
        }
    }

    public static Dictionary<string, ShardType>? BuildMemberTypeMap(
        ShardType? targetType,
        ISymbolTable symbols,
        string? declaringMethodName = null,
        FunctionDecl? declaringMethod = null)
    {
        ShardType.NamedType? startNamed = null;
        Dictionary<string, ShardType>? fallbackMap = null;

        if (targetType is ShardType.NamedType named)
        {
            if (named.TypeArgs is { Count: > 0 } dataArgs
                && symbols.DataTypes.TryGetValue(named.Name, out var dataDecl)
                && dataDecl.TypeParams is { Count: > 0 } dataParams)
            {
                return BuildTypeMap(dataParams, dataArgs);
            }

            startNamed = named;
        }
        else if (targetType is ShardType.ImplType { ImplName: var implName, InterfaceName: var implIfaceName } impl
            && symbols.Implementations.TryGetValue(SymbolTable.ImplKey(implName, implIfaceName), out var implDecl))
        {
            var (resolvedIface, implMap) = ResolveImplInterfaceType(impl, symbols);
            bool inOwnMembers = declaringMethod is not null
                ? implDecl.Members.OfType<MemberMethodDecl>().Any(m => ReferenceEquals(m.Method, declaringMethod))
                : declaringMethodName is not null && implDecl.Members.OfType<MemberMethodDecl>().Any(m => m.Method.Name == declaringMethodName);
            if (inOwnMembers)
                return implMap;

            fallbackMap = implMap;
            startNamed = resolvedIface;
        }

        if (startNamed is null)
            return fallbackMap;

        var queue = new Queue<ShardType.NamedType>();
        var visited = new HashSet<string>();
        queue.Enqueue(startNamed);
        Dictionary<string, ShardType>? merged = fallbackMap is not null ? new(fallbackMap) : null;

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!visited.Add(current.Name) || !symbols.Interfaces.TryGetValue(current.Name, out var ifaceDecl))
                continue;

            bool declaredHere = declaringMethod is not null
                ? ifaceDecl.Members.OfType<MemberMethodDecl>().Any(m => ReferenceEquals(m.Method, declaringMethod))
                : declaringMethodName is not null && ifaceDecl.Members.OfType<MemberMethodDecl>().Any(m => m.Method.Name == declaringMethodName);

            Dictionary<string, ShardType>? localMap = null;
            if (ifaceDecl.TypeParams is { Count: > 0 } tp && current.TypeArgs is { Count: > 0 } ca)
            {
                localMap = BuildTypeMap(tp, ca);
                if (declaredHere)
                    return localMap;

                merged ??= new();
                foreach (var (k, v) in localMap)
                    merged.TryAdd(k, v);
            }
            else if (declaredHere)
            {
                return null;
            }

            EnqueueBaseInterfaces(ifaceDecl, localMap, symbols, queue);
        }

        return merged;
    }
}
