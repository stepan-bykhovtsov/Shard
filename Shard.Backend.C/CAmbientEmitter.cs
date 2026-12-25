using System.Text;
using Shard.Backend.C.Adt;
using Shard.Backend.C.Ambients;
using Shard.Backend.C.Ir;

namespace Shard.Backend.C;

/// <summary>
/// Emits ambient capability singleton forward declarations, vtables, and dispatchers,
/// delegating policy bodies to <see cref="CValuePolicyEmitter"/> and codecs to <see cref="CCodecEmitter"/>.
/// </summary>
internal sealed class CAmbientEmitter
{
    private readonly CEmissionState _state;
    private readonly CTypeEmitter _types;
    private readonly CValuePolicyEmitter _policies;
    private readonly CCodecEmitter _codecs;

    public CAmbientEmitter(CEmissionState state, CTypeEmitter types)
    {
        _state = state;
        _types = types;
        _policies = new CValuePolicyEmitter(state, types);
        _codecs = new CCodecEmitter(state, types, this, _policies);
    }

    public CAdtEmitter AdtEmitter
    {
        get => _policies.AdtEmitter;
        set
        {
            _policies.AdtEmitter = value;
            _codecs.AdtEmitter = value;
        }
    }

    private IrProgram Ir => _state.Ir;

    public string GetSingletonExpr(IrAmbientDecl amb) =>
        $"(({amb.InterfaceType.MangledName}){{ (void*)&{amb.MangledName}_obj, &{amb.MangledName}_vt }})";

    public string GetSingletonExprByKey(string capKey)
    {
        if (Ir.FindAmbient(capKey) is { } amb)
            return GetSingletonExpr(amb);
        return $"/* missing ambient {capKey} */ {IrMangler.MangleAmbientName(capKey)}_val";
    }

    public void EmitAllAmbientForwardDecls(StringBuilder sb)
    {
        if (Ir.Ambients.Count == 0)
            return;
        sb.AppendLine("/* === Ambient singleton forward declarations === */");
        foreach (var amb in Ir.Ambients)
        {
            if (Ir.FindInterface(amb.InterfaceType.CanonicalKey) is not { } ifaceDecl)
                continue;
            sb.AppendLine($"extern ShardRcHeader {amb.MangledName}_obj;");
            foreach (var m in ifaceDecl.Methods)
                sb.AppendLine($"{BuildAmbientSig(m.Parameters, m.CapParams, m.ReturnType, m.UsesCompiler, $"{amb.MangledName}_m_{m.MangledSlotName}")};");
            foreach (var slot in ifaceDecl.GenericSlots)
                sb.AppendLine($"{BuildAmbientSig(slot.Parameters, slot.CapParams, slot.ReturnType, slot.UsesCompiler, $"{amb.MangledName}_g_{slot.MangledSlotName}")};");
            sb.AppendLine($"extern const {_types.VTableTypeName(ifaceDecl)} {amb.MangledName}_vt;");
        }
        sb.AppendLine();
    }

    public void EmitAllAmbients(StringBuilder sb)
    {
        if (Ir.Ambients.Count == 0)
            return;

        sb.AppendLine("/* === Ambient default singletons === */");
        foreach (var amb in Ir.Ambients)
        {
            if (Ir.FindInterface(amb.InterfaceType.CanonicalKey) is not { } ifaceDecl)
                continue;

            sb.AppendLine($"ShardRcHeader {amb.MangledName}_obj = SHARD_RC_HEADER_IMMORTAL;");
            var vtInits = new List<string>();
            foreach (var b in ifaceDecl.BaseInterfaces)
            {
                if (Ir.FindInterface(b.CanonicalKey) is not null)
                    vtInits.Add("NULL");
            }
            EmitAmbientFieldAccessors(sb, amb, ifaceDecl, vtInits);
            foreach (var m in ifaceDecl.Methods)
            {
                string fnName = $"{amb.MangledName}_m_{m.MangledSlotName}";
                EmitAmbientMethod(sb, amb, m, fnName);
                vtInits.Add(fnName);
            }
            foreach (var slot in ifaceDecl.GenericSlots)
            {
                string fnName = $"{amb.MangledName}_g_{slot.MangledSlotName}";
                EmitAmbientGenericSlot(sb, amb, slot, fnName);
                vtInits.Add(fnName);
            }
            if (vtInits.Count == 0)
                vtInits.Add("0u");
            sb.AppendLine($"const {_types.VTableTypeName(ifaceDecl)} {amb.MangledName}_vt = {{ {string.Join(", ", vtInits)} }};");
            sb.AppendLine();
        }
    }

    private void EmitAmbientFieldAccessors(StringBuilder sb, IrAmbientDecl amb, IrInterfaceDecl ifaceDecl, List<string> vtInits)
    {
        foreach (var f in ifaceDecl.Fields)
        {
            string gName = $"{amb.MangledName}_get_{f.Name}";
            sb.AppendLine($"static {_types.CType(f.Type)} {gName}(void* self) {{ (void)self; return {_types.ZeroExpr(f.Type)}; }}");
            vtInits.Add(gName);
            if (f.IsVar && f.SetterSlotName is not null)
            {
                string sName = $"{amb.MangledName}_set_{f.Name}";
                sb.AppendLine($"static void {sName}(void* self, {_types.CType(f.Type)} v) {{ (void)self; (void)v; }}");
                vtInits.Add(sName);
            }
        }
    }

    private string BuildAmbientSig(
        IReadOnlyList<IrParam> parameters,
        IReadOnlyList<IrCapParam> capParams,
        IrType returnType,
        bool usesCompiler,
        string fnName)
    {
        var sig = new List<string> { "void* sh_self" };
        for (int i = 0; i < parameters.Count; i++)
            sig.Add($"{_types.CType(parameters[i].Type)} sh_p{i}");
        for (int i = 0; i < capParams.Count; i++)
            sig.Add($"{_types.CType(capParams[i].InterfaceType)} sh_c{i}");
        if (usesCompiler)
        {
            sig.Add("const char* const* sh_arg_names");
            sig.Add("const char* const* sh_arg_exprs");
            sig.Add("int64_t sh_arg_count");
        }
        return $"{_types.CReturnType(returnType)} {fnName}({string.Join(", ", sig)})";
    }

    private static void EmitUnusedParamCasts(StringBuilder sb, int paramCount, int capCount, bool usesCompiler)
    {
        sb.AppendLine("    (void)sh_self;");
        for (int i = 0; i < paramCount; i++)
            sb.AppendLine($"    (void)sh_p{i};");
        for (int i = 0; i < capCount; i++)
            sb.AppendLine($"    (void)sh_c{i};");
        if (usesCompiler)
            sb.AppendLine("    (void)sh_arg_names; (void)sh_arg_exprs; (void)sh_arg_count;");
    }

    private void EmitAmbientMethod(StringBuilder sb, IrAmbientDecl amb, IrInterfaceMethodDecl m, string fnName)
    {
        sb.AppendLine($"{BuildAmbientSig(m.Parameters, m.CapParams, m.ReturnType, m.UsesCompiler, fnName)} {{");
        EmitUnusedParamCasts(sb, m.Parameters.Count, m.CapParams.Count, m.UsesCompiler);

        switch (amb.Kind)
        {
            case IrAmbientKind.Compiler:
                EmitCompilerMethodBody(sb, m);
                break;
            case IrAmbientKind.Eq when m.MethodName == "eq" && m.Parameters.Count == 2:
                EmitEqBody(sb, m.Parameters[0].Type, "sh_p0", "sh_p1", "sh_eq_res", 1);
                sb.AppendLine("    return sh_eq_res;");
                break;
            case IrAmbientKind.Hash when m.MethodName == "hash" && m.Parameters.Count == 1:
                EmitHashBody(sb, m.Parameters[0].Type, "sh_p0", "sh_h_res", 1);
                sb.AppendLine("    return sh_h_res;");
                break;
            case IrAmbientKind.Ord when m.MethodName == "compare" && m.Parameters.Count == 2:
                EmitOrdBody(sb, m.Parameters[0].Type, "sh_p0", "sh_p1", "sh_cmp_res", 1);
                sb.AppendLine("    return sh_cmp_res;");
                break;
            case IrAmbientKind.Display when m.MethodName == "display" && m.Parameters.Count == 1:
                _policies.EmitDisplayBody(sb, amb, m.Parameters[0].Type, "sh_p0", 1);
                break;
            case IrAmbientKind.Encode when m.MethodName == "encode" && m.Parameters.Count == 2:
                _codecs.EmitEncodeBody(sb, amb, m.Parameters[0].Type, "sh_p0", "sh_p1", m.Parameters[1].Type, 1);
                break;
            case IrAmbientKind.Decode when m.MethodName == "decode" && m.Parameters.Count == 1:
                _codecs.EmitDecodeBody(sb, amb, m.Parameters[0].Type, "sh_p0", m.ReturnType, 1);
                break;
            default:
                if (m.ReturnType is not IrVoidType)
                    sb.AppendLine($"    return {_types.ZeroExpr(m.ReturnType)};");
                break;
        }
        sb.AppendLine("}");
    }

    private void EmitCompilerMethodBody(StringBuilder sb, IrInterfaceMethodDecl m)
    {
        if (m.MethodName is "getMyArgumentName" or "getMyArgumentExpression" && m.Parameters.Count >= 1)
        {
            if (m.UsesCompiler)
            {
                string arrName = m.MethodName == "getMyArgumentName" ? "sh_arg_names" : "sh_arg_exprs";
                sb.AppendLine($"    if (sh_p0 >= 0 && sh_p0 < sh_arg_count && {arrName} != NULL && {arrName}[sh_p0] != NULL)");
                sb.AppendLine($"        return shard_str_from_cstr({arrName}[sh_p0]);");
            }
            sb.AppendLine("    return shard_str_empty();");
        }
        else if (m.ReturnType is not IrVoidType)
        {
            sb.AppendLine($"    return {_types.ZeroExpr(m.ReturnType)};");
        }
    }

    private void EmitAmbientGenericSlot(StringBuilder sb, IrAmbientDecl amb, IrGenericSlot slot, string fnName)
    {
        sb.AppendLine($"{BuildAmbientSig(slot.Parameters, slot.CapParams, slot.ReturnType, slot.UsesCompiler, fnName)} {{");
        EmitUnusedParamCasts(sb, slot.Parameters.Count, slot.CapParams.Count, slot.UsesCompiler);

        if (amb.Kind == IrAmbientKind.Compiler && slot.MethodName == "getTypeName" && slot.MethodTypeArgs is [var tArg])
            sb.AppendLine($"    return {_state.InternString(tArg.DisplayName)};");
        else if (slot.ReturnType is not IrVoidType)
            sb.AppendLine($"    return {_types.ZeroExpr(slot.ReturnType)};");
        sb.AppendLine("}");
    }

    public void EmitEqBody(StringBuilder sb, IrType type, string a, string b, string outVar, int indent, int depth = 0) =>
        _policies.EmitEqBody(sb, type, a, b, outVar, indent, depth);

    public void EmitHashBody(StringBuilder sb, IrType type, string val, string outVar, int indent, int depth = 0) =>
        _policies.EmitHashBody(sb, type, val, outVar, indent, depth);

    public void EmitOrdBody(StringBuilder sb, IrType type, string a, string b, string outVar, int indent) =>
        _policies.EmitOrdBody(sb, type, a, b, outVar, indent);

    public void EmitAppendInterpValue(StringBuilder sb, string sbVar, string expr, IrType type, int indent, bool nullWhenMissing = false) =>
        _policies.EmitAppendInterpValue(sb, sbVar, expr, type, indent, nullWhenMissing);
}
