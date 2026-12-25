using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Capabilities;

/// <summary>
/// Validates capability requirements on calls, implementations, and member indexers,
/// seeding synthesizable ambient capabilities on demand and marking providers as read.
/// </summary>
internal sealed class CapabilityCheckHelper(ISymbolTable symbols)
{
    public void CheckRequiredCapabilities(
        IReadOnlyList<CapabilityRequirement> requirements,
        SemanticScope scope,
        string ownerDisplay,
        IDiagnosticSink diagnostics,
        IReadOnlyDictionary<string, ShardType>? typeMap = null)
    {
        foreach (var req in requirements)
            CheckSingleCapability(req, scope, ownerDisplay, diagnostics, typeMap);
    }

    public CapabilityEntry? FindOrSeedCapability(string capabilityKey, SemanticScope scope)
    {
        var provider = scope.Capabilities.FindProvider(capabilityKey);
        if (provider is null
            && !scope.Capabilities.WasRevoked(capabilityKey)
            && AmbientCapabilities.TryResolveSynthesizableGenericDataKey(capabilityKey, symbols))
        {
            scope.Capabilities.SeedAmbient(symbols, capabilityKey);
            provider = scope.Capabilities.FindProvider(capabilityKey);
        }
        return provider;
    }

    public void MarkRead(CapabilityEntry entry)
    {
        entry.WasRead = true;
        if (AmbientCapabilities.EnumerateAmbientKeys(symbols).Contains(entry.Key)
            || AmbientCapabilities.TryResolveSynthesizableGenericDataKey(entry.Key, symbols))
        {
            (symbols as SymbolTable)?.RecordUsedAmbientKey(entry.Key);
        }
    }

    public CapabilityEntry? FindOrSeedCapabilityForShardType(ShardType reqShard, string requiredKey, SemanticScope scope) =>
        FindOrSeedWithNullableFallback(reqShard, requiredKey, scope);

    private void CheckSingleCapability(
        CapabilityRequirement req,
        SemanticScope scope,
        string ownerDisplay,
        IDiagnosticSink diagnostics,
        IReadOnlyDictionary<string, ShardType>? typeMap)
    {
        var reqShard = ShardType.FromTypeRef(req.Type, symbols).AsReadOnly().AsNonNullable();
        if (typeMap is { Count: > 0 })
            reqShard = GenericTypeSubstitution.Substitute(reqShard, typeMap);
        string requiredKey = reqShard.ToCapabilityKey();

        var provider = FindOrSeedWithNullableFallback(reqShard, requiredKey, scope);
        if (provider is not null)
        {
            MarkRead(provider);
            if (req.Type.IsMutable && !provider.IsMutable)
                diagnostics.Error($"{ownerDisplay} requires mutable capability 'mut {requiredKey}', but '{requiredKey}' in scope is read-only.");
            return;
        }

        var atomicParts = symbols.GetAtomicParts(requiredKey).ToList();
        if (atomicParts.Count > 1 && atomicParts.All(p => scope.Capabilities.FindProvider(p) is not null))
        {
            diagnostics.Error($"{ownerDisplay} requires composite '{requiredKey}', which cannot be implicitly assembled from separate capabilities ({string.Join(", ", atomicParts)}). Assemble it explicitly using delegation.");
            return;
        }

        string reason = scope.Capabilities.WasRevoked(requiredKey) ? "was revoked" : "is not active";
        diagnostics.Error($"{ownerDisplay} requires capability '{requiredKey}', which {reason}.");
    }

    private CapabilityEntry? FindOrSeedWithNullableFallback(ShardType reqShard, string requiredKey, SemanticScope scope)
    {
        var provider = FindOrSeedCapability(requiredKey, scope);
        if (provider is not null || scope.Capabilities.WasRevoked(requiredKey))
            return provider;

        if (reqShard is ShardType.NamedType { Name: var capName, TypeArgs: [ShardType capArg] }
            && ModulePathHelper.ShortName(capName) is "Eq" or "Hash" or "Display"
            && capArg.IsNullableType)
        {
            var innerArg = capArg.UnwrapOptional();
            var innerCap = ShardType.Named(capName, typeArgs: [innerArg]);
            string baseKey = innerCap.ToCapabilityKey();
            return FindOrSeedWithNullableFallback(innerCap, baseKey, scope);
        }

        return null;
    }
}
