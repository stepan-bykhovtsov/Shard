using System.Text;
using Shard.Backend.C.Ir;
using Shard.Backend.C.Modular.Smeta;
using Shard.Backend.C.Types;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C.Modular;

/// <summary>
/// Phase 2 modular emitter: generates the single whole-program link unit <c>__shard_link.c</c>
/// from merged <c>.smeta</c> manifests (without reading any <c>.shard</c> source files):
/// <list type="bullet">
/// <item><description>Defines <c>const ShardTypeInfo</c> in <c>.rodata</c> using global SCC <c>is_cyclic</c> results.</description></item>
/// <item><description>Defines complete <c>const VTable</c>s with whole-program generic slots appended at the end.</description></item>
/// <item><description>Defines 1-line generic vcall trampolines (<c>shard_vcall_*</c>).</description></item>
/// <item><description>Defines monomorphized generics, ambients, deep-copy helpers, host shims.</description></item>
/// <item><description>Defines <c>__shard_static_init()</c> calling per-module initializers in topological order and <c>int main(void)</c>.</description></item>
/// </list>
/// </summary>
internal static class CLinkUnitEmitter
{
    public static string Emit(
        IrProgram ir,
        ISymbolTable symbols,
        IReadOnlyList<SmetaManifest> orderedManifests,
        IReadOnlyDictionary<Shard.Compiler.Ast.TopLevelDecl, string> declOwners)
    {
        var ownedDropTypes = new HashSet<string>(StringComparer.Ordinal);
        var ownedTraceTypes = new HashSet<string>(StringComparer.Ordinal);
        var ownedLibFields = new HashSet<string>(StringComparer.Ordinal);
        var ownedVTables = new List<SmetaVTableEntry>();
        var nodeMeta = new Dictionary<string, SmetaTypeNode>(StringComparer.Ordinal);

        foreach (var m in orderedManifests)
        {
            if (m.LinkMetadata.OwnedDropTypes is { } drops)
                foreach (var d in drops) ownedDropTypes.Add(d);
            if (m.LinkMetadata.OwnedTraceTypes is { } traces)
                foreach (var t in traces) ownedTraceTypes.Add(t);
            if (m.LinkMetadata.OwnedLibraryFields is { } fields)
                foreach (var f in fields) ownedLibFields.Add(f);
            if (m.LinkMetadata.OwnedVTables is { } vts)
                ownedVTables.AddRange(vts);
            foreach (var n in m.TypeGraph.Nodes)
                nodeMeta[n.MangledName] = n;
        }

        // Merge global SCC / GREEN flags across all .smeta graphs and the monomorphized IR.
        var globalCyclic = ComputeGlobalCyclicSet(ir, orderedManifests);
        foreach (var d in ir.DataTypes) d.IsCyclic = globalCyclic.Contains(d.MangledName);
        foreach (var u in ir.Unions) u.IsCyclic = u.IsHeap && globalCyclic.Contains(u.MangledName);
        foreach (var im in ir.Implementations) im.IsCyclic = !im.IsScoped && globalCyclic.Contains(im.MangledName);
        foreach (var lam in ir.Lambdas) lam.IsCyclic = !lam.IsScoped && globalCyclic.Contains(lam.MangledName);
        foreach (var iface in ir.Interfaces) iface.IsCyclic = globalCyclic.Contains(iface.MangledName);

        // Merge UsesCompiler ABI flags recorded in .smeta for precompiled non-generic impls
        // (their bodies are stripped in .smeta, so Phase 2 propagates UsesCompiler from .smeta metadata).
        SyncExternalUsesCompilerAbi(ir, orderedManifests);

        var config = new CModularEmissionConfig
        {
            IsLinkUnit = true,
            ModuleId = "__shard_link__"
        };
        var ctx = ShardCEmitter.CreateEmitterContext(ir, symbols, config);
        var (state, types, ambients, _, _, stmts, impls, adt, _, deepCopy, concurrency, _, bytes, env, net) = ctx;

        var header = new StringBuilder(64 * 1024);
        var bodies = new StringBuilder(64 * 1024);

        header.AppendLine("/* Shard whole-program link unit (__shard_link.c) */");
        if (ir.Release)
            header.AppendLine("#define SHARD_BUILD_RELEASE 1");
        header.AppendLine("#include \"shard_rt.h\"");
        header.AppendLine();

        // 1. Forward typedefs, complete structs, and FULL vtable structs (generic slots appended at end).
        types.EmitForwardTypedefs(header);
        types.EmitAllStructAndVTableDefs(header);

        // 2. ShardTypeInfo definitions in .rodata (external trace/drop for precompiled types, local for generics).
        EmitLinkTypeInfoDefs(header, ir, types, ownedDropTypes, ownedTraceTypes, nodeMeta, globalCyclic);

        // 3. Library static fields: extern if defined in a module .o, local otherwise (e.g. generic fallback).
        EmitLinkLibraryFields(header, state, types, ownedLibFields);

        // 4. Forward decls for shims, deep copy, concurrency, ambients, impls, lambdas, functions.
        ShardCEmitter.EmitRuntimeShimForwardDecls(header, ir, symbols, types);
        deepCopy.EmitForwardDecls(header);
        concurrency.EmitForwardDecls(header);
        bytes.EmitForwardDecls(header);
        env.EmitForwardDecls(header);
        net.EmitForwardDecls(header);
        ambients.EmitAllAmbientForwardDecls(header);
        impls.EmitImplForwardDecls(header);
        impls.EmitLambdaForwardDecls(header);
        ShardCEmitter.EmitFunctionForwardDecls(header, ir, stmts);

        // Extern declarations for per-module static initializers.
        var initSymbols = orderedManifests
            .Select(m => m.LinkMetadata.LibraryInitSymbol)
            .Where(s => !string.IsNullOrEmpty(s))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        foreach (var sym in initSymbols)
            header.AppendLine($"extern void {sym}(void);");
        header.AppendLine("void __shard_static_init(void);");
        header.AppendLine();

        // 5. Bodies for link-unit-owned entities: enum helpers, deep copy, concurrency, host shims, ambients.
        adt.EmitEnumHelpers(bodies);
        deepCopy.EmitDefinitions(bodies);
        concurrency.EmitShims(bodies);
        bytes.EmitShims(bodies);
        env.EmitShims(bodies);
        net.EmitShims(bodies);
        ShardCEmitter.EmitRuntimeShims(bodies, ir, symbols, types, concurrency, env, net);
        ambients.EmitAllAmbients(bodies);

        // Emit definitions for generic/monomorphized impls (non-generic named impls live in module .o,
        // so emit ONLY their vtable definitions here with generic slots appended at the end!).
        var emittedVTableSymbols = new HashSet<string>(StringComparer.Ordinal);
        bodies.AppendLine("/* === Generic / link-unit implementations and whole-program vtables === */");
        foreach (var im in ir.Implementations)
        {
            bool isPrebuiltNonGeneric = im.TypeArgs.Count == 0
                && im.SourceDecl is not null
                && im.SourceDecl.TypeParams is null or { Count: 0 }
                && ownedDropTypes.Contains(im.MangledName);

            if (!isPrebuiltNonGeneric)
            {
                impls.EmitSingleImpl(bodies, im);
            }
            else
            {
                impls.EmitGenericImplMethods(bodies, im);
                EmitVTableOnlyForPrebuiltImpl(bodies, ir, types, impls, im, emittedVTableSymbols);
            }
        }

        // Emit vtables for precompiled anonymous/module-local impls recorded in .smeta.
        EmitRecordedExternalVTables(bodies, ir, types, ownedVTables, emittedVTableSymbols);
        bodies.AppendLine();

        // Emit generic vcall trampolines for all generic interface slots.
        EmitGenericVcallTrampolines(bodies, ir, types);

        // Emit lambdas belonging to the link unit (i.e. inside monomorphized generic bodies).
        bodies.AppendLine("/* === Link-unit lambdas === */");
        foreach (var lam in ir.Lambdas.Where(l => !ownedDropTypes.Contains(l.MangledName)))
            impls.EmitSingleLambda(bodies, lam);
        bodies.AppendLine();

        // Emit monomorphized generic functions (non-generic functions live in module .o / std.a).
        bodies.AppendLine("/* === Monomorphized generic functions === */");
        foreach (var fn in ir.Functions)
        {
            bool isPrebuiltNonGeneric = fn.TypeArgs.Count == 0
                && fn.Decl.TypeParams is null or { Count: 0 }
                && !fn.IsLocalFunction
                && declOwners.ContainsKey(fn.Decl);
            if (!isPrebuiltNonGeneric)
                stmts.EmitFunctionBody(bodies, fn);
        }

        // 6. Topological __shard_static_init().
        bodies.AppendLine("void __shard_static_init(void) {");
        foreach (var sym in initSymbols)
            bodies.AppendLine($"    {sym}();");
        bodies.AppendLine("}");
        bodies.AppendLine();

        // 7. Entry point.
        if (ir.Mode == CompileMode.Test)
        {
            for (int i = 0; i < ir.Tests.Count; i++)
                stmts.EmitRootTestEntry(bodies, ir.Tests[i], i);
        }
        if (ir.Mode == CompileMode.Test || ir.HasMain)
            ShardCEmitter.EmitMain(bodies, ir, symbols, types, state, ambients, concurrency, env, net);

        return ShardCEmitter.AssembleFinalSource(header, bodies, state, isStaticLiterals: true);
    }

    private static void SyncExternalUsesCompilerAbi(IrProgram ir, IReadOnlyList<SmetaManifest> manifests)
    {
        var compilerImplKeys = new HashSet<string>(StringComparer.Ordinal);
        var compilerSlotNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in manifests)
        {
            foreach (var sym in m.Symbols)
            {
                if (sym.UsesCompiler && sym.Kind is "impl" or "interface" or "library_interface")
                    compilerImplKeys.Add(sym.CanonicalKey);
            }
            if (m.LinkMetadata.OwnedVTables is { } vts)
            {
                foreach (var vt in vts)
                {
                    foreach (var (slotName, _, sig) in vt.FieldAndMethodSymbols)
                    {
                        if (sig is not null && sig.Contains("const char* const*", StringComparison.Ordinal))
                            compilerSlotNames.Add($"{vt.InterfaceCanonicalKey}::{slotName}");
                    }
                }
            }
        }

        if (compilerSlotNames.Count == 0)
            return;

        foreach (var iface in ir.Interfaces)
        {
            foreach (var method in iface.Methods)
            {
                if (compilerSlotNames.Contains($"{iface.CanonicalKey}::{method.MangledSlotName}"))
                    method.UsesCompiler = true;
            }
        }

        foreach (var impl in ir.Implementations)
        {
            foreach (var im in impl.Methods)
            {
                var iface = ir.FindInterface(impl.InterfaceKey);
                var matched = iface?.Methods.FirstOrDefault(x => x.MethodName == im.MethodName && x.Parameters.Count == im.Parameters.Count);
                if (matched is { UsesCompiler: true })
                    im.UsesCompiler = true;
            }
        }
    }

    private static HashSet<string> ComputeGlobalCyclicSet(IrProgram ir, IReadOnlyList<SmetaManifest> manifests)
    {
        var adj = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void Ensure(string id)
        {
            if (!adj.ContainsKey(id)) adj[id] = new HashSet<string>(StringComparer.Ordinal);
        }
        void AddEdge(string from, string to)
        {
            Ensure(from);
            Ensure(to);
            adj[from].Add(to);
        }

        // Start from IR's own cyclic edges (already computed by IrCyclicAnalyzer).
        foreach (var name in ir.CyclicTypes)
            Ensure(name);

        // Merge strong-ref edges and Impl -> Interface edges from all .smeta manifests.
        var implsByIface = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var m in manifests)
        {
            foreach (var n in m.TypeGraph.Nodes)
            {
                Ensure(n.MangledName);
                foreach (var edge in n.StrongEdges)
                    AddEdge(n.MangledName, edge);
            }
            foreach (var ie in m.TypeGraph.ImplEdges)
            {
                if (ie.IsScoped) continue;
                if (!implsByIface.TryGetValue(ie.InterfaceCanonicalKey, out var list))
                {
                    list = [];
                    implsByIface[ie.InterfaceCanonicalKey] = list;
                }
                list.Add(ie.ImplMangledName);
            }
        }

        foreach (var iface in ir.Interfaces)
        {
            if (implsByIface.TryGetValue(iface.CanonicalKey, out var list))
            {
                foreach (var implM in list)
                    AddEdge(iface.MangledName, implM);
            }
        }

        // Propagate global cyclicity backward from both IR cycles and any newly formed cross-module SCCs.
        var cyclic = new HashSet<string>(ir.CyclicTypes, StringComparer.Ordinal);
        var revAdj = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var k in adj.Keys) revAdj[k] = [];
        foreach (var (from, tos) in adj)
            foreach (var to in tos)
                revAdj[to].Add(from);

        // Simple iterative DFS SCC detection for cross-module cycles.
        int index = 0;
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        var low = new Dictionary<string, int>(StringComparer.Ordinal);
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var callStack = new Stack<(string Node, IEnumerator<string> It)>();
        foreach (var start in adj.Keys)
        {
            if (indices.ContainsKey(start)) continue;
            indices[start] = low[start] = index++;
            stack.Push(start);
            onStack.Add(start);
            callStack.Push((start, adj[start].GetEnumerator()));
            while (callStack.Count > 0)
            {
                var (v, it) = callStack.Peek();
                if (it.MoveNext())
                {
                    string w = it.Current;
                    if (!indices.ContainsKey(w))
                    {
                        indices[w] = low[w] = index++;
                        stack.Push(w);
                        onStack.Add(w);
                        callStack.Push((w, adj[w].GetEnumerator()));
                    }
                    else if (onStack.Contains(w) && indices[w] < low[v])
                    {
                        low[v] = indices[w];
                    }
                }
                else
                {
                    it.Dispose();
                    callStack.Pop();
                    if (callStack.Count > 0)
                    {
                        string parent = callStack.Peek().Node;
                        if (low[v] < low[parent]) low[parent] = low[v];
                    }
                    if (low[v] == indices[v])
                    {
                        var scc = new List<string>();
                        while (true)
                        {
                            string w = stack.Pop();
                            onStack.Remove(w);
                            scc.Add(w);
                            if (w == v) break;
                        }
                        if (scc.Count > 1 || adj[v].Contains(v))
                            foreach (var member in scc) cyclic.Add(member);
                    }
                }
            }
        }

        // Backward reachability so no GREEN type points to a cyclic type.
        var queue = new Queue<string>(cyclic);
        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            if (!revAdj.TryGetValue(cur, out var preds)) continue;
            foreach (var p in preds)
                if (cyclic.Add(p)) queue.Enqueue(p);
        }

        return cyclic;
    }

    private static void EmitLinkTypeInfoDefs(
        StringBuilder sb,
        IrProgram ir,
        CTypeEmitter types,
        HashSet<string> ownedDropTypes,
        HashSet<string> ownedTraceTypes,
        Dictionary<string, SmetaTypeNode> nodeMeta,
        HashSet<string> globalCyclic)
    {
        sb.AppendLine("/* === Global ShardTypeInfo definitions (.rodata) === */");
        var emitted = new HashSet<string>(StringComparer.Ordinal);

        // Emit TypeInfo for all precompiled types owned by module .o / std.a.
        foreach (var mangled in ownedDropTypes.OrderBy(x => x, StringComparer.Ordinal))
        {
            string display = nodeMeta.TryGetValue(mangled, out var n) ? n.DisplayName : mangled;
            bool isCyclic = globalCyclic.Contains(mangled);
            bool hasTrace = ownedTraceTypes.Contains(mangled);
            types.EmitModularExternalTypeInfoDef(sb, mangled, display, isCyclic, hasTrace);
            emitted.Add(mangled);
        }

        // Emit trace/drop + TypeInfo for link-unit-owned types (generics, RawArrays, link-unit lambdas/impls).
        foreach (var d in ir.DataTypes.Where(d => !emitted.Contains(d.MangledName)))
        {
            bool isCyclic = globalCyclic.Contains(d.MangledName);
            types.EmitModularOwnedTraceDrop(sb, d.MangledName, emitTrace: isCyclic, d.Fields.Select(f => (f.MangledName, f.Type)).ToList());
            sb.AppendLine($"const ShardTypeInfo {types.TypeInfoName(d.MangledName)} = {{ \"{IrMangler.EscapeCString(d.DisplayName)}\", {(isCyclic ? "1u" : "0u")}, {(isCyclic ? types.TraceFnName(d.MangledName) : "NULL")}, {types.DropFnName(d.MangledName)} }};");
            emitted.Add(d.MangledName);
        }
        foreach (var u in ir.Unions.Where(u => u.IsHeap && !emitted.Contains(u.MangledName)))
        {
            bool isCyclic = globalCyclic.Contains(u.MangledName);
            types.EmitModularUnionTraceDrop(sb, u, emitTrace: isCyclic);
            sb.AppendLine($"const ShardTypeInfo {types.TypeInfoName(u.MangledName)} = {{ \"{IrMangler.EscapeCString(u.DisplayName)}\", {(isCyclic ? "1u" : "0u")}, {(isCyclic ? types.TraceFnName(u.MangledName) : "NULL")}, {types.DropFnName(u.MangledName)} }};");
            emitted.Add(u.MangledName);
        }
        foreach (var arr in ir.RawArrays.Where(a => !emitted.Contains(a.MangledName)))
        {
            bool isCyclic = globalCyclic.Contains(arr.MangledName);
            EmitRawArrayTraceDropAndTi(sb, types, arr, isCyclic);
            emitted.Add(arr.MangledName);
        }
        foreach (var im in ir.Implementations.Where(i => !(i.IsScoped && i.IsAnonymous) && !emitted.Contains(i.MangledName)))
        {
            bool isCyclic = globalCyclic.Contains(im.MangledName);
            types.EmitModularOwnedTraceDrop(sb, im.MangledName, emitTrace: isCyclic, CRcAndGcEmitter.GetImplGcFields(im));
            sb.AppendLine($"const ShardTypeInfo {types.TypeInfoName(im.MangledName)} = {{ \"{IrMangler.EscapeCString(im.DisplayName)}\", {(isCyclic ? "1u" : "0u")}, {(isCyclic ? types.TraceFnName(im.MangledName) : "NULL")}, {types.DropFnName(im.MangledName)} }};");
            emitted.Add(im.MangledName);
        }
        foreach (var lam in ir.Lambdas.Where(l => !l.IsScoped && !emitted.Contains(l.MangledName)))
        {
            bool isCyclic = globalCyclic.Contains(lam.MangledName);
            types.EmitModularOwnedTraceDrop(sb, lam.MangledName, emitTrace: isCyclic, lam.CapturedVars.Where(c => !c.ByRef).Select(c => (c.FieldName, c.Type)).ToList());
            sb.AppendLine($"const ShardTypeInfo {types.TypeInfoName(lam.MangledName)} = {{ \"{IrMangler.EscapeCString(lam.MangledName)}\", {(isCyclic ? "1u" : "0u")}, {(isCyclic ? types.TraceFnName(lam.MangledName) : "NULL")}, {types.DropFnName(lam.MangledName)} }};");
            emitted.Add(lam.MangledName);
        }
        sb.AppendLine();
    }

    private static void EmitRawArrayTraceDropAndTi(StringBuilder sb, CTypeEmitter types, IrRawArrayType arr, bool isCyclic)
    {
        if (isCyclic)
        {
            sb.AppendLine($"void {types.TraceFnName(arr.MangledName)}(ShardRcHeader* sh_obj, ShardVisitFn visit, ShardObjStack* stack) {{");
            sb.AppendLine($"    {arr.MangledName}* self = ({arr.MangledName}*)sh_obj;");
            if (types.ContainsNonStringRcRef(arr.ElementType))
            {
                sb.AppendLine("    for (int64_t sh_i = 0; sh_i < self->length; sh_i++) {");
                types.EmitTraceFieldStmt(sb, "self->data[sh_i]", arr.ElementType, 2);
                sb.AppendLine("    }");
            }
            else
            {
                sb.AppendLine("    (void)self; (void)visit; (void)stack;");
            }
            sb.AppendLine("}");
        }
        sb.AppendLine($"void {types.DropFnName(arr.MangledName)}(ShardRcHeader* sh_obj, bool release_children) {{");
        sb.AppendLine($"    {arr.MangledName}* self = ({arr.MangledName}*)sh_obj;");
        if (arr.ElementType.ContainsRef)
        {
            sb.AppendLine("    for (int64_t sh_i = 0; sh_i < self->length; sh_i++) {");
            types.EmitReleaseStmt(sb, "self->data[sh_i]", arr.ElementType, 2);
            sb.AppendLine("        self->data[sh_i] = " + types.ZeroExpr(arr.ElementType) + ";");
            sb.AppendLine("    }");
        }
        else
        {
            sb.AppendLine("    (void)self;");
        }
        sb.AppendLine("    (void)release_children;");
        sb.AppendLine("}");
        sb.AppendLine($"const ShardTypeInfo {types.TypeInfoName(arr.MangledName)} = {{ \"{IrMangler.EscapeCString(arr.DisplayName)}\", {(isCyclic ? "1u" : "0u")}, {(isCyclic ? types.TraceFnName(arr.MangledName) : "NULL")}, {types.DropFnName(arr.MangledName)} }};");
    }

    private static void EmitLinkLibraryFields(StringBuilder sb, CEmissionState state, CTypeEmitter types, HashSet<string> ownedLibFields)
    {
        bool any = false;
        foreach (var lib in state.Ir.Libraries)
        {
            foreach (var f in lib.StaticFields)
            {
                if (!any) { sb.AppendLine("/* === Library static fields (extern from modules) === */"); any = true; }
                string cName = state.GetStaticFieldCName(lib, f);
                sb.AppendLine(ownedLibFields.Contains(cName)
                    ? $"extern {types.CType(f.Type)} {cName};"
                    : $"{types.CType(f.Type)} {cName} = {types.ZeroExpr(f.Type)};");
            }
        }
        if (any) sb.AppendLine();
    }

    private static void EmitVTableOnlyForPrebuiltImpl(
        StringBuilder sb,
        IrProgram ir,
        CTypeEmitter types,
        CImplAndLambdaEmitter impls,
        IrImplDecl im,
        HashSet<string> emittedVTableSymbols)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<IrInterfaceDecl>();
        void Visit(string key)
        {
            if (!visited.Add(key) || ir.FindInterface(key) is not { } iface) return;
            foreach (var b in iface.BaseInterfaces) Visit(b.CanonicalKey);
            ordered.Add(iface);
        }
        Visit(im.InterfaceType.CanonicalKey);

        foreach (var iface in ordered)
        {
            string vtSym = types.GetImplVTableName(im, iface);
            if (!emittedVTableSymbols.Add(vtSym)) continue;
            var inits = new List<string>();
            foreach (var b in iface.BaseInterfaces)
                if (ir.FindInterface(b.CanonicalKey) is { } bDecl)
                    inits.Add($"&{types.GetImplVTableName(im, bDecl)}");
            foreach (var f in iface.Fields)
            {
                inits.Add($"{im.MangledName}_get_{f.Name}");
                if (f.IsVar && f.SetterSlotName is not null)
                    inits.Add($"{im.MangledName}_set_{f.Name}");
            }
            foreach (var m in iface.Methods)
            {
                var matched = impls.FindImplMethodForInterfaceMethod(im, m);
                inits.Add(matched is not null ? matched.MangledName : "NULL");
            }
            foreach (var slot in iface.GenericSlots)
            {
                var matched = im.Methods.FirstOrDefault(x => x.GenericSlotId == slot.SlotId);
                inits.Add(matched is not null ? matched.MangledName : "NULL");
            }
            if (inits.Count == 0) inits.Add("0u");
            sb.AppendLine($"const {types.VTableTypeName(iface)} {vtSym} = {{ {string.Join(", ", inits)} }};");
        }
    }

    private static void EmitRecordedExternalVTables(
        StringBuilder sb,
        IrProgram ir,
        CTypeEmitter types,
        List<SmetaVTableEntry> recordedVTables,
        HashSet<string> emittedVTableSymbols)
    {
        var declaredExternFns = new HashSet<string>(StringComparer.Ordinal);
        var vtBySym = new Dictionary<string, SmetaVTableEntry>(StringComparer.Ordinal);
        foreach (var vt in recordedVTables)
            vtBySym.TryAdd(vt.VTableSymbolName, vt);

        // Emit forward declarations for all referenced target functions and base sub-vtables first.
        foreach (var vt in recordedVTables)
        {
            if (emittedVTableSymbols.Contains(vt.VTableSymbolName))
                continue;
            if (ir.FindInterface(vt.InterfaceCanonicalKey) is not { } iface)
                continue;
            foreach (var baseSym in vt.BaseVTableSymbols)
            {
                if (vtBySym.TryGetValue(baseSym, out var baseVt) && ir.FindInterface(baseVt.InterfaceCanonicalKey) is { } baseIface)
                    sb.AppendLine($"extern const {types.VTableTypeName(baseIface)} {baseSym};");
            }
            foreach (var (_, target, sig) in vt.FieldAndMethodSymbols)
            {
                if (target is not null && sig is not null && declaredExternFns.Add(target))
                    sb.AppendLine($"extern {sig};");
            }
            _ = iface;
        }

        foreach (var vt in recordedVTables)
        {
            if (emittedVTableSymbols.Contains(vt.VTableSymbolName))
                continue;
            if (ir.FindInterface(vt.InterfaceCanonicalKey) is not { } iface)
                continue;
            emittedVTableSymbols.Add(vt.VTableSymbolName);

            var inits = new List<string>();
            foreach (var baseSym in vt.BaseVTableSymbols)
                inits.Add($"&{baseSym}");
            foreach (var (_, target, _) in vt.FieldAndMethodSymbols)
                inits.Add(target ?? "NULL");
            for (int i = 0; i < iface.GenericSlots.Count; i++)
                inits.Add("NULL");
            if (inits.Count == 0) inits.Add("0u");
            sb.AppendLine($"const {types.VTableTypeName(iface)} {vt.VTableSymbolName} = {{ {string.Join(", ", inits)} }};");
        }
    }

    private static void EmitGenericVcallTrampolines(StringBuilder sb, IrProgram ir, CTypeEmitter types)
    {
        bool any = false;
        foreach (var iface in ir.Interfaces)
        {
            foreach (var slot in iface.GenericSlots)
            {
                if (!any) { sb.AppendLine("/* === Generic interface vcall trampolines === */"); any = true; }
                string name = $"sh_vcall_{iface.MangledName}_{slot.MangledSlotName}";
                var sig = new List<string> { $"{iface.MangledName} sh_iface" };
                var args = new List<string> { "sh_iface.data" };
                foreach (var p in slot.Parameters)
                {
                    sig.Add($"{types.CType(p.Type)} {p.MangledName}");
                    args.Add(p.MangledName);
                }
                foreach (var c in slot.CapParams)
                {
                    sig.Add($"{types.CType(c.InterfaceType)} {c.MangledName}");
                    args.Add(c.MangledName);
                }
                if (slot.UsesCompiler)
                {
                    sig.Add("const char* const* sh_arg_names");
                    sig.Add("const char* const* sh_arg_exprs");
                    sig.Add("int64_t sh_arg_count");
                    args.Add("sh_arg_names");
                    args.Add("sh_arg_exprs");
                    args.Add("sh_arg_count");
                }
                string callExpr = $"sh_iface.vtable->{slot.MangledSlotName}({string.Join(", ", args)})";
                sb.AppendLine($"{types.CReturnType(slot.ReturnType)} {name}({string.Join(", ", sig)}) {{ {(slot.ReturnType is IrVoidType ? callExpr + ";" : "return " + callExpr + ";")} }}");
            }
        }
        if (any) sb.AppendLine();
    }
}
