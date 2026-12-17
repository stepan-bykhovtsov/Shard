using Shard.Compiler.Ast;

namespace Shard.Compiler.Semantics;

public sealed record EqualityResolution(string CapabilityKey, ShardType OperandType);

internal static class AmbientCapabilities
{
    public static readonly string[] PrimitiveTypes = ["int", "double", "string", "bool", "char"];
    public static readonly string[] OrderedPrimitiveTypes = ["int", "double", "string", "bool", "char"];

    public static IEnumerable<string> EnumerateAmbientKeys(ISymbolTable symbols)
    {
        if (symbols.Interfaces.ContainsKey("Eq"))
        {
            foreach (var p in PrimitiveTypes)
                yield return $"Eq<{p}>";
            foreach (var d in symbols.DataTypes.Values.Where(d => d.TypeParams is null or { Count: 0 }))
                yield return $"Eq<{d.Name}>";
            foreach (var e in symbols.Errors.Values)
                yield return $"Eq<{e.Name}>";
        }

        if (symbols.Interfaces.ContainsKey("Hash"))
        {
            foreach (var p in PrimitiveTypes)
                yield return $"Hash<{p}>";
            foreach (var d in symbols.DataTypes.Values.Where(d => d.TypeParams is null or { Count: 0 }))
                yield return $"Hash<{d.Name}>";
            foreach (var e in symbols.Errors.Values)
                yield return $"Hash<{e.Name}>";
        }

        if (symbols.Interfaces.ContainsKey("Ord"))
        {
            foreach (var p in OrderedPrimitiveTypes)
                yield return $"Ord<{p}>";
        }

        if (symbols.Interfaces.ContainsKey("Display"))
        {
            foreach (var p in PrimitiveTypes)
                yield return $"Display<{p}>";
            foreach (var d in symbols.DataTypes.Values.Where(d => d.TypeParams is null or { Count: 0 }))
                yield return $"Display<{d.Name}>";
            foreach (var e in symbols.Errors.Values)
                yield return $"Display<{e.Name}>";
        }
    }

    public static void SeedDefaults(ICapabilityContainer container, ISymbolTable symbols)
    {
        foreach (var key in EnumerateAmbientKeys(symbols))
            container.SeedAmbient(symbols, key);
    }

    public static bool TryResolveSynthesizableGenericDataKey(string capabilityKey, ISymbolTable symbols)
    {
        var (capName, capArgs) = SymbolTable.ParseGenericKey(capabilityKey);
        if (capName is not ("Eq" or "Hash" or "Display") || capArgs.Count != 1 || !symbols.Interfaces.ContainsKey(capName))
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
            .Replace("<", "_")
            .Replace(">", "")
            .Replace(", ", "_")
            .Replace(",", "_")
            .Replace("?", "_null")
            .Replace(" ", "_");
        return $"__Default_{sanitized}";
    }
}
