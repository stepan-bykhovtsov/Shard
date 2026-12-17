using Shard.Compiler.Ast;

namespace Shard.Compiler.Semantics;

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
        string ownerDisplay)
    {
        int count = Math.Min(typeParams.Count, typeArgs.Count);
        for (int i = 0; i < count; i++)
        {
            if (typeParams[i].Constraint is not { } constraintRef)
                continue;

            var constraintType = ShardType.FromTypeRef(constraintRef, symbols);
            if (!TypeCompatibility.IsAssignable(typeArgs[i], constraintType, symbols))
                diagnostics.Error($"Type argument '{typeArgs[i].DisplayName}' does not satisfy constraint '{constraintType.DisplayName}' for type parameter '{typeParams[i].Name}' in {ownerDisplay}.");
        }
    }

    public static ShardType Substitute(ShardType type, IReadOnlyDictionary<string, ShardType> typeMap)
    {
        if (typeMap.Count == 0)
            return type;

        return type switch
        {
            ShardType.NamedType n when typeMap.TryGetValue(n.Name, out var sub)
                => ApplyModifiers(sub, n.IsNullable, n.IsMutable),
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
        IReadOnlyList<ShardType> argTypes)
    {
        var paramSet = typeParams.Select(t => t.Name).ToHashSet();
        var map = new Dictionary<string, ShardType>();
        int count = Math.Min(parameters.Count, argTypes.Count);
        for (int i = 0; i < count; i++)
            MatchTypeRef(parameters[i].Type, argTypes[i], paramSet, map);
        return map;
    }

    private static ShardType ApplyModifiers(ShardType sub, bool isNullable, bool isMutable)
    {
        var result = isNullable ? sub.AsNullable() : sub;
        return isMutable ? result.AsMutable() : result;
    }

    private static void MatchTypeRef(
        TypeRef paramType,
        ShardType argType,
        HashSet<string> typeParams,
        Dictionary<string, ShardType> map)
    {
        if (argType is ShardType.UnknownType or ShardType.NullType)
            return;

        if (typeParams.Contains(paramType.Name))
        {
            var baseArg = paramType.IsNullable ? argType.AsNonNullable() : argType;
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
}
