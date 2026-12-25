using System.Text;
using Shard.Backend.C.Ir;
using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C.Concurrency;

/// <summary>
/// Emits C11 host runtime shims for <c>std/concurrency</c>:
/// <c>Async</c>, <c>TaskScope</c>, <c>Task&lt;T&gt;</c>, <c>Threads</c>, <c>ThreadHandle&lt;T&gt;</c>,
/// <c>Channel&lt;T&gt;</c>, <c>Shared&lt;T&gt;</c>, <c>Cancellation</c>, and <c>CancellationSource</c>.
/// </summary>
internal sealed class CConcurrencyEmitter(CEmissionState state, CTypeEmitter types)
{
    private IrProgram Ir => state.Ir;
    private ISymbolTable Symbols => state.Symbols;

    public IrInterfaceDecl? FindConcurrencyInterface(string shortName) =>
        Ir.Interfaces.FirstOrDefault(i =>
            i.TypeArgs.Count == 0
            && IrMonomorphizer.IsStdConcurrencyKey(i.BaseCanonicalKey)
            && ModulePathHelper.ShortName(i.BaseCanonicalKey) == shortName);

    public IEnumerable<IrInterfaceDecl> FindConcurrencyGenericInterfaces(string shortName) =>
        Ir.Interfaces.Where(i =>
            i.TypeArgs.Count == 1
            && IrMonomorphizer.IsStdConcurrencyKey(i.BaseCanonicalKey)
            && ModulePathHelper.ShortName(i.BaseCanonicalKey) == shortName);

    private IrErrorDecl? FindConcurrencyError(string shortName) =>
        Ir.Errors.FirstOrDefault(e =>
            IrMonomorphizer.IsStdConcurrencyKey(e.CanonicalKey)
            && ModulePathHelper.ShortName(e.CanonicalKey) == shortName);

    public static string ChannelVTableName(IrInterfaceDecl iface) => $"sh_rt_chan_vt_{iface.MangledName}";
    public static string ChannelNewFnName(IrInterfaceDecl iface) => $"sh_rt_chan_new_{iface.MangledName}";
    public static string SharedVTableName(IrInterfaceDecl iface) => $"sh_rt_shared_vt_{iface.MangledName}";
    public static string SharedNewFnName(IrInterfaceDecl iface) => $"sh_rt_shared_new_{iface.MangledName}";

    public void EmitForwardDecls(StringBuilder sb)
    {
        var asyncIface = FindConcurrencyInterface("Async");
        var threadsIface = FindConcurrencyInterface("Threads");
        var cancelIface = FindConcurrencyInterface("Cancellation");
        var cancelSrcIface = FindConcurrencyInterface("CancellationSource");
        var chanIfaces = FindConcurrencyGenericInterfaces("Channel").ToList();
        var sharedIfaces = FindConcurrencyGenericInterfaces("Shared").ToList();

        if (asyncIface is null && threadsIface is null && cancelIface is null && cancelSrcIface is null
            && chanIfaces.Count == 0 && sharedIfaces.Count == 0)
        {
            return;
        }

        sb.AppendLine("/* === Concurrency runtime shim declarations === */");
        if (asyncIface is not null)
            sb.AppendLine($"extern {asyncIface.MangledName} sh_rt_async;");
        if (threadsIface is not null)
            sb.AppendLine($"extern {threadsIface.MangledName} sh_rt_threads;");
        if (cancelIface is not null)
        {
            sb.AppendLine($"extern {cancelIface.MangledName} sh_rt_cancel_root;");
            sb.AppendLine($"extern const {types.VTableTypeName(cancelIface)} sh_rt_cancel_vt;");
        }
        if (cancelSrcIface is not null)
            sb.AppendLine($"extern const {types.VTableTypeName(cancelSrcIface)} sh_rt_cancel_src_vt;");
        foreach (var ch in chanIfaces)
            sb.AppendLine($"static inline {ch.MangledName} {ChannelNewFnName(ch)}(int64_t cap);");
        foreach (var sh in sharedIfaces)
            sb.AppendLine($"static inline {sh.MangledName} {SharedNewFnName(sh)}({types.CType(sh.TypeArgs[0])} value);");
        sb.AppendLine();
    }

    public void EmitShims(StringBuilder sb)
    {
        var asyncIface = FindConcurrencyInterface("Async");
        var taskScopeIface = FindConcurrencyInterface("TaskScope");
        var threadsIface = FindConcurrencyInterface("Threads");
        var cancelIface = FindConcurrencyInterface("Cancellation");
        var cancelSrcIface = FindConcurrencyInterface("CancellationSource");
        var taskIfaces = FindConcurrencyGenericInterfaces("Task").ToList();
        var thrIfaces = FindConcurrencyGenericInterfaces("ThreadHandle").ToList();
        var chanIfaces = FindConcurrencyGenericInterfaces("Channel").ToList();
        var sharedIfaces = FindConcurrencyGenericInterfaces("Shared").ToList();

        if (asyncIface is null && taskScopeIface is null && threadsIface is null
            && cancelIface is null && cancelSrcIface is null
            && taskIfaces.Count == 0 && thrIfaces.Count == 0 && chanIfaces.Count == 0 && sharedIfaces.Count == 0)
        {
            return;
        }

        sb.AppendLine("/* === Concurrency runtime shims === */");

        if (cancelIface is not null)
            EmitCancellationShims(sb, cancelIface, cancelSrcIface);

        foreach (var task in taskIfaces)
            EmitTaskShims(sb, task);

        foreach (var th in thrIfaces)
            EmitThreadHandleShims(sb, th);

        if (taskScopeIface is not null)
            EmitTaskScopeShims(sb, taskScopeIface, taskIfaces);

        if (asyncIface is not null)
            EmitAsyncShims(sb, asyncIface, taskScopeIface);

        if (threadsIface is not null)
            EmitThreadsShims(sb, threadsIface, thrIfaces);

        foreach (var ch in chanIfaces)
            EmitChannelShims(sb, ch);

        foreach (var sh in sharedIfaces)
            EmitSharedShims(sb, sh);

        sb.AppendLine();
    }

    private void EmitCancellationShims(StringBuilder sb, IrInterfaceDecl cancelIface, IrInterfaceDecl? cancelSrcIface)
    {
        var cancelledErr = FindConcurrencyError("CancelledError");
        sb.AppendLine("static bool sh_rt_cancel_isCancelled(void* self) { return shard_cancel_node_is_cancelled((const ShardCancelNode*)self); }");

        var checkMethod = cancelIface.Methods.FirstOrDefault(m => m.MethodName == "check");
        if (checkMethod is not null)
        {
            string retC = types.CReturnType(checkMethod.ReturnType);
            sb.AppendLine($"static {retC} sh_rt_cancel_check(void* self) {{");
            if (checkMethod.ReturnType is IrResultType res && cancelledErr is not null)
            {
                var varTag = cancelledErr.Variants.FirstOrDefault(v => v.Name == "Cancelled")?.Tag ?? 0;
                sb.AppendLine("    if (shard_cancel_node_is_cancelled((const ShardCancelNode*)self)) {");
                sb.AppendLine($"        {cancelledErr.MangledName} err = {types.ZeroExpr(res.ErrorType)}; err.tag = {varTag};");
                sb.AppendLine($"        return ({retC}){{ .is_ok = false, .error = err }};");
                sb.AppendLine("    }");
                sb.AppendLine($"    return ({retC}){{ .is_ok = true, .value = SHARD_UNIT }};");
            }
            else
            {
                sb.AppendLine($"    (void)self; return {types.ZeroExpr(checkMethod.ReturnType)};");
            }
            sb.AppendLine("}");
        }

        EmitSimpleVTable(sb, cancelIface, "sh_rt_cancel_vt", new Dictionary<string, string>
        {
            ["isCancelled"] = "sh_rt_cancel_isCancelled",
            ["check"] = "sh_rt_cancel_check"
        });
        sb.AppendLine($"{cancelIface.MangledName} sh_rt_cancel_root = {{ NULL, &sh_rt_cancel_vt }};");

        if (cancelSrcIface is not null)
        {
            sb.AppendLine($"static {cancelIface.MangledName} sh_rt_csrc_token(void* self) {{");
            sb.AppendLine("    ShardCancelNode* node = (ShardCancelNode*)self;");
            sb.AppendLine("    shard_cancel_node_retain(node);");
            sb.AppendLine($"    return ({cancelIface.MangledName}){{ (void*)node, &sh_rt_cancel_vt }};");
            sb.AppendLine("}");
            sb.AppendLine("static void sh_rt_csrc_cancel(void* self) { shard_cancel_node_cancel((ShardCancelNode*)self); }");
            EmitSimpleVTable(sb, cancelSrcIface, "sh_rt_cancel_src_vt", new Dictionary<string, string>
            {
                ["token"] = "sh_rt_csrc_token",
                ["cancel"] = "sh_rt_csrc_cancel"
            });
        }
    }

    private void EmitTaskShims(StringBuilder sb, IrInterfaceDecl task)
    {
        var elem = task.TypeArgs[0];
        string elemC = types.CType(elem);
        string retC = elem is IrVoidType ? "void" : elemC;

        sb.AppendLine($"static {retC} sh_rt_task_await_{task.MangledName}(void* self) {{");
        if (elem is IrVoidType)
        {
            sb.AppendLine("    shard_task_await((ShardTask*)self, NULL, NULL);");
        }
        else
        {
            sb.AppendLine($"    {elemC} out = {types.ZeroExpr(elem)};");
            sb.AppendLine($"    shard_task_await((ShardTask*)self, &out, {CDeepCopyEmitter.SlotCopyFnName(elem)});");
            sb.AppendLine("    return out;");
        }
        sb.AppendLine("}");
        sb.AppendLine($"static void sh_rt_task_cancel_{task.MangledName}(void* self) {{ shard_task_cancel((ShardTask*)self); }}");
        sb.AppendLine($"static bool sh_rt_task_isDone_{task.MangledName}(void* self) {{ return shard_task_is_done((const ShardTask*)self); }}");

        EmitSimpleVTable(sb, task, $"sh_rt_task_vt_{task.MangledName}", new Dictionary<string, string>
        {
            ["await"] = $"sh_rt_task_await_{task.MangledName}",
            ["cancel"] = $"sh_rt_task_cancel_{task.MangledName}",
            ["isDone"] = $"sh_rt_task_isDone_{task.MangledName}"
        });
    }

    private void EmitTaskScopeShims(StringBuilder sb, IrInterfaceDecl scopeIface, List<IrInterfaceDecl> taskIfaces)
    {
        var slotMap = new Dictionary<string, string>();
        foreach (var slot in scopeIface.GenericSlots)
        {
            if (slot.MethodName != "spawn" || slot.Parameters.Count != 1 || slot.Parameters[0].Type is not IrFunctionType workFt)
                continue;
            var taskRet = slot.ReturnType as IrInterfaceType;
            var taskDecl = taskRet is not null ? taskIfaces.FirstOrDefault(t => t.CanonicalKey == taskRet.CanonicalKey) : null;
            if (taskDecl is null || taskRet is null)
                continue;

            var elem = taskDecl.TypeArgs[0];
            string trampName = $"sh_rt_spawn_tramp_{slot.MangledSlotName}";
            string envDropName = $"sh_rt_spawn_drop_{slot.MangledSlotName}";
            string fnName = $"sh_rt_task_scope_spawn_{slot.MangledSlotName}";

            sb.AppendLine($"static void {trampName}(void* env_raw, void* out_raw) {{");
            sb.AppendLine($"    {types.CType(workFt)} clo = ({types.CType(workFt)})env_raw;");
            if (elem is IrVoidType)
            {
                sb.AppendLine("    (void)out_raw;");
                sb.AppendLine("    clo->fn((void*)clo);");
            }
            else
            {
                sb.AppendLine($"    {types.CType(elem)} r = clo->fn((void*)clo);");
                sb.AppendLine("    memcpy(out_raw, &r, sizeof(r));");
            }
            sb.AppendLine("}");

            sb.AppendLine($"static void {envDropName}(void* slot_raw) {{");
            sb.AppendLine($"    {types.CType(workFt)} clo;");
            sb.AppendLine("    memcpy(&clo, slot_raw, sizeof(clo));");
            if (!workFt.IsScoped)
                sb.AppendLine("    SHARD_RELEASE(clo);");
            sb.AppendLine("}");

            sb.AppendLine($"static {taskDecl.MangledName} {fnName}(void* self, {types.CType(workFt)} work) {{");
            if (!workFt.IsScoped)
                sb.AppendLine("    SHARD_RETAIN(work);");
            string resSize = elem is IrVoidType ? "0u" : $"sizeof({types.CType(elem)})";
            string resDrop = elem is IrVoidType ? "NULL" : CDeepCopyEmitter.SlotDropFnName(elem);
            sb.AppendLine($"    ShardTask* t = shard_scope_spawn((ShardTaskScope*)self, {resSize}, (void*)work, {trampName}, {envDropName}, {resDrop});");
            sb.AppendLine($"    return ({taskDecl.MangledName}){{ (void*)t, &sh_rt_task_vt_{taskDecl.MangledName} }};");
            sb.AppendLine("}");

            slotMap[slot.MangledSlotName] = fnName;
        }

        EmitSimpleVTable(sb, scopeIface, "sh_rt_task_scope_vt", new(), slotMap);
    }

    private void EmitAsyncShims(StringBuilder sb, IrInterfaceDecl asyncIface, IrInterfaceDecl? taskScopeIface)
    {
        var cancelledErr = FindConcurrencyError("CancelledError");
        sb.AppendLine("ShardRcHeader sh_rt_async_obj = SHARD_RC_HEADER_IMMORTAL;");
        sb.AppendLine("static void sh_rt_async_yield(void* self) { (void)self; shard_worker_yield(); }");

        var methodMap = new Dictionary<string, string> { ["yield"] = "sh_rt_async_yield" };

        var sleepMethod = asyncIface.Methods.FirstOrDefault(m => m.MethodName == "sleep");
        if (sleepMethod is not null)
        {
            string retC = types.CReturnType(sleepMethod.ReturnType);
            string durC = types.CType(sleepMethod.Parameters[0].Type);
            string capArg = sleepMethod.CapParams.Count > 0 ? $"{types.CType(sleepMethod.CapParams[0].InterfaceType)} cap_cancel" : "";
            string sig = capArg.Length > 0 ? $"void* self, {durC} dur, {capArg}" : $"void* self, {durC} dur";
            sb.AppendLine($"static {retC} sh_rt_async_sleep({sig}) {{");
            sb.AppendLine("    (void)self;");
            string cancelPtr = sleepMethod.CapParams.Count > 0 ? "(ShardCancelNode*)cap_cancel.data" : "NULL";
            sb.AppendLine($"    bool ok = shard_sleep_ms(dur != NULL ? dur->millis : INT64_C(0), {cancelPtr});");
            if (sleepMethod.ReturnType is IrResultType res && cancelledErr is not null)
            {
                var varTag = cancelledErr.Variants.FirstOrDefault(v => v.Name == "Cancelled")?.Tag ?? 0;
                sb.AppendLine("    if (!ok) {");
                sb.AppendLine($"        {cancelledErr.MangledName} err = {types.ZeroExpr(res.ErrorType)}; err.tag = {varTag};");
                sb.AppendLine($"        return ({retC}){{ .is_ok = false, .error = err }};");
                sb.AppendLine("    }");
                sb.AppendLine($"    return ({retC}){{ .is_ok = true, .value = SHARD_UNIT }};");
            }
            else
            {
                sb.AppendLine($"    (void)ok; return {types.ZeroExpr(sleepMethod.ReturnType)};");
            }
            sb.AppendLine("}");
            methodMap["sleep"] = "sh_rt_async_sleep";
        }

        var slotMap = new Dictionary<string, string>();
        foreach (var slot in asyncIface.GenericSlots)
        {
            if (slot.MethodName != "scope" || slot.Parameters.Count != 1 || slot.Parameters[0].Type is not IrFunctionType blockFt)
                continue;
            string fnName = $"sh_rt_async_scope_{slot.MangledSlotName}";
            string retC = types.CReturnType(slot.ReturnType);
            sb.AppendLine($"static {retC} {fnName}(void* self, {types.CType(blockFt)} block) {{");
            sb.AppendLine("    (void)self;");
            sb.AppendLine("    ShardTaskScope sc;");
            sb.AppendLine("    shard_scope_init(&sc, NULL);");
            string scopeExpr = taskScopeIface is not null
                ? $"({taskScopeIface.MangledName}){{ (void*)&sc, &sh_rt_task_scope_vt }}"
                : "NULL";
            string callExpr = blockFt.IsScoped
                ? $"block.fn(block.env, {scopeExpr})"
                : $"block->fn((void*)block, {scopeExpr})";
            if (slot.ReturnType is IrVoidType)
            {
                sb.AppendLine($"    {callExpr};");
                sb.AppendLine("    shard_scope_finish(&sc, false);");
            }
            else
            {
                sb.AppendLine($"    {retC} res = {callExpr};");
                string forceCancel = slot.ReturnType is IrResultType ? "(!res.is_ok)" : "false";
                sb.AppendLine($"    shard_scope_finish(&sc, {forceCancel});");
                sb.AppendLine("    return res;");
            }
            sb.AppendLine("}");
            slotMap[slot.MangledSlotName] = fnName;
        }

        EmitSimpleVTable(sb, asyncIface, "sh_rt_async_vt", methodMap, slotMap);
        sb.AppendLine($"{asyncIface.MangledName} sh_rt_async = {{ (void*)&sh_rt_async_obj, &sh_rt_async_vt }};");
    }

    private void EmitThreadHandleShims(StringBuilder sb, IrInterfaceDecl th)
    {
        var elem = th.TypeArgs[0];
        var threadErr = FindConcurrencyError("ThreadError");
        var joinMethod = th.Methods.FirstOrDefault(m => m.MethodName == "join");
        if (joinMethod is null || joinMethod.ReturnType is not IrResultType res || threadErr is null)
            return;

        string retC = types.CReturnType(res);
        var panicTag = threadErr.Variants.FirstOrDefault(v => v.Name == "Panicked");
        sb.AppendLine($"static {retC} sh_rt_thr_join_{th.MangledName}(void* self) {{");
        sb.AppendLine("    ShardString* pmsg = NULL;");
        if (elem is IrVoidType)
        {
            sb.AppendLine("    int32_t rc = shard_thread_join((ShardThreadHandle*)self, NULL, &pmsg);");
        }
        else
        {
            sb.AppendLine($"    {types.CType(elem)} out = {types.ZeroExpr(elem)};");
            sb.AppendLine("    int32_t rc = shard_thread_join((ShardThreadHandle*)self, &out, &pmsg);");
        }
        sb.AppendLine("    if (rc != 0) {");
        sb.AppendLine($"        {threadErr.MangledName} err = {types.ZeroExpr(res.ErrorType)};");
        sb.AppendLine($"        err.tag = {panicTag?.Tag ?? 0};");
        if (panicTag is { Fields: [var msgField] })
            sb.AppendLine($"        err.u.{panicTag.MangledName}.{msgField.MangledName} = pmsg;");
        else
            sb.AppendLine("        shard_str_release(pmsg);");
        sb.AppendLine($"        return ({retC}){{ .is_ok = false, .error = err }};");
        sb.AppendLine("    }");
        if (elem is IrVoidType)
            sb.AppendLine($"    return ({retC}){{ .is_ok = true, .value = SHARD_UNIT }};");
        else
            sb.AppendLine($"    return ({retC}){{ .is_ok = true, .value = out }};");
        sb.AppendLine("}");

        EmitSimpleVTable(sb, th, $"sh_rt_thr_vt_{th.MangledName}", new Dictionary<string, string>
        {
            ["join"] = $"sh_rt_thr_join_{th.MangledName}"
        });
    }

    private void EmitThreadsShims(StringBuilder sb, IrInterfaceDecl threadsIface, List<IrInterfaceDecl> thrIfaces)
    {
        sb.AppendLine("ShardRcHeader sh_rt_threads_obj = SHARD_RC_HEADER_IMMORTAL;");
        sb.AppendLine("static int64_t sh_rt_threads_cpuCount(void* self) { (void)self; return shard_cpu_count(); }");

        var slotMap = new Dictionary<string, string>();
        foreach (var slot in threadsIface.GenericSlots)
        {
            if (slot.MethodName != "spawn" || slot.Parameters.Count != 1 || slot.Parameters[0].Type is not IrFunctionType workFt)
                continue;
            var thRet = slot.ReturnType as IrInterfaceType;
            var thDecl = thRet is not null ? thrIfaces.FirstOrDefault(t => t.CanonicalKey == thRet.CanonicalKey) : null;
            if (thDecl is null)
                continue;

            var elem = thDecl.TypeArgs[0];
            string trampName = $"sh_rt_thr_tramp_{slot.MangledSlotName}";
            string envDropName = $"sh_rt_thr_drop_{slot.MangledSlotName}";
            string fnName = $"sh_rt_threads_spawn_{slot.MangledSlotName}";

            sb.AppendLine($"static void {trampName}(void* env_raw, void* out_raw) {{");
            sb.AppendLine($"    {types.CType(workFt)} clo = ({types.CType(workFt)})env_raw;");
            if (elem is IrVoidType)
            {
                sb.AppendLine("    (void)out_raw;");
                sb.AppendLine("    clo->fn((void*)clo);");
            }
            else
            {
                sb.AppendLine($"    {types.CType(elem)} r = clo->fn((void*)clo);");
                sb.AppendLine("    memcpy(out_raw, &r, sizeof(r));");
            }
            sb.AppendLine("}");

            sb.AppendLine($"static void {envDropName}(void* slot_raw) {{");
            sb.AppendLine($"    {types.CType(workFt)} clo;");
            sb.AppendLine("    memcpy(&clo, slot_raw, sizeof(clo));");
            sb.AppendLine("    SHARD_RELEASE(clo);");
            sb.AppendLine("}");

            sb.AppendLine($"static {thDecl.MangledName} {fnName}(void* self, {types.CType(workFt)} work) {{");
            sb.AppendLine("    (void)self;");
            sb.AppendLine("    ShardDeepCopyCtx ctx;");
            sb.AppendLine("    shard_deepcopy_init(&ctx, false);");
            sb.AppendLine($"    {types.CType(workFt)} work_copy = {CDeepCopyEmitter.DeepCopyFnName(workFt)}(work, &ctx);");
            sb.AppendLine("    shard_deepcopy_free(&ctx);");
            string resSize = elem is IrVoidType ? "0u" : $"sizeof({types.CType(elem)})";
            string resDrop = elem is IrVoidType ? "NULL" : CDeepCopyEmitter.SlotDropFnName(elem);
            string resCopy = elem is IrVoidType ? "NULL" : CDeepCopyEmitter.SlotCopyFnName(elem);
            sb.AppendLine($"    ShardThreadHandle* h = shard_thread_spawn({resSize}, (void*)work_copy, {trampName}, {envDropName}, {resDrop}, {resCopy});");
            sb.AppendLine($"    return ({thDecl.MangledName}){{ (void*)h, &sh_rt_thr_vt_{thDecl.MangledName} }};");
            sb.AppendLine("}");

            slotMap[slot.MangledSlotName] = fnName;
        }

        EmitSimpleVTable(sb, threadsIface, "sh_rt_threads_vt", new Dictionary<string, string>
        {
            ["cpuCount"] = "sh_rt_threads_cpuCount"
        }, slotMap);
        sb.AppendLine($"{threadsIface.MangledName} sh_rt_threads = {{ (void*)&sh_rt_threads_obj, &sh_rt_threads_vt }};");
    }

    private void EmitChannelShims(StringBuilder sb, IrInterfaceDecl ch)
    {
        var elem = ch.TypeArgs[0];
        string elemC = types.CType(elem);
        var chErr = FindConcurrencyError("ChannelError");
        int closedTag = chErr?.Variants.FirstOrDefault(v => v.Name == "Closed")?.Tag ?? 0;
        int cancelledTag = chErr?.Variants.FirstOrDefault(v => v.Name == "Cancelled")?.Tag ?? 1;

        var sendM = ch.Methods.FirstOrDefault(m => m.MethodName == "send");
        var recvM = ch.Methods.FirstOrDefault(m => m.MethodName == "recv");
        var tryRecvM = ch.Methods.FirstOrDefault(m => m.MethodName == "tryRecv");

        if (sendM is not null && sendM.ReturnType is IrResultType sendRes && chErr is not null)
        {
            string cancelParam = sendM.CapParams.Count > 0 ? $", {types.CType(sendM.CapParams[0].InterfaceType)} cap_cancel" : "";
            string cancelArg = sendM.CapParams.Count > 0 ? "(ShardCancelNode*)cap_cancel.data" : "NULL";
            sb.AppendLine($"static {types.CType(sendRes)} sh_rt_chan_send_{ch.MangledName}(void* self, {elemC} val{cancelParam}) {{");
            types.EmitRetainStmt(sb, "val", elem, 1);
            sb.AppendLine($"    int32_t rc = shard_channel_send((ShardChannel*)self, &val, {cancelArg});");
            sb.AppendLine($"    if (rc == 0) return ({types.CType(sendRes)}){{ .is_ok = true, .value = SHARD_UNIT }};");
            types.EmitReleaseStmt(sb, "val", elem, 1);
            sb.AppendLine($"    {chErr.MangledName} err = {types.ZeroExpr(sendRes.ErrorType)};");
            sb.AppendLine($"    err.tag = (rc == 1) ? {closedTag} : {cancelledTag};");
            sb.AppendLine($"    return ({types.CType(sendRes)}){{ .is_ok = false, .error = err }};");
            sb.AppendLine("}");
        }

        if (recvM is not null && recvM.ReturnType is IrResultType recvRes && chErr is not null)
        {
            string cancelParam = recvM.CapParams.Count > 0 ? $", {types.CType(recvM.CapParams[0].InterfaceType)} cap_cancel" : "";
            string cancelArg = recvM.CapParams.Count > 0 ? "(ShardCancelNode*)cap_cancel.data" : "NULL";
            sb.AppendLine($"static {types.CType(recvRes)} sh_rt_chan_recv_{ch.MangledName}(void* self{cancelParam}) {{");
            sb.AppendLine($"    {elemC} out = {types.ZeroExpr(elem)};");
            sb.AppendLine($"    int32_t rc = shard_channel_recv((ShardChannel*)self, &out, {cancelArg});");
            sb.AppendLine($"    if (rc == 0) return ({types.CType(recvRes)}){{ .is_ok = true, .value = out }};");
            sb.AppendLine($"    {chErr.MangledName} err = {types.ZeroExpr(recvRes.ErrorType)};");
            sb.AppendLine($"    err.tag = (rc == 1) ? {closedTag} : {cancelledTag};");
            sb.AppendLine($"    return ({types.CType(recvRes)}){{ .is_ok = false, .error = err }};");
            sb.AppendLine("}");
        }

        sb.AppendLine($"static bool sh_rt_chan_trySend_{ch.MangledName}(void* self, {elemC} val) {{");
        types.EmitRetainStmt(sb, "val", elem, 1);
        sb.AppendLine("    bool ok = shard_channel_try_send((ShardChannel*)self, &val);");
        if (elem.ContainsRef)
        {
            sb.AppendLine("    if (!ok) {");
            types.EmitReleaseStmt(sb, "val", elem, 2);
            sb.AppendLine("    }");
        }
        sb.AppendLine("    return ok;");
        sb.AppendLine("}");

        if (tryRecvM is not null)
        {
            var optType = tryRecvM.ReturnType;
            sb.AppendLine($"static {types.CType(optType)} sh_rt_chan_tryRecv_{ch.MangledName}(void* self) {{");
            sb.AppendLine($"    {elemC} out = {types.ZeroExpr(elem)};");
            sb.AppendLine("    if (shard_channel_try_recv((ShardChannel*)self, &out)) {");
            if (optType is IrOptionType { IsBareNullableRef: false } opt)
                sb.AppendLine($"        return ({opt.MangledName}){{ .has_value = true, .value = out }};");
            else
                sb.AppendLine("        return out;");
            sb.AppendLine("    }");
            sb.AppendLine($"    return {types.ZeroExpr(optType)};");
            sb.AppendLine("}");
        }

        sb.AppendLine($"static void sh_rt_chan_close_{ch.MangledName}(void* self) {{ shard_channel_close((ShardChannel*)self); }}");
        sb.AppendLine($"static bool sh_rt_chan_isClosed_{ch.MangledName}(void* self) {{ return shard_channel_is_closed((ShardChannel*)self); }}");

        EmitSimpleVTable(sb, ch, ChannelVTableName(ch), new Dictionary<string, string>
        {
            ["send"] = $"sh_rt_chan_send_{ch.MangledName}",
            ["recv"] = $"sh_rt_chan_recv_{ch.MangledName}",
            ["trySend"] = $"sh_rt_chan_trySend_{ch.MangledName}",
            ["tryRecv"] = $"sh_rt_chan_tryRecv_{ch.MangledName}",
            ["close"] = $"sh_rt_chan_close_{ch.MangledName}",
            ["isClosed"] = $"sh_rt_chan_isClosed_{ch.MangledName}"
        });

        sb.AppendLine($"static inline {ch.MangledName} {ChannelNewFnName(ch)}(int64_t cap) {{");
        sb.AppendLine($"    ShardChannel* c = shard_channel_new(cap, sizeof({elemC}), {CDeepCopyEmitter.SlotDropFnName(elem)}, {CDeepCopyEmitter.SlotCopyFnName(elem)});");
        sb.AppendLine($"    return ({ch.MangledName}){{ (void*)c, &{ChannelVTableName(ch)} }};");
        sb.AppendLine("}");
    }

    private void EmitSharedShims(StringBuilder sb, IrInterfaceDecl sh)
    {
        var elem = sh.TypeArgs[0];
        string elemC = types.CType(elem);

        sb.AppendLine($"static {elemC} sh_rt_shared_get_{sh.MangledName}(void* self) {{");
        sb.AppendLine($"    {elemC} val;");
        sb.AppendLine("    memcpy(&val, shard_shared_data((const ShardShared*)self), sizeof(val));");
        types.EmitRetainStmt(sb, "val", elem, 1);
        sb.AppendLine("    return val;");
        sb.AppendLine("}");

        EmitSimpleVTable(sb, sh, SharedVTableName(sh), new Dictionary<string, string>
        {
            ["get"] = $"sh_rt_shared_get_{sh.MangledName}"
        });

        sb.AppendLine($"static inline {sh.MangledName} {SharedNewFnName(sh)}({elemC} value) {{");
        sb.AppendLine($"    {elemC} copied = {types.ZeroExpr(elem)};");
        sb.AppendLine($"    {CDeepCopyEmitter.SlotCopyFnName(elem)}(&value, &copied, true);");
        sb.AppendLine($"    ShardShared* s = shard_shared_new(sizeof({elemC}), &copied, {CDeepCopyEmitter.SlotDropFnName(elem)});");
        sb.AppendLine($"    return ({sh.MangledName}){{ (void*)s, &{SharedVTableName(sh)} }};");
        sb.AppendLine("}");
    }

    private void EmitSimpleVTable(
        StringBuilder sb,
        IrInterfaceDecl iface,
        string vtName,
        Dictionary<string, string> methodMap,
        Dictionary<string, string>? slotMap = null)
    {
        var inits = new List<string>();
        foreach (var _ in iface.BaseInterfaces)
            inits.Add("NULL");
        foreach (var f in iface.Fields)
        {
            inits.Add("NULL");
            if (f.IsVar && f.SetterSlotName is not null)
                inits.Add("NULL");
        }
        foreach (var m in iface.Methods)
            inits.Add(methodMap.TryGetValue(m.MethodName, out var fn) ? fn : "NULL");
        foreach (var s in iface.GenericSlots)
            inits.Add(slotMap is not null && slotMap.TryGetValue(s.MangledSlotName, out var fn) ? fn : "NULL");
        if (inits.Count == 0)
            inits.Add("0u");
        sb.AppendLine($"const {types.VTableTypeName(iface)} {vtName} = {{ {string.Join(", ", inits)} }};");
    }

    public CExprResult? TryEmitStaticCall(
        CallExpr call,
        StaticAccessExpr sa,
        string targetKey,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        CCallEmitter calls,
        CExpressionEmitter exprs,
        int indent)
    {
        if (!IrMonomorphizer.IsStdConcurrencyKey(targetKey))
            return null;

        string libShort = ModulePathHelper.ShortName(targetKey);
        if (libShort == "Channel" && sa.MemberName is "bounded" or "unbounded")
        {
            var retType = calls.ResolveIrType(Symbols.GetExprType(call), scope);
            if (retType is IrInterfaceType chType && Ir.FindInterface(chType.CanonicalKey) is { } chDecl)
            {
                string capExpr = "INT64_C(-1)";
                if (sa.MemberName == "bounded" && call.Arguments.Count == 1)
                {
                    var capVal = exprs.EmitExpr(call.Arguments[0], preamble, scope, fnState, indent, IrType.Int64);
                    capExpr = types.HoistToTemp(preamble, fnState, capVal, indent);
                }
                string tmp = fnState.NextTemp("ch");
                CEmissionState.AppendLine(preamble, indent, $"{chDecl.MangledName} {tmp} = {ChannelNewFnName(chDecl)}({capExpr});");
                return new CExprResult(tmp, retType, true);
            }
        }
        else if (libShort == "Shared" && sa.MemberName == "of" && call.Arguments.Count == 1)
        {
            var retType = calls.ResolveIrType(Symbols.GetExprType(call), scope);
            if (retType is IrInterfaceType shType && Ir.FindInterface(shType.CanonicalKey) is { } shDecl)
            {
                var val = exprs.EmitExpr(call.Arguments[0], preamble, scope, fnState, indent, shDecl.TypeArgs[0]);
                val = types.EmitConvert(preamble, fnState, val, shDecl.TypeArgs[0], indent);
                string valTmp = types.HoistToTemp(preamble, fnState, val, indent);
                string tmp = fnState.NextTemp("sh");
                CEmissionState.AppendLine(preamble, indent, $"{shDecl.MangledName} {tmp} = {SharedNewFnName(shDecl)}({valTmp});");
                if (val.IsOwned && val.Type.ContainsRef)
                    types.EmitReleaseStmt(preamble, valTmp, val.Type, indent);
                return new CExprResult(tmp, retType, true);
            }
        }
        else if (libShort == "Cancellation" && sa.MemberName == "create")
        {
            var cancelSrc = FindConcurrencyInterface("CancellationSource");
            if (cancelSrc is not null)
            {
                string parentExpr = TryResolveActiveCancelExpr(scope, calls, preamble, fnState, indent);
                string tmp = fnState.NextTemp("csrc");
                CEmissionState.AppendLine(preamble, indent, $"ShardCancelNode* {tmp}_n = shard_cancel_node_new({parentExpr});");
                CEmissionState.AppendLine(preamble, indent, $"{cancelSrc.MangledName} {tmp} = {{ (void*){tmp}_n, &sh_rt_cancel_src_vt }};");
                return new CExprResult(tmp, IrTypeConverter.MakeInterface(cancelSrc.CanonicalKey, []), true);
            }
        }
        else if (libShort == "Cancellation" && sa.MemberName == "withTimeout" && call.Arguments.Count == 1)
        {
            var cancelIface = FindConcurrencyInterface("Cancellation");
            if (cancelIface is not null)
            {
                var dur = exprs.EmitExpr(call.Arguments[0], preamble, scope, fnState, indent);
                string durTmp = types.HoistToTemp(preamble, fnState, dur, indent);
                string parentExpr = TryResolveActiveCancelExpr(scope, calls, preamble, fnState, indent);
                string tmp = fnState.NextTemp("cto");
                CEmissionState.AppendLine(preamble, indent, $"ShardCancelNode* {tmp}_n = shard_cancel_with_timeout({durTmp} != NULL ? {durTmp}->millis : INT64_C(0), {parentExpr});");
                if (dur.IsOwned && dur.Type.ContainsRef)
                    types.EmitReleaseStmt(preamble, durTmp, dur.Type, indent);
                CEmissionState.AppendLine(preamble, indent, $"{cancelIface.MangledName} {tmp} = {{ (void*){tmp}_n, &sh_rt_cancel_vt }};");
                return new CExprResult(tmp, IrTypeConverter.MakeInterface(cancelIface.CanonicalKey, []), true);
            }
        }

        return null;
    }

    public string TryResolveActiveCancelExpr(
        CEmitterScope scope,
        CCallEmitter calls,
        StringBuilder preamble,
        CFunctionState fnState,
        int indent)
    {
        var cancelIface = FindConcurrencyInterface("Cancellation");
        if (cancelIface is null)
            return "NULL";
        string? resolved = calls.TryResolveCapabilityExpr(cancelIface.CanonicalKey, IrTypeConverter.MakeInterface(cancelIface.CanonicalKey, []), scope, preamble, fnState, indent);
        return resolved is not null ? $"(ShardCancelNode*)({resolved}).data" : "NULL";
    }
}
