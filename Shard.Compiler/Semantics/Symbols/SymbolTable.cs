using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Symbols;

public sealed class SymbolTable : ISymbolTable
{
    private readonly Dictionary<(string ImplName, string IfaceName), ImplementationDecl> _implementationsByKey = new();
    private readonly Dictionary<(string LibName, string IfaceName), LibraryDecl> _librariesByKey = new();
    private readonly List<CompilationUnit> _registeredUnits = [];
    private readonly Dictionary<CompilationUnit, UnitSymbolEntry> _unitEntries = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<CompilationUnit, UnitImportScope> _unitScopes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TypeRef, string> _resolvedTypeRefs = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Expr, string> _resolvedExprSymbols = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Expr, string> _resolvedUsedLibraryKeys = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TopLevelDecl, string> _declCanonicalKeys = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, List<FunctionDecl>> _functionOverloadsMutable = new();
    private readonly Dictionary<FunctionDecl, FunctionMangleInfo> _functionMangleInfos = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<FunctionDecl, string> _localFunctionCsNames = new(ReferenceEqualityComparer.Instance);
    private readonly SymbolHierarchyResolver _hierarchy;
    private readonly SymbolTablePreparation _preparation;
    private int _localFunctionCounter;

    public SymbolTable()
    {
        _hierarchy = new SymbolHierarchyResolver(this);
        _preparation = new SymbolTablePreparation(
            this,
            _registeredUnits,
            _unitEntries,
            _unitScopes,
            _implementationsByKey,
            _librariesByKey,
            _declCanonicalKeys,
            _functionOverloadsMutable,
            _functionMangleInfos);
    }

    public Dictionary<string, InterfaceDecl> Interfaces { get; } = new();
    public Dictionary<string, LibraryDecl> Libraries { get; } = new();
    public Dictionary<string, DataDecl> DataTypes { get; } = new();
    public Dictionary<string, FunctionDecl> Functions { get; } = new();
    public Dictionary<string, IReadOnlyList<FunctionDecl>> FunctionOverloads { get; } = new();
    public Dictionary<string, ImplementationDecl> Implementations { get; } = new();
    public Dictionary<string, ErrorDecl> Errors { get; } = new();
    public Dictionary<string, EnumDecl> Enums { get; } = new();
    public Dictionary<string, UnionDecl> Unions { get; } = new();
    public Dictionary<string, TypeAliasDecl> TypeAliases { get; } = new();
    public Dictionary<Pattern, ShardType> PatternTypes { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<IsExpr, IReadOnlyList<(string Name, ShardType Type)>> IsPatternBindings { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<Expr, ShardType> ExprTypes { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<OrElseExpr, OrElseResolution> OrElseResolutions { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<IdentifierExpr, ShardType> NarrowedIdentifiers { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<StaticAccessExpr, IReadOnlyList<ShardType>> StaticCallTypeArgs { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<CallExpr, IReadOnlyList<ShardType>> CallTypeArgs { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<BinaryExpr, EqualityResolution> EqualityResolutions { get; } = new(ReferenceEqualityComparer.Instance);
    public HashSet<string> UsedAmbientKeys { get; } = new();
    public List<RegisteredTest> Tests { get; } = [];
    public Dictionary<LocalFunctionStmt, string> LocalFunctionNames { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<CallExpr, FunctionDecl> ResolvedCallTargets { get; } = new(ReferenceEqualityComparer.Instance);

    IReadOnlyDictionary<string, InterfaceDecl> ISymbolTable.Interfaces => Interfaces;
    IReadOnlyDictionary<string, LibraryDecl> ISymbolTable.Libraries => Libraries;
    IReadOnlyDictionary<string, DataDecl> ISymbolTable.DataTypes => DataTypes;
    IReadOnlyDictionary<string, FunctionDecl> ISymbolTable.Functions => Functions;
    IReadOnlyDictionary<string, IReadOnlyList<FunctionDecl>> ISymbolTable.FunctionOverloads => FunctionOverloads;
    IReadOnlyDictionary<string, ImplementationDecl> ISymbolTable.Implementations => Implementations;
    IReadOnlyDictionary<string, ErrorDecl> ISymbolTable.Errors => Errors;
    IReadOnlyDictionary<string, EnumDecl> ISymbolTable.Enums => Enums;
    IReadOnlyDictionary<string, UnionDecl> ISymbolTable.Unions => Unions;
    IReadOnlyDictionary<string, TypeAliasDecl> ISymbolTable.TypeAliases => TypeAliases;
    IReadOnlyDictionary<Pattern, ShardType> ISymbolTable.PatternTypes => PatternTypes;
    IReadOnlyDictionary<IsExpr, IReadOnlyList<(string Name, ShardType Type)>> ISymbolTable.IsPatternBindings => IsPatternBindings;
    IReadOnlyDictionary<Expr, ShardType> ISymbolTable.ExprTypes => ExprTypes;
    IReadOnlyDictionary<OrElseExpr, OrElseResolution> ISymbolTable.OrElseResolutions => OrElseResolutions;
    IReadOnlyDictionary<IdentifierExpr, ShardType> ISymbolTable.NarrowedIdentifiers => NarrowedIdentifiers;
    IReadOnlyDictionary<StaticAccessExpr, IReadOnlyList<ShardType>> ISymbolTable.StaticCallTypeArgs => StaticCallTypeArgs;
    IReadOnlyDictionary<CallExpr, IReadOnlyList<ShardType>> ISymbolTable.CallTypeArgs => CallTypeArgs;
    IReadOnlyDictionary<BinaryExpr, EqualityResolution> ISymbolTable.EqualityResolutions => EqualityResolutions;
    IReadOnlySet<string> ISymbolTable.UsedAmbientKeys => UsedAmbientKeys;
    IReadOnlyList<RegisteredTest> ISymbolTable.Tests => Tests;
    IReadOnlyDictionary<LocalFunctionStmt, string> ISymbolTable.LocalFunctionNames => LocalFunctionNames;
    IReadOnlyDictionary<CallExpr, FunctionDecl> ISymbolTable.ResolvedCallTargets => ResolvedCallTargets;

    private static readonly HashSet<string> Primitives = NumericTypes.AllPrimitiveNames;

    public static string ImplKey(string implName, string interfaceName) => $"{implName}:{interfaceName}";

    public static string LibraryKey(LibraryDecl lib) =>
        lib.InterfaceType is not null ? ImplKey(lib.Name, lib.InterfaceType.Name) : lib.Name;

    internal static bool TryParseImplKey(string typeName, out (string ImplName, string IfaceName) key)
    {
        int colon = typeName.IndexOf(':');
        if (colon > 0 && colon < typeName.Length - 1 && typeName.IndexOf(':', colon + 1) < 0)
        {
            key = (typeName[..colon], typeName[(colon + 1)..]);
            return true;
        }

        key = default;
        return false;
    }

    internal static string StripGenericArgs(string key)
    {
        int lt = key.IndexOf('<');
        return lt > 0 ? key[..lt] : key;
    }

    internal static (string Name, List<string> Args) ParseGenericKey(string key)
    {
        int lt = key.IndexOf('<');
        if (lt <= 0 || !key.EndsWith('>'))
            return (key, []);

        string name = key[..lt];
        string inner = key[(lt + 1)..^1];
        var args = new List<string>();
        int depth = 0;
        int start = 0;
        for (int i = 0; i < inner.Length; i++)
        {
            char c = inner[i];
            if (c is '<' or '(') depth++;
            else if (c is '>' or ')') depth--;
            else if (c == ',' && depth == 0)
            {
                args.Add(inner[start..i].Trim());
                start = i + 1;
            }
        }
        if (start < inner.Length)
            args.Add(inner[start..].Trim());
        return (name, args);
    }

    internal bool TryGetImplementation(string implName, string ifaceName, out ImplementationDecl? impl) =>
        _implementationsByKey.TryGetValue((implName, ifaceName), out impl);

    internal bool TryFindImplementation(string typeName, out ImplementationDecl? impl)
    {
        if (TryParseImplKey(typeName, out var tupleKey) && _implementationsByKey.TryGetValue(tupleKey, out impl))
            return true;

        return Implementations.TryGetValue(typeName, out impl);
    }

    internal void ClearSemanticResolutions()
    {
        ExprTypes.Clear();
        PatternTypes.Clear();
        IsPatternBindings.Clear();
        OrElseResolutions.Clear();
        NarrowedIdentifiers.Clear();
        StaticCallTypeArgs.Clear();
        CallTypeArgs.Clear();
        EqualityResolutions.Clear();
        UsedAmbientKeys.Clear();
        LocalFunctionNames.Clear();
        _localFunctionCsNames.Clear();
        ResolvedCallTargets.Clear();
        _functionMangleInfos.Clear();
        _localFunctionCounter = 0;
        _resolvedExprSymbols.Clear();
        _resolvedUsedLibraryKeys.Clear();
    }

    internal string RegisterLocalFunctionName(LocalFunctionStmt stmt)
    {
        string csName = $"__local_{stmt.Function.Name}_{++_localFunctionCounter}";
        LocalFunctionNames[stmt] = csName;
        _localFunctionCsNames[stmt.Function] = csName;
        return csName;
    }

    internal void RecordResolvedCallTarget(CallExpr call, FunctionDecl fn) => ResolvedCallTargets[call] = fn;
    public FunctionMangleInfo? GetFunctionMangleInfo(FunctionDecl fn) => _functionMangleInfos.GetValueOrDefault(fn);
    public string? GetLocalFunctionCsName(FunctionDecl fn) => _localFunctionCsNames.GetValueOrDefault(fn);
    internal void RecordExprType(Expr expr, ShardType type) => ExprTypes[expr] = type;
    internal void RecordPatternType(Pattern pat, ShardType type) => PatternTypes[pat] = type;
    internal void RecordIsPatternBindings(IsExpr isExpr, IReadOnlyList<(string Name, ShardType Type)> bindings) => IsPatternBindings[isExpr] = bindings;
    internal void RecordOrElseResolution(OrElseExpr expr, OrElseResolution resolution) => OrElseResolutions[expr] = resolution;
    internal void RecordNarrowedIdentifier(IdentifierExpr id, ShardType narrowedType) => NarrowedIdentifiers[id] = narrowedType;
    internal void RecordStaticCallTypeArgs(StaticAccessExpr sa, IReadOnlyList<ShardType> typeArgs) => StaticCallTypeArgs[sa] = typeArgs;
    internal void RecordCallTypeArgs(CallExpr call, IReadOnlyList<ShardType> typeArgs) => CallTypeArgs[call] = typeArgs;
    internal void RecordEqualityResolution(BinaryExpr bin, EqualityResolution resolution) => EqualityResolutions[bin] = resolution;
    internal void RecordUsedAmbientKey(string key) => UsedAmbientKeys.Add(key);
    internal void RecordResolvedTypeRef(TypeRef typeRef, string canonicalName) => _resolvedTypeRefs[typeRef] = canonicalName;
    internal void RecordResolvedExprSymbol(Expr expr, string canonicalSymbol) => _resolvedExprSymbols[expr] = canonicalSymbol;
    internal void RecordResolvedUsedLibraryKey(Expr expr, string libraryKey) => _resolvedUsedLibraryKeys[expr] = libraryKey;

    public string ResolveTypeRefName(TypeRef typeRef) =>
        _resolvedTypeRefs.TryGetValue(typeRef, out var resolved)
            ? (typeRef.Namespace is null ? NumericTypes.Canonicalize(resolved) : resolved)
            : (typeRef.Namespace is not null
                ? ModulePathHelper.CanonicalName(typeRef.Namespace, typeRef.Name)
                : NumericTypes.Canonicalize(typeRef.Name));

    public string? GetResolvedExprSymbol(Expr expr) => _resolvedExprSymbols.GetValueOrDefault(expr);
    public string? GetResolvedUsedLibraryKey(Expr expr) => _resolvedUsedLibraryKeys.GetValueOrDefault(expr);

    public string GetCanonicalKey(TopLevelDecl decl)
    {
        if (_declCanonicalKeys.TryGetValue(decl, out var key))
            return key;

        return decl switch
        {
            InterfaceDecl i => i.Name,
            LibraryDecl l => LibraryKey(l),
            DataDecl d => d.Name,
            EnumDecl en => en.Name,
            UnionDecl u => u.Name,
            TypeAliasDecl ta => ta.Name,
            ErrorDecl e => e.Name,
            FunctionDecl f => f.Name,
            ImplementationDecl impl => ImplKey(impl.Name, ResolveTypeRefName(impl.InterfaceType)),
            _ => ""
        };
    }

    internal UnitImportScope? GetUnitScope(CompilationUnit unit) => _unitScopes.GetValueOrDefault(unit);

    public void Register(CompilationUnit unit)
    {
        _registeredUnits.Add(unit);
        var entry = new UnitSymbolEntry(unit);
        _unitEntries[unit] = entry;
        foreach (var decl in unit.Declarations)
            RegisterDeclaration(unit, entry, decl);
    }

    private void RegisterDeclaration(CompilationUnit unit, UnitSymbolEntry entry, TopLevelDecl decl)
    {
        string ns = entry.Namespace;
        switch (decl)
        {
            case InterfaceDecl iface:
            {
                string key = ModulePathHelper.CanonicalName(ns, iface.Name);
                Interfaces[key] = iface;
                _declCanonicalKeys[iface] = key;
                entry.Interfaces[iface.Name] = key;
                if (iface.IsLibrary)
                    entry.LibraryInterfaces[iface.Name] = key;
                break;
            }
            case LibraryDecl lib:
                RegisterLibrary(entry, ns, lib);
                break;
            case DataDecl data:
            {
                string key = ModulePathHelper.CanonicalName(ns, data.Name);
                DataTypes[key] = data;
                _declCanonicalKeys[data] = key;
                entry.DataTypes[data.Name] = key;
                break;
            }
            case EnumDecl enumDecl:
            {
                string key = ModulePathHelper.CanonicalName(ns, enumDecl.Name);
                Enums[key] = enumDecl;
                _declCanonicalKeys[enumDecl] = key;
                entry.Enums[enumDecl.Name] = key;
                break;
            }
            case UnionDecl unionDecl:
            {
                string key = ModulePathHelper.CanonicalName(ns, unionDecl.Name);
                Unions[key] = unionDecl;
                _declCanonicalKeys[unionDecl] = key;
                entry.Unions[unionDecl.Name] = key;
                break;
            }
            case TypeAliasDecl aliasDecl:
            {
                string key = ModulePathHelper.CanonicalName(ns, aliasDecl.Name);
                TypeAliases[key] = aliasDecl;
                _declCanonicalKeys[aliasDecl] = key;
                entry.TypeAliases[aliasDecl.Name] = key;
                break;
            }
            case ErrorDecl err:
            {
                string key = ModulePathHelper.CanonicalName(ns, err.Name);
                Errors[key] = err;
                _declCanonicalKeys[err] = key;
                entry.Errors[err.Name] = key;
                break;
            }
            case FunctionDecl fn:
                RegisterFunction(entry, ns, fn);
                break;
            case ImplementationDecl impl:
            {
                string implOwner = ModulePathHelper.CanonicalName(ns, impl.Name);
                string ifaceKey = ModulePathHelper.CanonicalName(ns, impl.InterfaceType.Name);
                string key = ImplKey(implOwner, ifaceKey);
                _implementationsByKey[(implOwner, ifaceKey)] = impl;
                Implementations[key] = impl;
                _declCanonicalKeys[impl] = key;
                break;
            }
            case TestDecl testDecl:
                Tests.Add(new RegisteredTest(unit, testDecl));
                break;
        }
    }

    private void RegisterLibrary(UnitSymbolEntry entry, string ns, LibraryDecl lib)
    {
        string libOwner = ModulePathHelper.CanonicalName(ns, lib.Name);
        if (lib.InterfaceType is { } libIface)
        {
            string ifaceKey = ModulePathHelper.CanonicalName(ns, libIface.Name);
            string key = ImplKey(libOwner, ifaceKey);
            Libraries[key] = lib;
            _librariesByKey[(libOwner, ifaceKey)] = lib;
            _declCanonicalKeys[lib] = key;
            return;
        }

        Libraries[libOwner] = lib;
        _declCanonicalKeys[lib] = libOwner;
        entry.StandaloneLibraries[lib.Name] = libOwner;
    }

    private void RegisterFunction(UnitSymbolEntry entry, string ns, FunctionDecl fn)
    {
        string key = ModulePathHelper.CanonicalName(ns, fn.Name);
        Functions.TryAdd(key, fn);
        if (!_functionOverloadsMutable.TryGetValue(key, out var list))
        {
            list = [];
            _functionOverloadsMutable[key] = list;
            FunctionOverloads[key] = list;
        }
        list.Add(fn);
        _declCanonicalKeys[fn] = key;
        entry.Functions[fn.Name] = key;
    }

    internal void PrepareUnitsForAnalysis(IReadOnlyList<CompilationUnit> activeUnits, DiagnosticSink diagnostics) =>
        _preparation.Prepare(activeUnits, diagnostics);

    public bool IsKnownType(string typeName) =>
        Primitives.Contains(typeName)
        || typeName is "StringCursor" or "std/string#StringCursor"
        || Interfaces.ContainsKey(typeName)
        || DataTypes.ContainsKey(typeName)
        || Enums.ContainsKey(typeName)
        || Unions.ContainsKey(typeName)
        || TypeAliases.ContainsKey(typeName)
        || Errors.ContainsKey(typeName)
        || TryFindImplementation(typeName, out _);

    public bool IsLibrary(string name) =>
        Libraries.ContainsKey(name)
        || (TryParseImplKey(name, out var libKey) && _librariesByKey.ContainsKey(libKey))
        || (Interfaces.TryGetValue(name, out var iface) && iface.IsLibrary);

    public string? GetImplementationInterface(string typeName) =>
        TryFindImplementation(typeName, out var impl) && impl is not null ? ResolveTypeRefName(impl.InterfaceType) : null;

    // Returns the interface itself and all transitive base interfaces in breadth-first order.
    public IEnumerable<string> GetInterfaceClosure(string interfaceName) =>
        _hierarchy.GetInterfaceClosure(interfaceName);

    // Leaf interfaces in the closure that have no base interfaces of their own.
    public IEnumerable<string> GetAtomicParts(string interfaceName) =>
        _hierarchy.GetAtomicParts(interfaceName);

    public bool CanCastUp(string sourceType, string targetType) =>
        _hierarchy.CanCastUp(sourceType, targetType);

    public IEnumerable<FunctionDecl> GetAllInterfaceMethods(string interfaceName) =>
        _hierarchy.GetAllInterfaceMethods(interfaceName);

    public IEnumerable<FieldDecl> GetAllInterfaceFields(string interfaceName) =>
        _hierarchy.GetAllInterfaceFields(interfaceName);

    public FieldDecl? FindField(string typeName, string fieldName) =>
        _hierarchy.FindField(typeName, fieldName);

    public FunctionDecl? FindMethod(string typeName, string methodName) =>
        GetMethodOverloads(typeName, methodName).FirstOrDefault();

    public IReadOnlyList<FunctionDecl> GetMethodOverloads(string typeName, string methodName) =>
        _hierarchy.GetMethodOverloads(typeName, methodName);

    public IReadOnlyList<FunctionDecl> GetLibraryMethodOverloads(LibraryDecl lib, string methodName) =>
        _hierarchy.GetLibraryMethodOverloads(lib, methodName);

    public string? ResolveMemberType(string typeName, string memberName) =>
        _hierarchy.ResolveMemberType(typeName, memberName);
}
