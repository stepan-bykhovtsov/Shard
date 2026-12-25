using System.Text;
using Shard.Backend.C.Ir;
using Shard.Backend.C.Types;

namespace Shard.Backend.C;

/// <summary>
/// Core C11 type mapping facade delegating definitions to <see cref="CTypeDefEmitter"/>,
/// RC/GC helpers to <see cref="CRcAndGcEmitter"/>, and conversions to <see cref="CTypeConversionEmitter"/>.
/// </summary>
internal sealed class CTypeEmitter
{
    private readonly CTypeDefEmitter _defs;
    private readonly CRcAndGcEmitter _rc;
    private readonly CTypeConversionEmitter _conv;

    public CTypeEmitter(CEmissionState state)
    {
        _defs = new CTypeDefEmitter(state, this);
        _rc = new CRcAndGcEmitter(state, this);
        _conv = new CTypeConversionEmitter(state, this);
    }

    public string CType(IrType type) => type switch
    {
        IrVoidType => "void",
        IrUnitType => "sh_unit",
        IrNullType => "void*",
        IrPrimitiveType p => p.MangledName,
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
    public string GetImplVTableName(IrImplDecl impl, IrInterfaceDecl targetIface) => $"sh_vti_{impl.MangledName}_{targetIface.MangledName}";

    public string ZeroExpr(IrType type) => type switch
    {
        IrVoidType => "",
        IrUnitType => "SHARD_UNIT",
        IrNullType or IrStringType or IrDataType or IrImplType or IrRawArrayType or IrFunctionType { IsScoped: false } => "NULL",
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
        IrStringCursorType => "((ShardStrCursor){ 0 })",
        IrEnumType en => ZeroExpr(en.BackingType),
        IrUnionType u => u.IsHeap ? "NULL" : $"(({u.MangledName}){{ 0 }})",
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
        IrStringType or IrDataType or IrImplType or IrRawArrayType or IrFunctionType or IrUnionType { IsHeap: true } => $"(({valueExpr}) == NULL)",
        _ => "false"
    };

    public string IsNotNullExpr(string valueExpr, IrType type) => IsNullExpr(valueExpr, type) switch
    {
        "true" => "false",
        "false" => "true",
        var check => $"(!{check})"
    };

    public string FormatWrapOption(string valueExpr, IrOptionType targetOpt) =>
        string.IsNullOrEmpty(valueExpr) ? ZeroExpr(targetOpt)
        : targetOpt.IsBareNullableRef ? valueExpr
        : $"(({targetOpt.MangledName}){{ true, {valueExpr} }})";

    public string FormatNoneOption(IrOptionType targetOpt) => ZeroExpr(targetOpt);

    public string FormatUnwrapOption(string optExpr, IrOptionType optType) =>
        optType.IsBareNullableRef ? optExpr : $"(({optExpr}).value)";

    public void EmitCleanupReleases(StringBuilder sb, CFunctionState fnState, int targetDepth, int indent)
    {
        foreach (var entry in fnState.SnapshotCleanupsFrom(targetDepth))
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

    public void EmitRetainStmt(StringBuilder sb, string expr, IrType type, int indent) =>
        _rc.EmitRetainStmt(sb, expr, type, indent);

    public void EmitReleaseStmt(StringBuilder sb, string expr, IrType type, int indent, bool releaseChildren = true) =>
        _rc.EmitReleaseStmt(sb, expr, type, indent, releaseChildren);

    public void EmitTraceFieldStmt(StringBuilder sb, string expr, IrType type, int indent) =>
        _rc.EmitTraceFieldStmt(sb, expr, type, indent);

    public bool ContainsNonStringRcRef(IrType type) => _rc.ContainsNonStringRcRef(type);
    public void EmitTypeInfoAndTraceDrop(StringBuilder sb) => _rc.EmitTypeInfoAndTraceDrop(sb);
    public void EmitModularExternalTypeInfoDef(StringBuilder sb, string mangledName, string displayName, bool isCyclic, bool hasExternalTrace) =>
        _rc.EmitModularExternalTypeInfoDef(sb, mangledName, displayName, isCyclic, hasExternalTrace);
    public void EmitModularOwnedTraceDrop(StringBuilder sb, string mangledName, bool emitTrace, List<(string Name, IrType Type)> fields) =>
        _rc.EmitModularOwnedTraceDrop(sb, mangledName, emitTrace, fields);
    public void EmitModularUnionTraceDrop(StringBuilder sb, IrUnionDecl u, bool emitTrace) =>
        _rc.EmitModularUnionTraceDrop(sb, u, emitTrace);

    public CExprResult EmitConvert(StringBuilder preamble, CFunctionState fnState, CExprResult value, IrType targetType, int indent, bool consumeOwnership = true) =>
        _conv.EmitConvert(preamble, fnState, value, targetType, indent, consumeOwnership);

    public CExprResult EnsureOwned(StringBuilder preamble, CFunctionState fnState, CExprResult value, int indent) =>
        _conv.EnsureOwned(preamble, fnState, value, indent);

    public string HoistToTemp(StringBuilder preamble, CFunctionState fnState, CExprResult value, int indent) =>
        _conv.HoistToTemp(preamble, fnState, value, indent);

    public string GetImplVTableCastExpr(IrImplType srcImpl, IrInterfaceType dstIface) =>
        _conv.GetImplVTableCastExpr(srcImpl, dstIface);

    public string GetInterfaceUpcastVTableExpr(IrInterfaceType srcIface, IrInterfaceType dstBaseIface, string vtablePtrExpr) =>
        _conv.GetInterfaceUpcastVTableExpr(srcIface, dstBaseIface, vtablePtrExpr);

    public List<IrInterfaceDecl>? FindBaseInterfacePath(string startKey, string targetKey) =>
        _conv.FindBaseInterfacePath(startKey, targetKey);

    public void EmitForwardTypedefs(StringBuilder sb) => _defs.EmitForwardTypedefs(sb);
    public void EmitAllStructAndVTableDefs(StringBuilder sb) => _defs.EmitAllStructAndVTableDefs(sb);

    public List<string> BuildMethodSlotParamTypes(IReadOnlyList<IrParam> parameters, IReadOnlyList<IrCapParam> caps, bool usesCompiler) =>
        _defs.BuildMethodSlotParamTypes(parameters, caps, usesCompiler);
}
