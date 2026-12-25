using System.Text;
using Shard.Backend.C.Adt;
using Shard.Backend.C.Ir;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C.Ambients;

/// <summary>
/// Emits default structural value policies (<c>Eq</c>, <c>Hash</c>, <c>Ord</c>, <c>Display</c>)
/// and interpolated value formatting for the C11 backend.
/// </summary>
internal sealed class CValuePolicyEmitter(CEmissionState state, CTypeEmitter types)
{
    public CAdtEmitter AdtEmitter { get; set; } = null!;
    private IrProgram Ir => state.Ir;
    private ISymbolTable Symbols => state.Symbols;

    private static bool IsStdBytesInterface(IrType type) =>
        type is IrInterfaceType iface
        && IrMonomorphizer.IsStdBytesKey(iface.BaseCanonicalKey)
        && ModulePathHelper.ShortName(iface.BaseCanonicalKey) == "Bytes";

    public void EmitEqBody(StringBuilder sb, IrType type, string a, string b, string outVar, int indent, int depth = 0)
    {
        if (depth > 8)
        {
            CEmissionState.AppendLine(sb, indent, $"bool {outVar} = false;");
            return;
        }

        switch (type)
        {
            case IrPrimitiveType or IrEnumType or IrImplType or IrRawArrayType or IrFunctionType { IsScoped: false }:
                CEmissionState.AppendLine(sb, indent, $"bool {outVar} = (({a}) == ({b}));");
                return;
            case IrUnionType uType:
                AdtEmitter.EmitUnionEqBody(uType, sb, a, b, outVar, indent, depth);
                return;
            case IrStringType:
                CEmissionState.AppendLine(sb, indent, $"bool {outVar} = shard_str_eq({a}, {b});");
                return;
            case IrNullType or IrUnitType or IrVoidType:
                CEmissionState.AppendLine(sb, indent, $"bool {outVar} = true;");
                return;
            case IrInterfaceType iface when IsStdBytesInterface(iface):
                CEmissionState.AppendLine(sb, indent, $"bool {outVar} = shard_bytes_eq((const ShardBytesView*)({a}).data, (const ShardBytesView*)({b}).data);");
                return;
            case IrInterfaceType:
                CEmissionState.AppendLine(sb, indent, $"bool {outVar} = (({a}).data == ({b}).data);");
                return;
            case IrFunctionType { IsScoped: true }:
                CEmissionState.AppendLine(sb, indent, $"bool {outVar} = ((({a}).env == ({b}).env) && (({a}).fn == ({b}).fn));");
                return;
            case IrOptionType opt:
                EmitOptionEq(sb, opt, a, b, outVar, indent, depth);
                return;
            case IrDataType dataType:
                EmitDataEq(sb, dataType, a, b, outVar, indent, depth);
                return;
            case IrErrorFamilyType errType:
                EmitErrorEq(sb, errType, a, b, outVar, indent, depth);
                return;
            default:
                CEmissionState.AppendLine(sb, indent, $"bool {outVar} = false;");
                return;
        }
    }

    private void EmitOptionEq(StringBuilder sb, IrOptionType opt, string a, string b, string outVar, int indent, int depth)
    {
        CEmissionState.AppendLine(sb, indent, $"bool {outVar} = false;");
        CEmissionState.AppendLine(sb, indent, $"if ({types.IsNullExpr(a, opt)} && {types.IsNullExpr(b, opt)}) {{ {outVar} = true; }}");
        CEmissionState.AppendLine(sb, indent, $"else if ({types.IsNotNullExpr(a, opt)} && {types.IsNotNullExpr(b, opt)}) {{");
        string innerOut = $"{outVar}_i{depth}";
        EmitEqBody(sb, opt.InnerType, types.FormatUnwrapOption(a, opt), types.FormatUnwrapOption(b, opt), innerOut, indent + 1, depth + 1);
        CEmissionState.AppendLine(sb, indent + 1, $"{outVar} = {innerOut};");
        CEmissionState.AppendLine(sb, indent, "}");
    }

    private void EmitDataEq(StringBuilder sb, IrDataType dataType, string a, string b, string outVar, int indent, int depth)
    {
        var dataDecl = Ir.FindData(dataType.CanonicalKey);
        CEmissionState.AppendLine(sb, indent, $"bool {outVar} = (({a}) == ({b}));");
        if (dataDecl is null)
            return;
        CEmissionState.AppendLine(sb, indent, $"if (!{outVar} && ({a}) != NULL && ({b}) != NULL) {{");
        CEmissionState.AppendLine(sb, indent + 1, $"{outVar} = true;");
        for (int i = 0; i < dataDecl.Fields.Count; i++)
        {
            var f = dataDecl.Fields[i];
            EmitEqFieldStep(sb, f.Type, $"({a})->{f.MangledName}", $"({b})->{f.MangledName}", outVar, $"{outVar}_f{depth}_{i}", indent + 1, depth + 1);
        }
        CEmissionState.AppendLine(sb, indent, "}");
    }

    private void EmitErrorEq(StringBuilder sb, IrErrorFamilyType errType, string a, string b, string outVar, int indent, int depth)
    {
        var errDecl = Ir.FindError(errType.BaseCanonicalKey);
        CEmissionState.AppendLine(sb, indent, $"bool {outVar} = (({a}).tag == ({b}).tag);");
        if (errDecl is null || !errDecl.Variants.Any(v => v.Fields.Count > 0))
            return;
        CEmissionState.AppendLine(sb, indent, $"if ({outVar}) {{");
        CEmissionState.AppendLine(sb, indent + 1, $"switch (({a}).tag) {{");
        foreach (var v in errDecl.Variants.Where(v => v.Fields.Count > 0))
        {
            CEmissionState.AppendLine(sb, indent + 2, $"case {v.Tag}: {{");
            for (int i = 0; i < v.Fields.Count; i++)
            {
                var f = v.Fields[i];
                EmitEqFieldStep(sb, f.Type, $"({a}).u.{v.MangledName}.{f.MangledName}", $"({b}).u.{v.MangledName}.{f.MangledName}", outVar, $"{outVar}_e{depth}_{v.Tag}_{i}", indent + 3, depth + 1);
            }
            CEmissionState.AppendLine(sb, indent + 3, "break;");
            CEmissionState.AppendLine(sb, indent + 2, "}");
        }
        CEmissionState.AppendLine(sb, indent + 2, "default: break;");
        CEmissionState.AppendLine(sb, indent + 1, "}");
        CEmissionState.AppendLine(sb, indent, "}");
    }

    private void EmitEqFieldStep(StringBuilder sb, IrType type, string fa, string fb, string outVar, string fOut, int indent, int depth)
    {
        CEmissionState.AppendLine(sb, indent, $"if ({outVar}) {{");
        EmitEqBody(sb, type, fa, fb, fOut, indent + 1, depth);
        CEmissionState.AppendLine(sb, indent + 1, $"{outVar} = {fOut};");
        CEmissionState.AppendLine(sb, indent, "}");
    }

    public void EmitHashBody(StringBuilder sb, IrType type, string val, string outVar, int indent, int depth = 0)
    {
        if (depth > 8)
        {
            CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = INT64_C(0);");
            return;
        }

        if (TryEmitScalarHash(sb, type, val, outVar, indent))
            return;

        switch (type)
        {
            case IrEnumType enIr:
                EmitHashBody(sb, enIr.BackingType, val, outVar, indent, depth);
                return;
            case IrUnionType uType:
                AdtEmitter.EmitUnionHashBody(uType, sb, val, outVar, indent, depth);
                return;
            case IrOptionType opt:
                EmitOptionHash(sb, opt, val, outVar, indent, depth);
                return;
            case IrDataType dataType:
                EmitDataHash(sb, dataType, val, outVar, indent, depth);
                return;
            case IrErrorFamilyType errType:
                EmitErrorHash(sb, errType, val, outVar, indent, depth);
                return;
            default:
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = INT64_C(0);");
                return;
        }
    }

    private static bool TryEmitScalarHash(StringBuilder sb, IrType type, string val, string outVar, int indent)
    {
        string? expr = type switch
        {
            IrPrimitiveType p when CNumericEmitter.IsSignedInteger(p) => $"shard_hash_i64((int64_t)({val}))",
            IrPrimitiveType p when CNumericEmitter.IsUnsignedInteger(p) => $"shard_hash_u64((uint64_t)({val}))",
            IrPrimitiveType { Kind: IrPrimitiveKind.Double } => $"shard_hash_double({val})",
            IrPrimitiveType { Kind: IrPrimitiveKind.Bool } => $"shard_hash_bool({val})",
            IrPrimitiveType { Kind: IrPrimitiveKind.Char } => $"shard_hash_char({val})",
            IrStringType => $"shard_str_hash({val})",
            IrInterfaceType iface when IsStdBytesInterface(iface) => $"shard_bytes_hash((const ShardBytesView*)({val}).data)",
            IrInterfaceType => $"shard_hash_i64((int64_t)(uintptr_t)({val}).data)",
            IrImplType or IrRawArrayType or IrFunctionType { IsScoped: false } => $"shard_hash_i64((int64_t)(uintptr_t)({val}))",
            _ => null
        };
        if (expr is null)
            return false;
        CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = {expr};");
        return true;
    }

    private void EmitOptionHash(StringBuilder sb, IrOptionType opt, string val, string outVar, int indent, int depth)
    {
        CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = INT64_C(0);");
        CEmissionState.AppendLine(sb, indent, $"if ({types.IsNotNullExpr(val, opt)}) {{");
        string innerOut = $"{outVar}_i{depth}";
        EmitHashBody(sb, opt.InnerType, types.FormatUnwrapOption(val, opt), innerOut, indent + 1, depth + 1);
        CEmissionState.AppendLine(sb, indent + 1, $"{outVar} = {innerOut};");
        CEmissionState.AppendLine(sb, indent, "}");
    }

    private void EmitDataHash(StringBuilder sb, IrDataType dataType, string val, string outVar, int indent, int depth)
    {
        var dataDecl = Ir.FindData(dataType.CanonicalKey);
        CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = INT64_C(0);");
        if (dataDecl is null)
            return;
        CEmissionState.AppendLine(sb, indent, $"if ({val} != NULL) {{");
        CEmissionState.AppendLine(sb, indent + 1, $"{outVar} = INT64_C({(dataDecl.Fields.Count == 0 ? 1 : 17)});");
        for (int i = 0; i < dataDecl.Fields.Count; i++)
        {
            var f = dataDecl.Fields[i];
            string fOut = $"{outVar}_f{depth}_{i}";
            EmitHashBody(sb, f.Type, $"({val})->{f.MangledName}", fOut, indent + 1, depth + 1);
            CEmissionState.AppendLine(sb, indent + 1, $"{outVar} = shard_hash_combine({outVar}, {fOut});");
        }
        CEmissionState.AppendLine(sb, indent, "}");
    }

    private void EmitErrorHash(StringBuilder sb, IrErrorFamilyType errType, string val, string outVar, int indent, int depth)
    {
        var errDecl = Ir.FindError(errType.BaseCanonicalKey);
        CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = shard_hash_i64((int64_t)({val}).tag);");
        if (errDecl is null || !errDecl.Variants.Any(v => v.Fields.Count > 0))
            return;
        CEmissionState.AppendLine(sb, indent, $"switch (({val}).tag) {{");
        foreach (var v in errDecl.Variants.Where(v => v.Fields.Count > 0))
        {
            CEmissionState.AppendLine(sb, indent + 1, $"case {v.Tag}: {{");
            for (int i = 0; i < v.Fields.Count; i++)
            {
                var f = v.Fields[i];
                string fOut = $"{outVar}_e{depth}_{v.Tag}_{i}";
                EmitHashBody(sb, f.Type, $"({val}).u.{v.MangledName}.{f.MangledName}", fOut, indent + 2, depth + 1);
                CEmissionState.AppendLine(sb, indent + 2, $"{outVar} = shard_hash_combine({outVar}, {fOut});");
            }
            CEmissionState.AppendLine(sb, indent + 2, "break;");
            CEmissionState.AppendLine(sb, indent + 1, "}");
        }
        CEmissionState.AppendLine(sb, indent + 1, "default: break;");
        CEmissionState.AppendLine(sb, indent, "}");
    }

    public void EmitOrdBody(StringBuilder sb, IrType type, string a, string b, string outVar, int indent)
    {
        switch (type)
        {
            case IrPrimitiveType p when CNumericEmitter.IsInteger(p) || p.Kind is IrPrimitiveKind.Char or IrPrimitiveKind.Double:
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = (({a}) < ({b}) ? INT64_C(-1) : (({a}) > ({b}) ? INT64_C(1) : INT64_C(0)));");
                return;
            case IrEnumType enIr when Ir.FindEnum(enIr.BaseCanonicalKey) is { } enDecl:
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar}_oa = {enDecl.MangledName}_ordinal({a});");
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar}_ob = {enDecl.MangledName}_ordinal({b});");
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = ({outVar}_oa < {outVar}_ob ? INT64_C(-1) : ({outVar}_oa > {outVar}_ob ? INT64_C(1) : INT64_C(0)));");
                return;
            case IrPrimitiveType { Kind: IrPrimitiveKind.Bool }:
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = (({a}) == ({b}) ? INT64_C(0) : (({a}) ? INT64_C(1) : INT64_C(-1)));");
                return;
            case IrStringType:
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = shard_str_compare({a}, {b});");
                return;
            case IrInterfaceType iface when IsStdBytesInterface(iface):
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = shard_bytes_compare((const ShardBytesView*)({a}).data, (const ShardBytesView*)({b}).data);");
                return;
            case IrOptionType opt:
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = INT64_C(0);");
                CEmissionState.AppendLine(sb, indent, $"if ({types.IsNullExpr(a, opt)}) {{ {outVar} = {types.IsNullExpr(b, opt)} ? INT64_C(0) : INT64_C(-1); }}");
                CEmissionState.AppendLine(sb, indent, $"else if ({types.IsNullExpr(b, opt)}) {{ {outVar} = INT64_C(1); }}");
                CEmissionState.AppendLine(sb, indent, "else {");
                EmitOrdBody(sb, opt.InnerType, types.FormatUnwrapOption(a, opt), types.FormatUnwrapOption(b, opt), $"{outVar}_i", indent + 1);
                CEmissionState.AppendLine(sb, indent + 1, $"{outVar} = {outVar}_i;");
                CEmissionState.AppendLine(sb, indent, "}");
                return;
            default:
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = INT64_C(0);");
                return;
        }
    }

    public void EmitDisplayBody(StringBuilder sb, IrAmbientDecl amb, IrType paramType, string val, int indent)
    {
        if (amb.CollectionDisplayKind != IrCollectionDisplayKind.None && amb.ElementOrKeyType is not null)
        {
            EmitCollectionDisplayBody(sb, amb, paramType, val, indent);
            return;
        }
        if (paramType is IrOptionType opt)
        {
            CEmissionState.AppendLine(sb, indent, $"if ({types.IsNullExpr(val, opt)}) return {state.InternString("null")};");
            EmitDisplayNonNull(sb, opt.InnerType, types.FormatUnwrapOption(val, opt), indent);
            return;
        }
        EmitDisplayNonNull(sb, paramType, val, indent);
    }

    private void EmitCollectionDisplayBody(StringBuilder sb, IrAmbientDecl amb, IrType paramType, string val, int indent)
    {
        if (paramType is IrOptionType opt)
        {
            CEmissionState.AppendLine(sb, indent, $"if ({types.IsNullExpr(val, opt)}) return {state.InternString("null")};");
            val = types.FormatUnwrapOption(val, opt);
            paramType = opt.InnerType;
        }
        else if (paramType is IrInterfaceType)
        {
            CEmissionState.AppendLine(sb, indent, $"if ({types.IsNullExpr(val, paramType)}) return {state.InternString("null")};");
        }

        string open = amb.CollectionDisplayKind == IrCollectionDisplayKind.List ? "[" : "{";
        string close = amb.CollectionDisplayKind == IrCollectionDisplayKind.List ? "]" : "}";

        var iterElemType = amb.CollectionDisplayKind == IrCollectionDisplayKind.Map && amb.ValueType is not null
            ? FindMapEntryType(amb.ElementOrKeyType!, amb.ValueType)
            : amb.ElementOrKeyType!;
        var iterInfo = ResolveIterableMethods(iterElemType);
        if (iterInfo is null || paramType is not IrInterfaceType targetIface)
        {
            CEmissionState.AppendLine(sb, indent, $"return {state.InternString(open + close)};");
            return;
        }

        var (iterIfaceType, itIfaceType, iterDecl, iterMethod, hasNextMethod, nextMethod) = iterInfo.Value;
        string upcastVt = types.GetInterfaceUpcastVTableExpr(targetIface, iterIfaceType, $"({val}).vtable");
        CEmissionState.AppendLine(sb, indent, "ShardStringBuilder sh_sb;");
        CEmissionState.AppendLine(sb, indent, "shard_sb_init(&sh_sb);");
        CEmissionState.AppendLine(sb, indent, $"shard_sb_append_cstr(&sh_sb, {state.FormatCStringLiteral(open)});");
        CEmissionState.AppendLine(sb, indent, $"const {types.VTableTypeName(iterDecl)}* sh_iter_vt = {upcastVt};");
        CEmissionState.AppendLine(sb, indent, $"{types.CType(itIfaceType)} sh_it = sh_iter_vt->{iterMethod.MangledSlotName}(({val}).data);");
        CEmissionState.AppendLine(sb, indent, "bool sh_first = true;");
        CEmissionState.AppendLine(sb, indent, $"while (sh_it.data != NULL && sh_it.vtable->{hasNextMethod.MangledSlotName}(sh_it.data)) {{");
        CEmissionState.AppendLine(sb, indent + 1, "if (!sh_first) shard_sb_append_cstr(&sh_sb, \", \");");
        CEmissionState.AppendLine(sb, indent + 1, "sh_first = false;");
        CEmissionState.AppendLine(sb, indent + 1, $"{types.CType(nextMethod.ReturnType)} sh_item = sh_it.vtable->{nextMethod.MangledSlotName}(sh_it.data);");
        EmitCollectionDisplayItem(sb, amb, iterElemType, nextMethod.ReturnType, indent + 1);
        types.EmitReleaseStmt(sb, "sh_item", nextMethod.ReturnType, indent + 1);
        CEmissionState.AppendLine(sb, indent, "}");
        types.EmitReleaseStmt(sb, "sh_it", itIfaceType, indent);
        CEmissionState.AppendLine(sb, indent, $"shard_sb_append_cstr(&sh_sb, {state.FormatCStringLiteral(close)});");
        CEmissionState.AppendLine(sb, indent, "return shard_sb_finish(&sh_sb);");
    }

    private void EmitCollectionDisplayItem(StringBuilder sb, IrAmbientDecl amb, IrType iterElemType, IrType itemType, int indent)
    {
        if (amb.CollectionDisplayKind == IrCollectionDisplayKind.Map && amb.ValueType is not null && iterElemType is IrDataType entryData)
        {
            var entryDecl = Ir.FindData(entryData.CanonicalKey);
            var kField = entryDecl?.Fields.FirstOrDefault(f => f.Name == "key");
            var vField = entryDecl?.Fields.FirstOrDefault(f => f.Name == "value");
            if (kField is not null && vField is not null)
            {
                CEmissionState.AppendLine(sb, indent, "if (sh_item != NULL) {");
                CEmissionState.AppendLine(sb, indent + 1, "shard_sb_append_cstr(&sh_sb, \"(\");");
                EmitAppendCollectionElemDisplay(sb, "sh_sb", $"sh_item->{kField.MangledName}", kField.Type, indent + 1);
                CEmissionState.AppendLine(sb, indent + 1, "shard_sb_append_cstr(&sh_sb, \": \");");
                EmitAppendCollectionElemDisplay(sb, "sh_sb", $"sh_item->{vField.MangledName}", vField.Type, indent + 1);
                CEmissionState.AppendLine(sb, indent + 1, "shard_sb_append_cstr(&sh_sb, \")\");");
                CEmissionState.AppendLine(sb, indent, "}");
            }
            return;
        }
        EmitAppendCollectionElemDisplay(sb, "sh_sb", "sh_item", itemType, indent);
    }

    private void EmitAppendCollectionElemDisplay(StringBuilder sb, string sbVar, string elemExpr, IrType elemType, int indent)
    {
        if (elemType is IrOptionType opt)
        {
            CEmissionState.AppendLine(sb, indent, $"if ({types.IsNullExpr(elemExpr, opt)}) {{ shard_sb_append_cstr(&{sbVar}, \"null\"); }} else {{");
            EmitAppendNonNullCollectionElem(sb, sbVar, types.FormatUnwrapOption(elemExpr, opt), opt.InnerType, indent + 1);
            CEmissionState.AppendLine(sb, indent, "}");
            return;
        }
        EmitAppendNonNullCollectionElem(sb, sbVar, elemExpr, elemType, indent);
    }

    private void EmitAppendNonNullCollectionElem(StringBuilder sb, string sbVar, string elemExpr, IrType elemType, int indent)
    {
        if (elemType is IrStringType)
        {
            CEmissionState.AppendLine(sb, indent, $"if ({elemExpr} == NULL) {{ shard_sb_append_cstr(&{sbVar}, \"null\"); }} else {{");
            CEmissionState.AppendLine(sb, indent + 1, $"shard_sb_append_cstr(&{sbVar}, \"\\\"\");");
            CEmissionState.AppendLine(sb, indent + 1, $"shard_sb_append_str(&{sbVar}, {elemExpr});");
            CEmissionState.AppendLine(sb, indent + 1, $"shard_sb_append_cstr(&{sbVar}, \"\\\"\");");
            CEmissionState.AppendLine(sb, indent, "}");
            return;
        }

        if (elemType is IrDataType or IrErrorFamilyType or IrInterfaceType
            && TryEmitAmbientDisplayCall(sb, sbVar, elemExpr, elemType, indent))
        {
            return;
        }

        EmitAppendInterpValue(sb, sbVar, elemExpr, elemType, indent, nullWhenMissing: true);
    }

    private bool TryEmitAmbientDisplayCall(StringBuilder sb, string sbVar, string expr, IrType elemType, int indent)
    {
        if (Symbols.FindBuiltinInterfaceKey("Display") is not { } dispKey
            || Ir.FindAmbient($"{dispKey}<{elemType.CanonicalKey}>") is not { } depAmb)
        {
            return false;
        }
        var dispMethod = Ir.FindInterface(depAmb.InterfaceType.CanonicalKey)?.Methods.FirstOrDefault(m => m.MethodName == "display");
        if (dispMethod is null)
            return false;

        CEmissionState.AppendLine(sb, indent, "{");
        CEmissionState.AppendLine(sb, indent + 1, $"ShardString* sh_de = {depAmb.MangledName}_m_{dispMethod.MangledSlotName}(&{depAmb.MangledName}_obj, {expr});");
        CEmissionState.AppendLine(sb, indent + 1, $"shard_sb_append_str(&{sbVar}, sh_de);");
        CEmissionState.AppendLine(sb, indent + 1, "shard_str_release(sh_de);");
        CEmissionState.AppendLine(sb, indent, "}");
        return true;
    }

    private void EmitDisplayNonNull(StringBuilder sb, IrType type, string val, int indent)
    {
        string? directReturn = type switch
        {
            IrStringType => $"{val} != NULL ? shard_str_retain({val}) : shard_str_empty()",
            IrPrimitiveType { Kind: IrPrimitiveKind.Bool } => $"shard_display_bool({val})",
            IrPrimitiveType p when CNumericEmitter.IsSignedInteger(p) => $"shard_display_int((int64_t)({val}))",
            IrPrimitiveType p when CNumericEmitter.IsUnsignedInteger(p) => $"shard_display_uint((uint64_t)({val}))",
            IrPrimitiveType { Kind: IrPrimitiveKind.Double } => $"shard_display_double({val})",
            IrPrimitiveType { Kind: IrPrimitiveKind.Char } => $"shard_display_char({val})",
            IrEnumType enIr when Ir.FindEnum(enIr.BaseCanonicalKey) is { } enDecl => $"shard_str_retain({enDecl.MangledName}_name({val}))",
            _ => null
        };
        if (directReturn is not null)
        {
            CEmissionState.AppendLine(sb, indent, $"return {directReturn};");
            return;
        }

        if (type is IrDataType dataType)
        {
            CEmissionState.AppendLine(sb, indent, $"if ({val} == NULL) return {state.InternString("null")};");
            CEmissionState.AppendLine(sb, indent, "ShardStringBuilder sh_sb;");
            CEmissionState.AppendLine(sb, indent, "shard_sb_init(&sh_sb);");
            EmitAppendDataDisplay(sb, "sh_sb", val, dataType, indent);
            CEmissionState.AppendLine(sb, indent, "return shard_sb_finish(&sh_sb);");
            return;
        }
        if (type is IrErrorFamilyType errType)
        {
            CEmissionState.AppendLine(sb, indent, "ShardStringBuilder sh_sb;");
            CEmissionState.AppendLine(sb, indent, "shard_sb_init(&sh_sb);");
            EmitAppendErrorDisplay(sb, "sh_sb", val, errType, indent);
            CEmissionState.AppendLine(sb, indent, "return shard_sb_finish(&sh_sb);");
            return;
        }
        if (type is IrUnionType uType)
        {
            CEmissionState.AppendLine(sb, indent, "ShardStringBuilder sh_sb;");
            CEmissionState.AppendLine(sb, indent, "shard_sb_init(&sh_sb);");
            AdtEmitter.EmitUnionDisplayAppend(uType, sb, "sh_sb", val, indent);
            CEmissionState.AppendLine(sb, indent, "return shard_sb_finish(&sh_sb);");
            return;
        }
        if (IsStdBytesInterface(type))
        {
            CEmissionState.AppendLine(sb, indent, $"return shard_bytes_display((const ShardBytesView*)({val}).data);");
            return;
        }
        CEmissionState.AppendLine(sb, indent, $"return {state.InternString(type.DisplayName)};");
    }

    public void EmitAppendInterpValue(StringBuilder sb, string sbVar, string expr, IrType type, int indent, bool nullWhenMissing = false)
    {
        if (TryEmitScalarInterpAppend(sb, sbVar, expr, type, indent, nullWhenMissing))
            return;

        switch (type)
        {
            case IrOptionType opt:
                CEmissionState.AppendLine(sb, indent, $"if ({types.IsNotNullExpr(expr, opt)}) {{");
                EmitAppendInterpValue(sb, sbVar, types.FormatUnwrapOption(expr, opt), opt.InnerType, indent + 1, nullWhenMissing);
                if (nullWhenMissing)
                {
                    CEmissionState.AppendLine(sb, indent, "} else {");
                    CEmissionState.AppendLine(sb, indent + 1, $"shard_sb_append_cstr(&{sbVar}, \"null\");");
                }
                CEmissionState.AppendLine(sb, indent, "}");
                return;
            case IrErrorFamilyType errType:
                EmitAppendErrorDisplay(sb, sbVar, expr, errType, indent);
                return;
            case IrEnumType enIr when Ir.FindEnum(enIr.BaseCanonicalKey) is { } enDecl:
                CEmissionState.AppendLine(sb, indent, $"shard_sb_append_str(&{sbVar}, {enDecl.MangledName}_name({expr}));");
                return;
            case IrUnionType uType:
                AdtEmitter.EmitUnionDisplayAppend(uType, sb, sbVar, expr, indent);
                return;
            case IrDataType dataType:
                if (TryEmitAmbientDisplayCall(sb, sbVar, expr, dataType, indent))
                    return;
                CEmissionState.AppendLine(sb, indent, $"if ({expr} != NULL) {{");
                EmitAppendDataDisplay(sb, sbVar, expr, dataType, indent + 1);
                CEmissionState.AppendLine(sb, indent, "}");
                return;
            case IrInterfaceType iface when IsStdBytesInterface(iface):
                CEmissionState.AppendLine(sb, indent, "{");
                CEmissionState.AppendLine(sb, indent + 1, $"ShardString* sh_bd = shard_bytes_display((const ShardBytesView*)({expr}).data);");
                CEmissionState.AppendLine(sb, indent + 1, $"shard_sb_append_str(&{sbVar}, sh_bd);");
                CEmissionState.AppendLine(sb, indent + 1, "shard_str_release(sh_bd);");
                CEmissionState.AppendLine(sb, indent, "}");
                return;
            default:
                CEmissionState.AppendLine(sb, indent, $"shard_sb_append_cstr(&{sbVar}, {state.FormatCStringLiteral(type.DisplayName)});");
                return;
        }
    }

    private bool TryEmitScalarInterpAppend(StringBuilder sb, string sbVar, string expr, IrType type, int indent, bool nullWhenMissing)
    {
        if (type is IrStringType)
        {
            if (expr.StartsWith("(&sh_lit_", StringComparison.Ordinal))
                CEmissionState.AppendLine(sb, indent, $"shard_sb_append_str(&{sbVar}, {expr});");
            else if (nullWhenMissing)
                CEmissionState.AppendLine(sb, indent, $"if ({expr} != NULL) shard_sb_append_str(&{sbVar}, {expr}); else shard_sb_append_cstr(&{sbVar}, \"null\");");
            else
                CEmissionState.AppendLine(sb, indent, $"if ({expr} != NULL) shard_sb_append_str(&{sbVar}, {expr});");
            return true;
        }
        if (type is IrNullType)
        {
            if (nullWhenMissing)
                CEmissionState.AppendLine(sb, indent, $"shard_sb_append_cstr(&{sbVar}, \"null\");");
            return true;
        }
        string? stmt = type switch
        {
            IrPrimitiveType p when CNumericEmitter.IsSignedInteger(p) => $"shard_sb_append_int(&{sbVar}, (int64_t)({expr}));",
            IrPrimitiveType p when CNumericEmitter.IsUnsignedInteger(p) => $"shard_sb_append_uint(&{sbVar}, (uint64_t)({expr}));",
            IrPrimitiveType { Kind: IrPrimitiveKind.Double } => $"shard_sb_append_double(&{sbVar}, {expr});",
            IrPrimitiveType { Kind: IrPrimitiveKind.Bool } => $"shard_sb_append_bool(&{sbVar}, {expr});",
            IrPrimitiveType { Kind: IrPrimitiveKind.Char } => $"shard_sb_append_char(&{sbVar}, {expr});",
            _ => null
        };
        if (stmt is null)
            return false;
        CEmissionState.AppendLine(sb, indent, stmt);
        return true;
    }

    private void EmitAppendDataDisplay(StringBuilder sb, string sbVar, string expr, IrDataType dataType, int indent)
    {
        var dataDecl = Ir.FindData(dataType.CanonicalKey);
        if (dataDecl is null)
        {
            CEmissionState.AppendLine(sb, indent, $"shard_sb_append_cstr(&{sbVar}, {state.FormatCStringLiteral(dataType.DisplayName)});");
            return;
        }
        string shortName = ModulePathHelper.ShortName(dataDecl.BaseCanonicalKey);
        EmitStructuredFieldsDisplay(sb, sbVar, shortName + "::{ ", " }", "=", dataDecl.Fields.Select(f => (f.Name, $"({expr})->{f.MangledName}", f.Type)).ToList(), indent);
    }

    private void EmitAppendErrorDisplay(StringBuilder sb, string sbVar, string expr, IrErrorFamilyType errType, int indent)
    {
        var errDecl = Ir.FindError(errType.BaseCanonicalKey);
        if (errDecl is null || errDecl.Variants.Count == 0)
        {
            CEmissionState.AppendLine(sb, indent, $"shard_sb_append_cstr(&{sbVar}, {state.FormatCStringLiteral(errType.DisplayName + " { }")});");
            return;
        }

        CEmissionState.AppendLine(sb, indent, $"switch (({expr}).tag) {{");
        foreach (var v in errDecl.Variants)
        {
            CEmissionState.AppendLine(sb, indent + 1, $"case {v.Tag}: {{");
            if (v.Fields.Count == 0)
            {
                CEmissionState.AppendLine(sb, indent + 2, $"shard_sb_append_cstr(&{sbVar}, {state.FormatCStringLiteral(v.Name + " { }")});");
            }
            else
            {
                EmitStructuredFieldsDisplay(sb, sbVar, v.Name + " { ", " }", " = ",
                    v.Fields.Select(f => (f.Name, $"({expr}).u.{v.MangledName}.{f.MangledName}", f.Type)).ToList(), indent + 2);
            }
            CEmissionState.AppendLine(sb, indent + 2, "break;");
            CEmissionState.AppendLine(sb, indent + 1, "}");
        }
        CEmissionState.AppendLine(sb, indent + 1, "default: break;");
        CEmissionState.AppendLine(sb, indent, "}");
    }

    private void EmitStructuredFieldsDisplay(
        StringBuilder sb,
        string sbVar,
        string prefix,
        string suffix,
        string eqToken,
        IReadOnlyList<(string Name, string Expr, IrType Type)> fields,
        int indent)
    {
        CEmissionState.AppendLine(sb, indent, $"shard_sb_append_cstr(&{sbVar}, {state.FormatCStringLiteral(prefix)});");
        for (int i = 0; i < fields.Count; i++)
        {
            if (i > 0)
                CEmissionState.AppendLine(sb, indent, $"shard_sb_append_cstr(&{sbVar}, \", \");");
            var f = fields[i];
            CEmissionState.AppendLine(sb, indent, $"shard_sb_append_cstr(&{sbVar}, {state.FormatCStringLiteral(f.Name + eqToken)});");
            EmitAppendInterpValue(sb, sbVar, f.Expr, f.Type, indent, nullWhenMissing: false);
        }
        CEmissionState.AppendLine(sb, indent, $"shard_sb_append_cstr(&{sbVar}, {state.FormatCStringLiteral(suffix)});");
    }

    internal (IrInterfaceType IterType, IrInterfaceType ItType, IrInterfaceDecl IterDecl, IrInterfaceMethodDecl IterM, IrInterfaceMethodDecl HasNextM, IrInterfaceMethodDecl NextM)? ResolveIterableMethods(IrType elemType)
    {
        string? iterKey = Symbols.FindBuiltinInterfaceKey("Iterable");
        string? itKey = Symbols.FindBuiltinInterfaceKey("Iterator");
        if (iterKey is null || itKey is null)
            return null;
        var iterType = IrTypeConverter.MakeInterface(iterKey, [elemType]);
        var itType = IrTypeConverter.MakeInterface(itKey, [elemType]);
        var iterDecl = Ir.FindInterface(iterType.CanonicalKey);
        var itDecl = Ir.FindInterface(itType.CanonicalKey);
        var iterM = iterDecl?.Methods.FirstOrDefault(m => m.MethodName == "iterator");
        var hasNextM = itDecl?.Methods.FirstOrDefault(m => m.MethodName == "hasNext");
        var nextM = itDecl?.Methods.FirstOrDefault(m => m.MethodName == "next");
        if (iterDecl is null || itDecl is null || iterM is null || hasNextM is null || nextM is null)
            return null;
        return (iterType, itType, iterDecl, iterM, hasNextM, nextM);
    }

    internal IrType FindMapEntryType(IrType keyType, IrType valType)
    {
        string entryKey = Symbols.DataTypes.Keys.FirstOrDefault(k => ModulePathHelper.ShortName(k) == "MapEntry") ?? "MapEntry";
        return IrTypeConverter.MakeData(entryKey, [keyType, valType]);
    }
}
