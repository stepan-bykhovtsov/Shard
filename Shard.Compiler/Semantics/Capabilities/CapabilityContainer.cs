using Shard.Compiler.Semantics.Symbols;

namespace Shard.Compiler.Semantics.Capabilities;

public sealed class CapabilityContainer : ICapabilityContainer
{
    private readonly List<(CapabilityEntry Entry, bool DeclaredInThisBlock)> _entries;
    private readonly HashSet<string> _revokedParts;

    public CapabilityContainer()
    {
        _entries = new();
        _revokedParts = new();
    }

    private CapabilityContainer(
        List<(CapabilityEntry Entry, bool DeclaredInThisBlock)> entries,
        HashSet<string> revokedParts)
    {
        _entries = entries;
        _revokedParts = revokedParts;
    }

    public ICapabilityContainer Fork() =>
        new CapabilityContainer(
            _entries.Select(e => (new CapabilityEntry(e.Entry.Key, e.Entry.Parts, e.Entry.IsMutable, e.Entry.IsImplicit) { WasRead = e.Entry.WasRead }, false)).ToList(),
            new HashSet<string>(_revokedParts));

    public ICapabilityContainer ForkReadOnly() =>
        new CapabilityContainer(
            _entries.Select(e => (new CapabilityEntry(e.Entry.Key, e.Entry.Parts, isMutable: false, e.Entry.IsImplicit) { WasRead = e.Entry.WasRead }, false)).ToList(),
            new HashSet<string>(_revokedParts));

    public CapabilityEntry? FindProvider(string interfaceName)
    {
        foreach (var (entry, _) in _entries)
        {
            if (entry.Parts.Contains(interfaceName))
                return entry;
        }
        return null;
    }

    public bool WasRevoked(string interfaceName) => _revokedParts.Contains(interfaceName);

    public void SeedAmbient(ISymbolTable symbols, string keyInterface)
    {
        var newParts = symbols.GetInterfaceClosure(keyInterface).ToHashSet();
        if (FindProvider(keyInterface) is not null)
            return;
        foreach (var (existing, _) in _entries)
        {
            if (existing.Parts.Overlaps(newParts))
                return;
        }
        _entries.Add((new CapabilityEntry(keyInterface, newParts, isMutable: false, isImplicit: true), false));
    }

    public void SeedTestRunner(ISymbolTable symbols)
    {
        if (symbols.FindBuiltinInterfaceKey("TestRunner") is not { } testRunnerKey)
            return;
        if (WasRevoked(testRunnerKey))
            return;

        var newParts = symbols.GetInterfaceClosure(testRunnerKey).ToHashSet();
        int existingIdx = _entries.FindIndex(e => e.Entry.Key == testRunnerKey);
        if (existingIdx >= 0)
        {
            var existing = _entries[existingIdx].Entry;
            if (existing.IsImplicit && !existing.IsMutable)
                _entries[existingIdx] = (new CapabilityEntry(testRunnerKey, newParts, isMutable: true, isImplicit: true) { WasRead = existing.WasRead }, false);
            return;
        }

        foreach (var (existing, _) in _entries)
        {
            if (existing.Parts.Overlaps(newParts))
                return;
        }

        _entries.Add((new CapabilityEntry(testRunnerKey, newParts, isMutable: true, isImplicit: true), false));
    }

    public void TryUse(ISymbolTable symbols, string keyInterface, Action<string> error, Action<string> warn) =>
        TryUse(symbols, keyInterface, isMutable: false, error, warn);

    public void TryUse(ISymbolTable symbols, string keyInterface, bool isMutable, Action<string> error, Action<string> warn)
    {
        var newParts = symbols.GetInterfaceClosure(keyInterface).ToHashSet();

        if (TryReplaceSameKey(keyInterface, newParts, isMutable, warn))
            return;

        if (HasOverlapError(keyInterface, newParts, error))
            return;

        _entries.Add((new CapabilityEntry(keyInterface, newParts, isMutable), true));
        ClearRevokedParts(newParts);
    }

    public void TryRevoke(string keyInterface, Action<string> error)
    {
        int idx = _entries.FindIndex(e => e.Entry.Key == keyInterface);
        if (idx >= 0)
        {
            var removed = _entries[idx].Entry;
            _entries.RemoveAt(idx);
            foreach (var p in removed.Parts)
                _revokedParts.Add(p);
            return;
        }

        var compositeOwner = FindProvider(keyInterface);
        if (compositeOwner is not null)
        {
            error($"Cannot revoke '{keyInterface}' because it is part of composite '{compositeOwner.Key}'. Revoke '{compositeOwner.Key}' instead ('revoke {compositeOwner.Key}').");
            return;
        }

        error($"Cannot revoke '{keyInterface}' because it is not present in the container.");
    }

    private bool TryReplaceSameKey(string keyInterface, HashSet<string> newParts, bool isMutable, Action<string> warn)
    {
        int sameKeyIdx = _entries.FindIndex(e => e.Entry.Key == keyInterface);
        if (sameKeyIdx < 0)
            return false;

        var (prevEntry, declaredHere) = _entries[sameKeyIdx];
        if (declaredHere && !prevEntry.WasRead)
            warn($"Redundant 'use {keyInterface}': previous 'use {keyInterface}' in this block was never used before being replaced.");

        _entries[sameKeyIdx] = (new CapabilityEntry(keyInterface, newParts, isMutable), true);
        ClearRevokedParts(newParts);
        return true;
    }

    private bool HasOverlapError(string keyInterface, HashSet<string> newParts, Action<string> error)
    {
        foreach (var (existing, _) in _entries)
        {
            if (!existing.Parts.Overlaps(newParts))
                continue;

            string msg = existing.Parts.Contains(keyInterface)
                ? $"Cannot 'use {keyInterface}' because it is already provided by composite '{existing.Key}'. Revoke '{existing.Key}' first ('revoke {existing.Key}')."
                : $"Cannot 'use {keyInterface}' because part '{existing.Key}' is already active in the container. Revoke '{existing.Key}' first ('revoke {existing.Key}').";
            error(msg);
            return true;
        }

        return false;
    }

    private void ClearRevokedParts(IEnumerable<string> parts)
    {
        foreach (var p in parts)
            _revokedParts.Remove(p);
    }
}
