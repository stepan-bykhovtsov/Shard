using System.Text;
using Shard.Backend.C.Ir;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C.Concurrency;

/// <summary>
/// Generates memoized deep-copy (<c>sh_dc_*</c>), slot-copy (<c>sh_dc_copy_*</c>),
/// and slot-drop (<c>sh_dc_drop_*</c>) helpers for types crossing <c>Shared&lt;T&gt;</c>,
/// <c>Channel&lt;T&gt;</c>, and <c>Threads.spawn</c> boundaries.
/// </summary>
internal sealed class CDeepCopyEmitter(CEmissionState state, CTypeEmitter types)
{
    private IrProgram Ir => state.Ir;

    private static readonly HashSet<string> ZeroCopyRuntimeInterfaces = new(StringComparer.Ordinal)
    {
        "Shared", "Cancellation", "Console", "ConsoleInput", "ConsoleOutput",
        "Clock", "Async", "Threads", "Task", "ThreadHandle", "TaskScope",
        "Env", "Net", "TcpListener", "TcpStream"
    };

    private static bool IsZeroCopyStdInterface(IrInterfaceType iface)
    {
        string shortName = ModulePathHelper.ShortName(iface.BaseCanonicalKey);
        if (IrMonomorphizer.IsStdBytesKey(iface.BaseCanonicalKey) && shortName == "Bytes")
            return true;
        if (IrMonomorphizer.IsStdEnvKey(iface.BaseCanonicalKey) && shortName == "Env")
            return true;
        if (IrMonomorphizer.IsStdNetKey(iface.BaseCanonicalKey) && shortName is "Net" or "TcpListener" or "TcpStream")
            return true;
        return IrMonomorphizer.IsStdConcurrencyKey(iface.BaseCanonicalKey)
            && (shortName == "Channel" || ZeroCopyRuntimeInterfaces.Contains(shortName));
    }

    private readonly HashSet<string> _queuedTypes = new(StringComparer.Ordinal);
    private readonly List<IrType> _orderedTypes = [];
    private readonly HashSet<string> _emittedImpls = new(StringComparer.Ordinal);
    private readonly List<IrImplDecl> _orderedImpls = [];
    private readonly HashSet<string> _emittedLambdas = new(StringComparer.Ordinal);
    private readonly List<IrLambdaDecl> _orderedLambdas = [];

    public static string DeepCopyFnName(IrType type) => $"sh_dc_{type.MangledName}";
    public static string SlotCopyFnName(IrType type) => $"sh_dc_copy_{type.MangledName}";
    public static string SlotDropFnName(IrType type) => $"sh_dc_drop_{type.MangledName}";
    public static string ImplDeepCopyFnName(IrImplDecl impl) => $"sh_dc_impl_{impl.MangledName}";
    public static string LambdaDeepCopyFnName(IrLambdaDecl lam) => $"sh_dc_lam_{lam.MangledName}";

    public void CollectClosure()
    {
        var queue = new Queue<IrType>();
        void Enqueue(IrType t)
        {
            if (t is IrVoidType or IrNullType)
                return;
            if (_queuedTypes.Add(t.MangledName))
            {
                _orderedTypes.Add(t);
                queue.Enqueue(t);
            }
        }

        foreach (var t in Ir.DeepCopyTypes)
            Enqueue(t);

        foreach (var iface in Ir.Interfaces)
        {
            string shortName = ModulePathHelper.ShortName(iface.BaseCanonicalKey);
            if (shortName is "Channel" or "Shared" && iface.TypeArgs.Count == 1)
                Enqueue(iface.TypeArgs[0]);
            else if (shortName == "Threads")
            {
                foreach (var slot in iface.GenericSlots.Where(s => s.MethodName == "spawn"))
                {
                    if (slot.Parameters.Count == 1)
                        Enqueue(slot.Parameters[0].Type);
                    if (slot.MethodTypeArgs.Count == 1)
                        Enqueue(slot.MethodTypeArgs[0]);
                }
            }
        }

        foreach (var lam in Ir.Lambdas)
        {
            if (Ir.ThreadSpawnLambdas.Contains(lam.SourceExpr))
            {
                EnqueueLambda(lam, Enqueue);
                Enqueue(lam.FunctionType);
            }
        }

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            switch (cur)
            {
                case IrOptionType opt:
                    Enqueue(opt.InnerType);
                    break;
                case IrResultType res:
                    Enqueue(res.ValueType);
                    Enqueue(res.ErrorType);
                    break;
                case IrRawArrayType arr:
                    Enqueue(arr.ElementType);
                    break;
                case IrDataType d when Ir.FindData(d.CanonicalKey) is { } dd:
                    foreach (var f in dd.Fields)
                        Enqueue(f.Type);
                    break;
                case IrUnionType u when Ir.FindUnion(u.CanonicalKey) is { } ud:
                    foreach (var v in ud.Variants)
                        foreach (var f in v.Fields)
                            Enqueue(f.Type);
                    break;
                case IrErrorFamilyType err when Ir.FindError(err.BaseCanonicalKey) is { } ed:
                    foreach (var v in ed.Variants)
                        foreach (var f in v.Fields)
                            Enqueue(f.Type);
                    break;
                case IrImplType im when (Ir.FindImplByMangled(im.MangledName) ?? Ir.FindImpl(im.CanonicalKey)) is { } implDecl:
                    EnqueueImpl(implDecl, Enqueue);
                    break;
                case IrInterfaceType iface:
                {
                    if (IsZeroCopyStdInterface(iface))
                        break;
                    foreach (var implDecl in Ir.Implementations)
                    {
                        if (!implDecl.IsScoped && CanImplement(implDecl, iface))
                            EnqueueImpl(implDecl, Enqueue);
                    }
                    break;
                }
                case IrFunctionType { IsScoped: false } ft:
                {
                    foreach (var lam in Ir.Lambdas)
                    {
                        if (!lam.IsScoped && lam.FunctionType.MangledName == ft.MangledName)
                            EnqueueLambda(lam, Enqueue);
                    }
                    break;
                }
            }
        }
    }

    private void EnqueueImpl(IrImplDecl impl, Action<IrType> enqueueType)
    {
        if (impl.IsScoped || !_emittedImpls.Add(impl.MangledName))
            return;
        _orderedImpls.Add(impl);
        foreach (var f in impl.Fields)
            enqueueType(f.Type);
        foreach (var cap in impl.UsesCaps)
            enqueueType(cap.InterfaceType);
        foreach (var cv in impl.CapturedVars)
            enqueueType(cv.Type);
        foreach (var del in impl.Delegates)
        {
            if (del.InterfaceType is not null)
                enqueueType(del.InterfaceType);
        }
    }

    private void EnqueueLambda(IrLambdaDecl lam, Action<IrType> enqueueType)
    {
        if (lam.IsScoped || !_emittedLambdas.Add(lam.MangledName))
            return;
        _orderedLambdas.Add(lam);
        foreach (var cv in lam.CapturedVars)
            enqueueType(cv.Type);
    }

    private bool CanImplement(IrImplDecl impl, IrInterfaceType targetIface)
    {
        if (impl.InterfaceType.CanonicalKey == targetIface.CanonicalKey)
            return true;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(impl.InterfaceType.CanonicalKey);
        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            if (!visited.Add(cur) || Ir.FindInterface(cur) is not { } ifaceDecl)
                continue;
            foreach (var b in ifaceDecl.BaseInterfaces)
            {
                if (b.CanonicalKey == targetIface.CanonicalKey)
                    return true;
                queue.Enqueue(b.CanonicalKey);
            }
        }
        return false;
    }

    public void EmitForwardDecls(StringBuilder sb)
    {
        if (_orderedTypes.Count == 0 && _orderedImpls.Count == 0 && _orderedLambdas.Count == 0)
            return;
        sb.AppendLine("/* === Deep-copy & slot-lifecycle forward declarations === */");
        foreach (var impl in _orderedImpls)
            sb.AppendLine($"static inline {impl.MangledName}* {ImplDeepCopyFnName(impl)}({impl.MangledName}* src, ShardDeepCopyCtx* ctx);");
        foreach (var lam in _orderedLambdas)
            sb.AppendLine($"static inline {lam.MangledName}* {LambdaDeepCopyFnName(lam)}({lam.MangledName}* src, ShardDeepCopyCtx* ctx);");
        foreach (var t in _orderedTypes)
        {
            sb.AppendLine($"static inline {types.CType(t)} {DeepCopyFnName(t)}({types.CType(t)} src, ShardDeepCopyCtx* ctx);");
            sb.AppendLine($"static inline void {SlotCopyFnName(t)}(const void* src_raw, void* dst_raw, bool atomic_alloc);");
            sb.AppendLine($"static inline void {SlotDropFnName(t)}(void* slot_raw);");
        }
        sb.AppendLine();
    }

    public void EmitDefinitions(StringBuilder sb)
    {
        if (_orderedTypes.Count == 0 && _orderedImpls.Count == 0 && _orderedLambdas.Count == 0)
            return;
        sb.AppendLine("/* === Deep-copy & slot-lifecycle helpers === */");
        foreach (var impl in _orderedImpls)
            EmitImplDeepCopy(sb, impl);
        foreach (var lam in _orderedLambdas)
            EmitLambdaDeepCopy(sb, lam);
        foreach (var t in _orderedTypes)
            EmitTypeDeepCopyAndSlotOps(sb, t);
        sb.AppendLine();
    }

    private void EmitImplDeepCopy(StringBuilder sb, IrImplDecl impl)
    {
        sb.AppendLine($"static inline {impl.MangledName}* {ImplDeepCopyFnName(impl)}({impl.MangledName}* src, ShardDeepCopyCtx* ctx) {{");
        sb.AppendLine("    if (src == NULL) return NULL;");
        sb.AppendLine("    if ((src->header.flags & SHARD_RC_IMMORTAL) != 0u) return src;");
        sb.AppendLine($"    {impl.MangledName}* cached = ({impl.MangledName}*)shard_deepcopy_lookup(ctx, (const void*)src);");
        sb.AppendLine("    if (cached != NULL) { SHARD_RETAIN(cached); return cached; }");
        sb.AppendLine($"    {impl.MangledName}* dst = ({impl.MangledName}*)shard_deepcopy_alloc(sizeof({impl.MangledName}), &{types.TypeInfoName(impl.MangledName)}, ctx->atomic_alloc);");
        sb.AppendLine("    shard_deepcopy_insert(ctx, (const void*)src, (void*)dst);");
        foreach (var cap in impl.UsesCaps)
            sb.AppendLine($"    dst->{cap.MangledName} = {CallDeepCopy(cap.InterfaceType, $"src->{cap.MangledName}")};");
        foreach (var del in impl.Delegates)
        {
            if (del.InterfaceType is null) continue;
            string df = del.IsDelegateAll ? "sh_delegate" : $"sh_del_{IrMangler.MangleSegment(del.InterfaceType.CanonicalKey)}";
            sb.AppendLine($"    dst->{df} = {CallDeepCopy(del.InterfaceType, $"src->{df}")};");
        }
        foreach (var cv in impl.CapturedVars)
        {
            if (cv.ByRef) continue;
            sb.AppendLine($"    dst->{cv.FieldName} = {CallDeepCopy(cv.Type, $"src->{cv.FieldName}")};");
        }
        foreach (var f in impl.Fields)
        {
            if (f.IsScopedField) continue;
            sb.AppendLine($"    dst->{f.MangledName} = {CallDeepCopy(f.Type, $"src->{f.MangledName}")};");
        }
        sb.AppendLine("    (void)ctx;");
        sb.AppendLine("    return dst;");
        sb.AppendLine("}");
    }

    private void EmitLambdaDeepCopy(StringBuilder sb, IrLambdaDecl lam)
    {
        sb.AppendLine($"static inline {lam.MangledName}* {LambdaDeepCopyFnName(lam)}({lam.MangledName}* src, ShardDeepCopyCtx* ctx) {{");
        sb.AppendLine("    if (src == NULL) return NULL;");
        sb.AppendLine("    if ((src->header.flags & SHARD_RC_IMMORTAL) != 0u) return src;");
        sb.AppendLine($"    {lam.MangledName}* cached = ({lam.MangledName}*)shard_deepcopy_lookup(ctx, (const void*)src);");
        sb.AppendLine("    if (cached != NULL) { SHARD_RETAIN(cached); return cached; }");
        sb.AppendLine($"    {lam.MangledName}* dst = ({lam.MangledName}*)shard_deepcopy_alloc(sizeof({lam.MangledName}), &{types.TypeInfoName(lam.MangledName)}, ctx->atomic_alloc);");
        sb.AppendLine("    shard_deepcopy_insert(ctx, (const void*)src, (void*)dst);");
        sb.AppendLine("    dst->fn = src->fn;");
        foreach (var cv in lam.CapturedVars)
        {
            if (cv.ByRef) continue;
            sb.AppendLine($"    dst->{cv.FieldName} = {CallDeepCopy(cv.Type, $"src->{cv.FieldName}")};");
        }
        sb.AppendLine("    (void)ctx;");
        sb.AppendLine("    return dst;");
        sb.AppendLine("}");
    }

    private void EmitTypeDeepCopyAndSlotOps(StringBuilder sb, IrType t)
    {
        string cType = types.CType(t);
        sb.AppendLine($"static inline {cType} {DeepCopyFnName(t)}({cType} src, ShardDeepCopyCtx* ctx) {{");
        sb.AppendLine("    (void)ctx;");
        switch (t)
        {
            case IrStringType:
                sb.AppendLine("    return shard_str_retain(src);");
                break;

            case IrRawArrayType arr:
                sb.AppendLine("    if (src == NULL) return NULL;");
                sb.AppendLine("    if ((src->header.flags & SHARD_RC_IMMORTAL) != 0u) return src;");
                sb.AppendLine($"    {cType} cached = ({cType})shard_deepcopy_lookup(ctx, (const void*)src);");
                sb.AppendLine("    if (cached != NULL) { SHARD_RETAIN(cached); return cached; }");
                sb.AppendLine($"    size_t n = (size_t)(src->length > 0 ? src->length : 0);");
                sb.AppendLine($"    {cType} dst = ({cType})shard_deepcopy_alloc(sizeof({arr.MangledName}) + n * sizeof({types.CType(arr.ElementType)}), &{types.TypeInfoName(arr.MangledName)}, ctx->atomic_alloc);");
                sb.AppendLine("    shard_deepcopy_insert(ctx, (const void*)src, (void*)dst);");
                sb.AppendLine("    dst->length = src->length;");
                sb.AppendLine("    for (size_t i = 0u; i < n; i++) {");
                sb.AppendLine($"        dst->data[i] = {CallDeepCopy(arr.ElementType, "src->data[i]")};");
                sb.AppendLine("    }");
                sb.AppendLine("    return dst;");
                break;

            case IrDataType d when Ir.FindData(d.CanonicalKey) is { } dd:
                sb.AppendLine("    if (src == NULL) return NULL;");
                sb.AppendLine("    if ((src->header.flags & SHARD_RC_IMMORTAL) != 0u) return src;");
                sb.AppendLine($"    {cType} cached = ({cType})shard_deepcopy_lookup(ctx, (const void*)src);");
                sb.AppendLine("    if (cached != NULL) { SHARD_RETAIN(cached); return cached; }");
                sb.AppendLine($"    {cType} dst = ({cType})shard_deepcopy_alloc(sizeof({d.MangledName}), &{types.TypeInfoName(d.MangledName)}, ctx->atomic_alloc);");
                sb.AppendLine("    shard_deepcopy_insert(ctx, (const void*)src, (void*)dst);");
                foreach (var f in dd.Fields)
                    sb.AppendLine($"    dst->{f.MangledName} = {CallDeepCopy(f.Type, $"src->{f.MangledName}")};");
                sb.AppendLine("    return dst;");
                break;

            case IrUnionType u when Ir.FindUnion(u.CanonicalKey) is { } ud:
                if (u.IsHeap)
                {
                    sb.AppendLine("    if (src == NULL) return NULL;");
                    sb.AppendLine("    if ((src->header.flags & SHARD_RC_IMMORTAL) != 0u) return src;");
                    sb.AppendLine($"    {cType} cached = ({cType})shard_deepcopy_lookup(ctx, (const void*)src);");
                    sb.AppendLine("    if (cached != NULL) { SHARD_RETAIN(cached); return cached; }");
                    sb.AppendLine($"    {cType} dst = ({cType})shard_deepcopy_alloc(sizeof({u.MangledName}), &{types.TypeInfoName(u.MangledName)}, ctx->atomic_alloc);");
                    sb.AppendLine("    shard_deepcopy_insert(ctx, (const void*)src, (void*)dst);");
                    sb.AppendLine("    dst->tag = src->tag;");
                    EmitVariantSwitchCopy(sb, ud.Variants, "dst->", "src->");
                    sb.AppendLine("    return dst;");
                }
                else
                {
                    sb.AppendLine($"    {cType} dst = src;");
                    EmitVariantSwitchCopy(sb, ud.Variants, "dst.", "src.");
                    sb.AppendLine("    return dst;");
                }
                break;

            case IrErrorFamilyType err when Ir.FindError(err.BaseCanonicalKey) is { } ed:
                sb.AppendLine($"    {cType} dst = src;");
                EmitVariantSwitchCopy(sb, ed.Variants, "dst.", "src.");
                sb.AppendLine("    return dst;");
                break;

            case IrOptionType opt:
                if (opt.IsBareNullableRef)
                {
                    sb.AppendLine($"    return {CallDeepCopy(opt.InnerType, "src")};");
                }
                else
                {
                    sb.AppendLine($"    {cType} dst = src;");
                    sb.AppendLine($"    if (src.has_value) dst.value = {CallDeepCopy(opt.InnerType, "src.value")};");
                    sb.AppendLine("    return dst;");
                }
                break;

            case IrResultType res:
                sb.AppendLine($"    {cType} dst = src;");
                sb.AppendLine("    if (src.is_ok) {");
                sb.AppendLine($"        dst.value = {CallDeepCopy(res.ValueType, "src.value")};");
                sb.AppendLine("    } else {");
                sb.AppendLine($"        dst.error = {CallDeepCopy(res.ErrorType, "src.error")};");
                sb.AppendLine("    }");
                sb.AppendLine("    return dst;");
                break;

            case IrImplType im when (Ir.FindImplByMangled(im.MangledName) ?? Ir.FindImpl(im.CanonicalKey)) is { } implDecl:
                sb.AppendLine(implDecl.IsScoped
                    ? "    SHARD_RETAIN(src); return src;"
                    : $"    return {ImplDeepCopyFnName(implDecl)}(src, ctx);");
                break;

            case IrInterfaceType iface:
            {
                string shortName = ModulePathHelper.ShortName(iface.BaseCanonicalKey);
                sb.AppendLine("    if (src.data == NULL) return src;");
                if (IrMonomorphizer.IsStdConcurrencyKey(iface.BaseCanonicalKey) && shortName == "Channel")
                {
                    sb.AppendLine("    shard_channel_mark_shared((ShardChannel*)src.data);");
                    sb.AppendLine("    SHARD_RETAIN(src.data);");
                    sb.AppendLine("    return src;");
                }
                else if (IsZeroCopyStdInterface(iface))
                {
                    sb.AppendLine("    SHARD_RETAIN(src.data);");
                    sb.AppendLine("    return src;");
                }
                else
                {
                    sb.AppendLine("    ShardRcHeader* hdr = (ShardRcHeader*)src.data;");
                    sb.AppendLine("    if ((hdr->flags & SHARD_RC_IMMORTAL) != 0u) return src;");
                    foreach (var implDecl in _orderedImpls)
                    {
                        if (!CanImplement(implDecl, iface)) continue;
                        sb.AppendLine($"    if (hdr->type_info == &{types.TypeInfoName(implDecl.MangledName)}) {{");
                        sb.AppendLine($"        return ({cType}){{ (void*){ImplDeepCopyFnName(implDecl)}(({implDecl.MangledName}*)src.data, ctx), src.vtable }};");
                        sb.AppendLine("    }");
                    }
                    sb.AppendLine("    SHARD_RETAIN(src.data);");
                    sb.AppendLine("    return src;");
                }
                break;
            }

            case IrFunctionType { IsScoped: false } ft:
                sb.AppendLine("    if (src == NULL) return NULL;");
                sb.AppendLine("    ShardRcHeader* hdr = (ShardRcHeader*)src;");
                sb.AppendLine("    if ((hdr->flags & SHARD_RC_IMMORTAL) != 0u) return src;");
                foreach (var lam in _orderedLambdas)
                {
                    if (lam.FunctionType.MangledName != ft.MangledName) continue;
                    sb.AppendLine($"    if (hdr->type_info == &{types.TypeInfoName(lam.MangledName)}) {{");
                    sb.AppendLine($"        return ({cType}){LambdaDeepCopyFnName(lam)}(({lam.MangledName}*)src, ctx);");
                    sb.AppendLine("    }");
                }
                sb.AppendLine("    SHARD_RETAIN(src);");
                sb.AppendLine("    return src;");
                break;

            default:
                sb.AppendLine("    return src;");
                break;
        }
        sb.AppendLine("}");

        sb.AppendLine($"static inline void {SlotCopyFnName(t)}(const void* src_raw, void* dst_raw, bool atomic_alloc) {{");
        sb.AppendLine($"    {cType} src;");
        sb.AppendLine("    memcpy(&src, src_raw, sizeof(src));");
        sb.AppendLine("    ShardDeepCopyCtx ctx;");
        sb.AppendLine("    shard_deepcopy_init(&ctx, atomic_alloc);");
        sb.AppendLine($"    {cType} dst = {DeepCopyFnName(t)}(src, &ctx);");
        sb.AppendLine("    shard_deepcopy_free(&ctx);");
        sb.AppendLine("    memcpy(dst_raw, &dst, sizeof(dst));");
        sb.AppendLine("}");

        sb.AppendLine($"static inline void {SlotDropFnName(t)}(void* slot_raw) {{");
        if (t.ContainsRef)
        {
            sb.AppendLine($"    {cType} val;");
            sb.AppendLine("    memcpy(&val, slot_raw, sizeof(val));");
            types.EmitReleaseStmt(sb, "val", t, 1);
        }
        else
        {
            sb.AppendLine("    (void)slot_raw;");
        }
        sb.AppendLine("}");
    }

    private void EmitVariantSwitchCopy(StringBuilder sb, IReadOnlyList<IrErrorVariant> variants, string dstPrefix, string srcPrefix)
    {
        var refVariants = variants.Where(v => v.HasRefFields).ToList();
        if (refVariants.Count == 0)
            return;
        sb.AppendLine($"    switch ({srcPrefix}tag) {{");
        foreach (var v in refVariants)
        {
            sb.AppendLine($"        case {v.Tag}:");
            foreach (var f in v.Fields)
            {
                if (!f.Type.ContainsRef) continue;
                sb.AppendLine($"            {dstPrefix}u.{v.MangledName}.{f.MangledName} = {CallDeepCopy(f.Type, $"{srcPrefix}u.{v.MangledName}.{f.MangledName}")};");
            }
            sb.AppendLine("            break;");
        }
        sb.AppendLine("        default: break;");
        sb.AppendLine("    }");
    }

    private string CallDeepCopy(IrType type, string expr) =>
        _queuedTypes.Contains(type.MangledName)
            ? $"{DeepCopyFnName(type)}({expr}, ctx)"
            : expr;
}
