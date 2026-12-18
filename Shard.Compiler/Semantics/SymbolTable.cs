using Shard.Compiler.Ast;

namespace Shard.Compiler.Semantics;

public sealed class SymbolTable : ISymbolTable
{
    private readonly Dictionary<(string ImplName, string IfaceName), ImplementationDecl> _implementationsByKey = new();
    private readonly Dictionary<(string LibName, string IfaceName), LibraryDecl> _librariesByKey = new();
    private readonly List<CompilationUnit> _registeredUnits = [];
    private readonly Dictionary<CompilationUnit, UnitSymbolEntry> _unitEntries = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<CompilationUnit, UnitImportScope> _unitScopes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TypeRef, string> _resolvedTypeRefs = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Expr, string> _resolvedExprSymbols = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TopLevelDecl, string> _declCanonicalKeys = new(ReferenceEqualityComparer.Instance);
    private int _localFunctionCounter;

    public Dictionary<string, InterfaceDecl> Interfaces { get; } = new();
    public Dictionary<string, LibraryDecl> Libraries { get; } = new();
    public Dictionary<string, DataDecl> DataTypes { get; } = new();
    public Dictionary<string, FunctionDecl> Functions { get; } = new();
    public Dictionary<string, ImplementationDecl> Implementations { get; } = new();
    public Dictionary<string, ErrorDecl> Errors { get; } = new();
    public Dictionary<Expr, ShardType> ExprTypes { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<OrElseExpr, OrElseResolution> OrElseResolutions { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<IdentifierExpr, ShardType> NarrowedIdentifiers { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<StaticAccessExpr, IReadOnlyList<ShardType>> StaticCallTypeArgs { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<CallExpr, IReadOnlyList<ShardType>> CallTypeArgs { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<BinaryExpr, EqualityResolution> EqualityResolutions { get; } = new(ReferenceEqualityComparer.Instance);
    public HashSet<string> UsedAmbientKeys { get; } = new();
    public List<RegisteredTest> Tests { get; } = [];
    public Dictionary<LocalFunctionStmt, string> LocalFunctionNames { get; } = new(ReferenceEqualityComparer.Instance);

    IReadOnlyDictionary<string, InterfaceDecl> ISymbolTable.Interfaces => Interfaces;
    IReadOnlyDictionary<string, LibraryDecl> ISymbolTable.Libraries => Libraries;
    IReadOnlyDictionary<string, DataDecl> ISymbolTable.DataTypes => DataTypes;
    IReadOnlyDictionary<string, FunctionDecl> ISymbolTable.Functions => Functions;
    IReadOnlyDictionary<string, ImplementationDecl> ISymbolTable.Implementations => Implementations;
    IReadOnlyDictionary<string, ErrorDecl> ISymbolTable.Errors => Errors;
    IReadOnlyDictionary<Expr, ShardType> ISymbolTable.ExprTypes => ExprTypes;
    IReadOnlyDictionary<OrElseExpr, OrElseResolution> ISymbolTable.OrElseResolutions => OrElseResolutions;
    IReadOnlyDictionary<IdentifierExpr, ShardType> ISymbolTable.NarrowedIdentifiers => NarrowedIdentifiers;
    IReadOnlyDictionary<StaticAccessExpr, IReadOnlyList<ShardType>> ISymbolTable.StaticCallTypeArgs => StaticCallTypeArgs;
    IReadOnlyDictionary<CallExpr, IReadOnlyList<ShardType>> ISymbolTable.CallTypeArgs => CallTypeArgs;
    IReadOnlyDictionary<BinaryExpr, EqualityResolution> ISymbolTable.EqualityResolutions => EqualityResolutions;
    IReadOnlySet<string> ISymbolTable.UsedAmbientKeys => UsedAmbientKeys;
    IReadOnlyList<RegisteredTest> ISymbolTable.Tests => Tests;
    IReadOnlyDictionary<LocalFunctionStmt, string> ISymbolTable.LocalFunctionNames => LocalFunctionNames;

    private static readonly HashSet<string> Primitives = ["int", "double", "string", "bool", "char", "void"];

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

    internal bool TryGetImplementation(string implName, string ifaceName, out ImplementationDecl? impl) =>
        _implementationsByKey.TryGetValue((implName, ifaceName), out impl);

    internal void ClearSemanticResolutions()
    {
        ExprTypes.Clear();
        OrElseResolutions.Clear();
        NarrowedIdentifiers.Clear();
        StaticCallTypeArgs.Clear();
        CallTypeArgs.Clear();
        EqualityResolutions.Clear();
        UsedAmbientKeys.Clear();
        LocalFunctionNames.Clear();
        _localFunctionCounter = 0;
        _resolvedExprSymbols.Clear();
    }

    internal string RegisterLocalFunctionName(LocalFunctionStmt stmt)
    {
        string csName = $"__local_{stmt.Function.Name}_{++_localFunctionCounter}";
        LocalFunctionNames[stmt] = csName;
        return csName;
    }

    internal void RecordExprType(Expr expr, ShardType type) => ExprTypes[expr] = type;

    internal void RecordOrElseResolution(OrElseExpr expr, OrElseResolution resolution) => OrElseResolutions[expr] = resolution;

    internal void RecordNarrowedIdentifier(IdentifierExpr id, ShardType narrowedType) => NarrowedIdentifiers[id] = narrowedType;

    internal void RecordStaticCallTypeArgs(StaticAccessExpr sa, IReadOnlyList<ShardType> typeArgs) => StaticCallTypeArgs[sa] = typeArgs;

    internal void RecordCallTypeArgs(CallExpr call, IReadOnlyList<ShardType> typeArgs) => CallTypeArgs[call] = typeArgs;

    internal void RecordEqualityResolution(BinaryExpr bin, EqualityResolution resolution) => EqualityResolutions[bin] = resolution;

    internal void RecordUsedAmbientKey(string key) => UsedAmbientKeys.Add(key);

    internal void RecordResolvedTypeRef(TypeRef typeRef, string canonicalName) => _resolvedTypeRefs[typeRef] = canonicalName;

    internal void RecordResolvedExprSymbol(Expr expr, string canonicalSymbol) => _resolvedExprSymbols[expr] = canonicalSymbol;

    public string ResolveTypeRefName(TypeRef typeRef) =>
        _resolvedTypeRefs.TryGetValue(typeRef, out var resolved)
            ? resolved
            : (typeRef.Namespace is not null ? ModulePathHelper.CanonicalName(typeRef.Namespace, typeRef.Name) : typeRef.Name);

    public string? GetResolvedExprSymbol(Expr expr) => _resolvedExprSymbols.GetValueOrDefault(expr);

    public string GetCanonicalKey(TopLevelDecl decl)
    {
        if (_declCanonicalKeys.TryGetValue(decl, out var key))
            return key;

        return decl switch
        {
            InterfaceDecl i => i.Name,
            LibraryDecl l => LibraryKey(l),
            DataDecl d => d.Name,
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
        string ns = entry.Namespace;

        foreach (var decl in unit.Declarations)
        {
            switch (decl)
            {
                case InterfaceDecl iface:
                {
                    string key = ModulePathHelper.CanonicalName(ns, iface.Name);
                    Interfaces[key] = iface;
                    _declCanonicalKeys[iface] = key;
                    entry.Interfaces[iface.Name] = key;
                    break;
                }
                case LibraryDecl lib:
                {
                    string libOwner = ModulePathHelper.CanonicalName(ns, lib.Name);
                    if (lib.InterfaceType is { } libIface)
                    {
                        string ifaceKey = ModulePathHelper.CanonicalName(ns, libIface.Name);
                        string key = ImplKey(libOwner, ifaceKey);
                        Libraries[key] = lib;
                        _librariesByKey[(libOwner, ifaceKey)] = lib;
                        _declCanonicalKeys[lib] = key;
                    }
                    else
                    {
                        Libraries[libOwner] = lib;
                        _declCanonicalKeys[lib] = libOwner;
                        entry.StandaloneLibraries[lib.Name] = libOwner;
                    }
                    break;
                }
                case DataDecl data:
                {
                    string key = ModulePathHelper.CanonicalName(ns, data.Name);
                    DataTypes[key] = data;
                    _declCanonicalKeys[data] = key;
                    entry.DataTypes[data.Name] = key;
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
                {
                    string key = ModulePathHelper.CanonicalName(ns, fn.Name);
                    Functions[key] = fn;
                    _declCanonicalKeys[fn] = key;
                    entry.Functions[fn.Name] = key;
                    break;
                }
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
                {
                    Tests.Add(new RegisteredTest(unit, testDecl));
                    break;
                }
            }
        }
    }

    internal void PrepareUnitsForAnalysis(IReadOnlyList<CompilationUnit> activeUnits, DiagnosticSink diagnostics)
    {
        var activeSet = new HashSet<CompilationUnit>(activeUnits, ReferenceEqualityComparer.Instance);
        var registry = new ModuleRegistry();

        foreach (var unit in _registeredUnits)
        {
            var entry = _unitEntries[unit];
            entry.Implementations.Clear();
            entry.InterfaceLibraries.Clear();
            registry.ByFile[entry.FileModulePath] = entry;
            if (!registry.ByNamespace.TryGetValue(entry.Namespace, out var nsList))
            {
                nsList = [];
                registry.ByNamespace[entry.Namespace] = nsList;
            }
            nsList.Add(entry);
        }

        _unitScopes.Clear();
        foreach (var unit in _registeredUnits)
        {
            var entry = _unitEntries[unit];
            var unitDiag = activeSet.Contains(unit)
                ? diagnostics.ForContext(Path.GetFileName(unit.FilePath))
                : null;
            _unitScopes[unit] = new UnitImportScope(registry, entry, unitDiag);
        }

        CheckSameNamespaceDuplicates(activeSet, diagnostics);

        // Rebuild Implementation and Interface-Library keys with resolved interface names.
        _implementationsByKey.Clear();
        Implementations.Clear();
        _librariesByKey.Clear();
        foreach (var key in Libraries.Where(kv => kv.Value.InterfaceType is not null).Select(kv => kv.Key).ToList())
            Libraries.Remove(key);

        foreach (var unit in _registeredUnits)
        {
            var entry = _unitEntries[unit];
            var scope = _unitScopes[unit];
            string ns = entry.Namespace;

            foreach (var decl in unit.Declarations)
            {
                ResolveDeclarationTypeRefs(decl, scope);

                if (decl is ImplementationDecl impl)
                {
                    string implOwner = ModulePathHelper.CanonicalName(ns, impl.Name);
                    string resolvedIface = ResolveTypeRefName(impl.InterfaceType);
                    string key = ImplKey(implOwner, resolvedIface);
                    _implementationsByKey[(implOwner, resolvedIface)] = impl;
                    Implementations[key] = impl;
                    _declCanonicalKeys[impl] = key;
                    entry.Implementations.Add((impl, impl.Name, key, resolvedIface, impl.InterfaceType.Name));
                }
                else if (decl is LibraryDecl { InterfaceType: not null } lib)
                {
                    string libOwner = ModulePathHelper.CanonicalName(ns, lib.Name);
                    string resolvedIface = ResolveTypeRefName(lib.InterfaceType);
                    string key = ImplKey(libOwner, resolvedIface);
                    _librariesByKey[(libOwner, resolvedIface)] = lib;
                    Libraries[key] = lib;
                    _declCanonicalKeys[lib] = key;
                    entry.InterfaceLibraries.Add((lib, lib.Name, key, resolvedIface, lib.InterfaceType.Name));
                }
            }
        }

        CheckSameNamespaceImplAndLibDuplicates(activeSet, diagnostics);
    }

    private void CheckSameNamespaceDuplicates(HashSet<CompilationUnit> activeSet, DiagnosticSink diagnostics)
    {
        var seenTypesByNs = new Dictionary<(string Ns, string Name), string>();
        var seenFnsByNs = new Dictionary<(string Ns, string Name), string>();
        var seenLibsByNs = new Dictionary<(string Ns, string Name), string>();

        foreach (var unit in _registeredUnits)
        {
            var entry = _unitEntries[unit];
            bool isActive = activeSet.Contains(unit);
            string nsLabel = string.IsNullOrEmpty(entry.Namespace) ? "<root>" : entry.Namespace;
            var unitDiag = isActive ? diagnostics.ForContext(Path.GetFileName(unit.FilePath)) : null;

            foreach (var decl in unit.Declarations)
            {
                switch (decl)
                {
                    case InterfaceDecl i:
                        if (!seenTypesByNs.TryAdd((entry.Namespace, i.Name), entry.FileModulePath))
                            unitDiag?.Error($"Duplicate declaration '{i.Name}' in namespace '{nsLabel}'.");
                        break;
                    case DataDecl d:
                        if (!seenTypesByNs.TryAdd((entry.Namespace, d.Name), entry.FileModulePath))
                            unitDiag?.Error($"Duplicate declaration '{d.Name}' in namespace '{nsLabel}'.");
                        break;
                    case ErrorDecl e:
                        if (!seenTypesByNs.TryAdd((entry.Namespace, e.Name), entry.FileModulePath))
                            unitDiag?.Error($"Duplicate declaration '{e.Name}' in namespace '{nsLabel}'.");
                        break;
                    case FunctionDecl f:
                        if (!seenFnsByNs.TryAdd((entry.Namespace, f.Name), entry.FileModulePath))
                            unitDiag?.Error($"Duplicate function '{f.Name}' in namespace '{nsLabel}'.");
                        break;
                    case LibraryDecl { InterfaceType: null } l:
                        if (!seenLibsByNs.TryAdd((entry.Namespace, l.Name), entry.FileModulePath))
                            unitDiag?.Error($"Duplicate library '{l.Name}' in namespace '{nsLabel}'.");
                        break;
                }
            }
        }
    }

    private void CheckSameNamespaceImplAndLibDuplicates(HashSet<CompilationUnit> activeSet, DiagnosticSink diagnostics)
    {
        var seenImpls = new HashSet<string>(StringComparer.Ordinal);
        var seenLibs = new HashSet<string>(StringComparer.Ordinal);

        foreach (var unit in _registeredUnits)
        {
            var entry = _unitEntries[unit];
            var unitDiag = activeSet.Contains(unit) ? diagnostics.ForContext(Path.GetFileName(unit.FilePath)) : null;
            string nsLabel = string.IsNullOrEmpty(entry.Namespace) ? "<root>" : entry.Namespace;

            foreach (var item in entry.Implementations)
            {
                if (!seenImpls.Add(item.CanonicalKey))
                    unitDiag?.Error($"Duplicate implementation '{item.ShortImplName}:{item.ShortIfaceName}' in namespace '{nsLabel}'.");
            }

            foreach (var item in entry.InterfaceLibraries)
            {
                if (!seenLibs.Add(item.CanonicalKey))
                    unitDiag?.Error($"Duplicate library '{item.ShortLibName}:{item.ShortIfaceName}' in namespace '{nsLabel}'.");
            }
        }
    }

    private void ResolveDeclarationTypeRefs(TopLevelDecl decl, UnitImportScope scope)
    {
        switch (decl)
        {
            case InterfaceDecl iface:
            {
                var tpSet = iface.TypeParams?.Select(t => t.Name).ToHashSet();
                ResolveTypeParamConstraints(iface.TypeParams, scope, tpSet);
                foreach (var baseRef in iface.BaseInterfaces)
                    ResolveTypeRefTree(baseRef, scope, tpSet);
                ResolveMemberTypeRefs(iface.Members, scope, tpSet);
                break;
            }
            case LibraryDecl lib:
            {
                if (lib.InterfaceType is not null)
                    ResolveTypeRefTree(lib.InterfaceType, scope, null);
                ResolveMemberTypeRefs(lib.Members, scope, null);
                break;
            }
            case DataDecl data:
            {
                var tpSet = data.TypeParams?.Select(t => t.Name).ToHashSet();
                ResolveTypeParamConstraints(data.TypeParams, scope, tpSet);
                foreach (var field in data.Fields)
                    ResolveTypeRefTree(field.Type, scope, tpSet);
                break;
            }
            case ErrorDecl err:
            {
                foreach (var variant in err.Variants)
                {
                    foreach (var f in variant.Fields)
                        ResolveTypeRefTree(f.Type, scope, null);
                }
                break;
            }
            case FunctionDecl fn:
            {
                ResolveFunctionTypeRefs(fn, scope, null);
                break;
            }
            case ImplementationDecl impl:
            {
                var tpSet = impl.TypeParams?.Select(t => t.Name).ToHashSet();
                ResolveTypeParamConstraints(impl.TypeParams, scope, tpSet);
                ResolveTypeRefTree(impl.InterfaceType, scope, tpSet);
                foreach (var p in impl.ConstructorParams)
                    ResolveTypeRefTree(p.Type, scope, tpSet);
                foreach (var u in impl.UsesDependencies)
                    ResolveTypeRefTree(u.Type, scope, tpSet);
                ResolveMemberTypeRefs(impl.Members, scope, tpSet);
                break;
            }
        }
    }

    private void ResolveMemberTypeRefs(IReadOnlyList<MemberDecl> members, UnitImportScope scope, HashSet<string>? outerTypeParams)
    {
        foreach (var member in members)
        {
            switch (member)
            {
                case MemberFieldDecl mf:
                    ResolveTypeRefTree(mf.Field.Type, scope, outerTypeParams);
                    break;
                case MemberVarDecl mv when mv.VarDecl.ExplicitType is not null:
                    ResolveTypeRefTree(mv.VarDecl.ExplicitType, scope, outerTypeParams);
                    break;
                case MemberMethodDecl mm:
                    ResolveFunctionTypeRefs(mm.Method, scope, outerTypeParams);
                    break;
                case DelegateMemberDecl dm:
                    ResolveTypeRefTree(dm.InterfaceType, scope, outerTypeParams);
                    break;
            }
        }
    }

    private void ResolveFunctionTypeRefs(FunctionDecl fn, UnitImportScope scope, HashSet<string>? outerTypeParams)
    {
        HashSet<string>? tpSet = outerTypeParams is not null ? new(outerTypeParams) : null;
        if (fn.TypeParams is { Count: > 0 })
        {
            tpSet ??= [];
            foreach (var tp in fn.TypeParams)
                tpSet.Add(tp.Name);
        }

        ResolveTypeParamConstraints(fn.TypeParams, scope, tpSet);
        if (fn.ReturnType is not null)
            ResolveTypeRefTree(fn.ReturnType, scope, tpSet);
        foreach (var p in fn.Parameters)
            ResolveTypeRefTree(p.Type, scope, tpSet);
        foreach (var cap in fn.WithCapabilities)
            ResolveTypeRefTree(cap.Type, scope, tpSet);
    }

    private void ResolveTypeParamConstraints(
        IReadOnlyList<TypeParameter>? typeParams,
        UnitImportScope scope,
        HashSet<string>? tpSet)
    {
        if (typeParams is null)
            return;
        foreach (var tp in typeParams)
        {
            if (tp.Constraint is not null)
                ResolveTypeRefTree(tp.Constraint, scope, tpSet);
        }
    }

    private void ResolveTypeRefTree(TypeRef typeRef, UnitImportScope scope, HashSet<string>? tpSet)
    {
        if (typeRef.IsFunctionType)
        {
            foreach (var p in typeRef.FunctionParamTypes!)
                ResolveTypeRefTree(p, scope, tpSet);
            if (typeRef.FunctionReturnType is not null)
                ResolveTypeRefTree(typeRef.FunctionReturnType, scope, tpSet);
        }
        else if (scope.ResolveTypeRefName(typeRef, null, tpSet) is { } resolved)
        {
            RecordResolvedTypeRef(typeRef, resolved);
        }

        foreach (var arg in typeRef.TypeArgs.OfType<TypeRefArg>())
            ResolveTypeRefTree(arg.Type, scope, tpSet);

        if (typeRef.ErrorType is not null)
            ResolveTypeRefTree(typeRef.ErrorType, scope, tpSet);
    }

    public bool IsKnownType(string typeName) =>
        Primitives.Contains(typeName)
        || Interfaces.ContainsKey(typeName)
        || DataTypes.ContainsKey(typeName)
        || Errors.ContainsKey(typeName)
        || TryFindImplementation(typeName, out _);

    public bool IsLibrary(string name) =>
        Libraries.ContainsKey(name)
        || (TryParseImplKey(name, out var libKey) && _librariesByKey.ContainsKey(libKey))
        || (Interfaces.TryGetValue(name, out var iface) && iface.IsLibrary);

    public string? GetImplementationInterface(string typeName) =>
        TryFindImplementation(typeName, out var impl) && impl is not null ? ResolveTypeRefName(impl.InterfaceType) : null;

    // Returns the interface itself and all transitive base interfaces in breadth-first order.
    public IEnumerable<string> GetInterfaceClosure(string interfaceName)
    {
        var visited = new HashSet<string>();
        var queue = new Queue<string>();
        queue.Enqueue(interfaceName);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!visited.Add(current)) continue;
            yield return current;

            EnqueueBaseInterfaces(current, queue);
        }
    }

    // Leaf interfaces in the closure that have no base interfaces of their own.
    public IEnumerable<string> GetAtomicParts(string interfaceName)
    {
        foreach (var part in GetInterfaceClosure(interfaceName))
        {
            string baseName = StripGenericArgs(part);
            if (Interfaces.TryGetValue(baseName, out var decl) && decl.BaseInterfaces.Count == 0)
                yield return part;
        }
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

    public bool CanCastUp(string sourceType, string targetType)
    {
        if (sourceType == targetType)
            return true;

        string targetBase = StripGenericArgs(targetType);
        if (TryFindImplementation(sourceType, out var impl) && impl is not null)
            return GetInterfaceClosure(ResolveTypeRefName(impl.InterfaceType)).Select(StripGenericArgs).Contains(targetBase);

        if (Interfaces.ContainsKey(sourceType) && Interfaces.ContainsKey(targetBase))
            return GetInterfaceClosure(sourceType).Select(StripGenericArgs).Contains(targetBase);

        return false;
    }

    public IEnumerable<FunctionDecl> GetAllInterfaceMethods(string interfaceName) =>
        GetAllInterfaceMembers(interfaceName, static m => (m as MemberMethodDecl)?.Method, static f => f.Name);

    public IEnumerable<FieldDecl> GetAllInterfaceFields(string interfaceName) =>
        GetAllInterfaceMembers(interfaceName, static m => (m as MemberFieldDecl)?.Field, static f => f.Name);

    public FieldDecl? FindField(string typeName, string fieldName) =>
        FindImplementationOrInterfaceMember(typeName, fieldName, static m => (m as MemberFieldDecl)?.Field, static f => f.Name)
        ?? FindDataField(typeName, fieldName);

    public FunctionDecl? FindMethod(string typeName, string methodName) =>
        typeName == "string"
            ? StringBuiltins.InstanceMethods.GetValueOrDefault(methodName)
            : FindImplementationOrInterfaceMember(typeName, methodName, static m => (m as MemberMethodDecl)?.Method, static f => f.Name);

    public string? ResolveMemberType(string typeName, string memberName)
    {
        if (FindField(typeName, memberName) is { } field)
            return ResolveTypeRefName(field.Type);

        if (FindMethod(typeName, memberName) is { } method)
            return method.ReturnType is not null ? ResolveTypeRefName(method.ReturnType) : "void";

        int dot = typeName.IndexOf('.');
        if (dot > 0 && ((ISymbolTable)this).FindErrorVariantField(typeName[..dot], typeName[(dot + 1)..], memberName) is { } errField)
            return ResolveTypeRefName(errField.Type);

        return null;
    }

    private bool TryFindImplementation(string typeName, out ImplementationDecl? impl)
    {
        if (TryParseImplKey(typeName, out var tupleKey) && _implementationsByKey.TryGetValue(tupleKey, out impl))
            return true;

        return Implementations.TryGetValue(typeName, out impl);
    }

    private void EnqueueBaseInterfaces(string interfaceKey, Queue<string> queue)
    {
        var (baseName, rawArgs) = ParseGenericKey(interfaceKey);
        if (!Interfaces.TryGetValue(baseName, out var decl))
            return;

        Dictionary<string, string>? paramMap = null;
        if (decl.TypeParams is { Count: > 0 } typeParams && rawArgs.Count == typeParams.Count)
        {
            paramMap = new Dictionary<string, string>();
            for (int i = 0; i < typeParams.Count; i++)
                paramMap[typeParams[i].Name] = rawArgs[i];
        }

        foreach (var baseRef in decl.BaseInterfaces)
            queue.Enqueue(SubstituteBaseInterfaceKey(baseRef, paramMap));
    }

    private string SubstituteBaseInterfaceKey(TypeRef baseRef, IReadOnlyDictionary<string, string>? paramMap)
    {
        if (paramMap is null || baseRef.TypeArgs.Count == 0)
            return ShardType.CapabilityKey(baseRef, this);

        string resolvedBaseName = ResolveTypeRefName(baseRef);
        var formattedArgs = baseRef.TypeArgs
            .OfType<TypeRefArg>()
            .Select(a => SubstituteTypeRefText(a.Type, paramMap))
            .ToList();
        return formattedArgs.Count > 0
            ? $"{resolvedBaseName}<{string.Join(", ", formattedArgs)}>"
            : resolvedBaseName;
    }

    private string SubstituteTypeRefText(TypeRef tr, IReadOnlyDictionary<string, string> paramMap)
    {
        string resolvedName = ResolveTypeRefName(tr);
        if (tr.TypeArgs.Count == 0 && !tr.IsFunctionType && paramMap.TryGetValue(tr.Name, out var bound))
            return tr.IsNullable && !bound.EndsWith('?') ? bound + "?" : bound;

        if (tr.TypeArgs.Count == 0)
            return tr.IsNullable ? resolvedName + "?" : resolvedName;

        var args = tr.TypeArgs.OfType<TypeRefArg>().Select(a => SubstituteTypeRefText(a.Type, paramMap));
        return $"{resolvedName}<{string.Join(", ", args)}>{(tr.IsNullable ? "?" : "")}";
    }

    private IEnumerable<T> GetAllInterfaceMembers<T>(
        string interfaceName,
        Func<MemberDecl, T?> selector,
        Func<T, string> getName) where T : class
    {
        var seen = new HashSet<string>();
        foreach (var ifaceName in GetInterfaceClosure(interfaceName))
        {
            if (!Interfaces.TryGetValue(StripGenericArgs(ifaceName), out var iface))
                continue;

            foreach (var item in SelectUniqueMembers(iface.Members, selector, getName, seen))
                yield return item;
        }
    }

    private static IEnumerable<T> SelectUniqueMembers<T>(
        IEnumerable<MemberDecl> members,
        Func<MemberDecl, T?> selector,
        Func<T, string> getName,
        HashSet<string> seen) where T : class
    {
        foreach (var member in members)
        {
            if (selector(member) is { } item && seen.Add(getName(item)))
                yield return item;
        }
    }

    private T? FindImplementationOrInterfaceMember<T>(
        string typeName,
        string memberName,
        Func<MemberDecl, T?> selector,
        Func<T, string> getName) where T : class
    {
        if (TryFindImplementation(typeName, out var impl) && impl is not null)
        {
            var own = impl.Members
                .Select(selector)
                .FirstOrDefault(item => item is not null && getName(item) == memberName);
            return own ?? FindImplementationOrInterfaceMember(ResolveTypeRefName(impl.InterfaceType), memberName, selector, getName);
        }

        return GetAllInterfaceMembers(typeName, selector, getName)
            .FirstOrDefault(item => getName(item) == memberName);
    }

    private FieldDecl? FindDataField(string typeName, string fieldName) =>
        DataTypes.TryGetValue(typeName, out var data)
            ? data.Fields.FirstOrDefault(f => f.Name == fieldName)
            : null;
}
