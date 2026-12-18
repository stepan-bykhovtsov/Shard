using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Capabilities;

public sealed record EqualityResolution(string CapabilityKey, ShardType OperandType);

internal static class AmbientCapabilities
{
    public static readonly string[] PrimitiveTypes = ["int", "double", "string", "bool", "char"];
    public static readonly string[] OrderedPrimitiveTypes = ["int", "double", "string", "bool", "char"];

    public static IEnumerable<string> EnumerateAmbientKeys(ISymbolTable symbols)
    {
        if (symbols.FindBuiltinInterfaceKey("Eq") is { } eqName)
        {
            foreach (var p in PrimitiveTypes)
                yield return $"{eqName}<{p}>";
            foreach (var kv in symbols.DataTypes.Where(kv => kv.Value.TypeParams is null or { Count: 0 }))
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
            foreach (var kv in symbols.Errors)
                yield return $"{hashName}<{kv.Key}>";
        }

        if (symbols.FindBuiltinInterfaceKey("Ord") is { } ordName)
        {
            foreach (var p in OrderedPrimitiveTypes)
                yield return $"{ordName}<{p}>";
        }

        if (symbols.FindBuiltinInterfaceKey("Display") is { } displayName)
        {
            foreach (var p in PrimitiveTypes)
                yield return $"{displayName}<{p}>";
            foreach (var kv in symbols.DataTypes.Where(kv => kv.Value.TypeParams is null or { Count: 0 }))
                yield return $"{displayName}<{kv.Key}>";
            foreach (var kv in symbols.Errors)
                yield return $"{displayName}<{kv.Key}>";
        }

        if (symbols.FindBuiltinInterfaceKey("Compiler") is { } compilerName)
            yield return compilerName;
    }

    public static void SeedDefaults(ICapabilityContainer container, ISymbolTable symbols)
    {
        foreach (var key in EnumerateAmbientKeys(symbols))
            container.SeedAmbient(symbols, key);
    }

    public static bool TryResolveSynthesizableGenericDataKey(string capabilityKey, ISymbolTable symbols)
    {
        var (capName, capArgs) = SymbolTable.ParseGenericKey(capabilityKey);
        string shortCap = ModulePathHelper.ShortName(capName);
        if (shortCap is not ("Eq" or "Hash" or "Display") || capArgs.Count != 1 || !symbols.Interfaces.ContainsKey(capName))
            return false;

        var (dataName, dataArgs) = SymbolTable.ParseGenericKey(capArgs[0]);
        if (dataArgs.Count == 0 || !symbols.DataTypes.TryGetValue(dataName, out var dataDecl))
            return false;
        if ((dataDecl.TypeParams?.Count ?? 0) != dataArgs.Count)
            return false;

        foreach (var arg in dataArgs)
        {
            var argBase = SymbolTable.StripGenericArgs(arg.TrimEnd('?'));
            if (!symbols.IsKnownType(argBase))
                return false;
        }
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
