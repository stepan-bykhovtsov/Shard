using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Symbols;

internal enum SymbolKindFilter
{
    Any,
    Type,
    Function,
    Library,
    Error,
    Data,
    Interface
}

internal sealed record ImportTarget(bool IsFile, string Path);

internal sealed class UnitSymbolEntry
{
    public UnitSymbolEntry(CompilationUnit unit)
    {
        Unit = unit;
        FileModulePath = ModulePathHelper.GetFileModulePath(unit.FilePath);
        Namespace = ModulePathHelper.GetNamespace(unit.FilePath);
    }

    public CompilationUnit Unit { get; }
    public string FileModulePath { get; }
    public string Namespace { get; }

    public Dictionary<string, string> Interfaces { get; } = new();
    public Dictionary<string, string> LibraryInterfaces { get; } = new();
    public Dictionary<string, string> DataTypes { get; } = new();
    public Dictionary<string, string> Enums { get; } = new();
    public Dictionary<string, string> Unions { get; } = new();
    public Dictionary<string, string> TypeAliases { get; } = new();
    public Dictionary<string, string> Errors { get; } = new();
    public Dictionary<string, string> Functions { get; } = new();
    public Dictionary<string, string> StandaloneLibraries { get; } = new();
    public List<(ImplementationDecl Decl, string ShortImplName, string CanonicalKey, string CanonicalIface, string ShortIfaceName)> Implementations { get; } = [];
    public List<(LibraryDecl Decl, string ShortLibName, string CanonicalKey, string CanonicalIface, string ShortIfaceName)> InterfaceLibraries { get; } = [];
}

internal sealed class ModuleRegistry
{
    public Dictionary<string, UnitSymbolEntry> ByFile { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<UnitSymbolEntry>> ByNamespace { get; } = new(StringComparer.Ordinal);
}

internal sealed class UnitImportScope
{
    private delegate bool EntryMatcher(UnitSymbolEntry entry, string shortName, out string? key);

    private readonly ModuleRegistry _registry;
    private readonly UnitSymbolEntry _self;
    private readonly HashSet<string> _sameNamespaceFiles = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unqualifiedImportedFiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ImportTarget> _aliases = new(StringComparer.Ordinal);
    private readonly List<string> _usedLibraryKeys = [];

    public UnitImportScope(ModuleRegistry registry, UnitSymbolEntry self, IDiagnosticSink? diagnostics = null)
    {
        _registry = registry;
        _self = self;

        if (registry.ByNamespace.TryGetValue(self.Namespace, out var sameNs))
        {
            foreach (var entry in sameNs)
                _sameNamespaceFiles.Add(entry.FileModulePath);
        }
        else
        {
            _sameNamespaceFiles.Add(self.FileModulePath);
        }

        if (self.Unit.Imports is { Count: > 0 } imports)
        {
            foreach (var imp in imports)
                ProcessImport(imp, diagnostics);
        }
    }

    public string Namespace => _self.Namespace;
    public string FileModulePath => _self.FileModulePath;
    public IReadOnlyList<string> UsedLibraryKeys => _usedLibraryKeys;

    public void AddUsedLibrary(string libraryKey)
    {
        if (!_usedLibraryKeys.Contains(libraryKey, StringComparer.Ordinal))
            _usedLibraryKeys.Add(libraryKey);
    }

    private void ProcessImport(ImportDecl imp, IDiagnosticSink? diagnostics)
    {
        string normPath = ModulePathHelper.NormalizePath(imp.Path);

        if (imp.IsWildcard)
            ProcessWildcardImport(normPath, diagnostics);
        else if (imp.SelectedFiles is { Count: > 0 } selected)
            ProcessSelectedFilesImport(normPath, selected, diagnostics);
        else if (imp.Alias is not null)
            ProcessAliasedImport(normPath, imp.Alias, diagnostics);
        else
            ProcessUnaliasedImport(normPath, diagnostics);
    }

    private void ProcessWildcardImport(string normPath, IDiagnosticSink? diagnostics)
    {
        bool matched = false;
        foreach (var (ns, entries) in _registry.ByNamespace)
        {
            if (ns != normPath && !ns.StartsWith(normPath + "/", StringComparison.Ordinal))
                continue;

            matched = true;
            foreach (var entry in entries)
                _unqualifiedImportedFiles.Add(entry.FileModulePath);
        }

        if (!matched)
            diagnostics?.Error($"Unknown namespace or empty wildcard import '{normPath}/*'.");
    }

    private void ProcessSelectedFilesImport(
        string normPath,
        IReadOnlyList<ImportItem> selected,
        IDiagnosticSink? diagnostics)
    {
        foreach (var item in selected)
        {
            string fileKey = $"{normPath}/{item.FileName}";
            if (!_registry.ByFile.ContainsKey(fileKey))
            {
                diagnostics?.Error($"Unknown module '{fileKey}' in import from '{normPath}'.");
                continue;
            }

            if (item.Alias is not null)
            {
                if (!_aliases.TryAdd(item.Alias, new ImportTarget(IsFile: true, fileKey)))
                    diagnostics?.Error($"Duplicate import alias '{item.Alias}'.");
            }
            else
            {
                _unqualifiedImportedFiles.Add(fileKey);
            }
        }
    }

    private void ProcessAliasedImport(string normPath, string alias, IDiagnosticSink? diagnostics)
    {
        bool isFile = _registry.ByFile.ContainsKey(normPath);
        bool isNs = _registry.ByNamespace.ContainsKey(normPath);
        if (!isFile && !isNs)
        {
            diagnostics?.Error($"Unknown import target '{normPath}'.");
            return;
        }

        if (!_aliases.TryAdd(alias, new ImportTarget(IsFile: isFile, normPath)))
            diagnostics?.Error($"Duplicate import alias '{alias}'.");
    }

    private void ProcessUnaliasedImport(string normPath, IDiagnosticSink? diagnostics)
    {
        bool anyMatched = false;
        if (_registry.ByNamespace.TryGetValue(normPath, out var nsEntries))
        {
            anyMatched = true;
            foreach (var entry in nsEntries)
                _unqualifiedImportedFiles.Add(entry.FileModulePath);
        }

        if (_registry.ByFile.ContainsKey(normPath))
        {
            anyMatched = true;
            _unqualifiedImportedFiles.Add(normPath);
        }

        if (!anyMatched)
            diagnostics?.Error($"Unknown import '{normPath}'.");
    }

    public string? ResolveSymbol(
        string? qualifier,
        string shortName,
        SymbolKindFilter filter,
        IDiagnosticSink? diagnostics = null)
    {
        if (qualifier is not null)
            return ResolveQualifiedSymbol(qualifier, shortName, filter, diagnostics);

        if (FindFirstInFiles(_sameNamespaceFiles, shortName, filter) is { } localKey)
            return localKey;

        var candidates = CollectDistinctCandidates(GetImportedEntries(), shortName, filter);
        if (candidates.Count == 0)
            return null;

        if (candidates.Count > 1)
        {
            string sources = string.Join(", ", candidates.Select(c => c.SourceFile));
            diagnostics?.Error($"Ambiguous reference '{shortName}': found in multiple imported modules ({sources}). Qualify it with '<namespace>#{shortName}' or an import alias.");
        }

        return candidates[0].CanonicalKey;
    }

    private IEnumerable<UnitSymbolEntry> GetImportedEntries()
    {
        foreach (var fileKey in _unqualifiedImportedFiles)
        {
            if (!_sameNamespaceFiles.Contains(fileKey) && _registry.ByFile.TryGetValue(fileKey, out var entry))
                yield return entry;
        }
    }

    private string? FindFirstInFiles(IEnumerable<string> fileKeys, string shortName, SymbolKindFilter filter)
    {
        var entries = fileKeys
            .Select(k => _registry.ByFile.TryGetValue(k, out var e) ? e : null)
            .Where(e => e is not null)
            .Select(e => e!)
            .ToList();

        foreach (var matcher in GetMatchersForFilter(filter))
        {
            foreach (var entry in entries)
            {
                if (matcher(entry, shortName, out var key))
                    return key;
            }
        }
        return null;
    }

    private static List<(string CanonicalKey, string SourceFile)> CollectDistinctCandidates(
        IEnumerable<UnitSymbolEntry> entries,
        string shortName,
        SymbolKindFilter filter)
    {
        var entryList = entries as IList<UnitSymbolEntry> ?? entries.ToList();
        foreach (var matcher in GetMatchersForFilter(filter))
        {
            var matches = CollectByMatcher(entryList, shortName, matcher);
            if (matches.Count > 0)
                return matches;
        }
        return [];
    }

    private static List<(string CanonicalKey, string SourceFile)> CollectByMatcher(
        IEnumerable<UnitSymbolEntry> entries,
        string shortName,
        EntryMatcher matcher)
    {
        var candidates = new List<(string CanonicalKey, string SourceFile)>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (matcher(entry, shortName, out string? key) && seenKeys.Add(key!))
                candidates.Add((key!, entry.FileModulePath));
        }
        return candidates;
    }

    private static IReadOnlyList<EntryMatcher> GetMatchersForFilter(SymbolKindFilter filter) => filter switch
    {
        SymbolKindFilter.Library =>
        [
            static (UnitSymbolEntry e, string n, out string? k) => e.StandaloneLibraries.TryGetValue(n, out k),
            static (UnitSymbolEntry e, string n, out string? k) => e.LibraryInterfaces.TryGetValue(n, out k)
        ],
        SymbolKindFilter.Any =>
        [
            TryFindNonLibraryInEntry,
            static (UnitSymbolEntry e, string n, out string? k) => e.StandaloneLibraries.TryGetValue(n, out k)
        ],
        _ => [(UnitSymbolEntry e, string n, out string? k) => TryFindInEntry(e, n, filter, out k)]
    };

    public string? ResolveTypeRefName(
        TypeRef typeRef,
        SemanticScope? semanticScope,
        IReadOnlySet<string>? declTypeParams,
        IDiagnosticSink? diagnostics = null)
    {
        if (typeRef.Namespace is null)
        {
            if (IsPrimitive(typeRef.Name))
                return typeRef.Name;

            if (semanticScope?.LookupTypeParam(typeRef.Name) is not null
                || (declTypeParams is not null && declTypeParams.Contains(typeRef.Name)))
            {
                return typeRef.Name;
            }

            if (SymbolTable.TryParseImplKey(typeRef.Name, out var implKey))
            {
                return ResolveImplKey(null, implKey.ImplName, new TypeRef(implKey.IfaceName, []), isLibrary: false, semanticScope, diagnostics)
                    ?? typeRef.Name;
            }
        }
        else if (IsPrimitive(typeRef.Name))
        {
            diagnostics?.Error($"Primitive type '{typeRef.Name}' cannot be qualified with namespace '{typeRef.Namespace}'.");
            return typeRef.Name;
        }

        return ResolveSymbol(typeRef.Namespace, typeRef.Name, SymbolKindFilter.Type, diagnostics);
    }

    public string? ResolveImplKey(
        string? qualifier,
        string shortImplName,
        TypeRef ifaceTypeRef,
        bool isLibrary,
        SemanticScope? semanticScope,
        IDiagnosticSink? diagnostics = null)
    {
        string? resolvedIface = ResolveTypeRefName(ifaceTypeRef, semanticScope, null, null);
        if (resolvedIface is null && qualifier is not null && ifaceTypeRef.Namespace is null)
            resolvedIface = ResolveQualifiedSymbol(qualifier, ifaceTypeRef.Name, SymbolKindFilter.Interface, null);

        if (resolvedIface is null)
            return null;

        if (qualifier is not null)
            return ResolveQualifiedImplKey(qualifier, shortImplName, ifaceTypeRef, resolvedIface, isLibrary, diagnostics);

        var localMatches = new List<string>();
        foreach (var fileKey in _sameNamespaceFiles)
        {
            if (_registry.ByFile.TryGetValue(fileKey, out var entry))
                CollectImplMatches(entry, shortImplName, resolvedIface, isLibrary, localMatches);
        }
        if (localMatches.Count > 0)
            return localMatches[0];

        return ResolveImportedImplKey(shortImplName, ifaceTypeRef, resolvedIface, isLibrary, diagnostics);
    }

    private string? ResolveQualifiedImplKey(
        string qualifier,
        string shortImplName,
        TypeRef ifaceTypeRef,
        string resolvedIface,
        bool isLibrary,
        IDiagnosticSink? diagnostics)
    {
        var entries = ResolveQualifierEntries(qualifier, diagnostics);
        if (entries is null)
            return null;

        var matches = new List<string>();
        foreach (var entry in entries)
            CollectImplMatches(entry, shortImplName, resolvedIface, isLibrary, matches);

        var distinct = matches.Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count == 0)
            return null;
        if (distinct.Count > 1)
            diagnostics?.Error($"Ambiguous {(isLibrary ? "library" : "implementation")} '{shortImplName}:{ifaceTypeRef.Name}' in '{qualifier}'.");
        return distinct[0];
    }

    private string? ResolveImportedImplKey(
        string shortImplName,
        TypeRef ifaceTypeRef,
        string resolvedIface,
        bool isLibrary,
        IDiagnosticSink? diagnostics)
    {
        var importedMatches = new List<(string Key, string SourceFile)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in GetImportedEntries())
        {
            var entryMatches = new List<string>();
            CollectImplMatches(entry, shortImplName, resolvedIface, isLibrary, entryMatches);
            foreach (var key in entryMatches)
            {
                if (seen.Add(key))
                    importedMatches.Add((key, entry.FileModulePath));
            }
        }

        if (importedMatches.Count == 0)
            return null;
        if (importedMatches.Count > 1)
        {
            string sources = string.Join(", ", importedMatches.Select(m => m.SourceFile));
            diagnostics?.Error($"Ambiguous {(isLibrary ? "library" : "implementation")} '{shortImplName}:{ifaceTypeRef.Name}' in imported modules ({sources}).");
        }
        return importedMatches[0].Key;
    }

    private string? ResolveQualifiedSymbol(
        string qualifier,
        string shortName,
        SymbolKindFilter filter,
        IDiagnosticSink? diagnostics)
    {
        var entries = ResolveQualifierEntries(qualifier, diagnostics);
        if (entries is null)
            return null;

        var matches = CollectDistinctCandidates(entries, shortName, filter);
        if (matches.Count == 0)
        {
            diagnostics?.Error($"Symbol '{shortName}' was not found in '{qualifier}'.");
            return null;
        }

        if (matches.Count > 1)
            diagnostics?.Error($"Ambiguous symbol '{shortName}' in '{qualifier}'.");

        return matches[0].CanonicalKey;
    }

    private IReadOnlyList<UnitSymbolEntry>? ResolveQualifierEntries(string qualifier, IDiagnosticSink? diagnostics)
    {
        string normQual = ModulePathHelper.NormalizePath(qualifier);
        if (_aliases.TryGetValue(qualifier, out var aliasTarget))
        {
            if (aliasTarget.IsFile)
                return _registry.ByFile.TryGetValue(aliasTarget.Path, out var f) ? [f] : null;
            return _registry.ByNamespace.TryGetValue(aliasTarget.Path, out var nsList) ? nsList : null;
        }

        var result = new List<UnitSymbolEntry>();
        if (_registry.ByFile.TryGetValue(normQual, out var fileEntry))
            result.Add(fileEntry);
        if (_registry.ByNamespace.TryGetValue(normQual, out var nsEntries))
        {
            foreach (var entry in nsEntries)
            {
                if (!result.Contains(entry))
                    result.Add(entry);
            }
        }

        if (result.Count == 0)
        {
            diagnostics?.Error($"Unknown namespace or module alias '{qualifier}'.");
            return null;
        }

        return result;
    }

    private static void CollectImplMatches(
        UnitSymbolEntry entry,
        string shortImplName,
        string resolvedIface,
        bool isLibrary,
        List<string> matches)
    {
        if (isLibrary)
        {
            foreach (var item in entry.InterfaceLibraries)
            {
                if (item.ShortLibName == shortImplName && item.CanonicalIface == resolvedIface)
                    matches.Add(item.CanonicalKey);
            }
        }
        else
        {
            foreach (var item in entry.Implementations)
            {
                if (item.ShortImplName == shortImplName && item.CanonicalIface == resolvedIface)
                    matches.Add(item.CanonicalKey);
            }
        }
    }

    private static bool TryFindNonLibraryInEntry(UnitSymbolEntry entry, string shortName, out string? key) =>
        entry.Interfaces.TryGetValue(shortName, out key)
        || entry.DataTypes.TryGetValue(shortName, out key)
        || entry.Enums.TryGetValue(shortName, out key)
        || entry.Unions.TryGetValue(shortName, out key)
        || entry.TypeAliases.TryGetValue(shortName, out key)
        || entry.Errors.TryGetValue(shortName, out key)
        || entry.Functions.TryGetValue(shortName, out key);

    private static bool TryFindInEntry(UnitSymbolEntry entry, string shortName, SymbolKindFilter filter, out string? key)
    {
        if (filter is SymbolKindFilter.Any or SymbolKindFilter.Type or SymbolKindFilter.Interface
            && entry.Interfaces.TryGetValue(shortName, out key))
            return true;

        if (filter is SymbolKindFilter.Any or SymbolKindFilter.Type or SymbolKindFilter.Data
            && entry.DataTypes.TryGetValue(shortName, out key))
            return true;

        if (filter is SymbolKindFilter.Any or SymbolKindFilter.Type
            && (entry.Enums.TryGetValue(shortName, out key)
                || entry.Unions.TryGetValue(shortName, out key)
                || entry.TypeAliases.TryGetValue(shortName, out key)))
            return true;

        if (filter is SymbolKindFilter.Any or SymbolKindFilter.Type or SymbolKindFilter.Error
            && entry.Errors.TryGetValue(shortName, out key))
            return true;

        if (filter is SymbolKindFilter.Any or SymbolKindFilter.Function
            && entry.Functions.TryGetValue(shortName, out key))
            return true;

        if (filter is SymbolKindFilter.Any or SymbolKindFilter.Library
            && entry.StandaloneLibraries.TryGetValue(shortName, out key))
            return true;

        if (filter == SymbolKindFilter.Library
            && entry.LibraryInterfaces.TryGetValue(shortName, out key))
            return true;

        key = null;
        return false;
    }

    private static bool IsPrimitive(string name) =>
        NumericTypes.IsPrimitive(name);
}
