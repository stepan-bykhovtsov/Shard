using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Calls;
using Shard.Compiler.Semantics.Capabilities;

namespace Shard.Compiler.Semantics.Symbols;

/// <summary>
/// Prepares registered <see cref="CompilationUnit"/> instances for semantic analysis:
/// builds import scopes, checks namespace collisions, resolves type-ref trees,
/// validates overloads, rebuilds mangling metadata, and resolves top-level <c>use</c> clauses.
/// </summary>
internal sealed class SymbolTablePreparation(
    SymbolTable symbols,
    IReadOnlyList<CompilationUnit> registeredUnits,
    Dictionary<CompilationUnit, UnitSymbolEntry> unitEntries,
    Dictionary<CompilationUnit, UnitImportScope> unitScopes,
    Dictionary<(string ImplName, string IfaceName), ImplementationDecl> implementationsByKey,
    Dictionary<(string LibName, string IfaceName), LibraryDecl> librariesByKey,
    Dictionary<TopLevelDecl, string> declCanonicalKeys,
    Dictionary<string, List<FunctionDecl>> functionOverloads,
    Dictionary<FunctionDecl, FunctionMangleInfo> functionMangleInfos)
{
    public void Prepare(IReadOnlyList<CompilationUnit> activeUnits, DiagnosticSink diagnostics)
    {
        var activeSet = new HashSet<CompilationUnit>(activeUnits, ReferenceEqualityComparer.Instance);
        var registry = BuildModuleRegistry();

        BuildUnitScopes(registry, activeSet, diagnostics);
        CheckSameNamespaceDuplicates(activeSet, diagnostics);
        RebuildCompositeDeclarations();
        CheckSameNamespaceImplAndLibDuplicates(activeSet, diagnostics);
        CheckFunctionOverloadsAndShadowing(activeSet, diagnostics);
        FunctionMangleBuilder.Rebuild(symbols, functionOverloads, functionMangleInfos);
        ResolveTopLevelUses(activeSet, diagnostics);
    }

    private ModuleRegistry BuildModuleRegistry()
    {
        var registry = new ModuleRegistry();
        foreach (var unit in registeredUnits)
        {
            var entry = unitEntries[unit];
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
        return registry;
    }

    private void BuildUnitScopes(ModuleRegistry registry, HashSet<CompilationUnit> activeSet, DiagnosticSink diagnostics)
    {
        unitScopes.Clear();
        foreach (var unit in registeredUnits)
        {
            var entry = unitEntries[unit];
            var unitDiag = activeSet.Contains(unit)
                ? diagnostics.ForContext(Path.GetFileName(unit.FilePath), unit.FilePath)
                : null;
            unitScopes[unit] = new UnitImportScope(registry, entry, unitDiag);
        }
    }

    private void RebuildCompositeDeclarations()
    {
        implementationsByKey.Clear();
        symbols.Implementations.Clear();
        librariesByKey.Clear();
        foreach (var key in symbols.Libraries.Where(kv => kv.Value.InterfaceType is not null).Select(kv => kv.Key).ToList())
            symbols.Libraries.Remove(key);

        foreach (var unit in registeredUnits)
        {
            var entry = unitEntries[unit];
            var scope = unitScopes[unit];
            string ns = entry.Namespace;

            foreach (var decl in unit.Declarations)
            {
                ResolveDeclarationTypeRefs(decl, scope);

                if (decl is ImplementationDecl impl)
                {
                    string implOwner = ModulePathHelper.CanonicalName(ns, impl.Name);
                    string resolvedIface = symbols.ResolveTypeRefName(impl.InterfaceType);
                    string key = SymbolTable.ImplKey(implOwner, resolvedIface);
                    implementationsByKey[(implOwner, resolvedIface)] = impl;
                    symbols.Implementations[key] = impl;
                    declCanonicalKeys[impl] = key;
                    entry.Implementations.Add((impl, impl.Name, key, resolvedIface, impl.InterfaceType.Name));
                }
                else if (decl is LibraryDecl { InterfaceType: not null } lib)
                {
                    string libOwner = ModulePathHelper.CanonicalName(ns, lib.Name);
                    string resolvedIface = symbols.ResolveTypeRefName(lib.InterfaceType);
                    string key = SymbolTable.ImplKey(libOwner, resolvedIface);
                    librariesByKey[(libOwner, resolvedIface)] = lib;
                    symbols.Libraries[key] = lib;
                    declCanonicalKeys[lib] = key;
                    entry.InterfaceLibraries.Add((lib, lib.Name, key, resolvedIface, lib.InterfaceType.Name));
                }
            }
        }
    }

    private void ResolveTopLevelUses(HashSet<CompilationUnit> activeSet, DiagnosticSink diagnostics)
    {
        foreach (var unit in registeredUnits)
        {
            var scope = unitScopes[unit];
            var unitDiag = activeSet.Contains(unit)
                ? diagnostics.ForContext($"{Path.GetFileName(unit.FilePath)} -> use", unit.FilePath)
                : null;

            foreach (var topUse in unit.Declarations.OfType<TopLevelUseDecl>())
            {
                if (unitDiag is not null)
                    unitDiag.CurrentLine = AstSourceMap.GetLine(topUse);
                ResolveSingleTopLevelUse(topUse.Target, scope, unitDiag);
            }
        }
    }

    private void ResolveSingleTopLevelUse(Expr target, UnitImportScope scope, IDiagnosticSink? unitDiag)
    {
        switch (target)
        {
            case IdentifierExpr id:
                ResolveTopLevelSymbolUse(null, id.Name, id.Name, scope, unitDiag);
                break;

            case QualifiedRefExpr qr:
                ResolveTopLevelSymbolUse(qr.Namespace, qr.Name, $"{qr.Namespace}#{qr.Name}", scope, unitDiag);
                break;

            case ImplRefExpr implRef:
                ResolveTopLevelImplUse(implRef, scope, unitDiag);
                break;

            default:
                unitDiag?.Error("Top-level 'use' expects a library ('<Library>' or '<Impl>:<LibraryInterface>').");
                break;
        }
    }

    private void ResolveTopLevelSymbolUse(
        string? qualifier,
        string shortName,
        string displayName,
        UnitImportScope scope,
        IDiagnosticSink? unitDiag)
    {
        string? libKey = scope.ResolveSymbol(qualifier, shortName, SymbolKindFilter.Library, unitDiag);
        if (libKey is not null && symbols.Libraries.ContainsKey(libKey))
        {
            scope.AddUsedLibrary(libKey);
            return;
        }

        if (libKey is not null && symbols.Interfaces.TryGetValue(libKey, out var libIface) && libIface.IsLibrary)
        {
            unitDiag?.Error($"Cannot 'use' library interface '{shortName}' directly at top level; specify '<Name>:{shortName}'.");
            return;
        }

        if (qualifier is null || libKey is not null)
            unitDiag?.Error($"Unknown library '{displayName}' in top-level 'use'.");
    }

    private void ResolveTopLevelImplUse(ImplRefExpr implRef, UnitImportScope scope, IDiagnosticSink? unitDiag)
    {
        string? libKey = scope.ResolveImplKey(
            implRef.Namespace,
            implRef.ImplName,
            implRef.InterfaceType,
            isLibrary: true,
            semanticScope: null,
            unitDiag);
        if (libKey is not null && symbols.Libraries.ContainsKey(libKey))
        {
            if (implRef.TypeArgs is { Count: > 0 } || implRef.InterfaceType.TypeArgs.Count > 0)
                unitDiag?.Error($"Library '{libKey}' cannot take generic type arguments in top-level 'use'.");
            else
                scope.AddUsedLibrary(libKey);
            return;
        }

        unitDiag?.Error($"Unknown library '{SymbolTable.ImplKey(implRef.ImplName, implRef.InterfaceType.Name)}' in top-level 'use'.");
    }

    private void CheckSameNamespaceDuplicates(HashSet<CompilationUnit> activeSet, DiagnosticSink diagnostics)
    {
        var seenTypesByNs = new Dictionary<(string Ns, string Name), string>();
        var seenFnsByNs = new Dictionary<(string Ns, string Name), string>();
        var seenLibsByNs = new Dictionary<(string Ns, string Name), string>();

        foreach (var unit in registeredUnits)
        {
            var entry = unitEntries[unit];
            string nsLabel = string.IsNullOrEmpty(entry.Namespace) ? "<root>" : entry.Namespace;
            var unitDiag = activeSet.Contains(unit) ? diagnostics.ForContext(Path.GetFileName(unit.FilePath), unit.FilePath) : null;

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
                    case EnumDecl en:
                        if (!seenTypesByNs.TryAdd((entry.Namespace, en.Name), entry.FileModulePath))
                            unitDiag?.Error($"Duplicate declaration '{en.Name}' in namespace '{nsLabel}'.");
                        break;
                    case UnionDecl u:
                        if (!seenTypesByNs.TryAdd((entry.Namespace, u.Name), entry.FileModulePath))
                            unitDiag?.Error($"Duplicate declaration '{u.Name}' in namespace '{nsLabel}'.");
                        break;
                    case TypeAliasDecl ta:
                        if (!seenTypesByNs.TryAdd((entry.Namespace, ta.Name), entry.FileModulePath))
                            unitDiag?.Error($"Duplicate declaration '{ta.Name}' in namespace '{nsLabel}'.");
                        break;
                    case ErrorDecl e:
                        if (!seenTypesByNs.TryAdd((entry.Namespace, e.Name), entry.FileModulePath))
                            unitDiag?.Error($"Duplicate declaration '{e.Name}' in namespace '{nsLabel}'.");
                        break;
                    case FunctionDecl f:
                        if (!seenFnsByNs.TryAdd((entry.Namespace, f.Name), entry.FileModulePath)
                            && seenFnsByNs[(entry.Namespace, f.Name)] != entry.FileModulePath)
                        {
                            unitDiag?.Error($"Duplicate function '{f.Name}' in namespace '{nsLabel}'.");
                        }
                        break;
                    case LibraryDecl { InterfaceType: null } l:
                        if (!seenLibsByNs.TryAdd((entry.Namespace, l.Name), entry.FileModulePath))
                            unitDiag?.Error($"Duplicate library '{l.Name}' in namespace '{nsLabel}'.");
                        break;
                }
            }
        }
    }

    private void CheckFunctionOverloadsAndShadowing(HashSet<CompilationUnit> activeSet, DiagnosticSink diagnostics)
    {
        foreach (var unit in registeredUnits)
        {
            var entry = unitEntries[unit];
            var unitDiag = activeSet.Contains(unit) ? diagnostics.ForContext(Path.GetFileName(unit.FilePath), unit.FilePath) : null;
            var scope = new SemanticScope(new CapabilityContainer()) { UnitScope = unitScopes[unit] };
            var seenInUnitByName = new Dictionary<string, List<FunctionDecl>>(StringComparer.Ordinal);
            string ownerDisplay = string.IsNullOrEmpty(entry.Namespace)
                ? $"file '{Path.GetFileName(unit.FilePath)}'"
                : $"namespace '{entry.Namespace}'";

            foreach (var fn in unit.Declarations.OfType<FunctionDecl>())
            {
                if (!seenInUnitByName.TryGetValue(fn.Name, out var earlier))
                {
                    seenInUnitByName[fn.Name] = [fn];
                    continue;
                }

                OverloadResolver.CheckOverloadDuplicateAndShadowing(earlier, fn, ownerDisplay, symbols, scope, unitDiag, out _);
                earlier.Add(fn);
            }
        }
    }

    private void CheckSameNamespaceImplAndLibDuplicates(HashSet<CompilationUnit> activeSet, DiagnosticSink diagnostics)
    {
        var seenImpls = new HashSet<string>(StringComparer.Ordinal);
        var seenLibs = new HashSet<string>(StringComparer.Ordinal);

        foreach (var unit in registeredUnits)
        {
            var entry = unitEntries[unit];
            var unitDiag = activeSet.Contains(unit) ? diagnostics.ForContext(Path.GetFileName(unit.FilePath), unit.FilePath) : null;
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
            case EnumDecl enumDecl:
            {
                if (enumDecl.ValueType is not null)
                    ResolveTypeRefTree(enumDecl.ValueType, scope, null);
                break;
            }
            case UnionDecl unionDecl:
            {
                var tpSet = unionDecl.TypeParams?.Select(t => t.Name).ToHashSet();
                ResolveTypeParamConstraints(unionDecl.TypeParams, scope, tpSet);
                foreach (var variant in unionDecl.Variants)
                {
                    foreach (var f in variant.Fields)
                        ResolveTypeRefTree(f.Type, scope, tpSet);
                }
                break;
            }
            case TypeAliasDecl aliasDecl:
            {
                var tpSet = aliasDecl.TypeParams?.Select(t => t.Name).ToHashSet();
                ResolveTypeParamConstraints(aliasDecl.TypeParams, scope, tpSet);
                ResolveTypeRefTree(aliasDecl.TargetType, scope, tpSet);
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
                ResolveFunctionTypeRefs(fn, scope, null);
                break;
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
            symbols.RecordResolvedTypeRef(typeRef, resolved);
        }

        foreach (var arg in typeRef.TypeArgs.OfType<TypeRefArg>())
            ResolveTypeRefTree(arg.Type, scope, tpSet);

        if (typeRef.ErrorType is not null)
            ResolveTypeRefTree(typeRef.ErrorType, scope, tpSet);
    }
}
