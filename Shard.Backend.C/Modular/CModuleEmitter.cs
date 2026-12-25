using System.Text;
using Shard.Backend.C.Ir;
using Shard.Backend.C.Modular.Smeta;
using Shard.Backend.C.Types;
using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C.Modular;

internal sealed record ModuleEmissionResult(
    string CSource,
    IReadOnlyList<SmetaSymbolEntry> Symbols,
    SmetaTypeGraph TypeGraph,
    SmetaLinkMetadata LinkMetadata);

/// <summary>
/// Phase 1 modular emitter: emits a standalone ISO C11 module source file (<c>&lt;ns&gt;.c</c>)
/// referencing <c>shard_rt.h</c>, declaring <c>ShardTypeInfo</c> and <c>VTable</c>s as <c>extern</c>,
/// emitting only the fixed non-generic vtable prefix, using <c>SHARD_RELEASE_GREEN</c> for
/// provably locally-green types, and defining <c>__shard_init_&lt;module&gt;()</c>.
/// </summary>
internal static class CModuleEmitter
{
    public static ModuleEmissionResult Emit(
        string moduleId,
        IrProgram ir,
        ISymbolTable symbols,
        IReadOnlyDictionary<TopLevelDecl, string> declOwners,
        IReadOnlyDictionary<FunctionDecl, string> methodOwners,
        IReadOnlySet<string> externalLocallyGreenTypes,
        IReadOnlyList<CompilationUnit> moduleUnits)
    {
        string modulePrefix = CModularEmissionConfig.ComputeModulePrefix(moduleId);
        string mangledModulePrefix = IrMangler.MangleSegment(modulePrefix);
        var config = new CModularEmissionConfig
        {
            IsModule = true,
            ModuleId = moduleId,
            ModulePrefix = modulePrefix
        };

        var typeGraph = BuildTypeGraphAndLocallyGreen(ir, moduleId, declOwners, externalLocallyGreenTypes, config.LocallyGreenTypes);
        var ctx = ShardCEmitter.CreateEmitterContext(ir, symbols, config);
        var (state, types, ambients, _, _, stmts, impls, adt, _, deepCopy, concurrency, _, bytes, env, net) = ctx;

        var header = new StringBuilder(64 * 1024);
        var bodies = new StringBuilder(64 * 1024);

        header.AppendLine($"/* Shard modular compilation unit: {moduleId} */");
        if (ir.Release)
            header.AppendLine("#define SHARD_BUILD_RELEASE 1");
        header.AppendLine("#include \"shard_rt.h\"");
        header.AppendLine();

        types.EmitForwardTypedefs(header);
        types.EmitAllStructAndVTableDefs(header);

        // Emit extern ShardTypeInfo declarations for ALL heap types referenced in this module,
        // and define sh_drop_ / sh_trace_ (external linkage) ONLY for non-generic types owned by this module.
        EmitModuleTypeInfoAndTraceDrop(header, ir, types, moduleId, declOwners, config);

        // Library static fields: defined if owned by module, extern otherwise.
        EmitModuleLibraryFields(header, state, types, moduleId, declOwners, config);

        // External forward decls for runtime shims, deep copy, concurrency, ambients.
        ShardCEmitter.EmitRuntimeShimForwardDecls(header, ir, symbols, types);
        deepCopy.EmitForwardDecls(header);
        concurrency.EmitForwardDecls(header);
        bytes.EmitForwardDecls(header);
        env.EmitForwardDecls(header);
        net.EmitForwardDecls(header);
        ambients.EmitAllAmbientForwardDecls(header);

        // Forward decls for all impls, lambdas, and functions referenced by this module.
        impls.EmitImplForwardDecls(header);
        impls.EmitLambdaForwardDecls(header);
        ShardCEmitter.EmitFunctionForwardDecls(header, ir, stmts);

        string initSymbol = CModularEmissionConfig.ComputeModuleInitSymbol(moduleId);
        header.AppendLine($"void {initSymbol}(void);");
        header.AppendLine();

        // Emit bodies ONLY for symbols owned by this module (non-generic).
        // Deep-copy and concurrency shims are `static inline` in each module that calls them,
        // so emitting their definitions here avoids `-Wunused-function` / undefined inline errors.
        adt.EmitEnumHelpers(bodies);
        deepCopy.EmitDefinitions(bodies);
        concurrency.EmitShims(bodies, moduleOnly: true);

        bool IsOwnedImpl(IrImplDecl im) =>
            im.TypeArgs.Count == 0
            && (im.SourceDecl is null
                ? im.MangledName.Contains(mangledModulePrefix, StringComparison.Ordinal)
                : declOwners.GetValueOrDefault(im.SourceDecl) == moduleId && im.SourceDecl.TypeParams is null or { Count: 0 });

        bool IsOwnedLambda(IrLambdaDecl lam) =>
            lam.MangledName.Contains(mangledModulePrefix, StringComparison.Ordinal);

        bool IsOwnedFunction(IrFunctionDecl fn)
        {
            if (fn.IsIntrinsic || fn.TypeArgs.Count > 0 || fn.Decl.TypeParams is { Count: > 0 })
                return false;
            if (fn.IsLocalFunction)
                return false;
            if (fn.OwnerLibraryKey is not null)
                return methodOwners.GetValueOrDefault(fn.Decl) == moduleId;
            return declOwners.GetValueOrDefault(fn.Decl) == moduleId;
        }

        bodies.AppendLine("/* === Owned implementation constructors, methods, and accessors === */");
        foreach (var im in ir.Implementations.Where(IsOwnedImpl))
            impls.EmitSingleImpl(bodies, im, skipGenericMethods: true);
        bodies.AppendLine();

        bodies.AppendLine("/* === Owned lambdas === */");
        foreach (var lam in ir.Lambdas.Where(IsOwnedLambda))
            impls.EmitSingleLambda(bodies, lam);
        bodies.AppendLine();

        bodies.AppendLine("/* === Owned functions and library methods === */");
        foreach (var fn in ir.Functions.Where(IsOwnedFunction))
            stmts.EmitFunctionBody(bodies, fn);

        stmts.EmitStaticInit(bodies, initSymbol, lib => declOwners.GetValueOrDefault(lib.Decl) == moduleId);

        // Emit extern declarations for any generic vcall trampolines used by this module.
        if (config.GenericVcalls.Count > 0)
        {
            header.AppendLine("/* === Generic interface vcall trampolines (defined in __shard_link.c) === */");
            foreach (var tr in config.GenericVcalls.Values.OrderBy(v => v.Name, StringComparer.Ordinal))
            {
                var sig = new List<string> { $"{tr.InterfaceMangledName} sh_iface" };
                foreach (var p in tr.Parameters)
                    sig.Add($"{types.CType(p.Type)} {p.MangledName}");
                foreach (var c in tr.CapParams)
                    sig.Add($"{types.CType(c.InterfaceType)} {c.MangledName}");
                if (tr.UsesCompiler)
                {
                    sig.Add("const char* const* sh_arg_names");
                    sig.Add("const char* const* sh_arg_exprs");
                    sig.Add("int64_t sh_arg_count");
                }
                header.AppendLine($"extern {types.CReturnType(tr.ReturnType)} {tr.Name}({string.Join(", ", sig)});");
            }
            header.AppendLine();
        }

        string cSource = ShardCEmitter.AssembleFinalSource(header, bodies, state, isStaticLiterals: true);

        var smetaSymbols = BuildSymbolEntries(ir, moduleId, declOwners, methodOwners);
        var linkMeta = BuildLinkMetadata(ir, symbols, moduleId, declOwners, moduleUnits, initSymbol, config);
        return new ModuleEmissionResult(cSource, smetaSymbols, typeGraph, linkMeta);
    }

    private static void EmitModuleTypeInfoAndTraceDrop(
        StringBuilder sb,
        IrProgram ir,
        CTypeEmitter types,
        string moduleId,
        IReadOnlyDictionary<TopLevelDecl, string> declOwners,
        CModularEmissionConfig config)
    {
        sb.AppendLine("/* === Extern ShardTypeInfo + owned trace_fn / drop_fn === */");
        foreach (var d in ir.DataTypes)
        {
            sb.AppendLine($"extern const ShardTypeInfo {types.TypeInfoName(d.MangledName)};");
            if (d.TypeArgs.Count == 0 && declOwners.GetValueOrDefault(d.Decl) == moduleId)
                types.EmitModularOwnedTraceDrop(sb, d.MangledName, emitTrace: !config.LocallyGreenTypes.Contains(d.MangledName), d.Fields.Select(f => (f.MangledName, f.Type)).ToList());
        }

        foreach (var u in ir.Unions.Where(u => u.IsHeap))
        {
            sb.AppendLine($"extern const ShardTypeInfo {types.TypeInfoName(u.MangledName)};");
            if (u.TypeArgs.Count == 0 && declOwners.GetValueOrDefault(u.Decl) == moduleId)
                types.EmitModularUnionTraceDrop(sb, u, emitTrace: !config.LocallyGreenTypes.Contains(u.MangledName));
        }

        foreach (var arr in ir.RawArrays)
            sb.AppendLine($"extern const ShardTypeInfo {types.TypeInfoName(arr.MangledName)};");

        foreach (var im in ir.Implementations.Where(i => !(i.IsScoped && i.IsAnonymous)))
        {
            sb.AppendLine($"extern const ShardTypeInfo {types.TypeInfoName(im.MangledName)};");
            bool owned = im.TypeArgs.Count == 0 && (im.SourceDecl is null
                ? im.MangledName.Contains(IrMangler.MangleSegment(config.ModulePrefix), StringComparison.Ordinal)
                : declOwners.GetValueOrDefault(im.SourceDecl) == moduleId && im.SourceDecl.TypeParams is null or { Count: 0 });
            if (owned)
                types.EmitModularOwnedTraceDrop(sb, im.MangledName, emitTrace: !config.LocallyGreenTypes.Contains(im.MangledName), CRcAndGcEmitter.GetImplGcFields(im));
        }

        foreach (var lam in ir.Lambdas.Where(l => !l.IsScoped))
        {
            sb.AppendLine($"extern const ShardTypeInfo {types.TypeInfoName(lam.MangledName)};");
            if (lam.MangledName.Contains(IrMangler.MangleSegment(config.ModulePrefix), StringComparison.Ordinal))
            {
                types.EmitModularOwnedTraceDrop(
                    sb,
                    lam.MangledName,
                    emitTrace: !config.LocallyGreenTypes.Contains(lam.MangledName),
                    lam.CapturedVars.Where(c => !c.ByRef).Select(c => (c.FieldName, c.Type)).ToList());
            }
        }
        sb.AppendLine();
    }

    private static void EmitModuleLibraryFields(
        StringBuilder sb,
        CEmissionState state,
        CTypeEmitter types,
        string moduleId,
        IReadOnlyDictionary<TopLevelDecl, string> declOwners,
        CModularEmissionConfig config)
    {
        bool any = false;
        foreach (var lib in state.Ir.Libraries)
        {
            bool owned = declOwners.GetValueOrDefault(lib.Decl) == moduleId;
            foreach (var f in lib.StaticFields)
            {
                if (!any)
                {
                    sb.AppendLine("/* === Library static fields === */");
                    any = true;
                }
                string cName = state.GetStaticFieldCName(lib, f);
                if (owned)
                {
                    sb.AppendLine($"{types.CType(f.Type)} {cName} = {types.ZeroExpr(f.Type)};");
                    config.RecordedLibFields.Add(cName);
                }
                else
                {
                    sb.AppendLine($"extern {types.CType(f.Type)} {cName};");
                }
            }
        }
        if (any)
            sb.AppendLine();
    }

    private static SmetaTypeGraph BuildTypeGraphAndLocallyGreen(
        IrProgram ir,
        string moduleId,
        IReadOnlyDictionary<TopLevelDecl, string> declOwners,
        IReadOnlySet<string> externalLocallyGreenTypes,
        HashSet<string> locallyGreenOut)
    {
        var nodes = new List<SmetaTypeNode>();
        var rawEdges = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var hasDynamicRef = new HashSet<string>(StringComparer.Ordinal);
        var ownedMangled = new HashSet<string>(StringComparer.Ordinal);
        string mangledPrefix = IrMangler.MangleSegment(CModularEmissionConfig.ComputeModulePrefix(moduleId));

        void CollectEdges(IrType type, HashSet<string> edges, ref bool dynamicRef)
        {
            switch (type)
            {
                case IrInterfaceType:
                    dynamicRef = true;
                    edges.Add(type.MangledName);
                    break;
                case IrFunctionType { IsScoped: false }:
                    dynamicRef = true;
                    edges.Add(type.MangledName);
                    break;
                case IrDataType or IrImplType or IrRawArrayType or IrUnionType { IsHeap: true }:
                    edges.Add(type.MangledName);
                    break;
                case IrUnionType { IsHeap: false } fu:
                    if (ir.FindUnion(fu.CanonicalKey) is { } ud)
                        foreach (var v in ud.Variants)
                            foreach (var f in v.Fields)
                                CollectEdges(f.Type, edges, ref dynamicRef);
                    break;
                case IrErrorFamilyType ef:
                    if (ir.FindError(ef.BaseCanonicalKey) is { } ed)
                        foreach (var v in ed.Variants)
                            foreach (var f in v.Fields)
                                CollectEdges(f.Type, edges, ref dynamicRef);
                    break;
                case IrOptionType opt:
                    CollectEdges(opt.InnerType, edges, ref dynamicRef);
                    break;
                case IrResultType res:
                    CollectEdges(res.ValueType, edges, ref dynamicRef);
                    CollectEdges(res.ErrorType, edges, ref dynamicRef);
                    break;
            }
        }

        void AddNode(string mangled, string canonical, string display, bool isHeap, bool isOwned, IEnumerable<IrType> fieldTypes)
        {
            var edges = new HashSet<string>(StringComparer.Ordinal);
            bool dyn = false;
            foreach (var ft in fieldTypes)
                CollectEdges(ft, edges, ref dyn);
            rawEdges[mangled] = edges;
            if (dyn) hasDynamicRef.Add(mangled);
            if (isOwned) ownedMangled.Add(mangled);
        }

        foreach (var d in ir.DataTypes.Where(d => d.TypeArgs.Count == 0 && declOwners.GetValueOrDefault(d.Decl) == moduleId))
            AddNode(d.MangledName, d.CanonicalKey, d.DisplayName, isHeap: true, isOwned: true, d.Fields.Select(f => f.Type));
        foreach (var u in ir.Unions.Where(u => u.IsHeap && u.TypeArgs.Count == 0 && declOwners.GetValueOrDefault(u.Decl) == moduleId))
            AddNode(u.MangledName, u.CanonicalKey, u.DisplayName, isHeap: true, isOwned: true, u.Variants.SelectMany(v => v.Fields.Select(f => f.Type)));
        foreach (var im in ir.Implementations.Where(i => !(i.IsScoped && i.IsAnonymous) && i.TypeArgs.Count == 0))
        {
            bool owned = im.SourceDecl is null
                ? im.MangledName.Contains(mangledPrefix, StringComparison.Ordinal)
                : declOwners.GetValueOrDefault(im.SourceDecl) == moduleId && im.SourceDecl.TypeParams is null or { Count: 0 };
            if (!owned) continue;
            var fTypes = CRcAndGcEmitter.GetImplGcFields(im).Select(x => x.Type);
            AddNode(im.MangledName, im.CanonicalKey, im.DisplayName, isHeap: true, isOwned: true, fTypes);
        }
        foreach (var lam in ir.Lambdas.Where(l => !l.IsScoped && l.MangledName.Contains(mangledPrefix, StringComparison.Ordinal)))
            AddNode(lam.MangledName, lam.MangledName, lam.MangledName, isHeap: true, isOwned: true, lam.CapturedVars.Where(c => !c.ByRef).Select(c => c.Type));

        // Conservative locally_green fixed point: no interface/closure refs, not locally cyclic,
        // and every referenced heap type is also locally_green (owned or from deps).
        var green = new HashSet<string>(ownedMangled.Where(m => !hasDynamicRef.Contains(m) && !ir.IsCyclic(m)), StringComparer.Ordinal);
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (var m in green.ToList())
            {
                if (!rawEdges.TryGetValue(m, out var edges)) continue;
                if (edges.Any(e => !green.Contains(e) && !externalLocallyGreenTypes.Contains(e)))
                {
                    green.Remove(m);
                    changed = true;
                }
            }
        }

        locallyGreenOut.Clear();
        foreach (var g in green)
            locallyGreenOut.Add(g);

        foreach (var d in ir.DataTypes.Where(d => d.TypeArgs.Count == 0 && declOwners.GetValueOrDefault(d.Decl) == moduleId))
            nodes.Add(new SmetaTypeNode(d.MangledName, d.CanonicalKey, d.DisplayName, green.Contains(d.MangledName), true, rawEdges[d.MangledName].OrderBy(x => x, StringComparer.Ordinal).ToList()));
        foreach (var u in ir.Unions.Where(u => u.IsHeap && u.TypeArgs.Count == 0 && declOwners.GetValueOrDefault(u.Decl) == moduleId))
            nodes.Add(new SmetaTypeNode(u.MangledName, u.CanonicalKey, u.DisplayName, green.Contains(u.MangledName), true, rawEdges[u.MangledName].OrderBy(x => x, StringComparer.Ordinal).ToList()));
        foreach (var im in ir.Implementations.Where(i => !(i.IsScoped && i.IsAnonymous) && ownedMangled.Contains(i.MangledName)))
            nodes.Add(new SmetaTypeNode(im.MangledName, im.CanonicalKey, im.DisplayName, green.Contains(im.MangledName), true, rawEdges[im.MangledName].OrderBy(x => x, StringComparer.Ordinal).ToList()));
        foreach (var lam in ir.Lambdas.Where(l => !l.IsScoped && ownedMangled.Contains(l.MangledName)))
            nodes.Add(new SmetaTypeNode(lam.MangledName, lam.MangledName, lam.MangledName, green.Contains(lam.MangledName), true, rawEdges[lam.MangledName].OrderBy(x => x, StringComparer.Ordinal).ToList()));

        var implEdges = new List<SmetaImplEdge>();
        foreach (var im in ir.Implementations)
        {
            bool owned = im.TypeArgs.Count == 0 && (im.SourceDecl is null
                ? im.MangledName.Contains(mangledPrefix, StringComparison.Ordinal)
                : declOwners.GetValueOrDefault(im.SourceDecl) == moduleId && im.SourceDecl.TypeParams is null or { Count: 0 });
            if (owned)
                implEdges.Add(new SmetaImplEdge(im.MangledName, im.CanonicalKey, im.InterfaceKey, im.IsAnonymous, im.IsScoped));
        }

        return new SmetaTypeGraph(nodes, implEdges);
    }

    private static List<SmetaSymbolEntry> BuildSymbolEntries(
        IrProgram ir,
        string moduleId,
        IReadOnlyDictionary<TopLevelDecl, string> declOwners,
        IReadOnlyDictionary<FunctionDecl, string> methodOwners)
    {
        var entries = new List<SmetaSymbolEntry>();
        foreach (var fn in ir.Functions.Where(f => !f.IsLocalFunction && f.TypeArgs.Count == 0 && (f.OwnerLibraryKey is null ? declOwners.GetValueOrDefault(f.Decl) == moduleId : methodOwners.GetValueOrDefault(f.Decl) == moduleId)))
            entries.Add(new SmetaSymbolEntry(fn.CanonicalKey, fn.IsLibraryMethod ? "lib_fun" : "fun", fn.MangledName, fn.Decl.TypeParams is { Count: > 0 }, fn.UsesCompiler, fn.MayPanic));
        foreach (var d in ir.DataTypes.Where(d => d.TypeArgs.Count == 0 && declOwners.GetValueOrDefault(d.Decl) == moduleId))
            entries.Add(new SmetaSymbolEntry(d.CanonicalKey, "data", d.MangledName, d.Decl.TypeParams is { Count: > 0 }, false, false, d.Fields.Any(f => f.IsInner)));
        foreach (var i in ir.Interfaces.Where(i => i.TypeArgs.Count == 0 && declOwners.GetValueOrDefault(i.Decl) == moduleId))
            entries.Add(new SmetaSymbolEntry(i.CanonicalKey, i.IsLibrary ? "library_interface" : "interface", i.MangledName, i.Decl.TypeParams is { Count: > 0 }, i.UsesCompiler, false));
        foreach (var im in ir.Implementations.Where(im => im.SourceDecl is not null && im.TypeArgs.Count == 0 && declOwners.GetValueOrDefault(im.SourceDecl) == moduleId))
            entries.Add(new SmetaSymbolEntry(im.CanonicalKey, "impl", im.MangledName, im.SourceDecl!.TypeParams is { Count: > 0 }, im.UsesCompiler, im.MayPanic));
        return entries;
    }

    private static SmetaLinkMetadata BuildLinkMetadata(
        IrProgram ir,
        ISymbolTable symbols,
        string moduleId,
        IReadOnlyDictionary<TopLevelDecl, string> declOwners,
        IReadOnlyList<CompilationUnit> moduleUnits,
        string initSymbol,
        CModularEmissionConfig config)
    {
        var ownedIfaces = ir.Interfaces
            .Where(i => i.TypeArgs.Count == 0 && declOwners.GetValueOrDefault(i.Decl) == moduleId)
            .Select(i => i.CanonicalKey)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();

        var ownedImpls = ir.Implementations
            .Where(im => im.SourceDecl is not null && im.TypeArgs.Count == 0 && declOwners.GetValueOrDefault(im.SourceDecl) == moduleId)
            .Select(im => im.CanonicalKey)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();

        var reqs = new List<SmetaGenericRequest>();
        foreach (var fn in ir.Functions.Where(f => f.TypeArgs.Count > 0))
        {
            if (fn.OwnerLibraryKey is not null)
                reqs.Add(new SmetaGenericRequest("lib_fun", $"{fn.OwnerLibraryKey}::{fn.Decl.Name}", fn.TypeArgs.Select(a => a.CanonicalKey).ToList()));
            else
                reqs.Add(new SmetaGenericRequest("fun", fn.CanonicalKey, fn.TypeArgs.Select(a => a.CanonicalKey).ToList()));
        }
        foreach (var d in ir.DataTypes.Where(d => d.TypeArgs.Count > 0))
            reqs.Add(new SmetaGenericRequest("data", d.BaseCanonicalKey, d.TypeArgs.Select(a => a.CanonicalKey).ToList()));
        foreach (var u in ir.Unions.Where(u => u.TypeArgs.Count > 0))
            reqs.Add(new SmetaGenericRequest("union", u.BaseCanonicalKey, u.TypeArgs.Select(a => a.CanonicalKey).ToList()));
        foreach (var i in ir.Interfaces)
            reqs.Add(new SmetaGenericRequest("interface", i.BaseCanonicalKey, i.TypeArgs.Select(a => a.CanonicalKey).ToList()));
        foreach (var im in ir.Implementations.Where(im => im.TypeArgs.Count > 0 && im.SourceDecl is not null))
            reqs.Add(new SmetaGenericRequest("impl", im.ImplKey, im.TypeArgs.Select(a => a.CanonicalKey).ToList()));
        foreach (var i in ir.Interfaces)
            foreach (var s in i.GenericSlots)
                reqs.Add(new SmetaGenericRequest("vslot", $"{i.CanonicalKey}::{s.MethodName}", s.MethodTypeArgs.Select(a => a.CanonicalKey).ToList()));

        bool hasMain = false;
        bool mainReturnsInt = false;
        foreach (var unit in moduleUnits)
        {
            var mainFn = unit.Declarations.OfType<FunctionDecl>().FirstOrDefault(f => f.Name == "main");
            if (mainFn is not null)
            {
                hasMain = true;
                mainReturnsInt = mainFn.ReturnType?.Name is "int" or "int64";
            }
        }

        _ = symbols;
        return new SmetaLinkMetadata(
            ownedIfaces,
            ownedImpls,
            initSymbol,
            reqs,
            ir.Ambients.Select(a => a.CapabilityKey).OrderBy(k => k, StringComparer.Ordinal).ToList(),
            RequiresRuntimeShims: ir.Interfaces.Any(i => ModulePathHelper.ShortName(i.BaseCanonicalKey) is "System" or "Console" or "Clock"),
            HasMain: hasMain,
            MainReturnsInt: mainReturnsInt,
            OwnedVTables: config.RecordedVTables,
            OwnedDropTypes: config.EmittedDropTypes.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            OwnedTraceTypes: config.EmittedTraceTypes.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            OwnedLibraryFields: config.RecordedLibFields.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            UsesConcurrency: ir.UsesConcurrency,
            UsesUnwind: ir.UsesUnwind);
    }
}
