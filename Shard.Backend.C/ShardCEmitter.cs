using System.Text;
using Shard.Backend.C.Adt;
using Shard.Backend.C.Concurrency;
using Shard.Backend.C.Runtime;
using Shard.Backend.C.Ir;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C;

/// <summary>
/// Emits complete, standalone, ISO C11 source code (including the bundled <c>libshard_rt</c> runtime)
/// from a semantically validated <see cref="ISymbolTable"/> via the monomorphized backend IR.
/// </summary>
public sealed class ShardCEmitter : IBackendEmitter
{
    public CompileBackend Backend => CompileBackend.C;

    EmitResult IBackendEmitter.Emit(ISymbolTable symbols, CompileOptions? options)
    {
        var (code, diagnostics) = EmitWithDiagnostics(symbols, options);
        return new EmitResult(code, diagnostics);
    }

    public string Emit(ISymbolTable symbols, CompileOptions? options = null)
    {
        var (code, diagnostics) = EmitWithDiagnostics(symbols, options);
        var errors = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (errors.Count > 0)
            throw new InvalidOperationException("C11 code generation failed: " + string.Join("; ", errors.Select(e => e.Message)));
        return code ?? throw new InvalidOperationException("C11 code generation returned no source code.");
    }

    public (string? Code, IReadOnlyList<Diagnostic> Diagnostics) EmitWithDiagnostics(ISymbolTable symbols, CompileOptions? options = null)
    {
        var ir = IrPassRunner.Build(symbols, options);
        if (ir.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            return (null, ir.Diagnostics);

        var state = new CEmissionState(ir, symbols);
        var types = new CTypeEmitter(state);
        var ambients = new CAmbientEmitter(state, types);
        var calls = new CCallEmitter(state, types, ambients);
        var exprs = new CExpressionEmitter(state, types, ambients, calls);
        var stmts = new CStatementEmitter(state, types, ambients, calls, exprs);
        var impls = new CImplAndLambdaEmitter(state, types, calls, exprs, stmts);
        var adt = new CAdtEmitter(state, types, ambients, calls) { ExprEmitter = exprs };
        var matches = new CMatchEmitter(state, types, calls, adt) { ExprEmitter = exprs };
        var deepCopy = new CDeepCopyEmitter(state, types);
        deepCopy.CollectClosure();
        var concurrency = new CConcurrencyEmitter(state, types);
        var selects = new CSelectEmitter(state, types, calls, exprs, stmts, concurrency);

        calls.ExprEmitter = exprs;
        calls.ImplEmitter = impls;
        calls.AdtEmitter = adt;
        calls.ConcurrencyEmitter = concurrency;
        ambients.AdtEmitter = adt;
        exprs.StmtEmitter = stmts;
        exprs.ImplEmitter = impls;
        exprs.AdtEmitter = adt;
        exprs.MatchEmitter = matches;
        exprs.SelectEmitter = selects;
        stmts.ImplEmitter = impls;
        stmts.MatchEmitter = matches;
        stmts.SelectEmitter = selects;

        var header = new StringBuilder(128 * 1024);
        var bodies = new StringBuilder(128 * 1024);

        // 1. Bundled C11 runtime (libshard_rt)
        header.AppendLine(ShardCRuntimeResources.GetBundledSource());

        // 2-4. Forward typedefs & ShardUnit
        types.EmitForwardTypedefs(header);

        // 5. Complete struct & vtable definitions in topological order
        types.EmitAllStructAndVTableDefs(header);

        // 6. ShardTypeInfo + trace_fn / drop_fn
        types.EmitTypeInfoAndTraceDrop(header);

        // 7. Library static global variables + forward declarations
        EmitLibraryStaticFields(header, state, types);
        EmitRuntimeShimForwardDecls(header, ir, symbols, types);
        deepCopy.EmitForwardDecls(header);
        concurrency.EmitForwardDecls(header);
        ambients.EmitAllAmbientForwardDecls(header);
        impls.EmitImplForwardDecls(header);
        impls.EmitLambdaForwardDecls(header);
        EmitFunctionForwardDecls(header, ir, stmts);
        header.AppendLine("void __shard_static_init(void);");
        header.AppendLine();

        // 8-10. Emit ALL bodies into `bodies` buffer so every interned string literal is collected!
        adt.EmitEnumHelpers(bodies);
        deepCopy.EmitDefinitions(bodies);
        concurrency.EmitShims(bodies);
        EmitRuntimeShims(bodies, ir, symbols, types, concurrency);
        ambients.EmitAllAmbients(bodies);
        impls.EmitAllImpls(bodies);
        impls.EmitAllLambdas(bodies);
        EmitAllFunctions(bodies, ir, stmts);
        if (ir.Mode == CompileMode.Test)
        {
            for (int i = 0; i < ir.Tests.Count; i++)
                stmts.EmitRootTestEntry(bodies, ir.Tests[i], i);
        }
        stmts.EmitStaticInit(bodies);

        // 11. Entry point `int main(void)` (only when Test mode OR HasMain!)
        if (ir.Mode == CompileMode.Test || ir.HasMain)
            EmitMain(bodies, ir, symbols, types, state, ambients, concurrency);

        // Assemble final C11 TU: header + interned string literals + hoisted helper forward decls + hoisted helpers + bodies
        var finalSb = new StringBuilder(header.Length + bodies.Length + 64 * 1024);
        finalSb.Append(header);
        EmitStringLiteralTable(finalSb, state);
        if (state.HoistedForwardDecls.Length > 0)
        {
            finalSb.AppendLine("/* === Hoisted helper forward declarations === */");
            finalSb.Append(state.HoistedForwardDecls);
            finalSb.AppendLine();
        }
        if (state.HoistedHelpers.Length > 0)
        {
            finalSb.AppendLine("/* === Hoisted helper definitions === */");
            finalSb.Append(state.HoistedHelpers);
            finalSb.AppendLine();
        }
        finalSb.Append(bodies);

        return (finalSb.ToString(), ir.Diagnostics);
    }

    private static void EmitStringLiteralTable(StringBuilder sb, CEmissionState state)
    {
        if (state.StringLiterals.Count == 0)
            return;
        sb.AppendLine("/* === Interned UTF-8 string literals === */");
        foreach (var lit in state.StringLiterals)
        {
            sb.AppendLine($"ShardString {lit.CName} = {{ SHARD_RC_HEADER_IMMORTAL, {lit.ByteLen}u, {lit.CharLen}u, {(lit.IsAscii ? "1u" : "0u")}, \"{lit.EscapedC}\" }};");
        }
        sb.AppendLine();
    }

    private static void EmitLibraryStaticFields(StringBuilder sb, CEmissionState state, CTypeEmitter types)
    {
        bool any = false;
        foreach (var lib in state.Ir.Libraries)
        {
            foreach (var f in lib.StaticFields)
            {
                if (!any)
                {
                    sb.AppendLine("/* === Library static fields === */");
                    any = true;
                }
                string cName = state.GetStaticFieldCName(lib, f);
                sb.AppendLine($"{types.CType(f.Type)} {cName} = {types.ZeroExpr(f.Type)};");
            }
        }
        if (any)
            sb.AppendLine();
    }

    private static void EmitFunctionForwardDecls(StringBuilder sb, IrProgram ir, CStatementEmitter stmts)
    {
        sb.AppendLine("/* === Function forward declarations === */");
        foreach (var fn in ir.Functions)
            stmts.EmitFunctionForwardDecl(sb, fn);
        sb.AppendLine();
    }

    private static void EmitAllFunctions(StringBuilder sb, IrProgram ir, CStatementEmitter stmts)
    {
        sb.AppendLine("/* === Functions === */");
        foreach (var fn in ir.Functions)
            stmts.EmitFunctionBody(sb, fn);
    }

    private static void EmitRuntimeShimForwardDecls(StringBuilder sb, IrProgram ir, ISymbolTable symbols, CTypeEmitter types)
    {
        bool hasConsole = FindInterface(ir, symbols, "Console") is not null;
        bool hasClock = FindInterface(ir, symbols, "Clock") is not null;
        bool hasSystem = FindInterface(ir, symbols, "System") is not null;
        bool hasTestRunner = ir.Mode == CompileMode.Test && FindInterface(ir, symbols, "TestRunner") is not null;
        if (!hasConsole && !hasClock && !hasSystem && !hasTestRunner)
            return;

        sb.AppendLine("/* === Runtime shim declarations === */");
        if (FindInterface(ir, symbols, "Console") is { } con)
            sb.AppendLine($"extern {types.CType(IrTypeConverter.MakeInterface(con.CanonicalKey, []))} sh_rt_console;");
        if (FindInterface(ir, symbols, "Clock") is { } clk)
            sb.AppendLine($"extern {types.CType(IrTypeConverter.MakeInterface(clk.CanonicalKey, []))} sh_rt_clock;");
        if (FindInterface(ir, symbols, "System") is { } sys)
            sb.AppendLine($"extern {types.CType(IrTypeConverter.MakeInterface(sys.CanonicalKey, []))} sh_rt_system;");
        if (hasTestRunner && FindInterface(ir, symbols, "TestRunner") is { } tr)
            sb.AppendLine($"extern {types.CType(IrTypeConverter.MakeInterface(tr.CanonicalKey, []))} sh_rt_test_runner;");
        sb.AppendLine();
    }

    private static void EmitRuntimeShims(StringBuilder sb, IrProgram ir, ISymbolTable symbols, CTypeEmitter types, CConcurrencyEmitter concurrency)
    {
        var conIn = FindInterface(ir, symbols, "ConsoleInput");
        var conOut = FindInterface(ir, symbols, "ConsoleOutput");
        var con = FindInterface(ir, symbols, "Console");
        var clk = FindInterface(ir, symbols, "Clock");
        var sys = FindInterface(ir, symbols, "System");
        var tr = ir.Mode == CompileMode.Test ? FindInterface(ir, symbols, "TestRunner") : null;

        if (con is null && clk is null && sys is null && tr is null)
            return;

        sb.AppendLine("/* === Runtime host capability shims === */");

        if (conIn is not null)
        {
            sb.AppendLine("ShardString* sh_rt_con_readLine(void* self) { (void)self; return shard_console_read_line(); }");
            EmitSimpleVTable(sb, conIn, types, "sh_rt_con_in_vt", new Dictionary<string, string> { ["readLine"] = "sh_rt_con_readLine" }, new());
        }
        if (conOut is not null)
        {
            sb.AppendLine("void sh_rt_con_writeLine(void* self, ShardString* s) { (void)self; shard_console_write_line(s); }");
            EmitSimpleVTable(sb, conOut, types, "sh_rt_con_out_vt", new Dictionary<string, string> { ["writeLine"] = "sh_rt_con_writeLine" }, new());
        }
        if (con is not null)
        {
            sb.AppendLine("ShardRcHeader sh_rt_console_obj = SHARD_RC_HEADER_IMMORTAL;");
            var mMap = new Dictionary<string, string>();
            if (conIn is null)
                sb.AppendLine("ShardString* sh_rt_con_readLine(void* self) { (void)self; return shard_console_read_line(); }");
            if (conOut is null)
                sb.AppendLine("void sh_rt_con_writeLine(void* self, ShardString* s) { (void)self; shard_console_write_line(s); }");
            mMap["readLine"] = "sh_rt_con_readLine";
            mMap["writeLine"] = "sh_rt_con_writeLine";
            var bMap = new Dictionary<string, string>();
            if (conIn is not null) bMap[conIn.CanonicalKey] = "&sh_rt_con_in_vt";
            if (conOut is not null) bMap[conOut.CanonicalKey] = "&sh_rt_con_out_vt";
            EmitSimpleVTable(sb, con, types, "sh_rt_console_vt", mMap, bMap);
            sb.AppendLine($"{con.MangledName} sh_rt_console = {{ (void*)&sh_rt_console_obj, &sh_rt_console_vt }};");
        }
        if (clk is not null)
        {
            sb.AppendLine("ShardRcHeader sh_rt_clock_obj = SHARD_RC_HEADER_IMMORTAL;");
            sb.AppendLine("int64_t sh_rt_clk_now(void* self) { (void)self; return shard_clock_now(); }");
            EmitSimpleVTable(sb, clk, types, "sh_rt_clock_vt", new Dictionary<string, string> { ["now"] = "sh_rt_clk_now" }, new());
            sb.AppendLine($"{clk.MangledName} sh_rt_clock = {{ (void*)&sh_rt_clock_obj, &sh_rt_clock_vt }};");
        }
        if (sys is not null)
        {
            sb.AppendLine("ShardRcHeader sh_rt_system_obj = SHARD_RC_HEADER_IMMORTAL;");
            var fMap = new Dictionary<string, string>();
            foreach (var f in sys.Fields)
            {
                string shortT = ModulePathHelper.ShortName(f.Type.CanonicalKey);
                string gName = $"sh_rt_sys_get_{f.Name}";
                if (shortT == "Console" && con is not null)
                    sb.AppendLine($"{types.CType(f.Type)} {gName}(void* self) {{ (void)self; return sh_rt_console; }}");
                else if (shortT == "Clock" && clk is not null)
                    sb.AppendLine($"{types.CType(f.Type)} {gName}(void* self) {{ (void)self; return sh_rt_clock; }}");
                else if (shortT == "Async" && concurrency.FindConcurrencyInterface("Async") is not null)
                    sb.AppendLine($"{types.CType(f.Type)} {gName}(void* self) {{ (void)self; return sh_rt_async; }}");
                else if (shortT == "Threads" && concurrency.FindConcurrencyInterface("Threads") is not null)
                    sb.AppendLine($"{types.CType(f.Type)} {gName}(void* self) {{ (void)self; return sh_rt_threads; }}");
                else if (shortT == "Cancellation" && concurrency.FindConcurrencyInterface("Cancellation") is not null)
                    sb.AppendLine($"{types.CType(f.Type)} {gName}(void* self) {{ (void)self; return sh_rt_cancel_root; }}");
                else
                    sb.AppendLine($"{types.CType(f.Type)} {gName}(void* self) {{ (void)self; return {types.ZeroExpr(f.Type)}; }}");
                fMap[f.Name] = gName;
            }
            EmitSimpleVTable(sb, sys, types, "sh_rt_system_vt", new(), new(), fMap);
            sb.AppendLine($"{sys.MangledName} sh_rt_system = {{ (void*)&sh_rt_system_obj, &sh_rt_system_vt }};");
        }
        if (tr is not null)
        {
            sb.AppendLine("ShardRcHeader sh_rt_test_runner_obj = SHARD_RC_HEADER_IMMORTAL;");
            sb.AppendLine("void sh_rt_tr_assert(void* self, ShardString* stmt, ShardString* msg, bool pass) { (void)self; shard_test_runner_assert(stmt, msg, pass); }");
            sb.AppendLine("void sh_rt_tr_fail(void* self, ShardString* msg) { (void)self; shard_test_runner_fail(msg); }");
            var catchMethod = tr.Methods.FirstOrDefault(m => m.MethodName == "runCatchingPanic");
            if (catchMethod is not null && catchMethod.Parameters.Count == 1 && catchMethod.Parameters[0].Type is IrFunctionType ft)
            {
                if (ft.IsScoped)
                    sb.AppendLine($"ShardString* sh_rt_tr_catch(void* self, {types.CType(ft)} act) {{ (void)self; return shard_test_runner_run_catching_panic(act.fn, act.env); }}");
                else
                    sb.AppendLine($"ShardString* sh_rt_tr_catch(void* self, {types.CType(ft)} act) {{ (void)self; return act != NULL ? shard_test_runner_run_catching_panic(act->fn, (void*)act) : NULL; }}");
            }
            var mMap = new Dictionary<string, string>
            {
                ["assert"] = "sh_rt_tr_assert",
                ["fail"] = "sh_rt_tr_fail",
                ["runCatchingPanic"] = "sh_rt_tr_catch"
            };
            EmitSimpleVTable(sb, tr, types, "sh_rt_test_runner_vt", mMap, new());
            sb.AppendLine($"{tr.MangledName} sh_rt_test_runner = {{ (void*)&sh_rt_test_runner_obj, &sh_rt_test_runner_vt }};");
        }
        sb.AppendLine();
    }

    private static void EmitSimpleVTable(
        StringBuilder sb,
        IrInterfaceDecl iface,
        CTypeEmitter types,
        string vtName,
        Dictionary<string, string> methodMap,
        Dictionary<string, string> baseMap,
        Dictionary<string, string>? fieldGetterMap = null)
    {
        var inits = new List<string>();
        foreach (var b in iface.BaseInterfaces)
            inits.Add(baseMap.TryGetValue(b.CanonicalKey, out var bPtr) ? bPtr : "NULL");
        foreach (var f in iface.Fields)
        {
            inits.Add(fieldGetterMap is not null && fieldGetterMap.TryGetValue(f.Name, out var g) ? g : "NULL");
            if (f.IsVar && f.SetterSlotName is not null)
                inits.Add("NULL");
        }
        foreach (var m in iface.Methods)
            inits.Add(methodMap.TryGetValue(m.MethodName, out var fn) ? fn : "NULL");
        foreach (var _ in iface.GenericSlots)
            inits.Add("NULL");
        if (inits.Count == 0)
            inits.Add("0u");
        sb.AppendLine($"const {types.VTableTypeName(iface)} {vtName} = {{ {string.Join(", ", inits)} }};");
    }

    private static void EmitMain(StringBuilder sb, IrProgram ir, ISymbolTable symbols, CTypeEmitter types, CEmissionState state, CAmbientEmitter ambients, CConcurrencyEmitter concurrency)
    {
        sb.AppendLine("int main(void) {");
        sb.AppendLine("    shard_io_init();");
        sb.AppendLine($"    shard_panic_set_unwind({(ir.UsesUnwind ? "true" : "false")});");
        sb.AppendLine("    __shard_static_init();");

        if (ir.Mode == CompileMode.Test)
        {
            for (int i = 0; i < ir.Tests.Count; i++)
            {
                var t = ir.Tests[i];
                sb.AppendLine($"    shard_tests_run({state.FormatCStringLiteral(t.Name)}, {state.FormatCStringLiteral(t.Location)}, sh_test_{i}, NULL);");
            }
            sb.AppendLine("    int sh_code = shard_tests_report();");
            sb.AppendLine("    shard_cc_collect_now();");
            sb.AppendLine("    shard_cc_free_thread_state();");
            sb.AppendLine("    shard_conc_shutdown_thread();");
            sb.AppendLine("    return sh_code;");
        }
        else if (ir.MainFunction is { } mainFn)
        {
            var args = new List<string>();
            foreach (var p in mainFn.Parameters)
                args.Add(ResolveHostMainArg(p.Type, ir, symbols, types, ambients, concurrency));
            foreach (var c in mainFn.CapParams)
                args.Add(ResolveHostMainArg(c.InterfaceType, ir, symbols, types, ambients, concurrency));
            if (mainFn.UsesCompiler)
            {
                args.Add("NULL");
                args.Add("NULL");
                args.Add("INT64_C(0)");
            }

            if (ir.MainReturnsInt)
            {
                sb.AppendLine($"    int64_t sh_exit = {mainFn.MangledName}({string.Join(", ", args)});");
                if (ir.UsesUnwind)
                {
                    sb.AppendLine("    if (shard_panic_is_pending()) {");
                    sb.AppendLine("        ShardString* sh_pm = shard_panic_take_message();");
                    sb.AppendLine("        fprintf(stderr, \"panic: %s\\n\", (sh_pm && sh_pm->bytes) ? sh_pm->bytes : \"panic\");");
                    sb.AppendLine("        fflush(stderr);");
                    sb.AppendLine("        shard_str_release(sh_pm);");
                    sb.AppendLine("        sh_exit = 101;");
                    sb.AppendLine("    }");
                }
                sb.AppendLine("    shard_cc_collect_now();");
                sb.AppendLine("    shard_cc_free_thread_state();");
                sb.AppendLine("    shard_conc_shutdown_thread();");
                sb.AppendLine("    return (int)sh_exit;");
            }
            else
            {
                sb.AppendLine($"    {mainFn.MangledName}({string.Join(", ", args)});");
                sb.AppendLine("    int sh_exit = 0;");
                if (ir.UsesUnwind)
                {
                    sb.AppendLine("    if (shard_panic_is_pending()) {");
                    sb.AppendLine("        ShardString* sh_pm = shard_panic_take_message();");
                    sb.AppendLine("        fprintf(stderr, \"panic: %s\\n\", (sh_pm && sh_pm->bytes) ? sh_pm->bytes : \"panic\");");
                    sb.AppendLine("        fflush(stderr);");
                    sb.AppendLine("        shard_str_release(sh_pm);");
                    sb.AppendLine("        sh_exit = 101;");
                    sb.AppendLine("    }");
                }
                sb.AppendLine("    shard_cc_collect_now();");
                sb.AppendLine("    shard_cc_free_thread_state();");
                sb.AppendLine("    shard_conc_shutdown_thread();");
                sb.AppendLine("    return sh_exit;");
            }
        }
        else
        {
            sb.AppendLine("    shard_cc_free_thread_state();");
            sb.AppendLine("    shard_conc_shutdown_thread();");
            sb.AppendLine("    return 0;");
        }
        sb.AppendLine("}");
    }

    private static string ResolveHostMainArg(IrType type, IrProgram ir, ISymbolTable symbols, CTypeEmitter types, CAmbientEmitter ambients, CConcurrencyEmitter concurrency)
    {
        if (type is IrInterfaceType iface)
        {
            string shortName = ModulePathHelper.ShortName(iface.BaseCanonicalKey);
            if (shortName == "System" && FindInterface(ir, symbols, "System") is not null)
                return "sh_rt_system";
            if (shortName == "Console" && FindInterface(ir, symbols, "Console") is not null)
                return "sh_rt_console";
            if (shortName == "ConsoleOutput" && FindInterface(ir, symbols, "Console") is { } conOut)
                return $"(({iface.MangledName}){{ sh_rt_console.data, {types.GetInterfaceUpcastVTableExpr(IrTypeConverter.MakeInterface(conOut.CanonicalKey, []), iface, "sh_rt_console.vtable")} }})";
            if (shortName == "ConsoleInput" && FindInterface(ir, symbols, "Console") is { } conIn)
                return $"(({iface.MangledName}){{ sh_rt_console.data, {types.GetInterfaceUpcastVTableExpr(IrTypeConverter.MakeInterface(conIn.CanonicalKey, []), iface, "sh_rt_console.vtable")} }})";
            if (shortName == "Clock" && FindInterface(ir, symbols, "Clock") is not null)
                return "sh_rt_clock";
            if (shortName == "Async" && concurrency.FindConcurrencyInterface("Async") is not null)
                return "sh_rt_async";
            if (shortName == "Threads" && concurrency.FindConcurrencyInterface("Threads") is not null)
                return "sh_rt_threads";
            if (shortName == "Cancellation" && concurrency.FindConcurrencyInterface("Cancellation") is not null)
                return "sh_rt_cancel_root";
            if (ir.FindAmbient(iface.CanonicalKey) is { } amb)
                return ambients.GetSingletonExpr(amb);
        }
        return types.ZeroExpr(type);
    }

    private static IrInterfaceDecl? FindInterface(IrProgram ir, ISymbolTable symbols, string shortName)
    {
        if (symbols.FindBuiltinInterfaceKey(shortName) is { } key && ir.FindInterface(key) is { } found)
            return found;
        return ir.Interfaces.FirstOrDefault(i => i.TypeArgs.Count == 0 && ModulePathHelper.ShortName(i.BaseCanonicalKey) == shortName);
    }
}
