using System.Text;
using Shard.Backend.C.Adt;
using Shard.Backend.C.Ir;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C.Ambients;

/// <summary>
/// Emits synthesized <c>Encode&lt;T&gt;</c> and <c>Decode&lt;T&gt;</c> ambient implementations
/// for primitives, nullables, enums, unions, data structs, lists/sets/iterables, and maps.
/// </summary>
internal sealed class CCodecEmitter(CEmissionState state, CTypeEmitter types, CAmbientEmitter ambients, CValuePolicyEmitter policies)
{
    public CAdtEmitter AdtEmitter { get; set; } = null!;
    private IrProgram Ir => state.Ir;
    private ISymbolTable Symbols => state.Symbols;

    public void EmitEncodeBody(StringBuilder sb, IrAmbientDecl amb, IrType valType, string valExpr, string targetExpr, IrType encoderType, int indent)
    {
        if (encoderType is not IrInterfaceType encIface || Ir.FindInterface(encIface.CanonicalKey) is not { } encDecl)
            return;

        switch (amb.CodecKind)
        {
            case IrCodecKind.Primitive:
                EmitEncodePrimitive(sb, encDecl, valType, valExpr, targetExpr, indent);
                break;
            case IrCodecKind.Nullable when amb.Dependencies.Count > 0 && valType is IrOptionType opt:
                EmitEncodeNullable(sb, amb, encDecl, opt, valExpr, targetExpr, indent);
                break;
            case IrCodecKind.Enum when valType is IrEnumType encEn && Ir.FindEnum(encEn.BaseCanonicalKey) is { } encEnDecl:
                EmitEncodeEnum(sb, encDecl, encEnDecl, valExpr, targetExpr, indent);
                break;
            case IrCodecKind.Union when valType is IrUnionType encU:
                AdtEmitter.EmitUnionEncodeBody(sb, amb, encU, valExpr, targetExpr, encDecl, indent);
                break;
            case IrCodecKind.Data when valType is IrDataType dataType && Ir.FindData(dataType.CanonicalKey) is { } dataDecl:
                EmitEncodeData(sb, amb, encDecl, dataDecl, valExpr, targetExpr, indent);
                break;
            case IrCodecKind.List or IrCodecKind.Set or IrCodecKind.Iterable when amb.ElementOrKeyType is not null && amb.Dependencies.Count > 0:
                EmitEncodeSequence(sb, amb, encDecl, valType, valExpr, targetExpr, indent);
                break;
            case IrCodecKind.Map when amb.ElementOrKeyType is not null && amb.ValueType is not null && amb.Dependencies.Count >= 2:
                EmitEncodeMap(sb, amb, encDecl, valType, valExpr, targetExpr, indent);
                break;
        }
    }

    private static void EmitEncodePrimitive(StringBuilder sb, IrInterfaceDecl encDecl, IrType valType, string valExpr, string targetExpr, int indent)
    {
        if (CNumericEmitter.IsInteger(valType))
        {
            if (FindSlot(encDecl, "writeInt") is { } intSlot)
                CEmissionState.AppendLine(sb, indent, $"({targetExpr}).vtable->{intSlot}(({targetExpr}).data, (int64_t)({valExpr}));");
            return;
        }
        string? slot = valType switch
        {
            IrPrimitiveType { Kind: IrPrimitiveKind.Double } => FindSlot(encDecl, "writeDouble"),
            IrPrimitiveType { Kind: IrPrimitiveKind.Bool } => FindSlot(encDecl, "writeBool"),
            IrPrimitiveType { Kind: IrPrimitiveKind.Char } => FindSlot(encDecl, "writeChar"),
            IrStringType => FindSlot(encDecl, "writeString"),
            _ => null
        };
        if (slot is not null)
            CEmissionState.AppendLine(sb, indent, $"({targetExpr}).vtable->{slot}(({targetExpr}).data, {valExpr});");
    }

    private void EmitEncodeNullable(StringBuilder sb, IrAmbientDecl amb, IrInterfaceDecl encDecl, IrOptionType opt, string valExpr, string targetExpr, int indent)
    {
        if (FindSlot(encDecl, "writeNull") is { } writeNull)
            CEmissionState.AppendLine(sb, indent, $"if ({types.IsNullExpr(valExpr, opt)}) {{ ({targetExpr}).vtable->{writeNull}(({targetExpr}).data); return; }}");
        if (Ir.FindAmbient(amb.Dependencies[0]) is { } innerAmb
            && Ir.FindInterface(innerAmb.InterfaceType.CanonicalKey)?.Methods.FirstOrDefault(m => m.MethodName == "encode") is { } innerEnc)
        {
            CEmissionState.AppendLine(sb, indent, $"{innerAmb.MangledName}_m_{innerEnc.MangledSlotName}(&{innerAmb.MangledName}_obj, {types.FormatUnwrapOption(valExpr, opt)}, {targetExpr});");
        }
    }

    private static void EmitEncodeEnum(StringBuilder sb, IrInterfaceDecl encDecl, IrEnumDecl encEnDecl, string valExpr, string targetExpr, int indent)
    {
        if (encEnDecl.ValueType is null && FindSlot(encDecl, "writeString") is { } nameSlot)
            CEmissionState.AppendLine(sb, indent, $"({targetExpr}).vtable->{nameSlot}(({targetExpr}).data, {encEnDecl.MangledName}_name({valExpr}));");
        else if (encEnDecl.EnumType.IsStringEnum && FindSlot(encDecl, "writeString") is { } strSlot)
            CEmissionState.AppendLine(sb, indent, $"({targetExpr}).vtable->{strSlot}(({targetExpr}).data, {encEnDecl.MangledName}_value({valExpr}));");
        else if (encEnDecl.ValueType is IrPrimitiveType { Kind: IrPrimitiveKind.Char } && FindSlot(encDecl, "writeChar") is { } chSlot)
            CEmissionState.AppendLine(sb, indent, $"({targetExpr}).vtable->{chSlot}(({targetExpr}).data, {valExpr});");
        else if (FindSlot(encDecl, "writeInt") is { } intSlot)
            CEmissionState.AppendLine(sb, indent, $"({targetExpr}).vtable->{intSlot}(({targetExpr}).data, (int64_t)({valExpr}));");
    }

    private void EmitEncodeData(StringBuilder sb, IrAmbientDecl amb, IrInterfaceDecl encDecl, IrDataDecl dataDecl, string valExpr, string targetExpr, int indent)
    {
        string? beginStruct = FindSlot(encDecl, "beginStruct");
        string? endStruct = FindSlot(encDecl, "endStruct");
        string? structEncKey = Symbols.FindBuiltinInterfaceKey("StructEncoder");
        var structEncDecl = structEncKey is not null ? Ir.FindInterface(structEncKey) : null;
        if (beginStruct is null || endStruct is null || structEncDecl is null)
            return;

        if (FindSlot(encDecl, "writeNull") is { } writeNull)
            CEmissionState.AppendLine(sb, indent, $"if ({valExpr} == NULL) {{ ({targetExpr}).vtable->{writeNull}(({targetExpr}).data); return; }}");

        var structType = IrTypeConverter.MakeInterface(structEncKey!, []);
        string shortName = ModulePathHelper.ShortName(dataDecl.BaseCanonicalKey);
        CEmissionState.AppendLine(sb, indent, $"{types.CType(structType)} sh_s = ({targetExpr}).vtable->{beginStruct}(({targetExpr}).data, {state.InternString(shortName)});");
        for (int i = 0; i < dataDecl.Fields.Count && i < amb.Dependencies.Count; i++)
        {
            var f = dataDecl.Fields[i];
            var fieldSlot = FindSingleGenericSlot(structEncDecl, "field", f.Type);
            var depAmb = Ir.FindAmbient(amb.Dependencies[i]);
            if (fieldSlot is not null && depAmb is not null)
                CEmissionState.AppendLine(sb, indent, $"sh_s.vtable->{fieldSlot.MangledSlotName}(sh_s.data, {state.InternString(f.Name)}, ({valExpr})->{f.MangledName}, {ambients.GetSingletonExpr(depAmb)});");
        }
        CEmissionState.AppendLine(sb, indent, $"({targetExpr}).vtable->{endStruct}(({targetExpr}).data, sh_s);");
        types.EmitReleaseStmt(sb, "sh_s", structType, indent);
    }

    private void EmitEncodeSequence(StringBuilder sb, IrAmbientDecl amb, IrInterfaceDecl encDecl, IrType valType, string valExpr, string targetExpr, int indent)
    {
        string? beginSeq = FindSlot(encDecl, "beginSeq");
        string? endSeq = FindSlot(encDecl, "endSeq");
        string? seqEncKey = Symbols.FindBuiltinInterfaceKey("SeqEncoder");
        var seqEncDecl = seqEncKey is not null ? Ir.FindInterface(seqEncKey) : null;
        var elemAmb = Ir.FindAmbient(amb.Dependencies[0]);
        var elemType = amb.ElementOrKeyType!;
        var itemSlot = seqEncDecl is not null ? FindSingleGenericSlot(seqEncDecl, "item", elemType) : null;
        var iterInfo = policies.ResolveIterableMethods(elemType);
        if (beginSeq is null || endSeq is null || seqEncDecl is null || elemAmb is null || itemSlot is null || iterInfo is null)
            return;

        EmitEncodeIterableLoop(sb, encDecl, seqEncKey!, "sh_seq", beginSeq, endSeq, valType, valExpr, targetExpr, iterInfo.Value, "sh_item",
            ind => CEmissionState.AppendLine(sb, ind, $"sh_seq.vtable->{itemSlot.MangledSlotName}(sh_seq.data, sh_item, {ambients.GetSingletonExpr(elemAmb)});"),
            indent);
    }

    private void EmitEncodeMap(StringBuilder sb, IrAmbientDecl amb, IrInterfaceDecl encDecl, IrType valType, string valExpr, string targetExpr, int indent)
    {
        string? beginMap = FindSlot(encDecl, "beginMap");
        string? endMap = FindSlot(encDecl, "endMap");
        string? mapEncKey = Symbols.FindBuiltinInterfaceKey("MapEncoder");
        var mapEncDecl = mapEncKey is not null ? Ir.FindInterface(mapEncKey) : null;
        var kAmb = Ir.FindAmbient(amb.Dependencies[0]);
        var vAmb = Ir.FindAmbient(amb.Dependencies[1]);
        var kType = amb.ElementOrKeyType!;
        var vType = amb.ValueType!;
        var entrySlot = mapEncDecl?.GenericSlots.FirstOrDefault(s =>
            s.MethodName == "entry" && s.MethodTypeArgs.Count == 2 && s.MethodTypeArgs[0].Equals(kType) && s.MethodTypeArgs[1].Equals(vType));
        var entryData = policies.FindMapEntryType(kType, vType);
        var entryDecl = entryData is IrDataType ed ? Ir.FindData(ed.CanonicalKey) : null;
        var kField = entryDecl?.Fields.FirstOrDefault(f => f.Name == "key");
        var vField = entryDecl?.Fields.FirstOrDefault(f => f.Name == "value");
        var iterInfo = policies.ResolveIterableMethods(entryData);
        if (beginMap is null || endMap is null || mapEncDecl is null || kAmb is null || vAmb is null || entrySlot is null || kField is null || vField is null || iterInfo is null)
            return;

        EmitEncodeIterableLoop(sb, encDecl, mapEncKey!, "sh_map", beginMap, endMap, valType, valExpr, targetExpr, iterInfo.Value, "sh_entry",
            ind =>
            {
                CEmissionState.AppendLine(sb, ind, "if (sh_entry != NULL) {");
                CEmissionState.AppendLine(sb, ind + 1, $"sh_map.vtable->{entrySlot.MangledSlotName}(sh_map.data, sh_entry->{kField.MangledName}, sh_entry->{vField.MangledName}, {ambients.GetSingletonExpr(kAmb)}, {ambients.GetSingletonExpr(vAmb)});");
                CEmissionState.AppendLine(sb, ind, "}");
            },
            indent);
    }

    private void EmitEncodeIterableLoop(
        StringBuilder sb,
        IrInterfaceDecl encDecl,
        string subEncKey,
        string subEncVar,
        string beginSlot,
        string endSlot,
        IrType valType,
        string valExpr,
        string targetExpr,
        (IrInterfaceType IterType, IrInterfaceType ItType, IrInterfaceDecl IterDecl, IrInterfaceMethodDecl IterM, IrInterfaceMethodDecl HasNextM, IrInterfaceMethodDecl NextM) iterInfo,
        string itemVar,
        Action<int> emitItem,
        int indent)
    {
        if (FindSlot(encDecl, "writeNull") is { } writeNull)
            CEmissionState.AppendLine(sb, indent, $"if ({types.IsNullExpr(valExpr, valType)}) {{ ({targetExpr}).vtable->{writeNull}(({targetExpr}).data); return; }}");

        var subEncType = IrTypeConverter.MakeInterface(subEncKey, []);
        string upcastVt = valType is IrInterfaceType srcIface
            ? types.GetInterfaceUpcastVTableExpr(srcIface, iterInfo.IterType, $"({valExpr}).vtable")
            : $"({valExpr}).vtable";
        CEmissionState.AppendLine(sb, indent, $"{types.CType(subEncType)} {subEncVar} = ({targetExpr}).vtable->{beginSlot}(({targetExpr}).data);");
        CEmissionState.AppendLine(sb, indent, $"const {types.VTableTypeName(iterInfo.IterDecl)}* sh_iter_vt = {upcastVt};");
        CEmissionState.AppendLine(sb, indent, $"{types.CType(iterInfo.ItType)} sh_it = sh_iter_vt->{iterInfo.IterM.MangledSlotName}(({valExpr}).data);");
        CEmissionState.AppendLine(sb, indent, $"while (sh_it.data != NULL && sh_it.vtable->{iterInfo.HasNextM.MangledSlotName}(sh_it.data)) {{");
        CEmissionState.AppendLine(sb, indent + 1, $"{types.CType(iterInfo.NextM.ReturnType)} {itemVar} = sh_it.vtable->{iterInfo.NextM.MangledSlotName}(sh_it.data);");
        emitItem(indent + 1);
        types.EmitReleaseStmt(sb, itemVar, iterInfo.NextM.ReturnType, indent + 1);
        CEmissionState.AppendLine(sb, indent, "}");
        types.EmitReleaseStmt(sb, "sh_it", iterInfo.ItType, indent);
        CEmissionState.AppendLine(sb, indent, $"({targetExpr}).vtable->{endSlot}(({targetExpr}).data, {subEncVar});");
        types.EmitReleaseStmt(sb, subEncVar, subEncType, indent);
    }

    public void EmitDecodeBody(StringBuilder sb, IrAmbientDecl amb, IrType decoderType, string sourceExpr, IrType retType, int indent)
    {
        if (decoderType is not IrInterfaceType decIface || Ir.FindInterface(decIface.CanonicalKey) is not { } decDecl || retType is not IrResultType resType)
        {
            CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(retType)};");
            return;
        }

        switch (amb.CodecKind)
        {
            case IrCodecKind.Primitive:
                EmitDecodePrimitive(sb, decDecl, sourceExpr, resType, indent);
                break;
            case IrCodecKind.Enum when resType.ValueType is IrEnumType decEn && Ir.FindEnum(decEn.BaseCanonicalKey) is { } decEnDecl:
                AdtEmitter.EmitEnumDecodeBody(sb, decEnDecl, sourceExpr, decDecl, resType, indent);
                break;
            case IrCodecKind.Union when resType.ValueType is IrUnionType decU:
                AdtEmitter.EmitUnionDecodeBody(sb, amb, decU, sourceExpr, decDecl, resType, indent);
                break;
            case IrCodecKind.Nullable when amb.Dependencies.Count > 0 && resType.ValueType is IrOptionType opt:
                EmitDecodeNullable(sb, amb, decDecl, opt, sourceExpr, resType, indent);
                break;
            case IrCodecKind.Data when resType.ValueType is IrDataType dataType && Ir.FindData(dataType.CanonicalKey) is { } dataDecl:
                EmitDecodeData(sb, amb, decDecl, dataDecl, sourceExpr, resType, indent);
                break;
            case IrCodecKind.List or IrCodecKind.Set when amb.ElementOrKeyType is not null && amb.DefaultCollectionImplKey is not null && amb.Dependencies.Count > 0:
                EmitDecodeSequence(sb, amb, decDecl, sourceExpr, resType, indent);
                break;
            case IrCodecKind.Map when amb.ElementOrKeyType is not null && amb.ValueType is not null && amb.DefaultCollectionImplKey is not null && amb.Dependencies.Count >= 2:
                EmitDecodeMap(sb, amb, decDecl, sourceExpr, resType, indent);
                break;
            default:
                CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(resType)};");
                break;
        }
    }

    private void EmitDecodePrimitive(StringBuilder sb, IrInterfaceDecl decDecl, string sourceExpr, IrResultType resType, int indent)
    {
        if (resType.ValueType is IrPrimitiveType decInt && CNumericEmitter.IsInteger(decInt) && decInt.Kind != IrPrimitiveKind.Int64)
        {
            EmitDecodeNarrowInt(sb, decDecl, decInt, sourceExpr, resType, indent);
            return;
        }

        string? slot = resType.ValueType switch
        {
            IrPrimitiveType { Kind: IrPrimitiveKind.Int64 } => FindSlot(decDecl, "readInt"),
            IrPrimitiveType { Kind: IrPrimitiveKind.Double } => FindSlot(decDecl, "readDouble"),
            IrPrimitiveType { Kind: IrPrimitiveKind.Bool } => FindSlot(decDecl, "readBool"),
            IrPrimitiveType { Kind: IrPrimitiveKind.Char } => FindSlot(decDecl, "readChar"),
            IrStringType => FindSlot(decDecl, "readString"),
            _ => null
        };
        CEmissionState.AppendLine(sb, indent, slot is not null
            ? $"return ({sourceExpr}).vtable->{slot}(({sourceExpr}).data);"
            : $"return {types.ZeroExpr(resType)};");
    }

    private void EmitDecodeNarrowInt(StringBuilder sb, IrInterfaceDecl decDecl, IrPrimitiveType decInt, string sourceExpr, IrResultType resType, int indent)
    {
        var readIntM = decDecl.Methods.FirstOrDefault(m => m.MethodName == "readInt");
        if (readIntM is null)
        {
            CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(resType)};");
            return;
        }
        string helper = decInt.Kind switch
        {
            IrPrimitiveKind.Int8 => "shard_i64_to_i8",
            IrPrimitiveKind.Int16 => "shard_i64_to_i16",
            IrPrimitiveKind.Int32 => "shard_i64_to_i32",
            IrPrimitiveKind.UInt8 => "shard_i64_to_u8",
            IrPrimitiveKind.UInt16 => "shard_i64_to_u16",
            IrPrimitiveKind.UInt32 => "shard_i64_to_u32",
            IrPrimitiveKind.UInt64 => "shard_i64_to_u64",
            _ => "shard_i64_to_i32"
        };
        string resCType = types.CType(resType);
        CEmissionState.AppendLine(sb, indent, $"{types.CType(readIntM.ReturnType)} sh_ir = ({sourceExpr}).vtable->{readIntM.MangledSlotName}(({sourceExpr}).data);");
        CEmissionState.AppendLine(sb, indent, $"if (!sh_ir.is_ok) return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, sh_ir.error }};");
        CEmissionState.AppendLine(sb, indent, $"{types.CType(decInt)} sh_nv = {types.ZeroExpr(decInt)};");
        CEmissionState.AppendLine(sb, indent, $"if (!{helper}(sh_ir.value, &sh_nv)) {{");
        EmitInvalidValueReturn(sb, resType, decInt.CanonicalKey, indent + 1);
        CEmissionState.AppendLine(sb, indent, "}");
        CEmissionState.AppendLine(sb, indent, $"return ({resCType}){{ true, sh_nv, {types.ZeroExpr(resType.ErrorType)} }};");
    }

    private void EmitInvalidValueReturn(StringBuilder sb, IrResultType resType, string targetTypeName, int indent)
    {
        string resCType = types.CType(resType);
        var invVariant = (resType.ErrorType is IrErrorFamilyType ef ? Ir.FindError(ef.BaseCanonicalKey) : null)
            ?.Variants.FirstOrDefault(v => v.Name == "InvalidValue");
        if (invVariant is { Fields.Count: 1 })
        {
            CEmissionState.AppendLine(sb, indent, $"{types.CType(resType.ErrorType)} sh_err = {types.ZeroExpr(resType.ErrorType)};");
            CEmissionState.AppendLine(sb, indent, $"sh_err.tag = {invVariant.Tag};");
            CEmissionState.AppendLine(sb, indent, $"sh_err.u.{invVariant.MangledName}.{invVariant.Fields[0].MangledName} = {state.InternString($"value out of range for {targetTypeName}")};");
            CEmissionState.AppendLine(sb, indent, $"return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, sh_err }};");
        }
        else
        {
            CEmissionState.AppendLine(sb, indent, $"return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, {types.ZeroExpr(resType.ErrorType)} }};");
        }
    }

    private void EmitDecodeNullable(StringBuilder sb, IrAmbientDecl amb, IrInterfaceDecl decDecl, IrOptionType opt, string sourceExpr, IrResultType resType, int indent)
    {
        string? isNullSlot = FindSlot(decDecl, "isNull");
        var innerAmb = Ir.FindAmbient(amb.Dependencies[0]);
        var innerDec = innerAmb is not null ? Ir.FindInterface(innerAmb.InterfaceType.CanonicalKey)?.Methods.FirstOrDefault(m => m.MethodName == "decode") : null;
        if (isNullSlot is null || innerAmb is null || innerDec is null)
        {
            CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(resType)};");
            return;
        }
        string resCType = types.CType(resType);
        CEmissionState.AppendLine(sb, indent, $"if (({sourceExpr}).vtable->{isNullSlot}(({sourceExpr}).data)) return ({resCType}){{ true, {types.NullExpr(opt)}, {types.ZeroExpr(resType.ErrorType)} }};");
        CEmissionState.AppendLine(sb, indent, $"{types.CType(innerDec.ReturnType)} sh_in = {innerAmb.MangledName}_m_{innerDec.MangledSlotName}(&{innerAmb.MangledName}_obj, {sourceExpr});");
        CEmissionState.AppendLine(sb, indent, $"if (!sh_in.is_ok) return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, sh_in.error }};");
        CEmissionState.AppendLine(sb, indent, $"return ({resCType}){{ true, {types.FormatWrapOption("sh_in.value", opt)}, {types.ZeroExpr(resType.ErrorType)} }};");
    }

    private void EmitDecodeData(StringBuilder sb, IrAmbientDecl amb, IrInterfaceDecl decDecl, IrDataDecl dataDecl, string sourceExpr, IrResultType resType, int indent)
    {
        string? beginStruct = FindSlot(decDecl, "beginStruct");
        string? endStruct = FindSlot(decDecl, "endStruct");
        string? structDecKey = Symbols.FindBuiltinInterfaceKey("StructDecoder");
        var structDecDecl = structDecKey is not null ? Ir.FindInterface(structDecKey) : null;
        var hasFieldM = structDecDecl?.Methods.FirstOrDefault(m => m.MethodName == "hasField");
        if (beginStruct is null || endStruct is null || structDecDecl is null || hasFieldM is null)
        {
            CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(resType)};");
            return;
        }

        string resCType = types.CType(resType);
        var sdType = IrTypeConverter.MakeInterface(structDecKey!, []);
        string shortName = ModulePathHelper.ShortName(dataDecl.BaseCanonicalKey);
        CEmissionState.AppendLine(sb, indent, $"{types.CType(decDecl.Methods.First(m => m.MethodName == "beginStruct").ReturnType)} sh_sr = ({sourceExpr}).vtable->{beginStruct}(({sourceExpr}).data, {state.InternString(shortName)});");
        CEmissionState.AppendLine(sb, indent, $"if (!sh_sr.is_ok) return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, sh_sr.error }};");
        CEmissionState.AppendLine(sb, indent, $"{types.CType(sdType)} sh_s = sh_sr.value;");

        for (int i = 0; i < dataDecl.Fields.Count; i++)
            CEmissionState.AppendLine(sb, indent, $"{types.CType(dataDecl.Fields[i].Type)} sh_fv{i} = {types.ZeroExpr(dataDecl.Fields[i].Type)};");

        for (int i = 0; i < dataDecl.Fields.Count && i < amb.Dependencies.Count; i++)
        {
            var f = dataDecl.Fields[i];
            var fieldSlot = FindSingleGenericSlot(structDecDecl, "field", f.Type);
            var depAmb = Ir.FindAmbient(amb.Dependencies[i]);
            if (fieldSlot is null || depAmb is null)
                continue;
            EmitDecodeDataField(sb, dataDecl, f, i, sdType, hasFieldM, fieldSlot, depAmb, resType, indent);
        }

        CEmissionState.AppendLine(sb, indent, $"{types.CType(decDecl.Methods.First(m => m.MethodName == "endStruct").ReturnType)} sh_er = ({sourceExpr}).vtable->{endStruct}(({sourceExpr}).data, sh_s);");
        types.EmitReleaseStmt(sb, "sh_s", sdType, indent);
        CEmissionState.AppendLine(sb, indent, "if (!sh_er.is_ok) {");
        for (int j = dataDecl.Fields.Count - 1; j >= 0; j--)
            types.EmitReleaseStmt(sb, $"sh_fv{j}", dataDecl.Fields[j].Type, indent + 1);
        CEmissionState.AppendLine(sb, indent + 1, $"return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, sh_er.error }};");
        CEmissionState.AppendLine(sb, indent, "}");

        CEmissionState.AppendLine(sb, indent, $"{dataDecl.MangledName}* sh_obj = SHARD_ALLOC({dataDecl.MangledName}, &{types.TypeInfoName(dataDecl.MangledName)});");
        for (int i = 0; i < dataDecl.Fields.Count; i++)
            CEmissionState.AppendLine(sb, indent, $"sh_obj->{dataDecl.Fields[i].MangledName} = sh_fv{i};");
        CEmissionState.AppendLine(sb, indent, $"return ({resCType}){{ true, sh_obj, {types.ZeroExpr(resType.ErrorType)} }};");
    }

    private void EmitDecodeDataField(
        StringBuilder sb,
        IrDataDecl dataDecl,
        IrField f,
        int index,
        IrInterfaceType sdType,
        IrInterfaceMethodDecl hasFieldM,
        IrGenericSlot fieldSlot,
        IrAmbientDecl depAmb,
        IrResultType resType,
        int indent)
    {
        int inner = f.Type.IsNullable ? indent + 1 : indent;
        if (f.Type.IsNullable)
            CEmissionState.AppendLine(sb, indent, $"if (sh_s.vtable->{hasFieldM.MangledSlotName}(sh_s.data, {state.InternString(f.Name)})) {{");

        CEmissionState.AppendLine(sb, inner, $"{types.CType(fieldSlot.ReturnType)} sh_fr{index} = sh_s.vtable->{fieldSlot.MangledSlotName}(sh_s.data, {state.InternString(f.Name)}, {ambients.GetSingletonExpr(depAmb)});");
        CEmissionState.AppendLine(sb, inner, $"if (!sh_fr{index}.is_ok) {{");
        for (int j = index - 1; j >= 0; j--)
            types.EmitReleaseStmt(sb, $"sh_fv{j}", dataDecl.Fields[j].Type, inner + 1);
        types.EmitReleaseStmt(sb, "sh_s", sdType, inner + 1);
        CEmissionState.AppendLine(sb, inner + 1, $"return ({types.CType(resType)}){{ false, {types.ZeroExpr(resType.ValueType)}, sh_fr{index}.error }};");
        CEmissionState.AppendLine(sb, inner, "}");
        CEmissionState.AppendLine(sb, inner, $"sh_fv{index} = sh_fr{index}.value;");

        if (f.Type.IsNullable)
            CEmissionState.AppendLine(sb, indent, "}");
    }

    private void EmitDecodeSequence(StringBuilder sb, IrAmbientDecl amb, IrInterfaceDecl decDecl, string sourceExpr, IrResultType resType, int indent)
    {
        string ifaceShort = amb.CodecKind == IrCodecKind.List ? "List" : "Set";
        string? beginSeq = FindSlot(decDecl, "beginSeq");
        string? endSeq = FindSlot(decDecl, "endSeq");
        string? seqDecKey = Symbols.FindBuiltinInterfaceKey("SeqDecoder");
        string? colKey = Symbols.FindBuiltinInterfaceKey(ifaceShort);
        var seqDecDecl = seqDecKey is not null ? Ir.FindInterface(seqDecKey) : null;
        var hasNextM = seqDecDecl?.Methods.FirstOrDefault(m => m.MethodName == "hasNext");
        var elemType = amb.ElementOrKeyType!;
        var nextSlot = seqDecDecl is not null ? FindSingleGenericSlot(seqDecDecl, "next", elemType) : null;
        var elemAmb = Ir.FindAmbient(amb.Dependencies[0]);
        var colImpl = Ir.FindImpl(new IrImplType(amb.DefaultCollectionImplKey!, [elemType], "").CanonicalKey);
        var addM = colImpl?.Methods.FirstOrDefault(m => m.MethodName == "add");
        if (beginSeq is null || endSeq is null || seqDecDecl is null || hasNextM is null || nextSlot is null || elemAmb is null || colImpl is null || addM is null || colKey is null)
        {
            CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(resType)};");
            return;
        }

        EmitDecodeCollectionLoop(sb, decDecl, sourceExpr, resType, "beginSeq", beginSeq, "endSeq", endSeq,
            IrTypeConverter.MakeInterface(seqDecKey!, []), "sh_seq", hasNextM,
            IrTypeConverter.MakeInterface(colKey, [elemType]), colImpl, amb,
            ind =>
            {
                CEmissionState.AppendLine(sb, ind, $"{types.CType(nextSlot.ReturnType)} sh_ir = sh_seq.vtable->{nextSlot.MangledSlotName}(sh_seq.data, {ambients.GetSingletonExpr(elemAmb)});");
                EmitDecodeErrorReturn(sb, "sh_ir", "sh_seq", IrTypeConverter.MakeInterface(seqDecKey!, []), resType, extraRelease: null, ind);
                CEmissionState.AppendLine(sb, ind, $"{addM.MangledName}(sh_col, sh_ir.value);");
                types.EmitReleaseStmt(sb, "sh_ir.value", elemType, ind);
            },
            indent);
    }

    private void EmitDecodeMap(StringBuilder sb, IrAmbientDecl amb, IrInterfaceDecl decDecl, string sourceExpr, IrResultType resType, int indent)
    {
        string? beginMap = FindSlot(decDecl, "beginMap");
        string? endMap = FindSlot(decDecl, "endMap");
        string? mapDecKey = Symbols.FindBuiltinInterfaceKey("MapDecoder");
        string? mapKey = Symbols.FindBuiltinInterfaceKey("Map");
        var mapDecDecl = mapDecKey is not null ? Ir.FindInterface(mapDecKey) : null;
        var hasNextM = mapDecDecl?.Methods.FirstOrDefault(m => m.MethodName == "hasNext");
        var kType = amb.ElementOrKeyType!;
        var vType = amb.ValueType!;
        var nkSlot = mapDecDecl is not null ? FindSingleGenericSlot(mapDecDecl, "nextKey", kType) : null;
        var nvSlot = mapDecDecl is not null ? FindSingleGenericSlot(mapDecDecl, "nextValue", vType) : null;
        var kAmb = Ir.FindAmbient(amb.Dependencies[0]);
        var vAmb = Ir.FindAmbient(amb.Dependencies[1]);
        var colImpl = Ir.FindImpl(new IrImplType(amb.DefaultCollectionImplKey!, [kType, vType], "").CanonicalKey);
        var setM = colImpl?.Methods.FirstOrDefault(m => m.MethodName == "set");
        if (beginMap is null || endMap is null || mapDecDecl is null || hasNextM is null || nkSlot is null || nvSlot is null || kAmb is null || vAmb is null || colImpl is null || setM is null || mapKey is null)
        {
            CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(resType)};");
            return;
        }

        var mdType = IrTypeConverter.MakeInterface(mapDecKey!, []);
        EmitDecodeCollectionLoop(sb, decDecl, sourceExpr, resType, "beginMap", beginMap, "endMap", endMap,
            mdType, "sh_map", hasNextM, IrTypeConverter.MakeInterface(mapKey, [kType, vType]), colImpl, amb,
            ind =>
            {
                CEmissionState.AppendLine(sb, ind, $"{types.CType(nkSlot.ReturnType)} sh_kr = sh_map.vtable->{nkSlot.MangledSlotName}(sh_map.data, {ambients.GetSingletonExpr(kAmb)});");
                EmitDecodeErrorReturn(sb, "sh_kr", "sh_map", mdType, resType, extraRelease: null, ind);
                CEmissionState.AppendLine(sb, ind, $"{types.CType(nvSlot.ReturnType)} sh_vr = sh_map.vtable->{nvSlot.MangledSlotName}(sh_map.data, {ambients.GetSingletonExpr(vAmb)});");
                EmitDecodeErrorReturn(sb, "sh_vr", "sh_map", mdType, resType, extraRelease: ("sh_kr.value", kType), ind);
                CEmissionState.AppendLine(sb, ind, $"{setM.MangledName}(sh_col, sh_kr.value, sh_vr.value);");
                types.EmitReleaseStmt(sb, "sh_kr.value", kType, ind);
                types.EmitReleaseStmt(sb, "sh_vr.value", vType, ind);
            },
            indent);
    }

    private void EmitDecodeCollectionLoop(
        StringBuilder sb,
        IrInterfaceDecl decDecl,
        string sourceExpr,
        IrResultType resType,
        string beginName,
        string beginSlot,
        string endName,
        string endSlot,
        IrInterfaceType subDecType,
        string subDecVar,
        IrInterfaceMethodDecl hasNextM,
        IrInterfaceType colIfaceType,
        IrImplDecl colImpl,
        IrAmbientDecl amb,
        Action<int> emitIteration,
        int indent)
    {
        string resCType = types.CType(resType);
        CEmissionState.AppendLine(sb, indent, $"{types.CType(decDecl.Methods.First(m => m.MethodName == beginName).ReturnType)} sh_br = ({sourceExpr}).vtable->{beginSlot}(({sourceExpr}).data);");
        CEmissionState.AppendLine(sb, indent, $"if (!sh_br.is_ok) return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, sh_br.error }};");
        CEmissionState.AppendLine(sb, indent, $"{types.CType(subDecType)} {subDecVar} = sh_br.value;");
        CEmissionState.AppendLine(sb, indent, $"{colImpl.MangledName}* sh_col = {EmitCollectionCtorCall(colImpl, amb)};");
        CEmissionState.AppendLine(sb, indent, $"while ({subDecVar}.vtable->{hasNextM.MangledSlotName}({subDecVar}.data)) {{");
        emitIteration(indent + 1);
        CEmissionState.AppendLine(sb, indent, "}");
        CEmissionState.AppendLine(sb, indent, $"{types.CType(decDecl.Methods.First(m => m.MethodName == endName).ReturnType)} sh_er = ({sourceExpr}).vtable->{endSlot}(({sourceExpr}).data, {subDecVar});");
        types.EmitReleaseStmt(sb, subDecVar, subDecType, indent);
        CEmissionState.AppendLine(sb, indent, "if (!sh_er.is_ok) {");
        CEmissionState.AppendLine(sb, indent + 1, "SHARD_RELEASE(sh_col);");
        CEmissionState.AppendLine(sb, indent + 1, $"return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, sh_er.error }};");
        CEmissionState.AppendLine(sb, indent, "}");
        string vtExpr = types.GetImplVTableCastExpr(new IrImplType(colImpl.ImplKey, colImpl.TypeArgs, colImpl.MangledName), colIfaceType);
        CEmissionState.AppendLine(sb, indent, $"return ({resCType}){{ true, (({colIfaceType.MangledName}){{ (void*)sh_col, {vtExpr} }}), {types.ZeroExpr(resType.ErrorType)} }};");
    }

    private void EmitDecodeErrorReturn(
        StringBuilder sb,
        string resVar,
        string subDecVar,
        IrInterfaceType subDecType,
        IrResultType resType,
        (string Expr, IrType Type)? extraRelease,
        int indent)
    {
        CEmissionState.AppendLine(sb, indent, $"if (!{resVar}.is_ok) {{");
        if (extraRelease is { } extra)
            types.EmitReleaseStmt(sb, extra.Expr, extra.Type, indent + 1);
        CEmissionState.AppendLine(sb, indent + 1, "SHARD_RELEASE(sh_col);");
        types.EmitReleaseStmt(sb, subDecVar, subDecType, indent + 1);
        CEmissionState.AppendLine(sb, indent + 1, $"return ({types.CType(resType)}){{ false, {types.ZeroExpr(resType.ValueType)}, {resVar}.error }};");
        CEmissionState.AppendLine(sb, indent, "}");
    }

    private string EmitCollectionCtorCall(IrImplDecl colImpl, IrAmbientDecl amb)
    {
        var args = new List<string>();
        foreach (var cap in colImpl.UsesCaps)
        {
            var found = Ir.FindAmbient(cap.CapabilityKey)
                ?? amb.Dependencies.Select(k => Ir.FindAmbient(k)).FirstOrDefault(a => a is not null && a.InterfaceType.CanonicalKey == cap.InterfaceType.CanonicalKey);
            args.Add(found is not null ? ambients.GetSingletonExpr(found) : types.ZeroExpr(cap.InterfaceType));
        }
        return $"{colImpl.MangledName}_new({string.Join(", ", args)})";
    }

    private static string? FindSlot(IrInterfaceDecl decl, string name) =>
        decl.Methods.FirstOrDefault(m => m.MethodName == name)?.MangledSlotName;

    private static IrGenericSlot? FindSingleGenericSlot(IrInterfaceDecl decl, string name, IrType argType) =>
        decl.GenericSlots.FirstOrDefault(s =>
            s.MethodName == name && s.MethodTypeArgs.Count == 1 && s.MethodTypeArgs[0].Equals(argType));
}
