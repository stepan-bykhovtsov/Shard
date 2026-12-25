using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Capabilities;

public sealed record EqualityResolution(string CapabilityKey, ShardType OperandType);

internal static class AmbientCapabilities
{
    public static readonly string[] PrimitiveTypes = NumericTypes.CanonicalNonVoidPrimitives;
    public static readonly string[] OrderedPrimitiveTypes = NumericTypes.CanonicalNonVoidPrimitives;

    public static IEnumerable<string> EnumerateAmbientKeys(ISymbolTable symbols)
    {
        if (symbols.FindBuiltinInterfaceKey("Eq") is { } eqName)
        {
            foreach (var p in PrimitiveTypes)
                yield return $"{eqName}<{p}>";
            foreach (var kv in symbols.DataTypes.Where(kv => kv.Value.TypeParams is null or { Count: 0 }))
                yield return $"{eqName}<{kv.Key}>";
            foreach (var kv in symbols.Enums)
                yield return $"{eqName}<{kv.Key}>";
            foreach (var kv in symbols.Unions.Where(kv => kv.Value.TypeParams is null or { Count: 0 }))
                yield return $"{eqName}<{kv.Key}>";
            foreach (var kv in symbols.Errors)
                yield return $"{eqName}<{kv.Key}>";
        }

        if (symbols.FindBuiltinInterfaceKey("Hash") is { } hashName)
        {
            foreach (var p in PrimitiveTypes)
                yield return $"{hashName}<{p}>";
            foreach (var kv in symbols.DataTypes.Where(kv => kv.Value.TypeParams is null or { Count: 0 }))
                yield return $"{hashName}<{kv.Key}>";
            foreach (var kv in symbols.Enums)
                yield return $"{hashName}<{kv.Key}>";
            foreach (var kv in symbols.Unions.Where(kv => kv.Value.TypeParams is null or { Count: 0 }))
                yield return $"{hashName}<{kv.Key}>";
            foreach (var kv in symbols.Errors)
                yield return $"{hashName}<{kv.Key}>";
        }

        if (symbols.FindBuiltinInterfaceKey("Ord") is { } ordName)
        {
            foreach (var p in OrderedPrimitiveTypes)
                yield return $"{ordName}<{p}>";
            foreach (var kv in symbols.Enums)
                yield return $"{ordName}<{kv.Key}>";
        }

        if (symbols.FindBuiltinInterfaceKey("Display") is { } displayName)
        {
            foreach (var p in PrimitiveTypes)
                yield return $"{displayName}<{p}>";
            foreach (var kv in symbols.DataTypes.Where(kv => kv.Value.TypeParams is null or { Count: 0 }))
                yield return $"{displayName}<{kv.Key}>";
            foreach (var kv in symbols.Enums)
                yield return $"{displayName}<{kv.Key}>";
            foreach (var kv in symbols.Unions.Where(kv => kv.Value.TypeParams is null or { Count: 0 }))
                yield return $"{displayName}<{kv.Key}>";
            foreach (var kv in symbols.Errors)
                yield return $"{displayName}<{kv.Key}>";
        }

        if (symbols.FindBuiltinInterfaceKey("Bytes") is { } bytesKey
            && ModulePathHelper.SplitCanonicalName(bytesKey).Namespace is "std/bytes" or "")
        {
            if (symbols.FindBuiltinInterfaceKey("Eq") is { } bEq)
                yield return $"{bEq}<{bytesKey}>";
            if (symbols.FindBuiltinInterfaceKey("Hash") is { } bHash)
                yield return $"{bHash}<{bytesKey}>";
            if (symbols.FindBuiltinInterfaceKey("Ord") is { } bOrd)
                yield return $"{bOrd}<{bytesKey}>";
            if (symbols.FindBuiltinInterfaceKey("Display") is { } bDisp)
                yield return $"{bDisp}<{bytesKey}>";
        }

        if (symbols.FindBuiltinInterfaceKey("Compiler") is { } compilerName)
            yield return compilerName;

        if (symbols.FindBuiltinInterfaceKey("Encode") is { } encodeName)
        {
            foreach (var p in PrimitiveTypes)
                yield return $"{encodeName}<{p}>";
            foreach (var kv in symbols.DataTypes.Where(kv => kv.Value.TypeParams is null or { Count: 0 }))
            {
                if (CodecSynthesizability.CanSynthesizeForData(kv.Key, isDecode: false, symbols))
                    yield return $"{encodeName}<{kv.Key}>";
            }
            foreach (var kv in symbols.Enums)
                yield return $"{encodeName}<{kv.Key}>";
            foreach (var kv in symbols.Unions.Where(kv => kv.Value.TypeParams is null or { Count: 0 }))
            {
                if (CodecSynthesizability.CanSynthesizeForUnion(kv.Key, isDecode: false, symbols))
                    yield return $"{encodeName}<{kv.Key}>";
            }
        }

        if (symbols.FindBuiltinInterfaceKey("Decode") is { } decodeName)
        {
            foreach (var p in PrimitiveTypes)
                yield return $"{decodeName}<{p}>";
            foreach (var kv in symbols.DataTypes.Where(kv => kv.Value.TypeParams is null or { Count: 0 }))
            {
                if (CodecSynthesizability.CanSynthesizeForData(kv.Key, isDecode: true, symbols))
                    yield return $"{decodeName}<{kv.Key}>";
            }
            foreach (var kv in symbols.Enums)
                yield return $"{decodeName}<{kv.Key}>";
            foreach (var kv in symbols.Unions.Where(kv => kv.Value.TypeParams is null or { Count: 0 }))
            {
                if (CodecSynthesizability.CanSynthesizeForUnion(kv.Key, isDecode: true, symbols))
                    yield return $"{decodeName}<{kv.Key}>";
            }
        }
    }

    public static void SeedDefaults(ICapabilityContainer container, ISymbolTable symbols)
    {
        foreach (var key in EnumerateAmbientKeys(symbols))
            container.SeedAmbient(symbols, key);
    }

    public static bool TryResolveSynthesizableGenericDataKey(string capabilityKey, ISymbolTable symbols)
    {
        if (CodecSynthesizability.TryResolveSynthesizableCodecKey(capabilityKey, symbols))
            return true;

        var (capName, capArgs) = SymbolTable.ParseGenericKey(capabilityKey);
        string shortCap = ModulePathHelper.ShortName(capName);
        if (shortCap is not ("Eq" or "Hash" or "Display") || capArgs.Count != 1 || !symbols.Interfaces.ContainsKey(capName))
            return false;

        if (shortCap == "Display" && TryResolveCollectionDisplayKind(capArgs[0], symbols, out _, out _, out _))
            return true;

        var (dataName, dataArgs) = SymbolTable.ParseGenericKey(capArgs[0]);
        if (dataArgs.Count == 0)
            return false;
        int expectedArity = symbols.DataTypes.TryGetValue(dataName, out var dataDecl)
            ? (dataDecl.TypeParams?.Count ?? 0)
            : (symbols.Unions.TryGetValue(dataName, out var unionDecl) ? (unionDecl.TypeParams?.Count ?? 0) : -1);
        if (expectedArity != dataArgs.Count)
            return false;

        foreach (var arg in dataArgs)
        {
            var argBase = SymbolTable.StripGenericArgs(arg.TrimEnd('?'));
            if (!symbols.IsKnownType(argBase))
                return false;
        }
        return true;
    }

    internal enum CollectionDisplayKind
    {
        None,
        List,
        Map,
        Iterable
    }

    internal static bool TryResolveCollectionDisplayKind(
        string targetKey,
        ISymbolTable symbols,
        out CollectionDisplayKind kind,
        out ShardType? keyOrElemType,
        out ShardType? valueType)
    {
        kind = CollectionDisplayKind.None;
        keyOrElemType = null;
        valueType = null;

        string trimmed = targetKey.Trim();
        if (trimmed.EndsWith('?'))
            return false;

        var targetType = ParseSimpleTypeKey(trimmed, symbols);
        if (targetType is null)
            return false;

        if (symbols.FindBuiltinInterfaceKey("List") is { } listKey)
        {
            var listMatches = GenericTypeSubstitution.FindInterfaceInstantiations(targetType, listKey, symbols);
            if (listMatches.Count == 1 && listMatches[0].TypeArgs is [var listElem] && IsKnownTypeTree(listElem, symbols))
            {
                kind = CollectionDisplayKind.List;
                keyOrElemType = listElem;
                return true;
            }
        }

        if (symbols.FindBuiltinInterfaceKey("Map") is { } mapKey)
        {
            var mapMatches = GenericTypeSubstitution.FindInterfaceInstantiations(targetType, mapKey, symbols);
            if (mapMatches.Count == 1 && mapMatches[0].TypeArgs is [var mapK, var mapV]
                && IsKnownTypeTree(mapK, symbols) && IsKnownTypeTree(mapV, symbols))
            {
                kind = CollectionDisplayKind.Map;
                keyOrElemType = mapK;
                valueType = mapV;
                return true;
            }
        }

        if (symbols.FindBuiltinInterfaceKey("Iterable") is { } iterKey)
        {
            var iterMatches = GenericTypeSubstitution.FindInterfaceInstantiations(targetType, iterKey, symbols);
            if (iterMatches.Count == 1 && iterMatches[0].TypeArgs is [var iterElem] && IsKnownTypeTree(iterElem, symbols))
            {
                kind = CollectionDisplayKind.Iterable;
                keyOrElemType = iterElem;
                return true;
            }
        }

        return false;
    }

    internal static ShardType? ParseSimpleTypeKey(string key, ISymbolTable symbols)
    {
        key = key.Trim();
        bool isNullable = key.EndsWith('?');
        string core = isNullable ? key[..^1] : key;
        var (name, args) = SymbolTable.ParseGenericKey(core);
        List<ShardType>? resolvedArgs = null;
        if (args.Count > 0)
        {
            resolvedArgs = new List<ShardType>(args.Count);
            foreach (var a in args)
            {
                if (ParseSimpleTypeKey(a, symbols) is not { } parsed)
                    return null;
                resolvedArgs.Add(parsed);
            }
        }
        if (symbols.Errors.ContainsKey(name) && !isNullable)
            return ShardType.ErrorType(name);
        return ShardType.Named(NumericTypes.Canonicalize(name), isNullable: isNullable, typeArgs: resolvedArgs);
    }

    private static bool IsKnownTypeTree(ShardType type, ISymbolTable symbols)
    {
        if (type is not ShardType.NamedType named)
            return false;
        if (!symbols.IsKnownType(named.Name))
            return false;
        if (named.TypeArgs is { Count: > 0 } args)
            return args.All(a => IsKnownTypeTree(a, symbols));
        return true;
    }

    public static string DefaultSingletonClassName(string capabilityKey)
    {
        string sanitized = capabilityKey
            .Replace("_", "__")
            .Replace("/", "_s_")
            .Replace("#", "_h_")
            .Replace("<", "_")
            .Replace(">", "")
            .Replace(", ", "_")
            .Replace(",", "_")
            .Replace("?", "_null")
            .Replace(" ", "_");
        return $"__Default_{sanitized}";
    }
}
