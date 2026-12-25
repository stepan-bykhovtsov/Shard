using System.Text;
using Shard.Backend.C.Ir;
using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C.Calls;

/// <summary>
/// Emits intrinsic C11 runtime calls for <c>RawArray</c>, <c>String</c>, <c>string</c> instance
/// methods, and empty <c>List&lt;T&gt;</c> construction.
/// </summary>
internal sealed class BuiltinCallEmitter(CEmissionState state, CTypeEmitter types, CCallEmitter calls)
{
    private IrProgram Ir => state.Ir;
    private ISymbolTable Symbols => state.Symbols;

    public CExprResult EmitRawArrayStaticCall(
        CallExpr call,
        string methodName,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType)
    {
        var callType = calls.ResolveIrType(Symbols.GetExprType(call), scope);
        return methodName switch
        {
            "alloc" => EmitRawArrayAlloc(call, callType, expectedType, isFilled: false, preamble, scope, fnState, indent),
            "filled" => EmitRawArrayAlloc(call, callType, expectedType, isFilled: true, preamble, scope, fnState, indent),
            "copy" => EmitRawArrayCopy(call, preamble, scope, fnState, indent),
            _ => new CExprResult("", IrType.Void, false)
        };
    }

    private CExprResult EmitRawArrayAlloc(
        CallExpr call,
        IrType callType,
        IrType? expectedType,
        bool isFilled,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        string sizeTmp = HoistArg(call.Arguments[0], IrType.Int64, preamble, scope, fnState, indent).Code;
        IrType defaultElem = isFilled ? IrType.Int64 : IrTypeConverter.MakeOption(IrType.Int64);
        var arrType = (callType as IrRawArrayType) ?? (expectedType as IrRawArrayType) ?? IrTypeConverter.MakeRawArray(defaultElem);
        string? elemTmp = null;
        if (isFilled)
        {
            var elemVal = calls.ExprEmitter.EmitExpr(call.Arguments[1], preamble, scope, fnState, indent, arrType.ElementType);
            elemVal = types.EmitConvert(preamble, fnState, elemVal, arrType.ElementType, indent);
            elemTmp = types.HoistToTemp(preamble, fnState, elemVal, indent);
            if (elemVal.IsOwned && elemVal.Type.ContainsRef)
                fnState.PushCleanup(elemTmp, elemVal.Type, isTemp: true);
        }

        string arrTmp = fnState.NextTemp("arr");
        string fnLabel = isFilled ? "RawArray::filled" : "RawArray::alloc";
        CEmissionState.AppendLine(preamble, indent, $"if ({sizeTmp} < 0) {{ shard_panic_cstr(\"{fnLabel} negative size\"); }}");
        if (fnState.UnwindEnabled)
            calls.EmitUnwindReturn(preamble, fnState, indent);
        CEmissionState.AppendLine(preamble, indent, $"{arrType.MangledName}* {arrTmp} = ({arrType.MangledName}*)shard_alloc(sizeof({arrType.MangledName}) + (size_t){sizeTmp} * sizeof({types.CType(arrType.ElementType)}), &{types.TypeInfoName(arrType.MangledName)});");
        CEmissionState.AppendLine(preamble, indent, $"{arrTmp}->length = {sizeTmp};");
        if (isFilled && elemTmp is not null)
        {
            CEmissionState.AppendLine(preamble, indent, $"for (int64_t sh_i = 0; sh_i < {sizeTmp}; sh_i++) {{");
            types.EmitRetainStmt(preamble, elemTmp, arrType.ElementType, indent + 1);
            CEmissionState.AppendLine(preamble, indent + 1, $"{arrTmp}->data[sh_i] = {elemTmp};");
            CEmissionState.AppendLine(preamble, indent, "}");
        }
        return new CExprResult(arrTmp, arrType, true);
    }

    private CExprResult EmitRawArrayCopy(
        CallExpr call,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        var src = HoistArg(call.Arguments[0], null, preamble, scope, fnState, indent);
        string srcIdx = HoistArg(call.Arguments[1], IrType.Int64, preamble, scope, fnState, indent).Code;
        var dst = HoistArg(call.Arguments[2], null, preamble, scope, fnState, indent);
        string dstIdx = HoistArg(call.Arguments[3], IrType.Int64, preamble, scope, fnState, indent).Code;
        string count = HoistArg(call.Arguments[4], IrType.Int64, preamble, scope, fnState, indent).Code;

        var elemType = (src.Type as IrRawArrayType)?.ElementType ?? (dst.Type as IrRawArrayType)?.ElementType ?? IrType.Int64;
        CEmissionState.AppendLine(preamble, indent, $"if (shard_raw_array_check_copy({src.Code}->length, {srcIdx}, {dst.Code}->length, {dstIdx}, {count}) && {count} > 0) {{");
        if (elemType.ContainsRef)
        {
            CEmissionState.AppendLine(preamble, indent + 1, $"for (int64_t sh_i = 0; sh_i < {count}; sh_i++) {{");
            types.EmitRetainStmt(preamble, $"{src.Code}->data[{srcIdx} + sh_i]", elemType, indent + 2);
            CEmissionState.AppendLine(preamble, indent + 1, "}");
            CEmissionState.AppendLine(preamble, indent + 1, $"for (int64_t sh_i = 0; sh_i < {count}; sh_i++) {{");
            types.EmitReleaseStmt(preamble, $"{dst.Code}->data[{dstIdx} + sh_i]", elemType, indent + 2);
            CEmissionState.AppendLine(preamble, indent + 1, "}");
        }
        CEmissionState.AppendLine(preamble, indent + 1, $"memmove(&{dst.Code}->data[{dstIdx}], &{src.Code}->data[{srcIdx}], (size_t){count} * sizeof({types.CType(elemType)}));");
        CEmissionState.AppendLine(preamble, indent, "}");
        if (fnState.UnwindEnabled)
            calls.EmitUnwindReturn(preamble, fnState, indent);
        return new CExprResult("", IrType.Void, false);
    }

    public CExprResult EmitRawArrayInstanceCall(
        CallExpr call,
        CExprResult targetVal,
        IrRawArrayType arrType,
        string methodName,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        if (methodName == "length")
            return new CExprResult($"({targetVal.Code})->length", IrType.Int64, false);

        if (methodName == "get")
        {
            string idx = HoistArg(call.Arguments[0], IrType.Int64, preamble, scope, fnState, indent).Code;
            CEmissionState.AppendLine(preamble, indent, $"shard_check_bounds({idx}, ({targetVal.Code})->length, \"RawArray index out of bounds\");");
            if (fnState.UnwindEnabled)
                calls.EmitUnwindReturn(preamble, fnState, indent);
            string retTmp = fnState.NextTemp("ae");
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(arrType.ElementType)} {retTmp} = ({targetVal.Code})->data[{idx}];");
            return new CExprResult(retTmp, arrType.ElementType, false);
        }

        if (methodName == "set")
        {
            string idx = HoistArg(call.Arguments[0], IrType.Int64, preamble, scope, fnState, indent).Code;
            var valRes = calls.ExprEmitter.EmitExpr(call.Arguments[1], preamble, scope, fnState, indent, arrType.ElementType);
            valRes = types.EmitConvert(preamble, fnState, valRes, arrType.ElementType, indent);
            valRes = types.EnsureOwned(preamble, fnState, valRes, indent);
            CEmissionState.AppendLine(preamble, indent, $"shard_check_bounds({idx}, ({targetVal.Code})->length, \"RawArray index out of bounds\");");
            if (fnState.UnwindEnabled)
                calls.EmitUnwindReturn(preamble, fnState, indent);
            if (arrType.ElementType.ContainsRef)
            {
                string oldTmp = fnState.NextTemp("old");
                CEmissionState.AppendLine(preamble, indent, $"{types.CType(arrType.ElementType)} {oldTmp} = ({targetVal.Code})->data[{idx}];");
                CEmissionState.AppendLine(preamble, indent, $"({targetVal.Code})->data[{idx}] = {valRes.Code};");
                types.EmitReleaseStmt(preamble, oldTmp, arrType.ElementType, indent);
            }
            else
            {
                CEmissionState.AppendLine(preamble, indent, $"({targetVal.Code})->data[{idx}] = {valRes.Code};");
            }
        }
        return new CExprResult("", IrType.Void, false);
    }

    public CExprResult EmitStringStaticCall(
        CallExpr call,
        string methodName,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        var args = HoistArgs(call.Arguments, preamble, scope, fnState, indent);
        return methodName switch
        {
            "empty" => new CExprResult("shard_str_empty()", IrType.String, false),
            "charRepeated" => new CExprResult($"shard_str_char_repeated({args[0].Code}, {args[1].Code})", IrType.String, true),
            "fromChar" => new CExprResult($"shard_str_from_char({args[0].Code})", IrType.String, true),
            "fromInt" => new CExprResult($"shard_str_from_int({args[0].Code})", IrType.String, true),
            "fromDouble" => new CExprResult($"shard_str_from_double({args[0].Code})", IrType.String, true),
            "fromBool" => new CExprResult($"shard_str_from_bool({args[0].Code})", IrType.String, true),
            "isNullOrEmpty" => new CExprResult($"shard_str_is_null_or_empty({args[0].Code})", IrType.Bool, false),
            "isNullOrBlank" => new CExprResult($"shard_str_is_null_or_blank({args[0].Code})", IrType.Bool, false),
            "compare" => new CExprResult($"shard_str_compare({args[0].Code}, {args[1].Code})", IrType.Int64, false),
            "equalsIgnoreCase" => new CExprResult($"shard_str_equals_ignore_case({args[0].Code}, {args[1].Code})", IrType.Bool, false),
            "parseInt" => EmitOptionOutCall(IrType.Int64, "pi", $"shard_str_parse_int({args[0].Code}, &{{0}})", preamble, fnState, indent),
            "parseDouble" => EmitOptionOutCall(IrType.Double, "pd", $"shard_str_parse_double({args[0].Code}, &{{0}})", preamble, fnState, indent),
            "parseBool" => EmitOptionOutCall(IrType.Bool, "pb", $"shard_str_parse_bool({args[0].Code}, &{{0}})", preamble, fnState, indent),
            "fromChars" => EmitStringFromList(args[0], "shard_char", "cb", $"shard_str_from_chars({{0}}, {{1}})", releaseItems: false, preamble, fnState, indent),
            "join" => EmitStringFromList(args[1], "ShardString*", "ps", $"shard_str_join({args[0].Code}, {{0}}, {{1}})", releaseItems: true, preamble, fnState, indent),
            "concat" => EmitStringFromList(args[0], "ShardString*", "ps", "shard_str_concat_many({0}, {1})", releaseItems: true, preamble, fnState, indent),
            _ => new CExprResult("shard_str_empty()", IrType.String, false)
        };
    }

    public CExprResult EmitStringInstanceCall(
        CallExpr call,
        CExprResult target,
        string methodName,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        var args = HoistArgs(call.Arguments, preamble, scope, fnState, indent);
        return methodName switch
        {
            "length" => new CExprResult($"shard_str_length({target.Code})", IrType.Int64, false),
            "byteLength" => new CExprResult($"((int64_t)shard_str_byte_len({target.Code}))", IrType.Int64, false),
            "cursor" => EmitCursorCall(target.Code, preamble, fnState, indent),
            "sliceBytes" => EmitUnwindingStrCall("sb", $"shard_str_slice_bytes({target.Code}, {args[0].Code}, {args[1].Code})", preamble, fnState, indent),
            "isEmpty" => new CExprResult($"shard_str_is_empty({target.Code})", IrType.Bool, false),
            "isBlank" => new CExprResult($"shard_str_is_blank({target.Code})", IrType.Bool, false),
            "get" or "charAt" => EmitCharAtCall(target.Code, args[0].Code, preamble, fnState, indent),
            "charAtOrNull" => EmitOptionOutCall(IrType.Char, "ch", $"shard_str_char_at_or_null({target.Code}, {args[0].Code}, &{{0}})", preamble, fnState, indent),
            "contains" => new CExprResult($"shard_str_contains({target.Code}, {args[0].Code})", IrType.Bool, false),
            "startsWith" => new CExprResult($"shard_str_starts_with({target.Code}, {args[0].Code})", IrType.Bool, false),
            "endsWith" => new CExprResult($"shard_str_ends_with({target.Code}, {args[0].Code})", IrType.Bool, false),
            "indexOf" => EmitOptionOutCall(IrType.Int64, "idx", $"shard_str_index_of({target.Code}, {args[0].Code}, &{{0}})", preamble, fnState, indent),
            "indexOfFrom" => EmitOptionOutCall(IrType.Int64, "idx", $"shard_str_index_of_from({target.Code}, {args[0].Code}, {args[1].Code}, &{{0}})", preamble, fnState, indent),
            "lastIndexOf" => EmitOptionOutCall(IrType.Int64, "idx", $"shard_str_last_index_of({target.Code}, {args[0].Code}, &{{0}})", preamble, fnState, indent),
            "substringFrom" => EmitUnwindingStrCall("sub", $"shard_str_substring_from({target.Code}, {args[0].Code})", preamble, fnState, indent),
            "substring" => EmitUnwindingStrCall("sub", $"shard_str_substring({target.Code}, {args[0].Code}, {args[1].Code})", preamble, fnState, indent),
            "toLower" => EmitOwnedStrCall($"shard_str_to_lower({target.Code})", preamble, fnState, indent),
            "toUpper" => EmitOwnedStrCall($"shard_str_to_upper({target.Code})", preamble, fnState, indent),
            "trim" => EmitOwnedStrCall($"shard_str_trim({target.Code})", preamble, fnState, indent),
            "trimStart" => EmitOwnedStrCall($"shard_str_trim_start({target.Code})", preamble, fnState, indent),
            "trimEnd" => EmitOwnedStrCall($"shard_str_trim_end({target.Code})", preamble, fnState, indent),
            "padLeft" => EmitOwnedStrCall($"shard_str_pad_left({target.Code}, {args[0].Code}, {args[1].Code})", preamble, fnState, indent),
            "padRight" => EmitOwnedStrCall($"shard_str_pad_right({target.Code}, {args[0].Code}, {args[1].Code})", preamble, fnState, indent),
            "replace" => EmitOwnedStrCall($"shard_str_replace({target.Code}, {args[0].Code}, {args[1].Code})", preamble, fnState, indent),
            "remove" => EmitUnwindingStrCall("rem", $"shard_str_remove({target.Code}, {args[0].Code}, {args[1].Code})", preamble, fnState, indent),
            "insert" => EmitUnwindingStrCall("ins", $"shard_str_insert({target.Code}, {args[0].Code}, {args[1].Code})", preamble, fnState, indent),
            "toChars" => EmitBufferToList(IrType.Char, "shard_char", "cn", "ca", $"shard_str_to_chars({target.Code}, &{{0}})", releaseItems: false, preamble, scope, fnState, indent),
            "split" => EmitBufferToList(IrType.String, "ShardString*", "sc", "sp", $"shard_str_split({target.Code}, {args[0].Code}, &{{0}})", releaseItems: true, preamble, scope, fnState, indent),
            "splitChar" => EmitBufferToList(IrType.String, "ShardString*", "sc", "sp", $"shard_str_split_char({target.Code}, {args[0].Code}, &{{0}})", releaseItems: true, preamble, scope, fnState, indent),
            "splitLines" => EmitBufferToList(IrType.String, "ShardString*", "sc", "sp", $"shard_str_split_lines({target.Code}, &{{0}})", releaseItems: true, preamble, scope, fnState, indent),
            _ => new CExprResult("shard_str_empty()", IrType.String, false)
        };
    }

    private CExprResult EmitOptionOutCall(
        IrType innerType,
        string prefix,
        string callFormat,
        StringBuilder preamble,
        CFunctionState fnState,
        int indent)
    {
        var opt = IrTypeConverter.MakeOption(innerType);
        string outVar = fnState.NextTemp(prefix);
        string resVar = fnState.NextTemp("opt");
        CEmissionState.AppendLine(preamble, indent, $"{types.CType(innerType)} {outVar} = {types.ZeroExpr(innerType)};");
        CEmissionState.AppendLine(preamble, indent, $"{types.CType(opt)} {resVar} = {string.Format(callFormat, outVar)} ? {types.FormatWrapOption(outVar, opt)} : {types.NullExpr(opt)};");
        return new CExprResult(resVar, opt, false);
    }

    private CExprResult EmitCursorCall(string strExpr, StringBuilder preamble, CFunctionState fnState, int indent)
    {
        string curVar = fnState.NextTemp("cur");
        CEmissionState.AppendLine(preamble, indent, $"ShardStrCursor {curVar} = shard_str_cursor_new({strExpr});");
        return new CExprResult(curVar, IrType.StringCursor, false);
    }

    private CExprResult EmitCharAtCall(string strExpr, string idxExpr, StringBuilder preamble, CFunctionState fnState, int indent)
    {
        string cTmp = fnState.NextTemp("ch");
        CEmissionState.AppendLine(preamble, indent, $"uint32_t {cTmp} = shard_str_char_at({strExpr}, {idxExpr});");
        if (fnState.UnwindEnabled)
            calls.EmitUnwindReturn(preamble, fnState, indent);
        return new CExprResult(cTmp, IrType.Char, false);
    }

    private CExprResult EmitOwnedStrCall(string expr, StringBuilder preamble, CFunctionState fnState, int indent)
    {
        string tmp = fnState.NextTemp("str");
        CEmissionState.AppendLine(preamble, indent, $"ShardString* {tmp} = {expr};");
        return new CExprResult(tmp, IrType.String, true);
    }

    private CExprResult EmitUnwindingStrCall(string prefix, string expr, StringBuilder preamble, CFunctionState fnState, int indent)
    {
        string tmp = fnState.NextTemp(prefix);
        CEmissionState.AppendLine(preamble, indent, $"ShardString* {tmp} = {expr};");
        if (fnState.UnwindEnabled)
            calls.EmitUnwindReturn(preamble, fnState, indent);
        return new CExprResult(tmp, IrType.String, true);
    }

    private CExprResult EmitStringFromList(
        CExprResult listVal,
        string cElemType,
        string bufPrefix,
        string callFormat,
        bool releaseItems,
        StringBuilder preamble,
        CFunctionState fnState,
        int indent)
    {
        if (listVal.Type is not IrInterfaceType listIface)
            return new CExprResult("shard_str_empty()", IrType.String, false);
        var listDecl = Ir.FindInterface(listIface.CanonicalKey);
        var sizeM = listDecl?.Methods.FirstOrDefault(m => m.MethodName == "size");
        var getM = listDecl?.Methods.FirstOrDefault(m => m.MethodName == "get");
        if (listDecl is null || sizeM is null || getM is null)
            return new CExprResult("shard_str_empty()", IrType.String, false);

        string nVar = fnState.NextTemp("n");
        string bufVar = fnState.NextTemp(bufPrefix);
        string resVar = fnState.NextTemp("str");
        CEmissionState.AppendLine(preamble, indent, $"int64_t {nVar} = ({listVal.Code}).vtable->{sizeM.MangledSlotName}(({listVal.Code}).data);");
        CEmissionState.AppendLine(preamble, indent, $"{cElemType}* {bufVar} = {nVar} > 0 ? ({cElemType}*)malloc((size_t){nVar} * sizeof({cElemType})) : NULL;");
        CEmissionState.AppendLine(preamble, indent, $"for (int64_t sh_i = 0; sh_i < {nVar}; sh_i++) {{ {bufVar}[sh_i] = ({listVal.Code}).vtable->{getM.MangledSlotName}(({listVal.Code}).data, sh_i); }}");
        CEmissionState.AppendLine(preamble, indent, $"ShardString* {resVar} = {string.Format(callFormat, bufVar, nVar)};");
        if (releaseItems)
            CEmissionState.AppendLine(preamble, indent, $"for (int64_t sh_i = 0; sh_i < {nVar}; sh_i++) {{ shard_str_release({bufVar}[sh_i]); }}");
        CEmissionState.AppendLine(preamble, indent, $"free({bufVar});");
        return new CExprResult(resVar, IrType.String, true);
    }

    private CExprResult EmitBufferToList(
        IrType elemType,
        string cElemType,
        string countPrefix,
        string bufPrefix,
        string callFormat,
        bool releaseItems,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        var listRes = EmitCreateEmptyList(elemType, preamble, scope, fnState, indent);
        if (listRes.Type is not IrInterfaceType listIface)
            return listRes;
        var addM = Ir.FindInterface(listIface.CanonicalKey)?.Methods.FirstOrDefault(m => m.MethodName == "add");
        if (addM is null)
            return listRes;

        string countVar = fnState.NextTemp(countPrefix);
        string arrVar = fnState.NextTemp(bufPrefix);
        CEmissionState.AppendLine(preamble, indent, $"int64_t {countVar} = INT64_C(0);");
        CEmissionState.AppendLine(preamble, indent, $"{cElemType}* {arrVar} = {string.Format(callFormat, countVar)};");
        CEmissionState.AppendLine(preamble, indent, $"for (int64_t sh_i = 0; sh_i < {countVar}; sh_i++) {{");
        CEmissionState.AppendLine(preamble, indent + 1, $"({listRes.Code}).vtable->{addM.MangledSlotName}(({listRes.Code}).data, {arrVar}[sh_i]);");
        if (releaseItems)
            CEmissionState.AppendLine(preamble, indent + 1, $"shard_str_release({arrVar}[sh_i]);");
        CEmissionState.AppendLine(preamble, indent, "}");
        CEmissionState.AppendLine(preamble, indent, $"free({arrVar});");
        return listRes;
    }

    public CExprResult EmitCreateEmptyList(IrType elemType, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        string? listKey = Symbols.FindBuiltinInterfaceKey("List");
        if (listKey is null)
            return new CExprResult("", IrType.Void, false);
        var listIface = IrTypeConverter.MakeInterface(listKey, [elemType]);
        string? libKey = scope.TryLookupSelectedLibrary(listKey)
            ?? Symbols.Libraries.Keys.FirstOrDefault(k =>
                Symbols.Libraries[k].InterfaceType is { } it
                && ModulePathHelper.ShortName(Symbols.ResolveTypeRefName(it)) == "List");
        var emptyFnDecl = libKey is not null && Symbols.Libraries.TryGetValue(libKey, out var listLibDecl)
            ? Symbols.FindLibraryMethod(listLibDecl, "empty")
            : null;
        var emptyIr = emptyFnDecl is not null ? Ir.FindFunction(emptyFnDecl, [elemType]) : null;
        if (emptyIr is not null)
        {
            string tmp = fnState.NextTemp("lst");
            var caps = emptyIr.CapParams.Select(c => calls.ResolveCapabilityExpr(c.CapabilityKey, c.InterfaceType, scope, preamble, fnState, indent)).ToList();
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(emptyIr.ReturnType)} {tmp} = {emptyIr.MangledName}({string.Join(", ", caps)});");
            return new CExprResult(tmp, emptyIr.ReturnType, true);
        }

        var arrImpl = Ir.FindImplsForInterface(listIface.CanonicalKey).FirstOrDefault(i => !i.IsAnonymous);
        if (arrImpl is not null)
        {
            string tmp = fnState.NextTemp("lst");
            var caps = arrImpl.UsesCaps.Select(c => calls.ResolveCapabilityExpr(c.CapabilityKey, c.InterfaceType, scope, preamble, fnState, indent)).ToList();
            string objTmp = fnState.NextTemp("lobj");
            CEmissionState.AppendLine(preamble, indent, $"{arrImpl.MangledName}* {objTmp} = {arrImpl.MangledName}_new({string.Join(", ", caps)});");
            string vtExpr = types.GetImplVTableCastExpr(new IrImplType(arrImpl.ImplKey, arrImpl.TypeArgs, arrImpl.MangledName), listIface);
            CEmissionState.AppendLine(preamble, indent, $"{listIface.MangledName} {tmp} = ({listIface.MangledName}){{ (void*){objTmp}, {vtExpr} }};");
            return new CExprResult(tmp, listIface, true);
        }

        return new CExprResult(types.ZeroExpr(listIface), listIface, false);
    }

    private List<CExprResult> HoistArgs(
        IReadOnlyList<Expr> arguments,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        var result = new List<CExprResult>(arguments.Count);
        foreach (var a in arguments)
            result.Add(HoistArg(a, null, preamble, scope, fnState, indent));
        return result;
    }

    private CExprResult HoistArg(
        Expr argExpr,
        IrType? expectedType,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        var res = calls.ExprEmitter.EmitExpr(argExpr, preamble, scope, fnState, indent, expectedType);
        string tmp = types.HoistToTemp(preamble, fnState, res, indent);
        if (res.IsOwned && res.Type.ContainsRef)
            fnState.PushCleanup(tmp, res.Type, isTemp: true);
        return new CExprResult(tmp, res.Type, res.IsOwned);
    }
}
