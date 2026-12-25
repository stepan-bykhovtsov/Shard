using System.Text;
using Shard.Backend.C.Ir;
using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C.StdIntrinsics;

/// <summary>
/// Emits C11 host runtime shims and static intrinsic calls for <c>std/bytes</c>
/// (<c>Bytes</c>, <c>ByteBuffer</c>, <c>Utf8Error</c>).
/// </summary>
internal sealed class CBytesEmitter(CEmissionState state, CTypeEmitter types)
{
    private IrProgram Ir => state.Ir;
    private ISymbolTable Symbols => state.Symbols;

    public IrInterfaceDecl? FindBytesInterface(string shortName) =>
        Ir.Interfaces.FirstOrDefault(i =>
            i.TypeArgs.Count == 0
            && IrMonomorphizer.IsStdBytesKey(i.BaseCanonicalKey)
            && ModulePathHelper.ShortName(i.BaseCanonicalKey) == shortName);

    private IrErrorDecl? FindUtf8Error() =>
        Ir.Errors.FirstOrDefault(e =>
            IrMonomorphizer.IsStdBytesKey(e.CanonicalKey)
            && ModulePathHelper.ShortName(e.CanonicalKey) == "Utf8Error");

    public void EmitForwardDecls(StringBuilder sb)
    {
        var bytesIface = FindBytesInterface("Bytes");
        var bbIface = FindBytesInterface("ByteBuffer");
        if (bytesIface is null && bbIface is null)
            return;

        sb.AppendLine("/* === std/bytes runtime shim declarations === */");
        if (bytesIface is not null)
        {
            sb.AppendLine($"extern {bytesIface.MangledName} sh_rt_bytes_empty;");
            sb.AppendLine($"extern const {types.VTableTypeName(bytesIface)} sh_rt_bytes_vt;");
        }
        if (bbIface is not null)
            sb.AppendLine($"extern const {types.VTableTypeName(bbIface)} sh_rt_bb_vt;");
        sb.AppendLine();
    }

    public void EmitShims(StringBuilder sb)
    {
        var bytesIface = FindBytesInterface("Bytes");
        var bbIface = FindBytesInterface("ByteBuffer");
        if (bytesIface is null && bbIface is null)
            return;

        sb.AppendLine("/* === std/bytes runtime shims === */");
        if (bytesIface is not null)
            EmitBytesShims(sb, bytesIface);
        if (bbIface is not null)
            EmitByteBufferShims(sb, bbIface, bytesIface);
        sb.AppendLine();
    }

    private void EmitBytesShims(StringBuilder sb, IrInterfaceDecl bytesIface)
    {
        string bytesC = bytesIface.MangledName;
        var intOpt = IrTypeConverter.MakeOption(IrType.Int64);
        var byteOpt = IrTypeConverter.MakeOption(IrType.UInt8);
        var u16Opt = IrTypeConverter.MakeOption(IrType.UInt16);
        var u32Opt = IrTypeConverter.MakeOption(IrType.UInt32);
        var u64Opt = IrTypeConverter.MakeOption(IrType.UInt64);
        var rawByteArr = IrTypeConverter.MakeRawArray(IrType.UInt8);

        sb.AppendLine("static uint8_t sh_rt_bytes_get(void* self, int64_t idx) { return shard_bytes_get((const ShardBytesView*)self, idx); }");
        sb.AppendLine($"static {types.CType(byteOpt)} sh_rt_bytes_getOrNull(void* self, int64_t idx) {{ uint8_t v = 0u; return shard_bytes_get_or_null((const ShardBytesView*)self, idx, &v) ? {types.FormatWrapOption("v", byteOpt)} : {types.ZeroExpr(byteOpt)}; }}");
        sb.AppendLine("static int64_t sh_rt_bytes_size(void* self) { return shard_bytes_length((const ShardBytesView*)self); }");
        sb.AppendLine("static bool sh_rt_bytes_isEmpty(void* self) { return shard_bytes_is_empty((const ShardBytesView*)self); }");
        sb.AppendLine("static int64_t sh_rt_bytes_length(void* self) { return shard_bytes_length((const ShardBytesView*)self); }");
        sb.AppendLine($"static {bytesC} sh_rt_bytes_slice(void* self, int64_t from, int64_t to) {{ return ({bytesC}){{ (void*)shard_bytes_slice((const ShardBytesView*)self, from, to), &sh_rt_bytes_vt }}; }}");
        sb.AppendLine($"static {bytesC} sh_rt_bytes_sliceFrom(void* self, int64_t from) {{ return ({bytesC}){{ (void*)shard_bytes_slice_from((const ShardBytesView*)self, from), &sh_rt_bytes_vt }}; }}");
        sb.AppendLine($"static {types.CType(intOpt)} sh_rt_bytes_indexOf(void* self, uint8_t target, int64_t from) {{ int64_t out = 0; return shard_bytes_index_of((const ShardBytesView*)self, target, from, &out) ? {types.FormatWrapOption("out", intOpt)} : {types.ZeroExpr(intOpt)}; }}");
        sb.AppendLine($"static {types.CType(intOpt)} sh_rt_bytes_indexOfBytes(void* self, {bytesC} needle, int64_t from) {{ int64_t out = 0; return shard_bytes_index_of_bytes((const ShardBytesView*)self, (const ShardBytesView*)needle.data, from, &out) ? {types.FormatWrapOption("out", intOpt)} : {types.ZeroExpr(intOpt)}; }}");
        sb.AppendLine($"static bool sh_rt_bytes_startsWith(void* self, {bytesC} prefix) {{ return shard_bytes_starts_with((const ShardBytesView*)self, (const ShardBytesView*)prefix.data); }}");
        sb.AppendLine($"static bool sh_rt_bytes_endsWith(void* self, {bytesC} suffix) {{ return shard_bytes_ends_with((const ShardBytesView*)self, (const ShardBytesView*)suffix.data); }}");
        sb.AppendLine("static ShardString* sh_rt_bytes_toUtf8Lossy(void* self) { return shard_bytes_to_utf8_lossy((const ShardBytesView*)self); }");
        sb.AppendLine("static ShardString* sh_rt_bytes_toHex(void* self) { return shard_bytes_to_hex((const ShardBytesView*)self); }");

        var toUtf8M = bytesIface.Methods.FirstOrDefault(m => m.MethodName == "toUtf8");
        var utf8Err = FindUtf8Error();
        if (toUtf8M is not null && toUtf8M.ReturnType is IrResultType res && utf8Err is not null)
        {
            var invVar = utf8Err.Variants.FirstOrDefault(v => v.Name == "InvalidSequence");
            string retC = types.CReturnType(res);
            sb.AppendLine($"static {retC} sh_rt_bytes_toUtf8(void* self) {{");
            sb.AppendLine("    ShardString* str = NULL; int64_t off = INT64_C(0);");
            sb.AppendLine("    if (shard_bytes_to_utf8((const ShardBytesView*)self, &str, &off))");
            sb.AppendLine($"        return ({retC}){{ .is_ok = true, .value = str }};");
            sb.AppendLine($"    {utf8Err.MangledName} err = {types.ZeroExpr(res.ErrorType)};");
            sb.AppendLine($"    err.tag = {invVar?.Tag ?? 0};");
            if (invVar is { Fields: [var offField] })
                sb.AppendLine($"    err.u.{invVar.MangledName}.{offField.MangledName} = off;");
            sb.AppendLine($"    return ({retC}){{ .is_ok = false, .error = err }};");
            sb.AppendLine("}");
        }

        var toRawArrM = bytesIface.Methods.FirstOrDefault(m => m.MethodName == "toRawArray");
        if (toRawArrM is not null)
        {
            string arrMangled = rawByteArr.MangledName;
            if (Ir.RawArrays.Any(a => a.MangledName == arrMangled))
            {
                sb.AppendLine($"static {arrMangled}* sh_rt_bytes_toRawArray(void* self) {{");
                sb.AppendLine("    const ShardBytesView* v = (const ShardBytesView*)self;");
                sb.AppendLine("    size_t n = v ? v->len : 0u;");
                sb.AppendLine($"    {arrMangled}* arr = ({arrMangled}*)shard_alloc(sizeof({arrMangled}) + n * sizeof(uint8_t), &{types.TypeInfoName(arrMangled)});");
                sb.AppendLine("    arr->length = (int64_t)n;");
                sb.AppendLine("    if (n > 0u) memcpy(arr->data, shard_bytes_data(v), n);");
                sb.AppendLine("    return arr;");
                sb.AppendLine("}");
            }
            else
            {
                sb.AppendLine($"static {types.CType(toRawArrM.ReturnType)} sh_rt_bytes_toRawArray(void* self) {{ (void)self; return NULL; }}");
            }
        }

        EmitReadNumHelper(sb, "sh_rt_bytes_readUInt16BE", "uint16_t", u16Opt, "shard_bytes_read_u16_be");
        EmitReadNumHelper(sb, "sh_rt_bytes_readUInt32BE", "uint32_t", u32Opt, "shard_bytes_read_u32_be");
        EmitReadNumHelper(sb, "sh_rt_bytes_readUInt64BE", "uint64_t", u64Opt, "shard_bytes_read_u64_be");
        EmitReadNumHelper(sb, "sh_rt_bytes_readUInt16LE", "uint16_t", u16Opt, "shard_bytes_read_u16_le");
        EmitReadNumHelper(sb, "sh_rt_bytes_readUInt32LE", "uint32_t", u32Opt, "shard_bytes_read_u32_le");
        EmitReadNumHelper(sb, "sh_rt_bytes_readUInt64LE", "uint64_t", u64Opt, "shard_bytes_read_u64_le");

        var methodMap = new Dictionary<string, string>
        {
            ["get"] = "sh_rt_bytes_get",
            ["getOrNull"] = "sh_rt_bytes_getOrNull",
            ["size"] = "sh_rt_bytes_size",
            ["isEmpty"] = "sh_rt_bytes_isEmpty",
            ["length"] = "sh_rt_bytes_length",
            ["slice"] = "sh_rt_bytes_slice",
            ["sliceFrom"] = "sh_rt_bytes_sliceFrom",
            ["indexOf"] = "sh_rt_bytes_indexOf",
            ["indexOfBytes"] = "sh_rt_bytes_indexOfBytes",
            ["startsWith"] = "sh_rt_bytes_startsWith",
            ["endsWith"] = "sh_rt_bytes_endsWith",
            ["toUtf8"] = "sh_rt_bytes_toUtf8",
            ["toUtf8Lossy"] = "sh_rt_bytes_toUtf8Lossy",
            ["toHex"] = "sh_rt_bytes_toHex",
            ["toRawArray"] = "sh_rt_bytes_toRawArray",
            ["readUInt16BE"] = "sh_rt_bytes_readUInt16BE",
            ["readUInt32BE"] = "sh_rt_bytes_readUInt32BE",
            ["readUInt64BE"] = "sh_rt_bytes_readUInt64BE",
            ["readUInt16LE"] = "sh_rt_bytes_readUInt16LE",
            ["readUInt32LE"] = "sh_rt_bytes_readUInt32LE",
            ["readUInt64LE"] = "sh_rt_bytes_readUInt64LE"
        };

        var baseMap = EmitBaseSubVTables(sb, bytesIface, "sh_rt_bytes_base", methodMap);
        ShardCEmitter.EmitSimpleVTable(sb, bytesIface, types, "sh_rt_bytes_vt", methodMap, baseMap);
        sb.AppendLine($"{bytesC} sh_rt_bytes_empty = {{ NULL, &sh_rt_bytes_vt }};");
    }

    private void EmitByteBufferShims(StringBuilder sb, IrInterfaceDecl bbIface, IrInterfaceDecl? bytesIface)
    {
        var intOpt = IrTypeConverter.MakeOption(IrType.Int64);
        var byteOpt = IrTypeConverter.MakeOption(IrType.UInt8);
        string bytesC = bytesIface?.MangledName ?? "void*";
        string WrapBytes(string expr) => bytesIface is not null ? $"({bytesC}){{ (void*)({expr}), &sh_rt_bytes_vt }}" : $"(void*)({expr})";

        sb.AppendLine("static uint8_t sh_rt_bb_get(void* self, int64_t idx) { return shard_bb_get((const ShardByteBuffer*)self, idx); }");
        sb.AppendLine($"static {types.CType(byteOpt)} sh_rt_bb_getOrNull(void* self, int64_t idx) {{ uint8_t v = 0u; return shard_bb_get_or_null((const ShardByteBuffer*)self, idx, &v) ? {types.FormatWrapOption("v", byteOpt)} : {types.ZeroExpr(byteOpt)}; }}");
        sb.AppendLine("static int64_t sh_rt_bb_size(void* self) { return shard_bb_length((const ShardByteBuffer*)self); }");
        sb.AppendLine("static bool sh_rt_bb_isEmpty(void* self) { return shard_bb_is_empty((const ShardByteBuffer*)self); }");
        sb.AppendLine("static int64_t sh_rt_bb_length(void* self) { return shard_bb_length((const ShardByteBuffer*)self); }");
        sb.AppendLine("static int64_t sh_rt_bb_capacity(void* self) { return shard_bb_capacity((const ShardByteBuffer*)self); }");
        sb.AppendLine("static void sh_rt_bb_set(void* self, int64_t idx, uint8_t val) { shard_bb_set((ShardByteBuffer*)self, idx, val); }");
        sb.AppendLine("static void sh_rt_bb_reserve(void* self, int64_t add) { shard_bb_reserve((ShardByteBuffer*)self, add); }");
        sb.AppendLine("static void sh_rt_bb_clear(void* self) { shard_bb_clear((ShardByteBuffer*)self); }");
        sb.AppendLine("static void sh_rt_bb_appendByte(void* self, uint8_t val) { shard_bb_append_byte((ShardByteBuffer*)self, val); }");
        if (bytesIface is not null)
        {
            sb.AppendLine($"static void sh_rt_bb_appendBytes(void* self, {bytesC} src) {{ shard_bb_append_bytes((ShardByteBuffer*)self, (const ShardBytesView*)src.data); }}");
            sb.AppendLine($"static {types.CType(intOpt)} sh_rt_bb_indexOfBytes(void* self, {bytesC} needle, int64_t from) {{ int64_t out = 0; return shard_bb_index_of_bytes((const ShardByteBuffer*)self, (const ShardBytesView*)needle.data, from, &out) ? {types.FormatWrapOption("out", intOpt)} : {types.ZeroExpr(intOpt)}; }}");
        }
        sb.AppendLine("static void sh_rt_bb_appendUtf8(void* self, ShardString* val) { shard_bb_append_utf8((ShardByteBuffer*)self, val); }");
        sb.AppendLine("static void sh_rt_bb_appendUInt16BE(void* self, uint16_t val) { shard_bb_append_u16_be((ShardByteBuffer*)self, val); }");
        sb.AppendLine("static void sh_rt_bb_appendUInt32BE(void* self, uint32_t val) { shard_bb_append_u32_be((ShardByteBuffer*)self, val); }");
        sb.AppendLine("static void sh_rt_bb_appendUInt64BE(void* self, uint64_t val) { shard_bb_append_u64_be((ShardByteBuffer*)self, val); }");
        sb.AppendLine("static void sh_rt_bb_appendUInt16LE(void* self, uint16_t val) { shard_bb_append_u16_le((ShardByteBuffer*)self, val); }");
        sb.AppendLine("static void sh_rt_bb_appendUInt32LE(void* self, uint32_t val) { shard_bb_append_u32_le((ShardByteBuffer*)self, val); }");
        sb.AppendLine("static void sh_rt_bb_appendUInt64LE(void* self, uint64_t val) { shard_bb_append_u64_le((ShardByteBuffer*)self, val); }");
        sb.AppendLine($"static {bytesC} sh_rt_bb_drainPrefix(void* self, int64_t count) {{ return {WrapBytes("shard_bb_drain_prefix((ShardByteBuffer*)self, count)")}; }}");
        sb.AppendLine($"static {bytesC} sh_rt_bb_toBytes(void* self) {{ return {WrapBytes("shard_bb_to_bytes((const ShardByteBuffer*)self)")}; }}");
        sb.AppendLine($"static {bytesC} sh_rt_bb_freeze(void* self) {{ return {WrapBytes("shard_bb_freeze((ShardByteBuffer*)self)")}; }}");

        var methodMap = new Dictionary<string, string>
        {
            ["get"] = "sh_rt_bb_get",
            ["getOrNull"] = "sh_rt_bb_getOrNull",
            ["size"] = "sh_rt_bb_size",
            ["isEmpty"] = "sh_rt_bb_isEmpty",
            ["length"] = "sh_rt_bb_length",
            ["capacity"] = "sh_rt_bb_capacity",
            ["set"] = "sh_rt_bb_set",
            ["reserve"] = "sh_rt_bb_reserve",
            ["clear"] = "sh_rt_bb_clear",
            ["appendByte"] = "sh_rt_bb_appendByte",
            ["appendBytes"] = "sh_rt_bb_appendBytes",
            ["appendUtf8"] = "sh_rt_bb_appendUtf8",
            ["appendUInt16BE"] = "sh_rt_bb_appendUInt16BE",
            ["appendUInt32BE"] = "sh_rt_bb_appendUInt32BE",
            ["appendUInt64BE"] = "sh_rt_bb_appendUInt64BE",
            ["appendUInt16LE"] = "sh_rt_bb_appendUInt16LE",
            ["appendUInt32LE"] = "sh_rt_bb_appendUInt32LE",
            ["appendUInt64LE"] = "sh_rt_bb_appendUInt64LE",
            ["indexOfBytes"] = "sh_rt_bb_indexOfBytes",
            ["drainPrefix"] = "sh_rt_bb_drainPrefix",
            ["toBytes"] = "sh_rt_bb_toBytes",
            ["freeze"] = "sh_rt_bb_freeze"
        };

        var baseMap = EmitBaseSubVTables(sb, bbIface, "sh_rt_bb_base", methodMap);
        ShardCEmitter.EmitSimpleVTable(sb, bbIface, types, "sh_rt_bb_vt", methodMap, baseMap);
    }

    private void EmitReadNumHelper(StringBuilder sb, string fnName, string cNum, IrOptionType optType, string rtFn)
    {
        sb.AppendLine($"static {types.CType(optType)} {fnName}(void* self, int64_t offset) {{");
        sb.AppendLine($"    {cNum} out = 0;");
        sb.AppendLine($"    return {rtFn}((const ShardBytesView*)self, offset, &out) ? {types.FormatWrapOption("out", optType)} : {types.ZeroExpr(optType)};");
        sb.AppendLine("}");
    }

    private Dictionary<string, string> EmitBaseSubVTables(
        StringBuilder sb,
        IrInterfaceDecl iface,
        string prefix,
        Dictionary<string, string> methodMap)
    {
        var baseMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var b in iface.BaseInterfaces)
        {
            if (Ir.FindInterface(b.CanonicalKey) is not { } bDecl)
                continue;
            var subBaseMap = EmitBaseSubVTables(sb, bDecl, $"{prefix}_{bDecl.MangledName}", methodMap);
            string vtName = $"{prefix}_{bDecl.MangledName}_vt";
            ShardCEmitter.EmitSimpleVTable(sb, bDecl, types, vtName, methodMap, subBaseMap);
            baseMap[b.CanonicalKey] = $"&{vtName}";
        }
        return baseMap;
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
        if (!IrMonomorphizer.IsStdBytesKey(targetKey))
            return null;

        string libShort = ModulePathHelper.ShortName(targetKey);
        if (libShort == "Bytes")
            return EmitBytesStaticCall(call, sa.MemberName, preamble, scope, fnState, calls, exprs, indent);
        if (libShort == "ByteBuffer")
            return EmitByteBufferStaticCall(call, sa.MemberName, preamble, scope, fnState, exprs, indent);
        return null;
    }

    private CExprResult? EmitBytesStaticCall(
        CallExpr call,
        string memberName,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        CCallEmitter calls,
        CExpressionEmitter exprs,
        int indent)
    {
        var bytesIface = FindBytesInterface("Bytes");
        if (bytesIface is null)
            return null;
        var bytesType = IrTypeConverter.MakeInterface(bytesIface.CanonicalKey, []);

        switch (memberName)
        {
            case "empty":
            {
                string tmp = fnState.NextTemp("be");
                CEmissionState.AppendLine(preamble, indent, $"{bytesIface.MangledName} {tmp} = ({bytesIface.MangledName}){{ (void*)shard_bytes_empty(), &sh_rt_bytes_vt }};");
                return new CExprResult(tmp, bytesType, false);
            }
            case "fromUtf8" when call.Arguments.Count == 1:
            {
                var arg = HoistArg(call.Arguments[0], IrType.String, preamble, scope, fnState, exprs, indent);
                string tmp = fnState.NextTemp("bu");
                CEmissionState.AppendLine(preamble, indent, $"{bytesIface.MangledName} {tmp} = ({bytesIface.MangledName}){{ (void*)shard_bytes_from_utf8({arg.Code}), &sh_rt_bytes_vt }};");
                return new CExprResult(tmp, bytesType, true);
            }
            case "fromArray" when call.Arguments.Count == 1:
            {
                var arg = HoistArg(call.Arguments[0], null, preamble, scope, fnState, exprs, indent);
                string tmp = fnState.NextTemp("ba");
                CEmissionState.AppendLine(preamble, indent, $"{bytesIface.MangledName} {tmp} = ({bytesIface.MangledName}){{ (void*)shard_bytes_from_raw({arg.Code} ? {arg.Code}->data : NULL, {arg.Code} ? (size_t){arg.Code}->length : 0u), &sh_rt_bytes_vt }};");
                return new CExprResult(tmp, bytesType, true);
            }
            case "fromHex" when call.Arguments.Count == 1:
            {
                var arg = HoistArg(call.Arguments[0], IrType.String, preamble, scope, fnState, exprs, indent);
                var optType = IrTypeConverter.MakeOption(bytesType);
                string viewTmp = fnState.NextTemp("bhv");
                string optTmp = fnState.NextTemp("bho");
                CEmissionState.AppendLine(preamble, indent, $"ShardBytesView* {viewTmp} = shard_bytes_from_hex({arg.Code});");
                CEmissionState.AppendLine(preamble, indent, $"{types.CType(optType)} {optTmp} = {viewTmp} != NULL ? {types.FormatWrapOption($"({bytesIface.MangledName}){{ (void*){viewTmp}, &sh_rt_bytes_vt }}", optType)} : {types.ZeroExpr(optType)};");
                return new CExprResult(optTmp, optType, true);
            }
            case "concat" when call.Arguments.Count == 1:
            {
                var listVal = HoistArg(call.Arguments[0], null, preamble, scope, fnState, exprs, indent);
                if (listVal.Type is not IrInterfaceType listIface)
                    return new CExprResult($"({bytesIface.MangledName}){{ (void*)shard_bytes_empty(), &sh_rt_bytes_vt }}", bytesType, false);
                var listDecl = Ir.FindInterface(listIface.CanonicalKey);
                var sizeM = listDecl?.Methods.FirstOrDefault(m => m.MethodName == "size");
                var getM = listDecl?.Methods.FirstOrDefault(m => m.MethodName == "get");
                if (listDecl is null || sizeM is null || getM is null)
                    return new CExprResult($"({bytesIface.MangledName}){{ (void*)shard_bytes_empty(), &sh_rt_bytes_vt }}", bytesType, false);

                string nVar = fnState.NextTemp("bn");
                string arrVar = fnState.NextTemp("bp");
                string tmp = fnState.NextTemp("bc");
                CEmissionState.AppendLine(preamble, indent, $"int64_t {nVar} = ({listVal.Code}).vtable->{sizeM.MangledSlotName}(({listVal.Code}).data);");
                CEmissionState.AppendLine(preamble, indent, $"ShardBytesView** {arrVar} = {nVar} > 0 ? (ShardBytesView**)malloc((size_t){nVar} * sizeof(ShardBytesView*)) : NULL;");
                CEmissionState.AppendLine(preamble, indent, $"for (int64_t sh_i = 0; sh_i < {nVar}; sh_i++) {{ {bytesIface.MangledName} sh_item = ({listVal.Code}).vtable->{getM.MangledSlotName}(({listVal.Code}).data, sh_i); {arrVar}[sh_i] = (ShardBytesView*)sh_item.data; }}");
                CEmissionState.AppendLine(preamble, indent, $"{bytesIface.MangledName} {tmp} = ({bytesIface.MangledName}){{ (void*)shard_bytes_concat({arrVar}, {nVar}), &sh_rt_bytes_vt }};");
                CEmissionState.AppendLine(preamble, indent, $"for (int64_t sh_i = 0; sh_i < {nVar}; sh_i++) {{ shard_bytes_release({arrVar}[sh_i]); }}");
                CEmissionState.AppendLine(preamble, indent, $"free({arrVar});");
                return new CExprResult(tmp, bytesType, true);
            }
            default:
                _ = calls;
                return null;
        }
    }

    private CExprResult? EmitByteBufferStaticCall(
        CallExpr call,
        string memberName,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        CExpressionEmitter exprs,
        int indent)
    {
        var bbIface = FindBytesInterface("ByteBuffer");
        if (bbIface is null)
            return null;
        var bbType = IrTypeConverter.MakeInterface(bbIface.CanonicalKey, []);

        if (memberName == "empty")
        {
            string tmp = fnState.NextTemp("bb");
            CEmissionState.AppendLine(preamble, indent, $"{bbIface.MangledName} {tmp} = ({bbIface.MangledName}){{ (void*)shard_bb_new(INT64_C(0)), &sh_rt_bb_vt }};");
            return new CExprResult(tmp, bbType, true);
        }
        if (memberName == "withCapacity" && call.Arguments.Count == 1)
        {
            var cap = HoistArg(call.Arguments[0], IrType.Int64, preamble, scope, fnState, exprs, indent);
            string tmp = fnState.NextTemp("bb");
            CEmissionState.AppendLine(preamble, indent, $"{bbIface.MangledName} {tmp} = ({bbIface.MangledName}){{ (void*)shard_bb_new({cap.Code}), &sh_rt_bb_vt }};");
            return new CExprResult(tmp, bbType, true);
        }
        return null;
    }

    private CExprResult HoistArg(
        Expr argExpr,
        IrType? expectedType,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        CExpressionEmitter exprs,
        int indent)
    {
        var res = exprs.EmitExpr(argExpr, preamble, scope, fnState, indent, expectedType);
        string tmp = types.HoistToTemp(preamble, fnState, res, indent);
        if (res.IsOwned && res.Type.ContainsRef)
            fnState.PushCleanup(tmp, res.Type, isTemp: true);
        return new CExprResult(tmp, res.Type, res.IsOwned);
    }
}
