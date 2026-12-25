using System.Text;
using Shard.Backend.C.Ir;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C;

internal sealed class CTypeEmitter(CEmissionState state)
{
    private IrProgram Ir => state.Ir;

    public string CType(IrType type) => type switch
    {
        IrVoidType => "void",
        IrUnitType => "sh_unit",
        IrNullType => "void*",
        IrPrimitiveType p => p.Kind switch
        {
            IrPrimitiveKind.Int8 => "int8_t",
            IrPrimitiveKind.Int16 => "int16_t",
            IrPrimitiveKind.Int32 => "int32_t",
            IrPrimitiveKind.Int64 => "int64_t",
            IrPrimitiveKind.UInt8 => "uint8_t",
            IrPrimitiveKind.UInt16 => "uint16_t",
            IrPrimitiveKind.UInt32 => "uint32_t",
            IrPrimitiveKind.UInt64 => "uint64_t",
            IrPrimitiveKind.Double => "double",
            IrPrimitiveKind.Bool => "bool",
            IrPrimitiveKind.Char => "uint32_t",
            IrPrimitiveKind.Void => "void",
            _ => "void"
        },
        IrStringType => "ShardString*",
        IrStringCursorType => "ShardStrCursor",
        IrEnumType en => CType(en.BackingType),
        IrUnionType u => u.IsHeap ? $"{u.MangledName}*" : u.MangledName,
        IrDataType d => $"{d.MangledName}*",
        IrErrorFamilyType e => e.MangledName,
        IrInterfaceType i => i.MangledName,
        IrImplType im => $"{im.MangledName}*",
        IrRawArrayType a => $"{a.MangledName}*",
        IrOptionType opt => opt.IsBareNullableRef ? CType(opt.InnerType) : opt.MangledName,
        IrResultType res => res.MangledName,
        IrFunctionType fn => fn.IsScoped ? fn.MangledName : $"{fn.MangledName}*",
        _ => "void*"
    };

    public string CReturnType(IrType type) => type is IrVoidType ? "void" : CType(type);

    public string VTableTypeName(IrInterfaceDecl iface) => $"sh_vt_{iface.MangledName}";
    public string VTableTypeName(IrInterfaceType iface) => $"sh_vt_{iface.MangledName}";
    public string TypeInfoName(string mangledTypeName) => $"sh_ti_{mangledTypeName}";
    public string TraceFnName(string mangledTypeName) => $"sh_trace_{mangledTypeName}";
    public string DropFnName(string mangledTypeName) => $"sh_drop_{mangledTypeName}";

    public string ZeroExpr(IrType type) => type switch
    {
        IrVoidType => "",
        IrUnitType => "SHARD_UNIT",
        IrNullType => "NULL",
        IrPrimitiveType { Kind: IrPrimitiveKind.Int8 } => "((int8_t)0)",
        IrPrimitiveType { Kind: IrPrimitiveKind.Int16 } => "((int16_t)0)",
        IrPrimitiveType { Kind: IrPrimitiveKind.Int32 } => "INT32_C(0)",
        IrPrimitiveType { Kind: IrPrimitiveKind.Int64 } => "INT64_C(0)",
        IrPrimitiveType { Kind: IrPrimitiveKind.UInt8 } => "((uint8_t)0u)",
        IrPrimitiveType { Kind: IrPrimitiveKind.UInt16 } => "((uint16_t)0u)",
        IrPrimitiveType { Kind: IrPrimitiveKind.UInt32 } => "UINT32_C(0)",
        IrPrimitiveType { Kind: IrPrimitiveKind.UInt64 } => "UINT64_C(0)",
        IrPrimitiveType { Kind: IrPrimitiveKind.Double } => "0.0",
        IrPrimitiveType { Kind: IrPrimitiveKind.Bool } => "false",
        IrPrimitiveType { Kind: IrPrimitiveKind.Char } => "((uint32_t)0u)",
        IrStringType => "NULL",
        IrStringCursorType => "((ShardStrCursor){ 0 })",
        IrEnumType en => ZeroExpr(en.BackingType),
        IrUnionType u => u.IsHeap ? "NULL" : $"(({u.MangledName}){{ 0 }})",
        IrDataType or IrImplType or IrRawArrayType => "NULL",
        IrFunctionType { IsScoped: false } => "NULL",
        IrOptionType { IsBareNullableRef: true } opt => ZeroExpr(opt.InnerType),
        IrInterfaceType or IrErrorFamilyType or IrOptionType or IrResultType or IrFunctionType => $"(({CType(type)}){{ 0 }})",
        _ => "NULL"
    };

    public string NullExpr(IrType targetType) => ZeroExpr(targetType);

    public string IsNullExpr(string valueExpr, IrType type) => type switch
    {
        IrNullType => "true",
        IrOptionType { IsBareNullableRef: false } => $"(!({valueExpr}).has_value)",
        IrOptionType { IsBareNullableRef: true } opt => IsNullExpr(valueExpr, opt.InnerType),
        IrInterfaceType => $"(({valueExpr}).data == NULL)",
        IrFunctionType { IsScoped: true } => $"(({valueExpr}).fn == NULL)",
        IrStringType or IrDataType or IrImplType or IrRawArrayType or IrFunctionType => $"(({valueExpr}) == NULL)",
        IrUnionType { IsHeap: true } => $"(({valueExpr}) == NULL)",
        _ => "false"
    };

    public string IsNotNullExpr(string valueExpr, IrType type)
    {
        string check = IsNullExpr(valueExpr, type);
        return check switch
        {
            "true" => "false",
            "false" => "true",
            _ => $"(!{check})"
        };
    }

    public void EmitRetainStmt(StringBuilder sb, string expr, IrType type, int indent)
    {
        if (!type.ContainsRef)
            return;

        switch (type)
        {
            case IrStringType:
                CEmissionState.AppendLine(sb, indent, $"shard_str_retain({expr});");
                break;
            case IrDataType or IrImplType or IrRawArrayType:
            case IrUnionType { IsHeap: true }:
            case IrFunctionType { IsScoped: false }:
                CEmissionState.AppendLine(sb, indent, $"SHARD_RETAIN({expr});");
                break;
            case IrUnionType { IsHeap: false } flatU:
                EmitUnionRetainOrRelease(sb, expr, flatU, isRetain: true, releaseChildren: true, indent);
                break;
            case IrInterfaceType:
                CEmissionState.AppendLine(sb, indent, $"SHARD_RETAIN(({expr}).data);");
                break;
            case IrOptionType { IsBareNullableRef: true } opt:
                EmitRetainStmt(sb, expr, opt.InnerType, indent);
                break;
            case IrOptionType { IsBareNullableRef: false } opt:
                if (opt.InnerType.ContainsRef)
                {
                    CEmissionState.AppendLine(sb, indent, $"if (({expr}).has_value) {{");
                    EmitRetainStmt(sb, $"({expr}).value", opt.InnerType, indent + 1);
                    CEmissionState.AppendLine(sb, indent, "}");
                }
                break;
            case IrResultType res:
                if (res.ValueType.ContainsRef && res.ErrorType.ContainsRef)
                {
                    CEmissionState.AppendLine(sb, indent, $"if (({expr}).is_ok) {{");
                    EmitRetainStmt(sb, $"({expr}).value", res.ValueType, indent + 1);
                    CEmissionState.AppendLine(sb, indent, "} else {");
                    EmitRetainStmt(sb, $"({expr}).error", res.ErrorType, indent + 1);
                    CEmissionState.AppendLine(sb, indent, "}");
                }
                else if (res.ValueType.ContainsRef)
                {
                    CEmissionState.AppendLine(sb, indent, $"if (({expr}).is_ok) {{");
                    EmitRetainStmt(sb, $"({expr}).value", res.ValueType, indent + 1);
                    CEmissionState.AppendLine(sb, indent, "}");
                }
                else if (res.ErrorType.ContainsRef)
                {
                    CEmissionState.AppendLine(sb, indent, $"if (!({expr}).is_ok) {{");
                    EmitRetainStmt(sb, $"({expr}).error", res.ErrorType, indent + 1);
                    CEmissionState.AppendLine(sb, indent, "}");
                }
                break;
            case IrErrorFamilyType err:
                EmitErrorRetainOrRelease(sb, expr, err, isRetain: true, releaseChildren: true, indent);
                break;
        }
    }

    public void EmitReleaseStmt(StringBuilder sb, string expr, IrType type, int indent, bool releaseChildren = true)
    {
        if (!type.ContainsRef)
            return;

        switch (type)
        {
            case IrStringType:
                CEmissionState.AppendLine(sb, indent, $"shard_str_release({expr});");
                break;
            case IrDataType or IrImplType or IrRawArrayType:
            case IrUnionType { IsHeap: true }:
            case IrFunctionType { IsScoped: false }:
                if (releaseChildren)
                    CEmissionState.AppendLine(sb, indent, $"SHARD_RELEASE({expr});");
                break;
            case IrUnionType { IsHeap: false } flatU:
                EmitUnionRetainOrRelease(sb, expr, flatU, isRetain: false, releaseChildren, indent);
                break;
            case IrInterfaceType:
                if (releaseChildren)
                    CEmissionState.AppendLine(sb, indent, $"SHARD_RELEASE(({expr}).data);");
                break;
            case IrOptionType { IsBareNullableRef: true } opt:
                EmitReleaseStmt(sb, expr, opt.InnerType, indent, releaseChildren);
                break;
            case IrOptionType { IsBareNullableRef: false } opt:
                if (opt.InnerType.ContainsRef)
                {
                    CEmissionState.AppendLine(sb, indent, $"if (({expr}).has_value) {{");
                    EmitReleaseStmt(sb, $"({expr}).value", opt.InnerType, indent + 1, releaseChildren);
                    CEmissionState.AppendLine(sb, indent, "}");
                }
                break;
            case IrResultType res:
                if (res.ValueType.ContainsRef && res.ErrorType.ContainsRef)
                {
                    CEmissionState.AppendLine(sb, indent, $"if (({expr}).is_ok) {{");
                    EmitReleaseStmt(sb, $"({expr}).value", res.ValueType, indent + 1, releaseChildren);
                    CEmissionState.AppendLine(sb, indent, "} else {");
                    EmitReleaseStmt(sb, $"({expr}).error", res.ErrorType, indent + 1, releaseChildren);
                    CEmissionState.AppendLine(sb, indent, "}");
                }
                else if (res.ValueType.ContainsRef)
                {
                    CEmissionState.AppendLine(sb, indent, $"if (({expr}).is_ok) {{");
                    EmitReleaseStmt(sb, $"({expr}).value", res.ValueType, indent + 1, releaseChildren);
                    CEmissionState.AppendLine(sb, indent, "}");
                }
                else if (res.ErrorType.ContainsRef)
                {
                    CEmissionState.AppendLine(sb, indent, $"if (!({expr}).is_ok) {{");
                    EmitReleaseStmt(sb, $"({expr}).error", res.ErrorType, indent + 1, releaseChildren);
                    CEmissionState.AppendLine(sb, indent, "}");
                }
                break;
            case IrErrorFamilyType err:
                EmitErrorRetainOrRelease(sb, expr, err, isRetain: false, releaseChildren, indent);
                break;
        }
    }

    private void EmitUnionStructDef(StringBuilder sb, IrUnionDecl u)
    {
        sb.AppendLine($"struct {u.MangledName} {{");
        if (u.IsHeap)
            sb.AppendLine("    ShardRcHeader header;");
        sb.AppendLine($"    {(u.Variants.Count > 256 ? "uint16_t" : "uint8_t")} tag;");
        bool hasNonEmpty = u.Variants.Any(v => v.Fields.Count > 0);
        if (hasNonEmpty)
        {
            sb.AppendLine("    union {");
            foreach (var v in u.Variants)
            {
                if (v.Fields.Count == 0)
                    continue;
                sb.AppendLine("        struct {");
                foreach (var f in v.Fields)
                    sb.AppendLine($"            {CType(f.Type)} {f.MangledName};");
                sb.AppendLine($"        }} {v.MangledName};");
            }
            sb.AppendLine("    } u;");
        }
        sb.AppendLine("};");
    }

    private void EmitUnionRetainOrRelease(
        StringBuilder sb,
        string expr,
        IrUnionType unionType,
        bool isRetain,
        bool releaseChildren,
        int indent)
    {
        if (Ir.FindUnion(unionType.CanonicalKey) is { HasRefFields: true } uDecl)
            EmitTaggedVariantRetainOrRelease(sb, expr, uDecl.Variants, isRetain, releaseChildren, indent);
    }

    private void EmitErrorRetainOrRelease(
        StringBuilder sb,
        string expr,
        IrErrorFamilyType errType,
        bool isRetain,
        bool releaseChildren,
        int indent)
    {
        if (Ir.FindError(errType.BaseCanonicalKey) is { HasRefFields: true } errDecl)
            EmitTaggedVariantRetainOrRelease(sb, expr, errDecl.Variants, isRetain, releaseChildren, indent);
    }

    private void EmitTaggedVariantRetainOrRelease(
        StringBuilder sb,
        string expr,
        IReadOnlyList<IrErrorVariant> variants,
        bool isRetain,
        bool releaseChildren,
        int indent)
    {
        var refVariants = variants.Where(v => v.HasRefFields).ToList();
        if (refVariants.Count == 0)
            return;

        CEmissionState.AppendLine(sb, indent, $"switch (({expr}).tag) {{");
        foreach (var v in refVariants)
        {
            CEmissionState.AppendLine(sb, indent + 1, $"case {v.Tag}: {{");
            foreach (var f in v.Fields)
            {
                if (!f.Type.ContainsRef)
                    continue;
                string fExpr = $"({expr}).u.{v.MangledName}.{f.MangledName}";
                if (isRetain)
                    EmitRetainStmt(sb, fExpr, f.Type, indent + 2);
                else
                    EmitReleaseStmt(sb, fExpr, f.Type, indent + 2, releaseChildren);
            }
            CEmissionState.AppendLine(sb, indent + 2, "break;");
            CEmissionState.AppendLine(sb, indent + 1, "}");
        }
        CEmissionState.AppendLine(sb, indent + 1, "default: break;");
        CEmissionState.AppendLine(sb, indent, "}");
    }

    public void EmitTraceFieldStmt(StringBuilder sb, string expr, IrType type, int indent)
    {
        if (!type.ContainsRef)
            return;

        switch (type)
        {
            case IrStringType:
                // ShardString* starts with ShardRcHeader (SHARD_RC_IS_ATOMIC, non-cyclic) and is always
                // released in drop_fn(false), so skipping visit() avoids unnecessary green_to_release entries.
                return;
            case IrDataType or IrImplType or IrRawArrayType:
            case IrUnionType { IsHeap: true }:
            case IrFunctionType { IsScoped: false }:
                CEmissionState.AppendLine(sb, indent, $"visit((ShardRcHeader*)({expr}), stack);");
                break;
            case IrUnionType { IsHeap: false } flatU:
            {
                var uDecl = Ir.FindUnion(flatU.CanonicalKey);
                if (uDecl is null || !uDecl.HasRefFields)
                    return;
                var refVariants = uDecl.Variants.Where(v => v.Fields.Any(f => ContainsNonStringRcRef(f.Type))).ToList();
                if (refVariants.Count == 0)
                    return;
                CEmissionState.AppendLine(sb, indent, $"switch (({expr}).tag) {{");
                foreach (var v in refVariants)
                {
                    CEmissionState.AppendLine(sb, indent + 1, $"case {v.Tag}: {{");
                    foreach (var f in v.Fields.Where(f => ContainsNonStringRcRef(f.Type)))
                        EmitTraceFieldStmt(sb, $"({expr}).u.{v.MangledName}.{f.MangledName}", f.Type, indent + 2);
                    CEmissionState.AppendLine(sb, indent + 2, "break;");
                    CEmissionState.AppendLine(sb, indent + 1, "}");
                }
                CEmissionState.AppendLine(sb, indent + 1, "default: break;");
                CEmissionState.AppendLine(sb, indent, "}");
                break;
            }
            case IrInterfaceType:
                CEmissionState.AppendLine(sb, indent, $"visit((ShardRcHeader*)(({expr}).data), stack);");
                break;
            case IrOptionType { IsBareNullableRef: true } opt:
                EmitTraceFieldStmt(sb, expr, opt.InnerType, indent);
                break;
            case IrOptionType { IsBareNullableRef: false } opt:
                if (ContainsNonStringRcRef(opt.InnerType))
                {
                    CEmissionState.AppendLine(sb, indent, $"if (({expr}).has_value) {{");
                    EmitTraceFieldStmt(sb, $"({expr}).value", opt.InnerType, indent + 1);
                    CEmissionState.AppendLine(sb, indent, "}");
                }
                break;
            case IrResultType res:
                if (ContainsNonStringRcRef(res.ValueType))
                {
                    CEmissionState.AppendLine(sb, indent, $"if (({expr}).is_ok) {{");
                    EmitTraceFieldStmt(sb, $"({expr}).value", res.ValueType, indent + 1);
                    CEmissionState.AppendLine(sb, indent, "}");
                }
                if (ContainsNonStringRcRef(res.ErrorType))
                {
                    CEmissionState.AppendLine(sb, indent, $"if (!({expr}).is_ok) {{");
                    EmitTraceFieldStmt(sb, $"({expr}).error", res.ErrorType, indent + 1);
                    CEmissionState.AppendLine(sb, indent, "}");
                }
                break;
            case IrErrorFamilyType errType:
            {
                var errDecl = Ir.FindError(errType.BaseCanonicalKey);
                if (errDecl is null || !errDecl.HasRefFields)
                    return;
                var refVariants = errDecl.Variants.Where(v => v.Fields.Any(f => ContainsNonStringRcRef(f.Type))).ToList();
                if (refVariants.Count == 0)
                    return;
                CEmissionState.AppendLine(sb, indent, $"switch (({expr}).tag) {{");
                foreach (var v in refVariants)
                {
                    CEmissionState.AppendLine(sb, indent + 1, $"case {v.Tag}: {{");
                    foreach (var f in v.Fields.Where(f => ContainsNonStringRcRef(f.Type)))
                        EmitTraceFieldStmt(sb, $"({expr}).u.{v.MangledName}.{f.MangledName}", f.Type, indent + 2);
                    CEmissionState.AppendLine(sb, indent + 2, "break;");
                    CEmissionState.AppendLine(sb, indent + 1, "}");
                }
                CEmissionState.AppendLine(sb, indent + 1, "default: break;");
                CEmissionState.AppendLine(sb, indent, "}");
                break;
            }
        }
    }

    public bool ContainsNonStringRcRef(IrType type) => type switch
    {
        IrStringType => false,
        IrDataType or IrImplType or IrRawArrayType or IrInterfaceType => true,
        IrUnionType u => u.IsHeap || (Ir.FindUnion(u.CanonicalKey)?.Variants
            .Any(v => v.Fields.Any(f => ContainsNonStringRcRef(f.Type))) ?? false),
        IrFunctionType { IsScoped: false } => true,
        IrOptionType opt => ContainsNonStringRcRef(opt.InnerType),
        IrResultType res => ContainsNonStringRcRef(res.ValueType) || ContainsNonStringRcRef(res.ErrorType),
        IrErrorFamilyType err => Ir.FindError(err.BaseCanonicalKey)?.Variants
            .Any(v => v.Fields.Any(f => ContainsNonStringRcRef(f.Type))) ?? false,
        _ => false
    };

    public string FormatWrapOption(string valueExpr, IrOptionType targetOpt)
    {
        if (string.IsNullOrEmpty(valueExpr))
            return ZeroExpr(targetOpt);
        if (targetOpt.IsBareNullableRef)
            return valueExpr;
        return $"(({targetOpt.MangledName}){{ true, {valueExpr} }})";
    }

    public string FormatNoneOption(IrOptionType targetOpt) => ZeroExpr(targetOpt);

    public string FormatUnwrapOption(string optExpr, IrOptionType optType)
    {
        if (optType.IsBareNullableRef)
            return optExpr;
        return $"(({optExpr}).value)";
    }

    public void EmitCleanupReleases(StringBuilder sb, CFunctionState fnState, int targetDepth, int indent)
    {
        var items = fnState.SnapshotCleanupsFrom(targetDepth);
        foreach (var entry in items)
            EmitReleaseStmt(sb, entry.CExpr, entry.Type, indent);
    }

    public void PopAndEmitCleanupReleases(StringBuilder sb, CFunctionState fnState, int targetDepth, int indent)
    {
        while (fnState.Cleanups.Count > targetDepth)
        {
            var last = fnState.Cleanups[^1];
            fnState.Cleanups.RemoveAt(fnState.Cleanups.Count - 1);
            if (!last.Moved)
                EmitReleaseStmt(sb, last.CExpr, last.Type, indent);
        }
    }

    public CExprResult EmitConvert(
        StringBuilder preamble,
        CFunctionState fnState,
        CExprResult value,
        IrType targetType,
        int indent,
        bool consumeOwnership = true)
    {
        if (targetType is IrVoidType)
        {
            if (value.IsOwned && value.Type.ContainsRef && !string.IsNullOrEmpty(value.Code))
            {
                string tmp = fnState.NextTemp("drop");
                CEmissionState.AppendLine(preamble, indent, $"{CType(value.Type)} {tmp} = {value.Code};");
                EmitReleaseStmt(preamble, tmp, value.Type, indent);
            }
            return new CExprResult("", IrType.Void, false);
        }

        if (value.Type is IrVoidType || string.IsNullOrEmpty(value.Code))
            return new CExprResult(ZeroExpr(targetType), targetType, false);

        if (value.Type.Equals(targetType))
        {
            if (consumeOwnership)
                return value;
            return EnsureOwned(preamble, fnState, value, indent);
        }

        // Null literal -> Option / Ref / Interface / Function
        if (value.Type is IrNullType)
            return new CExprResult(NullExpr(targetType), targetType, false);

        // Unit/Void -> Unit
        if (targetType is IrUnitType && value.Type is IrVoidType)
            return new CExprResult("SHARD_UNIT", IrType.Unit, false);

        // Option<T> target
        if (targetType is IrOptionType targetOpt)
        {
            if (value.Type is IrOptionType srcOpt)
            {
                if (srcOpt.InnerType.Equals(targetOpt.InnerType))
                {
                    if (srcOpt.IsBareNullableRef == targetOpt.IsBareNullableRef)
                        return value;
                    string srcTmp = HoistToTemp(preamble, fnState, value, indent);
                    return EmitOptionRewrap(preamble, fnState, srcTmp, srcOpt, targetOpt, value.IsOwned, indent);
                }

                // Option<A> -> Option<B> (e.g. Option<Impl> -> Option<Interface>, or Option<Option<T>>!)
                if (value.Type.Equals(targetOpt.InnerType))
                {
                    // Wrapping an Option<T> into Option<Option<T>>!
                    return new CExprResult(FormatWrapOption(value.Code, targetOpt), targetOpt, value.IsOwned);
                }

                return EmitOptionInnerConvert(preamble, fnState, value, srcOpt, targetOpt, indent);
            }

            // Inner value -> Option<T> (including nested Option<Option<T>> via recursion!)
            if (!value.Type.Equals(targetOpt.InnerType))
            {
                var convertedInner = EmitConvert(preamble, fnState, value, targetOpt.InnerType, indent, consumeOwnership);
                return new CExprResult(FormatWrapOption(convertedInner.Code, targetOpt), targetOpt, convertedInner.IsOwned);
            }
            return new CExprResult(FormatWrapOption(value.Code, targetOpt), targetOpt, value.IsOwned);
        }

        // Option<T> -> T (bridging when concrete impl returns T and iface returns T? or vice-versa)
        if (value.Type is IrOptionType srcOptUnwrap && srcOptUnwrap.InnerType.Equals(targetType))
        {
            if (srcOptUnwrap.IsBareNullableRef)
                return new CExprResult(value.Code, targetType, value.IsOwned);
            string tmp = HoistToTemp(preamble, fnState, value, indent);
            return new CExprResult($"({tmp}.has_value ? {tmp}.value : {ZeroExpr(targetType)})", targetType, value.IsOwned);
        }

        // Impl* -> Interface fat pointer
        if (value.Type is IrImplType srcImpl && targetType is IrInterfaceType dstIface)
        {
            string vtExpr = GetImplVTableCastExpr(srcImpl, dstIface);
            if (value.IsOwned)
            {
                string tmp = HoistToTemp(preamble, fnState, value, indent);
                return new CExprResult($"(({dstIface.MangledName}){{ (void*){tmp}, ({tmp} != NULL ? {vtExpr} : NULL) }})", dstIface, true);
            }
            string safeTmp = HoistToTemp(preamble, fnState, value, indent);
            return new CExprResult($"(({dstIface.MangledName}){{ (void*){safeTmp}, ({safeTmp} != NULL ? {vtExpr} : NULL) }})", dstIface, false);
        }

        // Interface -> Base Interface upcast
        if (value.Type is IrInterfaceType srcIface && targetType is IrInterfaceType dstBaseIface)
        {
            if (srcIface.CanonicalKey == dstBaseIface.CanonicalKey)
                return value;
            string tmp = HoistToTemp(preamble, fnState, value, indent);
            string basePtr = GetInterfaceUpcastVTableExpr(srcIface, dstBaseIface, $"{tmp}.vtable");
            return new CExprResult($"(({dstBaseIface.MangledName}){{ {tmp}.data, ({tmp}.vtable != NULL ? {basePtr} : NULL) }})", dstBaseIface, value.IsOwned);
        }

        // Capturing closure -> Scoped function fat pointer
        if (value.Type is IrFunctionType { IsScoped: false } srcClo && targetType is IrFunctionType { IsScoped: true } dstFnPtr)
        {
            string tmp = HoistToTemp(preamble, fnState, value, indent);
            string wrapper = GetClosureToScopedWrapper(srcClo, dstFnPtr);
            // If owned, wait: scoped fat ptr does not own heap object, caller keeps alive in cleanup or temp!
            if (value.IsOwned)
                fnState.PushCleanup(tmp, srcClo, isTemp: true);
            return new CExprResult($"(({dstFnPtr.MangledName}){{ (void*){tmp}, ({tmp} != NULL ? {wrapper} : NULL) }})", dstFnPtr, false);
        }

        // Result<A, E> -> Result<B, E> (e.g., Impl -> Interface or T -> Option<T> inside Result)
        if (value.Type is IrResultType srcRes && targetType is IrResultType dstRes)
        {
            if (srcRes.MangledName == dstRes.MangledName)
                return value;
            string srcTmp = HoistToTemp(preamble, fnState, value, indent);
            string dstTmp = fnState.NextTemp("res");
            CEmissionState.AppendLine(preamble, indent, $"{CType(dstRes)} {dstTmp} = {ZeroExpr(dstRes)};");
            CEmissionState.AppendLine(preamble, indent, $"if ({srcTmp}.is_ok) {{");
            var convVal = EmitConvert(preamble, fnState, new CExprResult($"{srcTmp}.value", srcRes.ValueType, value.IsOwned), dstRes.ValueType, indent + 1);
            CEmissionState.AppendLine(preamble, indent + 1, $"{dstTmp}.is_ok = true;");
            CEmissionState.AppendLine(preamble, indent + 1, $"{dstTmp}.value = {convVal.Code};");
            CEmissionState.AppendLine(preamble, indent, "} else {");
            var convErr = EmitConvert(preamble, fnState, new CExprResult($"{srcTmp}.error", srcRes.ErrorType, value.IsOwned), dstRes.ErrorType, indent + 1);
            CEmissionState.AppendLine(preamble, indent + 1, $"{dstTmp}.is_ok = false;");
            CEmissionState.AppendLine(preamble, indent + 1, $"{dstTmp}.error = {convErr.Code};");
            CEmissionState.AppendLine(preamble, indent, "}");
            return new CExprResult(dstTmp, dstRes, value.IsOwned);
        }

        // Primitive / identity fallback
        if (value.Type is IrPrimitiveType sp && targetType is IrPrimitiveType dp && sp.Kind != dp.Kind)
        {
            return new CExprResult($"(({CType(targetType)})({value.Code}))", targetType, false);
        }

        return new CExprResult(value.Code, targetType, value.IsOwned);
    }

    private CExprResult EmitOptionRewrap(
        StringBuilder preamble,
        CFunctionState fnState,
        string srcTmp,
        IrOptionType srcOpt,
        IrOptionType targetOpt,
        bool isOwned,
        int indent)
    {
        string optTmp = fnState.NextTemp("opt");
        CEmissionState.AppendLine(preamble, indent, $"{CType(targetOpt)} {optTmp} = {NullExpr(targetOpt)};");
        CEmissionState.AppendLine(preamble, indent, $"if ({IsNotNullExpr(srcTmp, srcOpt)}) {{");
        string innerExpr = FormatUnwrapOption(srcTmp, srcOpt);
        CEmissionState.AppendLine(preamble, indent + 1, $"{optTmp} = {FormatWrapOption(innerExpr, targetOpt)};");
        CEmissionState.AppendLine(preamble, indent, "}");
        return new CExprResult(optTmp, targetOpt, isOwned);
    }

    private CExprResult EmitOptionInnerConvert(
        StringBuilder preamble,
        CFunctionState fnState,
        CExprResult value,
        IrOptionType srcOpt,
        IrOptionType targetOpt,
        int indent)
    {
        string srcTmp = HoistToTemp(preamble, fnState, value, indent);
        string optTmp = fnState.NextTemp("opt");
        CEmissionState.AppendLine(preamble, indent, $"{CType(targetOpt)} {optTmp} = {NullExpr(targetOpt)};");
        CEmissionState.AppendLine(preamble, indent, $"if ({IsNotNullExpr(srcTmp, srcOpt)}) {{");
        var conv = EmitConvert(preamble, fnState, new CExprResult(FormatUnwrapOption(srcTmp, srcOpt), srcOpt.InnerType, value.IsOwned), targetOpt.InnerType, indent + 1);
        CEmissionState.AppendLine(preamble, indent + 1, $"{optTmp} = {FormatWrapOption(conv.Code, targetOpt)};");
        CEmissionState.AppendLine(preamble, indent, "}");
        return new CExprResult(optTmp, targetOpt, value.IsOwned);
    }

    public CExprResult EnsureOwned(StringBuilder preamble, CFunctionState fnState, CExprResult value, int indent)
    {
        if (value.IsOwned || !value.Type.ContainsRef)
            return value;
        string tmp = HoistToTemp(preamble, fnState, value, indent);
        EmitRetainStmt(preamble, tmp, value.Type, indent);
        return new CExprResult(tmp, value.Type, true);
    }

    public string HoistToTemp(StringBuilder preamble, CFunctionState fnState, CExprResult value, int indent)
    {
        if (value.Type is IrVoidType)
            return "";
        string tmp = fnState.NextTemp("v");
        CEmissionState.AppendLine(preamble, indent, $"{CType(value.Type)} {tmp} = {value.Code};");
        CEmissionState.AppendLine(preamble, indent, $"(void){tmp};");
        return tmp;
    }

    public string GetImplVTableName(IrImplDecl impl, IrInterfaceDecl targetIface) =>
        $"sh_vti_{impl.MangledName}_{targetIface.MangledName}";

    public string GetImplVTableCastExpr(IrImplType srcImpl, IrInterfaceType dstIface)
    {
        var implDecl = Ir.FindImplByMangled(srcImpl.MangledName);
        var ifaceDecl = Ir.FindInterface(dstIface.CanonicalKey);
        if (implDecl is not null && ifaceDecl is not null)
        {
            if (implDecl.InterfaceType.CanonicalKey == dstIface.CanonicalKey)
                return $"&{GetImplVTableName(implDecl, ifaceDecl)}";

            var basePath = FindBaseInterfacePath(implDecl.InterfaceType.CanonicalKey, dstIface.CanonicalKey);
            if (basePath is not null)
            {
                var ownIfaceDecl = Ir.FindInterface(implDecl.InterfaceType.CanonicalKey)!;
                string expr = $"(&{GetImplVTableName(implDecl, ownIfaceDecl)})";
                for (int i = 1; i < basePath.Count; i++)
                    expr = $"({expr})->base_{basePath[i].MangledName}";
                return expr;
            }
        }
        return $"(&sh_vti_{srcImpl.MangledName}_{dstIface.MangledName})";
    }

    public string GetInterfaceUpcastVTableExpr(IrInterfaceType srcIface, IrInterfaceType dstBaseIface, string vtablePtrExpr)
    {
        if (srcIface.CanonicalKey == dstBaseIface.CanonicalKey)
            return vtablePtrExpr;
        var path = FindBaseInterfacePath(srcIface.CanonicalKey, dstBaseIface.CanonicalKey);
        if (path is { Count: >= 2 })
        {
            string expr = vtablePtrExpr;
            for (int i = 1; i < path.Count; i++)
                expr = $"({expr})->base_{path[i].MangledName}";
            return expr;
        }
        return $"({vtablePtrExpr})->base_{dstBaseIface.MangledName}";
    }

    public List<IrInterfaceDecl>? FindBaseInterfacePath(string startKey, string targetKey)
    {
        if (startKey == targetKey)
            return Ir.FindInterface(startKey) is { } s ? [s] : null;

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<List<IrInterfaceDecl>>();
        if (Ir.FindInterface(startKey) is not { } root)
            return null;
        queue.Enqueue([root]);
        visited.Add(root.CanonicalKey);

        while (queue.Count > 0)
        {
            var path = queue.Dequeue();
            var cur = path[^1];
            foreach (var b in cur.BaseInterfaces)
            {
                if (!visited.Add(b.CanonicalKey))
                    continue;
                if (Ir.FindInterface(b.CanonicalKey) is not { } bDecl)
                    continue;
                var nextPath = new List<IrInterfaceDecl>(path) { bDecl };
                if (b.CanonicalKey == targetKey)
                    return nextPath;
                queue.Enqueue(nextPath);
            }
        }
        return null;
    }

    private string GetClosureToScopedWrapper(IrFunctionType srcClo, IrFunctionType dstFnPtr)
    {
        string fnName = $"sh_wrap_{srcClo.MangledName}_to_{dstFnPtr.MangledName}";
        if (!state.EmittedLocalFnDecls.Add(fnName))
            return fnName;

        var sb = state.HoistedHelpers;
        var paramDecls = new List<string> { "void* sh_env" };
        var callArgs = new List<string> { "sh_env" };
        for (int i = 0; i < dstFnPtr.ParamTypes.Count; i++)
        {
            paramDecls.Add($"{CType(dstFnPtr.ParamTypes[i])} sh_p{i}");
            callArgs.Add($"sh_p{i}");
        }
        sb.AppendLine($"static {CReturnType(dstFnPtr.ReturnType)} {fnName}({string.Join(", ", paramDecls)}) {{");
        sb.AppendLine($"    {CType(srcClo)} sh_c = ({CType(srcClo)})sh_env;");
        if (dstFnPtr.ReturnType is IrVoidType)
            sb.AppendLine($"    sh_c->fn({string.Join(", ", callArgs)});");
        else
            sb.AppendLine($"    return sh_c->fn({string.Join(", ", callArgs)});");
        sb.AppendLine("}");
        sb.AppendLine();
        state.HoistedForwardDecls.AppendLine($"static {CReturnType(dstFnPtr.ReturnType)} {fnName}({string.Join(", ", paramDecls)});");
        return fnName;
    }

    public void EmitForwardTypedefs(StringBuilder sb)
    {
        sb.AppendLine("/* === Forward typedefs === */");
        sb.AppendLine("typedef struct sh_unit { uint8_t _unused; } sh_unit;");
        sb.AppendLine("#define SHARD_UNIT ((sh_unit){ 0u })");
        sb.AppendLine();

        foreach (var d in Ir.DataTypes)
            sb.AppendLine($"typedef struct {d.MangledName} {d.MangledName};");
        foreach (var u in Ir.Unions)
            sb.AppendLine($"typedef struct {u.MangledName} {u.MangledName};");
        foreach (var e in Ir.Errors)
            sb.AppendLine($"typedef struct {e.MangledName} {e.MangledName};");
        foreach (var iface in Ir.Interfaces)
        {
            sb.AppendLine($"typedef struct {VTableTypeName(iface)} {VTableTypeName(iface)};");
            sb.AppendLine($"typedef struct {iface.MangledName} {iface.MangledName};");
        }
        foreach (var im in Ir.Implementations)
            sb.AppendLine($"typedef struct {im.MangledName} {im.MangledName};");
        foreach (var arr in Ir.RawArrays)
            sb.AppendLine($"typedef struct {arr.MangledName} {arr.MangledName};");
        foreach (var opt in Ir.Options.Where(o => !o.IsBareNullableRef))
            sb.AppendLine($"typedef struct {opt.MangledName} {opt.MangledName};");
        foreach (var res in Ir.Results)
            sb.AppendLine($"typedef struct {res.MangledName} {res.MangledName};");
        foreach (var fn in Ir.FunctionTypes)
            sb.AppendLine($"typedef struct {fn.MangledName} {fn.MangledName};");
        foreach (var lam in Ir.Lambdas)
            sb.AppendLine($"typedef struct {lam.MangledName} {lam.MangledName};");
        sb.AppendLine();
    }

    public void EmitAllStructAndVTableDefs(StringBuilder sb)
    {
        // 1. Interface fat pointer structs (only contain pointers -> no ordering dep!)
        sb.AppendLine("/* === Interface fat pointers === */");
        foreach (var iface in Ir.Interfaces)
        {
            sb.AppendLine($"struct {iface.MangledName} {{ void* data; const {VTableTypeName(iface)}* vtable; }};");
        }
        sb.AppendLine();

        // 2. Scoped/capturing function type structs (only contain pointers -> no ordering dep!)
        sb.AppendLine("/* === Function type representations === */");
        foreach (var fn in Ir.FunctionTypes)
        {
            var sigParams = new List<string> { "void*" };
            sigParams.AddRange(fn.ParamTypes.Select(CType));
            string fnPtrField = $"{CReturnType(fn.ReturnType)} (*fn)({string.Join(", ", sigParams)});";
            if (fn.IsScoped)
                sb.AppendLine($"struct {fn.MangledName} {{ void* env; {fnPtrField} }};");
            else
                sb.AppendLine($"struct {fn.MangledName} {{ ShardRcHeader header; {fnPtrField} }};");
        }
        sb.AppendLine();

        // 3. Value types (Error, non-bare Option, Result) in topological order of by-value containment!
        sb.AppendLine("/* === Value types (topologically ordered) === */");
        EmitValueTypesTopologically(sb);
        sb.AppendLine();

        // 4. VTables (now all value types and fat pointers are complete!)
        sb.AppendLine("/* === Interface vtables === */");
        foreach (var iface in Ir.Interfaces)
            EmitVTableStruct(sb, iface);
        sb.AppendLine();

        // 5. Heap RC structs (Data, RawArray, Impl, Lambda) — can appear in any order!
        sb.AppendLine("/* === Heap RC structs === */");
        foreach (var d in Ir.DataTypes)
        {
            sb.AppendLine($"struct {d.MangledName} {{");
            sb.AppendLine("    ShardRcHeader header;");
            foreach (var f in d.Fields)
                sb.AppendLine($"    {CType(f.Type)} {f.MangledName};");
            sb.AppendLine("};");
        }

        foreach (var u in Ir.Unions.Where(u => u.IsHeap))
            EmitUnionStructDef(sb, u);

        foreach (var arr in Ir.RawArrays)
        {
            sb.AppendLine($"struct {arr.MangledName} {{");
            sb.AppendLine("    ShardRcHeader header;");
            sb.AppendLine("    int64_t length;");
            sb.AppendLine($"    {CType(arr.ElementType)} data[];");
            sb.AppendLine("};");
        }

        foreach (var im in Ir.Implementations)
        {
            sb.AppendLine($"struct {im.MangledName} {{");
            sb.AppendLine("    ShardRcHeader header;");
            var emittedFields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var cap in im.UsesCaps)
            {
                if (emittedFields.Add(cap.MangledName))
                    sb.AppendLine($"    {CType(cap.InterfaceType)} {cap.MangledName};");
            }
            foreach (var cv in im.CapturedVars)
            {
                if (!emittedFields.Add(cv.FieldName))
                    continue;
                string fType = cv.ByRef ? $"{CType(cv.Type)}*" : CType(cv.Type);
                sb.AppendLine($"    {fType} {cv.FieldName};");
            }
            foreach (var del in im.Delegates)
            {
                string delField = del.IsDelegateAll ? "sh_delegate" : $"sh_del_{IrMangler.MangleSegment(del.InterfaceType!.CanonicalKey)}";
                if (del.InterfaceType is not null && emittedFields.Add(delField))
                    sb.AppendLine($"    {CType(del.InterfaceType)} {delField};");
            }
            foreach (var f in im.Fields)
            {
                if (emittedFields.Add(f.MangledName))
                    sb.AppendLine($"    {CType(f.Type)} {f.MangledName};");
            }
            sb.AppendLine("};");
        }

        foreach (var lam in Ir.Lambdas)
        {
            sb.AppendLine($"struct {lam.MangledName} {{");
            if (!lam.IsScoped)
            {
                var sigParams = new List<string> { "void*" };
                sigParams.AddRange(lam.FunctionType.ParamTypes.Select(CType));
                sb.AppendLine("    ShardRcHeader header;");
                sb.AppendLine($"    {CReturnType(lam.FunctionType.ReturnType)} (*fn)({string.Join(", ", sigParams)});");
            }
            bool anyField = !lam.IsScoped;
            foreach (var cv in lam.CapturedVars)
            {
                string fType = cv.ByRef ? $"{CType(cv.Type)}*" : CType(cv.Type);
                sb.AppendLine($"    {fType} {cv.FieldName};");
                anyField = true;
            }
            if (!anyField)
                sb.AppendLine("    uint8_t _unused;");
            sb.AppendLine("};");
        }
        sb.AppendLine();
    }

    private void EmitValueTypesTopologically(StringBuilder sb)
    {
        var nodes = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var u in Ir.Unions.Where(u => !u.IsHeap))
            nodes[u.MangledName] = u;
        foreach (var e in Ir.Errors)
            nodes[e.MangledName] = e;
        foreach (var opt in Ir.Options.Where(o => !o.IsBareNullableRef))
            nodes[opt.MangledName] = opt;
        foreach (var res in Ir.Results)
            nodes[res.MangledName] = res;

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);

        void EmitDep(IrType t)
        {
            switch (t)
            {
                case IrUnionType { IsHeap: false } fu when nodes.ContainsKey(fu.MangledName):
                    Visit(fu.MangledName);
                    break;
                case IrErrorFamilyType e when nodes.ContainsKey(e.MangledName):
                    Visit(e.MangledName);
                    break;
                case IrOptionType { IsBareNullableRef: false } o when nodes.ContainsKey(o.MangledName):
                    Visit(o.MangledName);
                    break;
                case IrResultType r when nodes.ContainsKey(r.MangledName):
                    Visit(r.MangledName);
                    break;
            }
        }

        void Visit(string key)
        {
            if (visited.Contains(key) || !visiting.Add(key))
                return;

            var node = nodes[key];
            switch (node)
            {
                case IrUnionDecl u:
                    foreach (var v in u.Variants)
                    {
                        foreach (var f in v.Fields)
                            EmitDep(f.Type);
                    }
                    EmitUnionStructDef(sb, u);
                    break;

                case IrErrorDecl e:
                    foreach (var v in e.Variants)
                    {
                        foreach (var f in v.Fields)
                            EmitDep(f.Type);
                    }
                    sb.AppendLine($"struct {e.MangledName} {{");
                    sb.AppendLine("    int32_t tag;");
                    bool hasNonEmpty = e.Variants.Any(v => v.Fields.Count > 0);
                    if (hasNonEmpty)
                    {
                        sb.AppendLine("    union {");
                        foreach (var v in e.Variants)
                        {
                            if (v.Fields.Count == 0)
                                continue;
                            sb.AppendLine("        struct {");
                            foreach (var f in v.Fields)
                                sb.AppendLine($"            {CType(f.Type)} {f.MangledName};");
                            sb.AppendLine($"        }} {v.MangledName};");
                        }
                        sb.AppendLine("    } u;");
                    }
                    else
                    {
                        sb.AppendLine("    uint8_t _unused;");
                    }
                    sb.AppendLine("};");
                    break;

                case IrOptionType opt:
                    EmitDep(opt.InnerType);
                    sb.AppendLine($"struct {opt.MangledName} {{ bool has_value; {CType(opt.InnerType)} value; }};");
                    break;

                case IrResultType res:
                    EmitDep(res.ValueType);
                    EmitDep(res.ErrorType);
                    sb.AppendLine($"struct {res.MangledName} {{ bool is_ok; {CType(res.ValueType)} value; {CType(res.ErrorType)} error; }};");
                    break;
            }

            visiting.Remove(key);
            visited.Add(key);
        }

        foreach (var key in nodes.Keys)
            Visit(key);
    }

    private void EmitVTableStruct(StringBuilder sb, IrInterfaceDecl iface)
    {
        sb.AppendLine($"struct {VTableTypeName(iface)} {{");
        bool any = false;
        foreach (var b in iface.BaseInterfaces)
        {
            if (Ir.FindInterface(b.CanonicalKey) is { } bDecl)
            {
                sb.AppendLine($"    const {VTableTypeName(bDecl)}* base_{bDecl.MangledName};");
                any = true;
            }
        }
        foreach (var f in iface.Fields)
        {
            sb.AppendLine($"    {CType(f.Type)} (*{f.GetterSlotName})(void* self);");
            if (f.IsVar && f.SetterSlotName is not null)
                sb.AppendLine($"    void (*{f.SetterSlotName})(void* self, {CType(f.Type)} value);");
            any = true;
        }
        foreach (var m in iface.Methods)
        {
            var sig = BuildMethodSlotParamTypes(m.Parameters, m.CapParams, m.UsesCompiler);
            sb.AppendLine($"    {CReturnType(m.ReturnType)} (*{m.MangledSlotName})({string.Join(", ", sig)});");
            any = true;
        }
        foreach (var s in iface.GenericSlots)
        {
            var sig = BuildMethodSlotParamTypes(s.Parameters, s.CapParams, s.UsesCompiler);
            sb.AppendLine($"    {CReturnType(s.ReturnType)} (*{s.MangledSlotName})({string.Join(", ", sig)});");
            any = true;
        }
        if (!any)
            sb.AppendLine("    uint8_t _unused;");
        sb.AppendLine("};");
    }

    public List<string> BuildMethodSlotParamTypes(
        IReadOnlyList<IrParam> parameters,
        IReadOnlyList<IrCapParam> caps,
        bool usesCompiler)
    {
        var list = new List<string> { "void*" };
        foreach (var p in parameters)
            list.Add(CType(p.Type));
        foreach (var c in caps)
            list.Add(CType(c.InterfaceType));
        if (usesCompiler)
        {
            list.Add("const char* const*");
            list.Add("const char* const*");
            list.Add("int64_t");
        }
        return list;
    }

    public void EmitTypeInfoAndTraceDrop(StringBuilder sb)
    {
        sb.AppendLine("/* === ShardTypeInfo + trace_fn / drop_fn === */");

        // Forward decls for all trace/drop functions
        foreach (var d in Ir.DataTypes)
            EmitTraceDropForward(sb, d.MangledName, d.IsCyclic);
        foreach (var u in Ir.Unions.Where(u => u.IsHeap))
            EmitTraceDropForward(sb, u.MangledName, u.IsCyclic);
        foreach (var arr in Ir.RawArrays)
            EmitTraceDropForward(sb, arr.MangledName, Ir.IsCyclic(arr.MangledName));
        foreach (var im in Ir.Implementations.Where(i => !(i.IsScoped && i.IsAnonymous)))
            EmitTraceDropForward(sb, im.MangledName, im.IsCyclic);
        foreach (var lam in Ir.Lambdas.Where(l => !l.IsScoped))
            EmitTraceDropForward(sb, lam.MangledName, lam.IsCyclic);
        sb.AppendLine();

        // Data types
        foreach (var d in Ir.DataTypes)
        {
            bool isCyclic = d.IsCyclic;
            if (isCyclic)
            {
                sb.AppendLine($"void {TraceFnName(d.MangledName)}(ShardRcHeader* sh_obj, ShardVisitFn visit, ShardObjStack* stack) {{");
                sb.AppendLine($"    {d.MangledName}* self = ({d.MangledName}*)sh_obj;");
                bool usedSelf = false;
                foreach (var f in d.Fields.Where(f => ContainsNonStringRcRef(f.Type)))
                {
                    usedSelf = true;
                    EmitTraceFieldStmt(sb, $"self->{f.MangledName}", f.Type, 1);
                }
                if (!usedSelf)
                    sb.AppendLine("    (void)self; (void)visit; (void)stack;");
                sb.AppendLine("}");
            }

            sb.AppendLine($"void {DropFnName(d.MangledName)}(ShardRcHeader* sh_obj, bool release_children) {{");
            sb.AppendLine($"    {d.MangledName}* self = ({d.MangledName}*)sh_obj;");
            bool anyField = false;
            foreach (var f in d.Fields.Where(f => f.Type.ContainsRef))
            {
                anyField = true;
                EmitDropFieldStmt(sb, $"self->{f.MangledName}", f.Type, 1);
            }
            if (!anyField)
                sb.AppendLine("    (void)self; (void)release_children;");
            else
                sb.AppendLine("    (void)release_children;");
            sb.AppendLine("}");
            EmitTypeInfoDef(sb, d.MangledName, d.DisplayName, isCyclic);
        }

        // Heap recursive unions
        foreach (var u in Ir.Unions.Where(u => u.IsHeap))
        {
            bool isCyclic = u.IsCyclic;
            if (isCyclic)
            {
                sb.AppendLine($"void {TraceFnName(u.MangledName)}(ShardRcHeader* sh_obj, ShardVisitFn visit, ShardObjStack* stack) {{");
                sb.AppendLine($"    {u.MangledName}* self = ({u.MangledName}*)sh_obj;");
                var refVariants = u.Variants.Where(v => v.Fields.Any(f => ContainsNonStringRcRef(f.Type))).ToList();
                if (refVariants.Count > 0)
                {
                    sb.AppendLine("    switch (self->tag) {");
                    foreach (var v in refVariants)
                    {
                        sb.AppendLine($"        case {v.Tag}: {{");
                        foreach (var f in v.Fields.Where(f => ContainsNonStringRcRef(f.Type)))
                            EmitTraceFieldStmt(sb, $"self->u.{v.MangledName}.{f.MangledName}", f.Type, 3);
                        sb.AppendLine("            break;");
                        sb.AppendLine("        }");
                    }
                    sb.AppendLine("        default: break;");
                    sb.AppendLine("    }");
                }
                else
                {
                    sb.AppendLine("    (void)self; (void)visit; (void)stack;");
                }
                sb.AppendLine("}");
            }

            sb.AppendLine($"void {DropFnName(u.MangledName)}(ShardRcHeader* sh_obj, bool release_children) {{");
            sb.AppendLine($"    {u.MangledName}* self = ({u.MangledName}*)sh_obj;");
            var dropVariants = u.Variants.Where(v => v.Fields.Any(f => f.Type.ContainsRef)).ToList();
            if (dropVariants.Count > 0)
            {
                sb.AppendLine("    switch (self->tag) {");
                foreach (var v in dropVariants)
                {
                    sb.AppendLine($"        case {v.Tag}: {{");
                    foreach (var f in v.Fields.Where(f => f.Type.ContainsRef))
                        EmitDropFieldStmt(sb, $"self->u.{v.MangledName}.{f.MangledName}", f.Type, 3);
                    sb.AppendLine("            break;");
                    sb.AppendLine("        }");
                }
                sb.AppendLine("        default: break;");
                sb.AppendLine("    }");
                sb.AppendLine("    (void)release_children;");
            }
            else
            {
                sb.AppendLine("    (void)self; (void)release_children;");
            }
            sb.AppendLine("}");
            EmitTypeInfoDef(sb, u.MangledName, u.DisplayName, isCyclic);
        }

        // RawArrays
        foreach (var arr in Ir.RawArrays)
        {
            bool isCyclic = Ir.IsCyclic(arr.MangledName);
            if (isCyclic)
            {
                sb.AppendLine($"void {TraceFnName(arr.MangledName)}(ShardRcHeader* sh_obj, ShardVisitFn visit, ShardObjStack* stack) {{");
                sb.AppendLine($"    {arr.MangledName}* self = ({arr.MangledName}*)sh_obj;");
                if (ContainsNonStringRcRef(arr.ElementType))
                {
                    sb.AppendLine("    for (int64_t sh_i = 0; sh_i < self->length; sh_i++) {");
                    EmitTraceFieldStmt(sb, "self->data[sh_i]", arr.ElementType, 2);
                    sb.AppendLine("    }");
                }
                else
                {
                    sb.AppendLine("    (void)self; (void)visit; (void)stack;");
                }
                sb.AppendLine("}");
            }

            sb.AppendLine($"void {DropFnName(arr.MangledName)}(ShardRcHeader* sh_obj, bool release_children) {{");
            sb.AppendLine($"    {arr.MangledName}* self = ({arr.MangledName}*)sh_obj;");
            if (arr.ElementType.ContainsRef)
            {
                sb.AppendLine("    for (int64_t sh_i = 0; sh_i < self->length; sh_i++) {");
                EmitDropFieldStmt(sb, "self->data[sh_i]", arr.ElementType, 2);
                sb.AppendLine("    }");
                sb.AppendLine("    (void)release_children;");
            }
            else
            {
                sb.AppendLine("    (void)self; (void)release_children;");
            }
            sb.AppendLine("}");
            EmitTypeInfoDef(sb, arr.MangledName, arr.DisplayName, isCyclic);
        }

        // Impls (skip stack-only anonymous scoped impls which use immortal header + NULL type_info)
        foreach (var im in Ir.Implementations.Where(i => !(i.IsScoped && i.IsAnonymous)))
        {
            bool isCyclic = im.IsCyclic;
            var traceFields = CollectImplGcFields(im);
            if (isCyclic)
            {
                sb.AppendLine($"void {TraceFnName(im.MangledName)}(ShardRcHeader* sh_obj, ShardVisitFn visit, ShardObjStack* stack) {{");
                sb.AppendLine($"    {im.MangledName}* self = ({im.MangledName}*)sh_obj;");
                bool used = false;
                foreach (var (name, type) in traceFields)
                {
                    if (!ContainsNonStringRcRef(type))
                        continue;
                    used = true;
                    EmitTraceFieldStmt(sb, $"self->{name}", type, 1);
                }
                if (!used)
                    sb.AppendLine("    (void)self; (void)visit; (void)stack;");
                sb.AppendLine("}");
            }

            sb.AppendLine($"void {DropFnName(im.MangledName)}(ShardRcHeader* sh_obj, bool release_children) {{");
            sb.AppendLine($"    {im.MangledName}* self = ({im.MangledName}*)sh_obj;");
            bool any = false;
            foreach (var (name, type) in traceFields)
            {
                if (!type.ContainsRef)
                    continue;
                any = true;
                EmitDropFieldStmt(sb, $"self->{name}", type, 1);
            }
            if (!any)
                sb.AppendLine("    (void)self; (void)release_children;");
            else
                sb.AppendLine("    (void)release_children;");
            sb.AppendLine("}");
            EmitTypeInfoDef(sb, im.MangledName, im.DisplayName, isCyclic);
        }

        // Capturing Lambdas
        foreach (var lam in Ir.Lambdas.Where(l => !l.IsScoped))
        {
            bool isCyclic = lam.IsCyclic;
            if (isCyclic)
            {
                sb.AppendLine($"void {TraceFnName(lam.MangledName)}(ShardRcHeader* sh_obj, ShardVisitFn visit, ShardObjStack* stack) {{");
                sb.AppendLine($"    {lam.MangledName}* self = ({lam.MangledName}*)sh_obj;");
                bool used = false;
                foreach (var cv in lam.CapturedVars.Where(c => !c.ByRef && ContainsNonStringRcRef(c.Type)))
                {
                    used = true;
                    EmitTraceFieldStmt(sb, $"self->{cv.FieldName}", cv.Type, 1);
                }
                if (!used)
                    sb.AppendLine("    (void)self; (void)visit; (void)stack;");
                sb.AppendLine("}");
            }

            sb.AppendLine($"void {DropFnName(lam.MangledName)}(ShardRcHeader* sh_obj, bool release_children) {{");
            sb.AppendLine($"    {lam.MangledName}* self = ({lam.MangledName}*)sh_obj;");
            bool any = false;
            foreach (var cv in lam.CapturedVars.Where(c => !c.ByRef && c.Type.ContainsRef))
            {
                any = true;
                EmitDropFieldStmt(sb, $"self->{cv.FieldName}", cv.Type, 1);
            }
            if (!any)
                sb.AppendLine("    (void)self; (void)release_children;");
            else
                sb.AppendLine("    (void)release_children;");
            sb.AppendLine("}");
            EmitTypeInfoDef(sb, lam.MangledName, lam.MangledName, isCyclic);
        }
        sb.AppendLine();
    }

    private void EmitDropFieldStmt(StringBuilder sb, string fieldExpr, IrType type, int indent)
    {
        if (!type.ContainsRef)
            return;

        // Strings are ALWAYS released even when release_children == false!
        if (type is IrStringType)
        {
            CEmissionState.AppendLine(sb, indent, $"shard_str_release({fieldExpr});");
            CEmissionState.AppendLine(sb, indent, $"{fieldExpr} = NULL;");
            return;
        }

        if (type is IrOptionType { IsBareNullableRef: true } opt)
        {
            EmitDropFieldStmt(sb, fieldExpr, opt.InnerType, indent);
            return;
        }

        if (type is IrOptionType { IsBareNullableRef: false } boxOpt)
        {
            CEmissionState.AppendLine(sb, indent, $"if (({fieldExpr}).has_value) {{");
            EmitDropFieldStmt(sb, $"({fieldExpr}).value", boxOpt.InnerType, indent + 1);
            CEmissionState.AppendLine(sb, indent, "}");
            CEmissionState.AppendLine(sb, indent, $"({fieldExpr}).has_value = false;");
            return;
        }

        if (type is IrResultType res)
        {
            if (res.ValueType.ContainsRef)
            {
                CEmissionState.AppendLine(sb, indent, $"if (({fieldExpr}).is_ok) {{");
                EmitDropFieldStmt(sb, $"({fieldExpr}).value", res.ValueType, indent + 1);
                CEmissionState.AppendLine(sb, indent, "}");
            }
            if (res.ErrorType.ContainsRef)
            {
                CEmissionState.AppendLine(sb, indent, $"if (!({fieldExpr}).is_ok) {{");
                EmitDropFieldStmt(sb, $"({fieldExpr}).error", res.ErrorType, indent + 1);
                CEmissionState.AppendLine(sb, indent, "}");
            }
            return;
        }

        if (type is IrErrorFamilyType err)
        {
            var errDecl = Ir.FindError(err.BaseCanonicalKey);
            if (errDecl is null || !errDecl.HasRefFields)
                return;
            CEmissionState.AppendLine(sb, indent, $"switch (({fieldExpr}).tag) {{");
            foreach (var v in errDecl.Variants.Where(v => v.HasRefFields))
            {
                CEmissionState.AppendLine(sb, indent + 1, $"case {v.Tag}: {{");
                foreach (var f in v.Fields.Where(f => f.Type.ContainsRef))
                    EmitDropFieldStmt(sb, $"({fieldExpr}).u.{v.MangledName}.{f.MangledName}", f.Type, indent + 2);
                CEmissionState.AppendLine(sb, indent + 2, "break;");
                CEmissionState.AppendLine(sb, indent + 1, "}");
            }
            CEmissionState.AppendLine(sb, indent + 1, "default: break;");
            CEmissionState.AppendLine(sb, indent, "}");
            return;
        }

        // Strong RC heap pointers / interfaces: release ONLY if release_children, ALWAYS zero!
        CEmissionState.AppendLine(sb, indent, "if (release_children) {");
        EmitReleaseStmt(sb, fieldExpr, type, indent + 1, releaseChildren: true);
        CEmissionState.AppendLine(sb, indent, "}");
        CEmissionState.AppendLine(sb, indent, $"{fieldExpr} = {ZeroExpr(type)};");
    }

    private List<(string Name, IrType Type)> CollectImplGcFields(IrImplDecl im)
    {
        var list = new List<(string, IrType)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cap in im.UsesCaps)
        {
            if (seen.Add(cap.MangledName))
                list.Add((cap.MangledName, cap.InterfaceType));
        }
        foreach (var cv in im.CapturedVars.Where(c => !c.ByRef))
        {
            if (seen.Add(cv.FieldName))
                list.Add((cv.FieldName, cv.Type));
        }
        foreach (var del in im.Delegates)
        {
            if (del.InterfaceType is null)
                continue;
            string delField = del.IsDelegateAll ? "sh_delegate" : $"sh_del_{IrMangler.MangleSegment(del.InterfaceType.CanonicalKey)}";
            if (seen.Add(delField))
                list.Add((delField, del.InterfaceType));
        }
        foreach (var f in im.Fields.Where(f => !f.IsScopedField))
        {
            if (seen.Add(f.MangledName))
                list.Add((f.MangledName, f.Type));
        }
        return list;
    }

    private void EmitTraceDropForward(StringBuilder sb, string mangledName, bool isCyclic)
    {
        if (isCyclic)
            sb.AppendLine($"void {TraceFnName(mangledName)}(ShardRcHeader* obj, ShardVisitFn visit, ShardObjStack* stack);");
        sb.AppendLine($"void {DropFnName(mangledName)}(ShardRcHeader* obj, bool release_children);");
    }

    private void EmitTypeInfoDef(StringBuilder sb, string mangledName, string displayName, bool isCyclic)
    {
        string traceRef = isCyclic ? TraceFnName(mangledName) : "NULL";
        string cyclicFlag = isCyclic ? "1u" : "0u";
        sb.AppendLine($"const ShardTypeInfo {TypeInfoName(mangledName)} = {{ \"{IrMangler.EscapeCString(displayName)}\", {cyclicFlag}, {traceRef}, {DropFnName(mangledName)} }};");
    }
}
