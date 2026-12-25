using System.Text;
using Shard.Backend.C.Adt;
using Shard.Backend.C.Ir;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C;

internal sealed class CAmbientEmitter(CEmissionState state, CTypeEmitter types)
{
    public CAdtEmitter AdtEmitter { get; set; } = null!;
    private IrProgram Ir => state.Ir;
    private ISymbolTable Symbols => state.Symbols;

    public string GetSingletonExpr(IrAmbientDecl amb) =>
        $"(({amb.InterfaceType.MangledName}){{ (void*)&{amb.MangledName}_obj, &{amb.MangledName}_vt }})";

    public string GetSingletonExprByKey(string capKey)
    {
        if (Ir.FindAmbient(capKey) is { } amb)
            return GetSingletonExpr(amb);
        string mangled = IrMangler.MangleAmbientName(capKey);
        return $"/* missing ambient {capKey} */ {mangled}_val";
    }

    public void EmitAllAmbientForwardDecls(StringBuilder sb)
    {
        if (Ir.Ambients.Count == 0)
            return;
        sb.AppendLine("/* === Ambient singleton forward declarations === */");
        foreach (var amb in Ir.Ambients)
        {
            var ifaceDecl = Ir.FindInterface(amb.InterfaceType.CanonicalKey);
            if (ifaceDecl is null)
                continue;
            sb.AppendLine($"extern ShardRcHeader {amb.MangledName}_obj;");
            foreach (var m in ifaceDecl.Methods)
            {
                string fnName = $"{amb.MangledName}_m_{m.MangledSlotName}";
                sb.AppendLine($"{BuildAmbientMethodSig(amb, m, fnName)};");
            }
            foreach (var slot in ifaceDecl.GenericSlots)
            {
                string fnName = $"{amb.MangledName}_g_{slot.MangledSlotName}";
                sb.AppendLine($"{BuildAmbientGenericSlotSig(amb, slot, fnName)};");
            }
            sb.AppendLine($"extern const {types.VTableTypeName(ifaceDecl)} {amb.MangledName}_vt;");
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
            var ifaceDecl = Ir.FindInterface(amb.InterfaceType.CanonicalKey);
            if (ifaceDecl is null)
                continue;

            sb.AppendLine($"ShardRcHeader {amb.MangledName}_obj = SHARD_RC_HEADER_IMMORTAL;");

            var vtInits = new List<string>();
            foreach (var b in ifaceDecl.BaseInterfaces)
            {
                if (Ir.FindInterface(b.CanonicalKey) is { } bDecl)
                    vtInits.Add("NULL"); // Standard ambients have no base interfaces with separate vtables
            }

            foreach (var f in ifaceDecl.Fields)
            {
                string gName = $"{amb.MangledName}_get_{f.Name}";
                sb.AppendLine($"static {types.CType(f.Type)} {gName}(void* self) {{ (void)self; return {types.ZeroExpr(f.Type)}; }}");
                vtInits.Add(gName);
                if (f.IsVar && f.SetterSlotName is not null)
                {
                    string sName = $"{amb.MangledName}_set_{f.Name}";
                    sb.AppendLine($"static void {sName}(void* self, {types.CType(f.Type)} v) {{ (void)self; (void)v; }}");
                    vtInits.Add(sName);
                }
            }

            foreach (var m in ifaceDecl.Methods)
            {
                string fnName = $"{amb.MangledName}_m_{m.MangledSlotName}";
                EmitAmbientMethod(sb, amb, ifaceDecl, m, fnName);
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

            sb.AppendLine($"const {types.VTableTypeName(ifaceDecl)} {amb.MangledName}_vt = {{ {string.Join(", ", vtInits)} }};");
            sb.AppendLine();
        }
    }

    private string BuildAmbientMethodSig(IrAmbientDecl amb, IrInterfaceMethodDecl m, string fnName)
    {
        _ = amb;
        var sig = new List<string> { "void* sh_self" };
        for (int i = 0; i < m.Parameters.Count; i++)
            sig.Add($"{types.CType(m.Parameters[i].Type)} sh_p{i}");
        for (int i = 0; i < m.CapParams.Count; i++)
            sig.Add($"{types.CType(m.CapParams[i].InterfaceType)} sh_c{i}");
        if (m.UsesCompiler)
        {
            sig.Add("const char* const* sh_arg_names");
            sig.Add("const char* const* sh_arg_exprs");
            sig.Add("int64_t sh_arg_count");
        }
        return $"{types.CReturnType(m.ReturnType)} {fnName}({string.Join(", ", sig)})";
    }

    private string BuildAmbientGenericSlotSig(IrAmbientDecl amb, IrGenericSlot slot, string fnName)
    {
        _ = amb;
        var sig = new List<string> { "void* sh_self" };
        for (int i = 0; i < slot.Parameters.Count; i++)
            sig.Add($"{types.CType(slot.Parameters[i].Type)} sh_p{i}");
        for (int i = 0; i < slot.CapParams.Count; i++)
            sig.Add($"{types.CType(slot.CapParams[i].InterfaceType)} sh_c{i}");
        if (slot.UsesCompiler)
        {
            sig.Add("const char* const* sh_arg_names");
            sig.Add("const char* const* sh_arg_exprs");
            sig.Add("int64_t sh_arg_count");
        }
        return $"{types.CReturnType(slot.ReturnType)} {fnName}({string.Join(", ", sig)})";
    }

    private void EmitAmbientMethod(
        StringBuilder sb,
        IrAmbientDecl amb,
        IrInterfaceDecl ifaceDecl,
        IrInterfaceMethodDecl m,
        string fnName)
    {
        sb.AppendLine($"{BuildAmbientMethodSig(amb, m, fnName)} {{");
        sb.AppendLine("    (void)sh_self;");
        for (int i = 0; i < m.Parameters.Count; i++)
            sb.AppendLine($"    (void)sh_p{i};");
        for (int i = 0; i < m.CapParams.Count; i++)
            sb.AppendLine($"    (void)sh_c{i};");
        if (m.UsesCompiler)
            sb.AppendLine("    (void)sh_arg_names; (void)sh_arg_exprs; (void)sh_arg_count;");

        switch (amb.Kind)
        {
            case IrAmbientKind.Compiler:
                if (m.MethodName == "getMyArgumentName" && m.Parameters.Count >= 1)
                {
                    if (m.UsesCompiler)
                    {
                        sb.AppendLine("    if (sh_p0 >= 0 && sh_p0 < sh_arg_count && sh_arg_names != NULL && sh_arg_names[sh_p0] != NULL)");
                        sb.AppendLine("        return shard_str_from_cstr(sh_arg_names[sh_p0]);");
                    }
                    sb.AppendLine("    return shard_str_empty();");
                }
                else if (m.MethodName == "getMyArgumentExpression" && m.Parameters.Count >= 1)
                {
                    if (m.UsesCompiler)
                    {
                        sb.AppendLine("    if (sh_p0 >= 0 && sh_p0 < sh_arg_count && sh_arg_exprs != NULL && sh_arg_exprs[sh_p0] != NULL)");
                        sb.AppendLine("        return shard_str_from_cstr(sh_arg_exprs[sh_p0]);");
                    }
                    sb.AppendLine("    return shard_str_empty();");
                }
                else if (m.ReturnType is not IrVoidType)
                {
                    sb.AppendLine($"    return {types.ZeroExpr(m.ReturnType)};");
                }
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
                EmitDisplayBody(sb, amb, m.Parameters[0].Type, "sh_p0", 1);
                break;

            case IrAmbientKind.Encode when m.MethodName == "encode" && m.Parameters.Count == 2:
                EmitEncodeBody(sb, amb, m.Parameters[0].Type, "sh_p0", "sh_p1", m.Parameters[1].Type, 1);
                break;

            case IrAmbientKind.Decode when m.MethodName == "decode" && m.Parameters.Count == 1:
                EmitDecodeBody(sb, amb, m.Parameters[0].Type, "sh_p0", m.ReturnType, 1);
                break;

            default:
                _ = ifaceDecl;
                if (m.ReturnType is not IrVoidType)
                    sb.AppendLine($"    return {types.ZeroExpr(m.ReturnType)};");
                break;
        }

        sb.AppendLine("}");
    }

    private void EmitAmbientGenericSlot(
        StringBuilder sb,
        IrAmbientDecl amb,
        IrGenericSlot slot,
        string fnName)
    {
        sb.AppendLine($"{BuildAmbientGenericSlotSig(amb, slot, fnName)} {{");
        sb.AppendLine("    (void)sh_self;");
        for (int i = 0; i < slot.Parameters.Count; i++)
            sb.AppendLine($"    (void)sh_p{i};");
        for (int i = 0; i < slot.CapParams.Count; i++)
            sb.AppendLine($"    (void)sh_c{i};");
        if (slot.UsesCompiler)
            sb.AppendLine("    (void)sh_arg_names; (void)sh_arg_exprs; (void)sh_arg_count;");

        if (amb.Kind == IrAmbientKind.Compiler && slot.MethodName == "getTypeName" && slot.MethodTypeArgs is [var tArg])
        {
            sb.AppendLine($"    return {state.InternString(tArg.DisplayName)};");
        }
        else if (slot.ReturnType is not IrVoidType)
        {
            sb.AppendLine($"    return {types.ZeroExpr(slot.ReturnType)};");
        }
        sb.AppendLine("}");
    }

    public void EmitEqBody(StringBuilder sb, IrType type, string a, string b, string outVar, int indent, int depth = 0)
    {
        if (depth > 8)
        {
            CEmissionState.AppendLine(sb, indent, $"bool {outVar} = false;");
            return;
        }

        switch (type)
        {
            case IrPrimitiveType:
                CEmissionState.AppendLine(sb, indent, $"bool {outVar} = (({a}) == ({b}));");
                return;
            case IrEnumType:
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
            case IrInterfaceType:
                CEmissionState.AppendLine(sb, indent, $"bool {outVar} = (({a}).data == ({b}).data);");
                return;
            case IrImplType:
            case IrRawArrayType:
            case IrFunctionType { IsScoped: false }:
                CEmissionState.AppendLine(sb, indent, $"bool {outVar} = (({a}) == ({b}));");
                return;
            case IrFunctionType { IsScoped: true }:
                CEmissionState.AppendLine(sb, indent, $"bool {outVar} = ((({a}).env == ({b}).env) && (({a}).fn == ({b}).fn));");
                return;
            case IrOptionType opt:
                CEmissionState.AppendLine(sb, indent, $"bool {outVar} = false;");
                CEmissionState.AppendLine(sb, indent, $"if ({types.IsNullExpr(a, opt)} && {types.IsNullExpr(b, opt)}) {{ {outVar} = true; }}");
                CEmissionState.AppendLine(sb, indent, $"else if ({types.IsNotNullExpr(a, opt)} && {types.IsNotNullExpr(b, opt)}) {{");
                string innerOut = $"{outVar}_i{depth}";
                EmitEqBody(sb, opt.InnerType, types.FormatUnwrapOption(a, opt), types.FormatUnwrapOption(b, opt), innerOut, indent + 1, depth + 1);
                CEmissionState.AppendLine(sb, indent + 1, $"{outVar} = {innerOut};");
                CEmissionState.AppendLine(sb, indent, "}");
                return;
            case IrDataType dataType:
            {
                var dataDecl = Ir.FindData(dataType.CanonicalKey);
                CEmissionState.AppendLine(sb, indent, $"bool {outVar} = (({a}) == ({b}));");
                if (dataDecl is not null)
                {
                    CEmissionState.AppendLine(sb, indent, $"if (!{outVar} && ({a}) != NULL && ({b}) != NULL) {{");
                    if (dataDecl.Fields.Count == 0)
                    {
                        CEmissionState.AppendLine(sb, indent + 1, $"{outVar} = true;");
                    }
                    else
                    {
                        CEmissionState.AppendLine(sb, indent + 1, $"{outVar} = true;");
                        for (int i = 0; i < dataDecl.Fields.Count; i++)
                        {
                            var f = dataDecl.Fields[i];
                            string fOut = $"{outVar}_f{depth}_{i}";
                            CEmissionState.AppendLine(sb, indent + 1, $"if ({outVar}) {{");
                            EmitEqBody(sb, f.Type, $"({a})->{f.MangledName}", $"({b})->{f.MangledName}", fOut, indent + 2, depth + 1);
                            CEmissionState.AppendLine(sb, indent + 2, $"{outVar} = {fOut};");
                            CEmissionState.AppendLine(sb, indent + 1, "}");
                        }
                    }
                    CEmissionState.AppendLine(sb, indent, "}");
                }
                return;
            }
            case IrErrorFamilyType errType:
            {
                var errDecl = Ir.FindError(errType.BaseCanonicalKey);
                CEmissionState.AppendLine(sb, indent, $"bool {outVar} = (({a}).tag == ({b}).tag);");
                if (errDecl is not null && errDecl.Variants.Any(v => v.Fields.Count > 0))
                {
                    CEmissionState.AppendLine(sb, indent, $"if ({outVar}) {{");
                    CEmissionState.AppendLine(sb, indent + 1, $"switch (({a}).tag) {{");
                    foreach (var v in errDecl.Variants.Where(v => v.Fields.Count > 0))
                    {
                        CEmissionState.AppendLine(sb, indent + 2, $"case {v.Tag}: {{");
                        for (int i = 0; i < v.Fields.Count; i++)
                        {
                            var f = v.Fields[i];
                            string fOut = $"{outVar}_e{depth}_{v.Tag}_{i}";
                            CEmissionState.AppendLine(sb, indent + 3, $"if ({outVar}) {{");
                            EmitEqBody(sb, f.Type, $"({a}).u.{v.MangledName}.{f.MangledName}", $"({b}).u.{v.MangledName}.{f.MangledName}", fOut, indent + 4, depth + 1);
                            CEmissionState.AppendLine(sb, indent + 4, $"{outVar} = {fOut};");
                            CEmissionState.AppendLine(sb, indent + 3, "}");
                        }
                        CEmissionState.AppendLine(sb, indent + 3, "break;");
                        CEmissionState.AppendLine(sb, indent + 2, "}");
                    }
                    CEmissionState.AppendLine(sb, indent + 2, "default: break;");
                    CEmissionState.AppendLine(sb, indent + 1, "}");
                    CEmissionState.AppendLine(sb, indent, "}");
                }
                return;
            }
            default:
                CEmissionState.AppendLine(sb, indent, $"bool {outVar} = false;");
                return;
        }
    }

    public void EmitHashBody(StringBuilder sb, IrType type, string val, string outVar, int indent, int depth = 0)
    {
        if (depth > 8)
        {
            CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = INT64_C(0);");
            return;
        }

        switch (type)
        {
            case IrPrimitiveType p when CNumericEmitter.IsSignedInteger(p):
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = shard_hash_i64((int64_t)({val}));");
                return;
            case IrEnumType enIr:
                EmitHashBody(sb, enIr.BackingType, val, outVar, indent, depth);
                return;
            case IrUnionType uType:
                AdtEmitter.EmitUnionHashBody(uType, sb, val, outVar, indent, depth);
                return;
            case IrPrimitiveType p when CNumericEmitter.IsUnsignedInteger(p):
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = shard_hash_u64((uint64_t)({val}));");
                return;
            case IrPrimitiveType { Kind: IrPrimitiveKind.Double }:
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = shard_hash_double({val});");
                return;
            case IrPrimitiveType { Kind: IrPrimitiveKind.Bool }:
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = shard_hash_bool({val});");
                return;
            case IrPrimitiveType { Kind: IrPrimitiveKind.Char }:
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = shard_hash_char({val});");
                return;
            case IrStringType:
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = shard_str_hash({val});");
                return;
            case IrOptionType opt:
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = INT64_C(0);");
                CEmissionState.AppendLine(sb, indent, $"if ({types.IsNotNullExpr(val, opt)}) {{");
                string innerOut = $"{outVar}_i{depth}";
                EmitHashBody(sb, opt.InnerType, types.FormatUnwrapOption(val, opt), innerOut, indent + 1, depth + 1);
                CEmissionState.AppendLine(sb, indent + 1, $"{outVar} = {innerOut};");
                CEmissionState.AppendLine(sb, indent, "}");
                return;
            case IrDataType dataType:
            {
                var dataDecl = Ir.FindData(dataType.CanonicalKey);
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = INT64_C(0);");
                if (dataDecl is not null)
                {
                    CEmissionState.AppendLine(sb, indent, $"if ({val} != NULL) {{");
                    if (dataDecl.Fields.Count == 0)
                    {
                        CEmissionState.AppendLine(sb, indent + 1, $"{outVar} = INT64_C(1);");
                    }
                    else
                    {
                        CEmissionState.AppendLine(sb, indent + 1, $"{outVar} = INT64_C(17);");
                        for (int i = 0; i < dataDecl.Fields.Count; i++)
                        {
                            var f = dataDecl.Fields[i];
                            string fOut = $"{outVar}_f{depth}_{i}";
                            EmitHashBody(sb, f.Type, $"({val})->{f.MangledName}", fOut, indent + 1, depth + 1);
                            CEmissionState.AppendLine(sb, indent + 1, $"{outVar} = shard_hash_combine({outVar}, {fOut});");
                        }
                    }
                    CEmissionState.AppendLine(sb, indent, "}");
                }
                return;
            }
            case IrErrorFamilyType errType:
            {
                var errDecl = Ir.FindError(errType.BaseCanonicalKey);
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = shard_hash_i64((int64_t)({val}).tag);");
                if (errDecl is not null && errDecl.Variants.Any(v => v.Fields.Count > 0))
                {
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
                return;
            }
            case IrInterfaceType:
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = shard_hash_i64((int64_t)(uintptr_t)({val}).data);");
                return;
            case IrImplType or IrRawArrayType:
            case IrFunctionType { IsScoped: false }:
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = shard_hash_i64((int64_t)(uintptr_t)({val}));");
                return;
            default:
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = INT64_C(0);");
                return;
        }
    }

    public void EmitOrdBody(StringBuilder sb, IrType type, string a, string b, string outVar, int indent)
    {
        switch (type)
        {
            case IrPrimitiveType p when CNumericEmitter.IsInteger(p) || p.Kind == IrPrimitiveKind.Char:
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
            case IrPrimitiveType { Kind: IrPrimitiveKind.Double }:
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = (({a}) < ({b}) ? INT64_C(-1) : (({a}) > ({b}) ? INT64_C(1) : INT64_C(0)));");
                return;
            case IrStringType:
                CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = shard_str_compare({a}, {b});");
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

    private void EmitDisplayBody(StringBuilder sb, IrAmbientDecl amb, IrType paramType, string val, int indent)
    {
        if (amb.CollectionDisplayKind != IrCollectionDisplayKind.None && amb.ElementOrKeyType is not null)
        {
            EmitCollectionDisplayBody(sb, amb, paramType, val, indent);
            return;
        }

        if (paramType is IrOptionType opt)
        {
            CEmissionState.AppendLine(sb, indent, $"if ({types.IsNullExpr(val, opt)}) return {state.InternString("null")};");
            EmitDisplayNonNull(sb, opt.InnerType, types.FormatUnwrapOption(val, opt), indent, emptyForNullField: false);
            return;
        }

        EmitDisplayNonNull(sb, paramType, val, indent, emptyForNullField: false);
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

        string? iterKey = Symbols.FindBuiltinInterfaceKey("Iterable");
        string? itKey = Symbols.FindBuiltinInterfaceKey("Iterator");
        if (iterKey is null || itKey is null || paramType is not IrInterfaceType targetIface)
        {
            CEmissionState.AppendLine(sb, indent, $"return {state.InternString(open + close)};");
            return;
        }

        var iterElemType = amb.CollectionDisplayKind == IrCollectionDisplayKind.Map && amb.ValueType is not null
            ? FindMapEntryType(amb.ElementOrKeyType!, amb.ValueType)
            : amb.ElementOrKeyType!;
        var iterIfaceType = IrTypeConverter.MakeInterface(iterKey, [iterElemType]);
        var itIfaceType = IrTypeConverter.MakeInterface(itKey, [iterElemType]);
        var iterIfaceDecl = Ir.FindInterface(iterIfaceType.CanonicalKey);
        var itIfaceDecl = Ir.FindInterface(itIfaceType.CanonicalKey);
        var iterMethod = iterIfaceDecl?.Methods.FirstOrDefault(m => m.MethodName == "iterator");
        var hasNextMethod = itIfaceDecl?.Methods.FirstOrDefault(m => m.MethodName == "hasNext");
        var nextMethod = itIfaceDecl?.Methods.FirstOrDefault(m => m.MethodName == "next");

        if (iterIfaceDecl is null || itIfaceDecl is null || iterMethod is null || hasNextMethod is null || nextMethod is null)
        {
            CEmissionState.AppendLine(sb, indent, $"return {state.InternString(open + close)};");
            return;
        }

        string upcastVt = types.GetInterfaceUpcastVTableExpr(targetIface, iterIfaceType, $"({val}).vtable");
        CEmissionState.AppendLine(sb, indent, "ShardStringBuilder sh_sb;");
        CEmissionState.AppendLine(sb, indent, "shard_sb_init(&sh_sb);");
        CEmissionState.AppendLine(sb, indent, $"shard_sb_append_cstr(&sh_sb, {state.FormatCStringLiteral(open)});");
        CEmissionState.AppendLine(sb, indent, $"const {types.VTableTypeName(iterIfaceDecl)}* sh_iter_vt = {upcastVt};");
        CEmissionState.AppendLine(sb, indent, $"{types.CType(itIfaceType)} sh_it = sh_iter_vt->{iterMethod.MangledSlotName}(({val}).data);");
        CEmissionState.AppendLine(sb, indent, "bool sh_first = true;");
        CEmissionState.AppendLine(sb, indent, $"while (sh_it.data != NULL && sh_it.vtable->{hasNextMethod.MangledSlotName}(sh_it.data)) {{");
        CEmissionState.AppendLine(sb, indent + 1, "if (!sh_first) shard_sb_append_cstr(&sh_sb, \", \");");
        CEmissionState.AppendLine(sb, indent + 1, "sh_first = false;");
        CEmissionState.AppendLine(sb, indent + 1, $"{types.CType(nextMethod.ReturnType)} sh_item = sh_it.vtable->{nextMethod.MangledSlotName}(sh_it.data);");
        if (amb.CollectionDisplayKind == IrCollectionDisplayKind.Map && amb.ValueType is not null && iterElemType is IrDataType entryData)
        {
            var entryDecl = Ir.FindData(entryData.CanonicalKey);
            var kField = entryDecl?.Fields.FirstOrDefault(f => f.Name == "key");
            var vField = entryDecl?.Fields.FirstOrDefault(f => f.Name == "value");
            if (kField is not null && vField is not null)
            {
                CEmissionState.AppendLine(sb, indent + 1, "if (sh_item != NULL) {");
                CEmissionState.AppendLine(sb, indent + 2, "shard_sb_append_cstr(&sh_sb, \"(\");");
                EmitAppendCollectionElemDisplay(sb, "sh_sb", $"sh_item->{kField.MangledName}", kField.Type, indent + 2);
                CEmissionState.AppendLine(sb, indent + 2, "shard_sb_append_cstr(&sh_sb, \": \");");
                EmitAppendCollectionElemDisplay(sb, "sh_sb", $"sh_item->{vField.MangledName}", vField.Type, indent + 2);
                CEmissionState.AppendLine(sb, indent + 2, "shard_sb_append_cstr(&sh_sb, \")\");");
                CEmissionState.AppendLine(sb, indent + 1, "}");
            }
        }
        else
        {
            EmitAppendCollectionElemDisplay(sb, "sh_sb", "sh_item", nextMethod.ReturnType, indent + 1);
        }
        types.EmitReleaseStmt(sb, "sh_item", nextMethod.ReturnType, indent + 1);
        CEmissionState.AppendLine(sb, indent, "}");
        types.EmitReleaseStmt(sb, "sh_it", itIfaceType, indent);
        CEmissionState.AppendLine(sb, indent, $"shard_sb_append_cstr(&sh_sb, {state.FormatCStringLiteral(close)});");
        CEmissionState.AppendLine(sb, indent, "return shard_sb_finish(&sh_sb);");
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

        // Check if a Display<elemType> ambient singleton exists
        if (elemType is IrDataType or IrErrorFamilyType or IrInterfaceType)
        {
            string? dispKey = Symbols.FindBuiltinInterfaceKey("Display");
            if (dispKey is not null)
            {
                string capKey = $"{dispKey}<{elemType.CanonicalKey}>";
                if (Ir.FindAmbient(capKey) is { } depAmb)
                {
                    var dispIface = Ir.FindInterface(depAmb.InterfaceType.CanonicalKey);
                    var dispMethod = dispIface?.Methods.FirstOrDefault(m => m.MethodName == "display");
                    if (dispMethod is not null)
                    {
                        CEmissionState.AppendLine(sb, indent, $"ShardString* sh_de = {depAmb.MangledName}_m_{dispMethod.MangledSlotName}(&{depAmb.MangledName}_obj, {elemExpr});");
                        CEmissionState.AppendLine(sb, indent, $"shard_sb_append_str(&{sbVar}, sh_de);");
                        CEmissionState.AppendLine(sb, indent, "shard_str_release(sh_de);");
                        return;
                    }
                }
            }
        }

        EmitAppendInterpValue(sb, sbVar, elemExpr, elemType, indent, nullWhenMissing: true);
    }

    private void EmitDisplayNonNull(StringBuilder sb, IrType type, string val, int indent, bool emptyForNullField)
    {
        switch (type)
        {
            case IrStringType:
                CEmissionState.AppendLine(sb, indent, $"return {val} != NULL ? shard_str_retain({val}) : shard_str_empty();");
                return;
            case IrPrimitiveType { Kind: IrPrimitiveKind.Bool }:
                CEmissionState.AppendLine(sb, indent, $"return shard_display_bool({val});");
                return;
            case IrPrimitiveType p when CNumericEmitter.IsSignedInteger(p):
                CEmissionState.AppendLine(sb, indent, $"return shard_display_int((int64_t)({val}));");
                return;
            case IrPrimitiveType p when CNumericEmitter.IsUnsignedInteger(p):
                CEmissionState.AppendLine(sb, indent, $"return shard_display_uint((uint64_t)({val}));");
                return;
            case IrPrimitiveType { Kind: IrPrimitiveKind.Double }:
                CEmissionState.AppendLine(sb, indent, $"return shard_display_double({val});");
                return;
            case IrPrimitiveType { Kind: IrPrimitiveKind.Char }:
                CEmissionState.AppendLine(sb, indent, $"return shard_display_char({val});");
                return;
            case IrDataType dataType:
            {
                var dataDecl = Ir.FindData(dataType.CanonicalKey);
                CEmissionState.AppendLine(sb, indent, $"if ({val} == NULL) return {state.InternString("null")};");
                CEmissionState.AppendLine(sb, indent, "ShardStringBuilder sh_sb;");
                CEmissionState.AppendLine(sb, indent, "shard_sb_init(&sh_sb);");
                if (dataDecl is not null)
                {
                    string shortName = ModulePathHelper.ShortName(dataDecl.BaseCanonicalKey);
                    CEmissionState.AppendLine(sb, indent, $"shard_sb_append_cstr(&sh_sb, {state.FormatCStringLiteral(shortName + "::{ ")});");
                    for (int i = 0; i < dataDecl.Fields.Count; i++)
                    {
                        if (i > 0)
                            CEmissionState.AppendLine(sb, indent, "shard_sb_append_cstr(&sh_sb, \", \");");
                        var f = dataDecl.Fields[i];
                        CEmissionState.AppendLine(sb, indent, $"shard_sb_append_cstr(&sh_sb, {state.FormatCStringLiteral(f.Name + "=")});");
                        EmitAppendInterpValue(sb, "sh_sb", $"({val})->{f.MangledName}", f.Type, indent, nullWhenMissing: false);
                    }
                    CEmissionState.AppendLine(sb, indent, "shard_sb_append_cstr(&sh_sb, \" }\");");
                }
                else
                {
                    CEmissionState.AppendLine(sb, indent, $"shard_sb_append_cstr(&sh_sb, {state.FormatCStringLiteral(dataType.DisplayName)});");
                }
                CEmissionState.AppendLine(sb, indent, "return shard_sb_finish(&sh_sb);");
                return;
            }
            case IrErrorFamilyType errType:
                CEmissionState.AppendLine(sb, indent, "ShardStringBuilder sh_sb;");
                CEmissionState.AppendLine(sb, indent, "shard_sb_init(&sh_sb);");
                EmitAppendErrorDisplay(sb, "sh_sb", val, errType, indent);
                CEmissionState.AppendLine(sb, indent, "return shard_sb_finish(&sh_sb);");
                return;
            case IrEnumType enIr when Ir.FindEnum(enIr.BaseCanonicalKey) is { } enDecl:
                CEmissionState.AppendLine(sb, indent, $"return shard_str_retain({enDecl.MangledName}_name({val}));");
                return;
            case IrUnionType uType:
                CEmissionState.AppendLine(sb, indent, "ShardStringBuilder sh_sb;");
                CEmissionState.AppendLine(sb, indent, "shard_sb_init(&sh_sb);");
                AdtEmitter.EmitUnionDisplayAppend(uType, sb, "sh_sb", val, indent);
                CEmissionState.AppendLine(sb, indent, "return shard_sb_finish(&sh_sb);");
                return;
            default:
                _ = emptyForNullField;
                CEmissionState.AppendLine(sb, indent, $"return {state.InternString(type.DisplayName)};");
                return;
        }
    }

    public void EmitAppendInterpValue(StringBuilder sb, string sbVar, string expr, IrType type, int indent, bool nullWhenMissing = false)
    {
        switch (type)
        {
            case IrStringType:
                bool isNonNullLit = expr.StartsWith("(&sh_lit_", StringComparison.Ordinal);
                if (isNonNullLit)
                    CEmissionState.AppendLine(sb, indent, $"shard_sb_append_str(&{sbVar}, {expr});");
                else if (nullWhenMissing)
                    CEmissionState.AppendLine(sb, indent, $"if ({expr} != NULL) shard_sb_append_str(&{sbVar}, {expr}); else shard_sb_append_cstr(&{sbVar}, \"null\");");
                else
                    CEmissionState.AppendLine(sb, indent, $"if ({expr} != NULL) shard_sb_append_str(&{sbVar}, {expr});");
                return;
            case IrPrimitiveType p when CNumericEmitter.IsSignedInteger(p):
                CEmissionState.AppendLine(sb, indent, $"shard_sb_append_int(&{sbVar}, (int64_t)({expr}));");
                return;
            case IrPrimitiveType p when CNumericEmitter.IsUnsignedInteger(p):
                CEmissionState.AppendLine(sb, indent, $"shard_sb_append_uint(&{sbVar}, (uint64_t)({expr}));");
                return;
            case IrPrimitiveType { Kind: IrPrimitiveKind.Double }:
                CEmissionState.AppendLine(sb, indent, $"shard_sb_append_double(&{sbVar}, {expr});");
                return;
            case IrPrimitiveType { Kind: IrPrimitiveKind.Bool }:
                CEmissionState.AppendLine(sb, indent, $"shard_sb_append_bool(&{sbVar}, {expr});");
                return;
            case IrPrimitiveType { Kind: IrPrimitiveKind.Char }:
                CEmissionState.AppendLine(sb, indent, $"shard_sb_append_char(&{sbVar}, {expr});");
                return;
            case IrNullType:
                if (nullWhenMissing)
                    CEmissionState.AppendLine(sb, indent, $"shard_sb_append_cstr(&{sbVar}, \"null\");");
                return;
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
            {
                string? dispKey = Symbols.FindBuiltinInterfaceKey("Display");
                if (dispKey is not null && Ir.FindAmbient($"{dispKey}<{dataType.CanonicalKey}>") is { } depAmb)
                {
                    var dispIface = Ir.FindInterface(depAmb.InterfaceType.CanonicalKey);
                    var dispMethod = dispIface?.Methods.FirstOrDefault(m => m.MethodName == "display");
                    if (dispMethod is not null)
                    {
                        CEmissionState.AppendLine(sb, indent, "{");
                        CEmissionState.AppendLine(sb, indent + 1, $"ShardString* sh_ds = {depAmb.MangledName}_m_{dispMethod.MangledSlotName}(&{depAmb.MangledName}_obj, {expr});");
                        CEmissionState.AppendLine(sb, indent + 1, $"shard_sb_append_str(&{sbVar}, sh_ds);");
                        CEmissionState.AppendLine(sb, indent + 1, "shard_str_release(sh_ds);");
                        CEmissionState.AppendLine(sb, indent, "}");
                        return;
                    }
                }
                // Inline structural formatting matching CSharpAmbientDefaultsEmitter!
                var dataDecl = Ir.FindData(dataType.CanonicalKey);
                if (dataDecl is not null)
                {
                    CEmissionState.AppendLine(sb, indent, $"if ({expr} != NULL) {{");
                    string shortName = ModulePathHelper.ShortName(dataDecl.BaseCanonicalKey);
                    CEmissionState.AppendLine(sb, indent + 1, $"shard_sb_append_cstr(&{sbVar}, {state.FormatCStringLiteral(shortName + "::{ ")});");
                    for (int i = 0; i < dataDecl.Fields.Count; i++)
                    {
                        if (i > 0)
                            CEmissionState.AppendLine(sb, indent + 1, $"shard_sb_append_cstr(&{sbVar}, \", \");");
                        var f = dataDecl.Fields[i];
                        CEmissionState.AppendLine(sb, indent + 1, $"shard_sb_append_cstr(&{sbVar}, {state.FormatCStringLiteral(f.Name + "=")});");
                        EmitAppendInterpValue(sb, sbVar, $"({expr})->{f.MangledName}", f.Type, indent + 1, nullWhenMissing: false);
                    }
                    CEmissionState.AppendLine(sb, indent + 1, $"shard_sb_append_cstr(&{sbVar}, \" }}\");");
                    CEmissionState.AppendLine(sb, indent, "}");
                    return;
                }
                CEmissionState.AppendLine(sb, indent, $"shard_sb_append_cstr(&{sbVar}, {state.FormatCStringLiteral(dataType.DisplayName)});");
                return;
            }
            default:
                CEmissionState.AppendLine(sb, indent, $"shard_sb_append_cstr(&{sbVar}, {state.FormatCStringLiteral(type.DisplayName)});");
                return;
        }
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
                CEmissionState.AppendLine(sb, indent + 2, $"shard_sb_append_cstr(&{sbVar}, {state.FormatCStringLiteral(v.Name + " { ")});");
                for (int i = 0; i < v.Fields.Count; i++)
                {
                    if (i > 0)
                        CEmissionState.AppendLine(sb, indent + 2, $"shard_sb_append_cstr(&{sbVar}, \", \");");
                    var f = v.Fields[i];
                    CEmissionState.AppendLine(sb, indent + 2, $"shard_sb_append_cstr(&{sbVar}, {state.FormatCStringLiteral(f.Name + " = ")});");
                    EmitAppendInterpValue(sb, sbVar, $"({expr}).u.{v.MangledName}.{f.MangledName}", f.Type, indent + 2, nullWhenMissing: false);
                }
                CEmissionState.AppendLine(sb, indent + 2, $"shard_sb_append_cstr(&{sbVar}, \" }}\");");
            }
            CEmissionState.AppendLine(sb, indent + 2, "break;");
            CEmissionState.AppendLine(sb, indent + 1, "}");
        }
        CEmissionState.AppendLine(sb, indent + 1, "default: break;");
        CEmissionState.AppendLine(sb, indent, "}");
    }

    private void EmitEncodeBody(
        StringBuilder sb,
        IrAmbientDecl amb,
        IrType valType,
        string valExpr,
        string targetExpr,
        IrType encoderType,
        int indent)
    {
        if (encoderType is not IrInterfaceType encIface || Ir.FindInterface(encIface.CanonicalKey) is not { } encDecl)
            return;

        string? encSlot(string name) => encDecl.Methods.FirstOrDefault(m => m.MethodName == name)?.MangledSlotName;
        string? writeNull = encSlot("writeNull");

        switch (amb.CodecKind)
        {
            case IrCodecKind.Primitive:
            {
                if (CNumericEmitter.IsInteger(valType))
                {
                    string? intSlot = encSlot("writeInt");
                    if (intSlot is not null)
                        CEmissionState.AppendLine(sb, indent, $"({targetExpr}).vtable->{intSlot}(({targetExpr}).data, (int64_t)({valExpr}));");
                    return;
                }
                string? slot = valType switch
                {
                    IrPrimitiveType { Kind: IrPrimitiveKind.Double } => encSlot("writeDouble"),
                    IrPrimitiveType { Kind: IrPrimitiveKind.Bool } => encSlot("writeBool"),
                    IrPrimitiveType { Kind: IrPrimitiveKind.Char } => encSlot("writeChar"),
                    IrStringType => encSlot("writeString"),
                    _ => null
                };
                if (slot is not null)
                    CEmissionState.AppendLine(sb, indent, $"({targetExpr}).vtable->{slot}(({targetExpr}).data, {valExpr});");
                return;
            }

            case IrCodecKind.Nullable when amb.Dependencies.Count > 0 && valType is IrOptionType opt:
            {
                if (writeNull is not null)
                    CEmissionState.AppendLine(sb, indent, $"if ({types.IsNullExpr(valExpr, opt)}) {{ ({targetExpr}).vtable->{writeNull}(({targetExpr}).data); return; }}");
                if (Ir.FindAmbient(amb.Dependencies[0]) is { } innerAmb)
                {
                    var innerIface = Ir.FindInterface(innerAmb.InterfaceType.CanonicalKey);
                    var innerEnc = innerIface?.Methods.FirstOrDefault(m => m.MethodName == "encode");
                    if (innerEnc is not null)
                    {
                        CEmissionState.AppendLine(sb, indent, $"{innerAmb.MangledName}_m_{innerEnc.MangledSlotName}(&{innerAmb.MangledName}_obj, {types.FormatUnwrapOption(valExpr, opt)}, {targetExpr});");
                    }
                }
                return;
            }

            case IrCodecKind.Enum when valType is IrEnumType encEn && Ir.FindEnum(encEn.BaseCanonicalKey) is { } encEnDecl:
            {
                if (encEnDecl.ValueType is null)
                {
                    if (encSlot("writeString") is { } ws)
                        CEmissionState.AppendLine(sb, indent, $"({targetExpr}).vtable->{ws}(({targetExpr}).data, {encEnDecl.MangledName}_name({valExpr}));");
                }
                else if (encEnDecl.EnumType.IsStringEnum)
                {
                    if (encSlot("writeString") is { } ws)
                        CEmissionState.AppendLine(sb, indent, $"({targetExpr}).vtable->{ws}(({targetExpr}).data, {encEnDecl.MangledName}_value({valExpr}));");
                }
                else if (encEnDecl.ValueType is IrPrimitiveType { Kind: IrPrimitiveKind.Char })
                {
                    if (encSlot("writeChar") is { } wc)
                        CEmissionState.AppendLine(sb, indent, $"({targetExpr}).vtable->{wc}(({targetExpr}).data, {valExpr});");
                }
                else if (encSlot("writeInt") is { } wi)
                {
                    CEmissionState.AppendLine(sb, indent, $"({targetExpr}).vtable->{wi}(({targetExpr}).data, (int64_t)({valExpr}));");
                }
                return;
            }

            case IrCodecKind.Union when valType is IrUnionType encU:
                AdtEmitter.EmitUnionEncodeBody(sb, amb, encU, valExpr, targetExpr, encDecl, indent);
                return;

            case IrCodecKind.Data when valType is IrDataType dataType && Ir.FindData(dataType.CanonicalKey) is { } dataDecl:
            {
                string? beginStruct = encSlot("beginStruct");
                string? endStruct = encSlot("endStruct");
                string? structEncKey = Symbols.FindBuiltinInterfaceKey("StructEncoder");
                var structEncDecl = structEncKey is not null ? Ir.FindInterface(structEncKey) : null;
                if (beginStruct is null || endStruct is null || structEncDecl is null)
                    return;

                if (writeNull is not null)
                    CEmissionState.AppendLine(sb, indent, $"if ({valExpr} == NULL) {{ ({targetExpr}).vtable->{writeNull}(({targetExpr}).data); return; }}");

                string shortName = ModulePathHelper.ShortName(dataDecl.BaseCanonicalKey);
                CEmissionState.AppendLine(sb, indent, $"{types.CType(IrTypeConverter.MakeInterface(structEncKey!, []))} sh_s = ({targetExpr}).vtable->{beginStruct}(({targetExpr}).data, {state.InternString(shortName)});");
                for (int i = 0; i < dataDecl.Fields.Count && i < amb.Dependencies.Count; i++)
                {
                    var f = dataDecl.Fields[i];
                    var fieldSlot = structEncDecl.GenericSlots.FirstOrDefault(s =>
                        s.MethodName == "field" && s.MethodTypeArgs.Count == 1 && s.MethodTypeArgs[0].Equals(f.Type));
                    var depAmb = Ir.FindAmbient(amb.Dependencies[i]);
                    if (fieldSlot is not null && depAmb is not null)
                    {
                        CEmissionState.AppendLine(sb, indent, $"sh_s.vtable->{fieldSlot.MangledSlotName}(sh_s.data, {state.InternString(f.Name)}, ({valExpr})->{f.MangledName}, {GetSingletonExpr(depAmb)});");
                    }
                }
                CEmissionState.AppendLine(sb, indent, $"({targetExpr}).vtable->{endStruct}(({targetExpr}).data, sh_s);");
                types.EmitReleaseStmt(sb, "sh_s", IrTypeConverter.MakeInterface(structEncKey!, []), indent);
                return;
            }

            case IrCodecKind.List or IrCodecKind.Set or IrCodecKind.Iterable when amb.ElementOrKeyType is not null && amb.Dependencies.Count > 0:
            {
                string? beginSeq = encSlot("beginSeq");
                string? endSeq = encSlot("endSeq");
                string? seqEncKey = Symbols.FindBuiltinInterfaceKey("SeqEncoder");
                var seqEncDecl = seqEncKey is not null ? Ir.FindInterface(seqEncKey) : null;
                string? iterKey = Symbols.FindBuiltinInterfaceKey("Iterable");
                string? itKey = Symbols.FindBuiltinInterfaceKey("Iterator");
                var elemAmb = Ir.FindAmbient(amb.Dependencies[0]);
                if (beginSeq is null || endSeq is null || seqEncDecl is null || iterKey is null || itKey is null || elemAmb is null)
                    return;

                var elemType = amb.ElementOrKeyType;
                var itemSlot = seqEncDecl.GenericSlots.FirstOrDefault(s =>
                    s.MethodName == "item" && s.MethodTypeArgs.Count == 1 && s.MethodTypeArgs[0].Equals(elemType));
                var iterIfaceType = IrTypeConverter.MakeInterface(iterKey, [elemType]);
                var itIfaceType = IrTypeConverter.MakeInterface(itKey, [elemType]);
                var iterDecl = Ir.FindInterface(iterIfaceType.CanonicalKey);
                var itDecl = Ir.FindInterface(itIfaceType.CanonicalKey);
                var iterM = iterDecl?.Methods.FirstOrDefault(m => m.MethodName == "iterator");
                var hasNextM = itDecl?.Methods.FirstOrDefault(m => m.MethodName == "hasNext");
                var nextM = itDecl?.Methods.FirstOrDefault(m => m.MethodName == "next");
                if (itemSlot is null || iterDecl is null || itDecl is null || iterM is null || hasNextM is null || nextM is null)
                    return;

                if (writeNull is not null)
                    CEmissionState.AppendLine(sb, indent, $"if ({types.IsNullExpr(valExpr, valType)}) {{ ({targetExpr}).vtable->{writeNull}(({targetExpr}).data); return; }}");

                string upcastVt = valType is IrInterfaceType srcIface
                    ? types.GetInterfaceUpcastVTableExpr(srcIface, iterIfaceType, $"({valExpr}).vtable")
                    : $"({valExpr}).vtable";
                CEmissionState.AppendLine(sb, indent, $"{types.CType(IrTypeConverter.MakeInterface(seqEncKey!, []))} sh_seq = ({targetExpr}).vtable->{beginSeq}(({targetExpr}).data);");
                CEmissionState.AppendLine(sb, indent, $"const {types.VTableTypeName(iterDecl)}* sh_iter_vt = {upcastVt};");
                CEmissionState.AppendLine(sb, indent, $"{types.CType(itIfaceType)} sh_it = sh_iter_vt->{iterM.MangledSlotName}(({valExpr}).data);");
                CEmissionState.AppendLine(sb, indent, $"while (sh_it.data != NULL && sh_it.vtable->{hasNextM.MangledSlotName}(sh_it.data)) {{");
                CEmissionState.AppendLine(sb, indent + 1, $"{types.CType(nextM.ReturnType)} sh_item = sh_it.vtable->{nextM.MangledSlotName}(sh_it.data);");
                CEmissionState.AppendLine(sb, indent + 1, $"sh_seq.vtable->{itemSlot.MangledSlotName}(sh_seq.data, sh_item, {GetSingletonExpr(elemAmb)});");
                types.EmitReleaseStmt(sb, "sh_item", nextM.ReturnType, indent + 1);
                CEmissionState.AppendLine(sb, indent, "}");
                types.EmitReleaseStmt(sb, "sh_it", itIfaceType, indent);
                CEmissionState.AppendLine(sb, indent, $"({targetExpr}).vtable->{endSeq}(({targetExpr}).data, sh_seq);");
                types.EmitReleaseStmt(sb, "sh_seq", IrTypeConverter.MakeInterface(seqEncKey!, []), indent);
                return;
            }

            case IrCodecKind.Map when amb.ElementOrKeyType is not null && amb.ValueType is not null && amb.Dependencies.Count >= 2:
            {
                string? beginMap = encSlot("beginMap");
                string? endMap = encSlot("endMap");
                string? mapEncKey = Symbols.FindBuiltinInterfaceKey("MapEncoder");
                var mapEncDecl = mapEncKey is not null ? Ir.FindInterface(mapEncKey) : null;
                string? iterKey = Symbols.FindBuiltinInterfaceKey("Iterable");
                string? itKey = Symbols.FindBuiltinInterfaceKey("Iterator");
                var kAmb = Ir.FindAmbient(amb.Dependencies[0]);
                var vAmb = Ir.FindAmbient(amb.Dependencies[1]);
                if (beginMap is null || endMap is null || mapEncDecl is null || iterKey is null || itKey is null || kAmb is null || vAmb is null)
                    return;

                var kType = amb.ElementOrKeyType;
                var vType = amb.ValueType;
                var entrySlot = mapEncDecl.GenericSlots.FirstOrDefault(s =>
                    s.MethodName == "entry" && s.MethodTypeArgs.Count == 2 && s.MethodTypeArgs[0].Equals(kType) && s.MethodTypeArgs[1].Equals(vType));
                var entryData = FindMapEntryType(kType, vType);
                var iterIfaceType = IrTypeConverter.MakeInterface(iterKey, [entryData]);
                var itIfaceType = IrTypeConverter.MakeInterface(itKey, [entryData]);
                var iterDecl = Ir.FindInterface(iterIfaceType.CanonicalKey);
                var itDecl = Ir.FindInterface(itIfaceType.CanonicalKey);
                var iterM = iterDecl?.Methods.FirstOrDefault(m => m.MethodName == "iterator");
                var hasNextM = itDecl?.Methods.FirstOrDefault(m => m.MethodName == "hasNext");
                var nextM = itDecl?.Methods.FirstOrDefault(m => m.MethodName == "next");
                var entryDecl = entryData is IrDataType ed ? Ir.FindData(ed.CanonicalKey) : null;
                var kField = entryDecl?.Fields.FirstOrDefault(f => f.Name == "key");
                var vField = entryDecl?.Fields.FirstOrDefault(f => f.Name == "value");
                if (entrySlot is null || iterDecl is null || itDecl is null || iterM is null || hasNextM is null || nextM is null || kField is null || vField is null)
                    return;

                if (writeNull is not null)
                    CEmissionState.AppendLine(sb, indent, $"if ({types.IsNullExpr(valExpr, valType)}) {{ ({targetExpr}).vtable->{writeNull}(({targetExpr}).data); return; }}");

                string upcastVt = valType is IrInterfaceType srcIface
                    ? types.GetInterfaceUpcastVTableExpr(srcIface, iterIfaceType, $"({valExpr}).vtable")
                    : $"({valExpr}).vtable";
                CEmissionState.AppendLine(sb, indent, $"{types.CType(IrTypeConverter.MakeInterface(mapEncKey!, []))} sh_map = ({targetExpr}).vtable->{beginMap}(({targetExpr}).data);");
                CEmissionState.AppendLine(sb, indent, $"const {types.VTableTypeName(iterDecl)}* sh_iter_vt = {upcastVt};");
                CEmissionState.AppendLine(sb, indent, $"{types.CType(itIfaceType)} sh_it = sh_iter_vt->{iterM.MangledSlotName}(({valExpr}).data);");
                CEmissionState.AppendLine(sb, indent, $"while (sh_it.data != NULL && sh_it.vtable->{hasNextM.MangledSlotName}(sh_it.data)) {{");
                CEmissionState.AppendLine(sb, indent + 1, $"{types.CType(nextM.ReturnType)} sh_entry = sh_it.vtable->{nextM.MangledSlotName}(sh_it.data);");
                CEmissionState.AppendLine(sb, indent + 1, "if (sh_entry != NULL) {");
                CEmissionState.AppendLine(sb, indent + 2, $"sh_map.vtable->{entrySlot.MangledSlotName}(sh_map.data, sh_entry->{kField.MangledName}, sh_entry->{vField.MangledName}, {GetSingletonExpr(kAmb)}, {GetSingletonExpr(vAmb)});");
                CEmissionState.AppendLine(sb, indent + 1, "}");
                types.EmitReleaseStmt(sb, "sh_entry", nextM.ReturnType, indent + 1);
                CEmissionState.AppendLine(sb, indent, "}");
                types.EmitReleaseStmt(sb, "sh_it", itIfaceType, indent);
                CEmissionState.AppendLine(sb, indent, $"({targetExpr}).vtable->{endMap}(({targetExpr}).data, sh_map);");
                types.EmitReleaseStmt(sb, "sh_map", IrTypeConverter.MakeInterface(mapEncKey!, []), indent);
                return;
            }
        }
    }

    private void EmitDecodeBody(
        StringBuilder sb,
        IrAmbientDecl amb,
        IrType decoderType,
        string sourceExpr,
        IrType retType,
        int indent)
    {
        if (decoderType is not IrInterfaceType decIface || Ir.FindInterface(decIface.CanonicalKey) is not { } decDecl || retType is not IrResultType resType)
        {
            CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(retType)};");
            return;
        }

        string? decSlot(string name) => decDecl.Methods.FirstOrDefault(m => m.MethodName == name)?.MangledSlotName;
        string resCType = types.CType(resType);

        switch (amb.CodecKind)
        {
            case IrCodecKind.Primitive:
            {
                if (resType.ValueType is IrPrimitiveType decInt && CNumericEmitter.IsInteger(decInt) && decInt.Kind != IrPrimitiveKind.Int64)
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
                    CEmissionState.AppendLine(sb, indent, $"{types.CType(readIntM.ReturnType)} sh_ir = ({sourceExpr}).vtable->{readIntM.MangledSlotName}(({sourceExpr}).data);");
                    CEmissionState.AppendLine(sb, indent, $"if (!sh_ir.is_ok) return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, sh_ir.error }};");
                    CEmissionState.AppendLine(sb, indent, $"{types.CType(decInt)} sh_nv = {types.ZeroExpr(decInt)};");
                    CEmissionState.AppendLine(sb, indent, $"if (!{helper}(sh_ir.value, &sh_nv)) {{");
                    var errDecl = resType.ErrorType is IrErrorFamilyType ef ? Ir.FindError(ef.BaseCanonicalKey) : null;
                    var invVariant = errDecl?.Variants.FirstOrDefault(v => v.Name == "InvalidValue");
                    if (invVariant is not null && invVariant.Fields.Count == 1)
                    {
                        CEmissionState.AppendLine(sb, indent + 1, $"{types.CType(resType.ErrorType)} sh_err = {types.ZeroExpr(resType.ErrorType)};");
                        CEmissionState.AppendLine(sb, indent + 1, $"sh_err.tag = {invVariant.Tag};");
                        CEmissionState.AppendLine(sb, indent + 1, $"sh_err.u.{invVariant.MangledName}.{invVariant.Fields[0].MangledName} = {state.InternString($"value out of range for {decInt.CanonicalKey}")};");
                        CEmissionState.AppendLine(sb, indent + 1, $"return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, sh_err }};");
                    }
                    else
                    {
                        CEmissionState.AppendLine(sb, indent + 1, $"return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, {types.ZeroExpr(resType.ErrorType)} }};");
                    }
                    CEmissionState.AppendLine(sb, indent, "}");
                    CEmissionState.AppendLine(sb, indent, $"return ({resCType}){{ true, sh_nv, {types.ZeroExpr(resType.ErrorType)} }};");
                    return;
                }
                string? slot = resType.ValueType switch
                {
                    IrPrimitiveType { Kind: IrPrimitiveKind.Int64 } => decSlot("readInt"),
                    IrPrimitiveType { Kind: IrPrimitiveKind.Double } => decSlot("readDouble"),
                    IrPrimitiveType { Kind: IrPrimitiveKind.Bool } => decSlot("readBool"),
                    IrPrimitiveType { Kind: IrPrimitiveKind.Char } => decSlot("readChar"),
                    IrStringType => decSlot("readString"),
                    _ => null
                };
                if (slot is not null)
                    CEmissionState.AppendLine(sb, indent, $"return ({sourceExpr}).vtable->{slot}(({sourceExpr}).data);");
                else
                    CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(resType)};");
                return;
            }

            case IrCodecKind.Enum when resType.ValueType is IrEnumType decEn && Ir.FindEnum(decEn.BaseCanonicalKey) is { } decEnDecl:
                AdtEmitter.EmitEnumDecodeBody(sb, decEnDecl, sourceExpr, decDecl, resType, indent);
                return;

            case IrCodecKind.Union when resType.ValueType is IrUnionType decU:
                AdtEmitter.EmitUnionDecodeBody(sb, amb, decU, sourceExpr, decDecl, resType, indent);
                return;

            case IrCodecKind.Nullable when amb.Dependencies.Count > 0 && resType.ValueType is IrOptionType opt:
            {
                string? isNullSlot = decSlot("isNull");
                var innerAmb = Ir.FindAmbient(amb.Dependencies[0]);
                var innerIface = innerAmb is not null ? Ir.FindInterface(innerAmb.InterfaceType.CanonicalKey) : null;
                var innerDec = innerIface?.Methods.FirstOrDefault(m => m.MethodName == "decode");
                if (isNullSlot is null || innerAmb is null || innerDec is null)
                {
                    CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(resType)};");
                    return;
                }
                CEmissionState.AppendLine(sb, indent, $"if (({sourceExpr}).vtable->{isNullSlot}(({sourceExpr}).data)) return ({resCType}){{ true, {types.NullExpr(opt)}, {types.ZeroExpr(resType.ErrorType)} }};");
                CEmissionState.AppendLine(sb, indent, $"{types.CType(innerDec.ReturnType)} sh_in = {innerAmb.MangledName}_m_{innerDec.MangledSlotName}(&{innerAmb.MangledName}_obj, {sourceExpr});");
                CEmissionState.AppendLine(sb, indent, $"if (!sh_in.is_ok) return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, sh_in.error }};");
                CEmissionState.AppendLine(sb, indent, $"return ({resCType}){{ true, {types.FormatWrapOption("sh_in.value", opt)}, {types.ZeroExpr(resType.ErrorType)} }};");
                return;
            }

            case IrCodecKind.Data when resType.ValueType is IrDataType dataType && Ir.FindData(dataType.CanonicalKey) is { } dataDecl:
            {
                string? beginStruct = decSlot("beginStruct");
                string? endStruct = decSlot("endStruct");
                string? structDecKey = Symbols.FindBuiltinInterfaceKey("StructDecoder");
                var structDecDecl = structDecKey is not null ? Ir.FindInterface(structDecKey) : null;
                var hasFieldM = structDecDecl?.Methods.FirstOrDefault(m => m.MethodName == "hasField");
                if (beginStruct is null || endStruct is null || structDecDecl is null || hasFieldM is null)
                {
                    CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(resType)};");
                    return;
                }
                var sdType = IrTypeConverter.MakeInterface(structDecKey!, []);
                string shortName = ModulePathHelper.ShortName(dataDecl.BaseCanonicalKey);
                CEmissionState.AppendLine(sb, indent, $"{types.CType(decDecl.Methods.First(m => m.MethodName == "beginStruct").ReturnType)} sh_sr = ({sourceExpr}).vtable->{beginStruct}(({sourceExpr}).data, {state.InternString(shortName)});");
                CEmissionState.AppendLine(sb, indent, $"if (!sh_sr.is_ok) return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, sh_sr.error }};");
                CEmissionState.AppendLine(sb, indent, $"{types.CType(sdType)} sh_s = sh_sr.value;");

                // Pre-declare decoded locals so error cleanup releases them cleanly
                for (int i = 0; i < dataDecl.Fields.Count; i++)
                {
                    var f = dataDecl.Fields[i];
                    CEmissionState.AppendLine(sb, indent, $"{types.CType(f.Type)} sh_fv{i} = {types.ZeroExpr(f.Type)};");
                }

                void EmitCleanupLocals(int upto, int ind)
                {
                    for (int j = upto - 1; j >= 0; j--)
                        types.EmitReleaseStmt(sb, $"sh_fv{j}", dataDecl.Fields[j].Type, ind);
                    types.EmitReleaseStmt(sb, "sh_s", sdType, ind);
                }

                for (int i = 0; i < dataDecl.Fields.Count && i < amb.Dependencies.Count; i++)
                {
                    var f = dataDecl.Fields[i];
                    var fieldSlot = structDecDecl.GenericSlots.FirstOrDefault(s =>
                        s.MethodName == "field" && s.MethodTypeArgs.Count == 1 && s.MethodTypeArgs[0].Equals(f.Type));
                    var depAmb = Ir.FindAmbient(amb.Dependencies[i]);
                    if (fieldSlot is null || depAmb is null)
                        continue;

                    if (f.Type.IsNullable)
                    {
                        CEmissionState.AppendLine(sb, indent, $"if (sh_s.vtable->{hasFieldM.MangledSlotName}(sh_s.data, {state.InternString(f.Name)})) {{");
                        CEmissionState.AppendLine(sb, indent + 1, $"{types.CType(fieldSlot.ReturnType)} sh_fr{i} = sh_s.vtable->{fieldSlot.MangledSlotName}(sh_s.data, {state.InternString(f.Name)}, {GetSingletonExpr(depAmb)});");
                        CEmissionState.AppendLine(sb, indent + 1, $"if (!sh_fr{i}.is_ok) {{");
                        EmitCleanupLocals(i, indent + 2);
                        CEmissionState.AppendLine(sb, indent + 2, $"return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, sh_fr{i}.error }};");
                        CEmissionState.AppendLine(sb, indent + 1, "}");
                        CEmissionState.AppendLine(sb, indent + 1, $"sh_fv{i} = sh_fr{i}.value;");
                        CEmissionState.AppendLine(sb, indent, "}");
                    }
                    else
                    {
                        CEmissionState.AppendLine(sb, indent, $"{types.CType(fieldSlot.ReturnType)} sh_fr{i} = sh_s.vtable->{fieldSlot.MangledSlotName}(sh_s.data, {state.InternString(f.Name)}, {GetSingletonExpr(depAmb)});");
                        CEmissionState.AppendLine(sb, indent, $"if (!sh_fr{i}.is_ok) {{");
                        EmitCleanupLocals(i, indent + 1);
                        CEmissionState.AppendLine(sb, indent + 1, $"return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, sh_fr{i}.error }};");
                        CEmissionState.AppendLine(sb, indent, "}");
                        CEmissionState.AppendLine(sb, indent, $"sh_fv{i} = sh_fr{i}.value;");
                    }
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
                return;
            }

            case IrCodecKind.List or IrCodecKind.Set when amb.ElementOrKeyType is not null && amb.DefaultCollectionImplKey is not null && amb.Dependencies.Count > 0:
            {
                string ifaceShort = amb.CodecKind == IrCodecKind.List ? "List" : "Set";
                string? beginSeq = decSlot("beginSeq");
                string? endSeq = decSlot("endSeq");
                string? seqDecKey = Symbols.FindBuiltinInterfaceKey("SeqDecoder");
                string? colKey = Symbols.FindBuiltinInterfaceKey(ifaceShort);
                var seqDecDecl = seqDecKey is not null ? Ir.FindInterface(seqDecKey) : null;
                var hasNextM = seqDecDecl?.Methods.FirstOrDefault(m => m.MethodName == "hasNext");
                var elemType = amb.ElementOrKeyType;
                var nextSlot = seqDecDecl?.GenericSlots.FirstOrDefault(s =>
                    s.MethodName == "next" && s.MethodTypeArgs.Count == 1 && s.MethodTypeArgs[0].Equals(elemType));
                var elemAmb = Ir.FindAmbient(amb.Dependencies[0]);
                var colImpl = Ir.FindImpl(new IrImplType(amb.DefaultCollectionImplKey, [elemType], "").CanonicalKey);
                var addM = colImpl?.Methods.FirstOrDefault(m => m.MethodName == "add");
                if (beginSeq is null || endSeq is null || seqDecDecl is null || hasNextM is null || nextSlot is null || elemAmb is null || colImpl is null || addM is null || colKey is null)
                {
                    CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(resType)};");
                    return;
                }

                var seqType = IrTypeConverter.MakeInterface(seqDecKey!, []);
                var colIfaceType = IrTypeConverter.MakeInterface(colKey, [elemType]);
                string ctorCall = EmitCollectionCtorCall(colImpl, amb);
                CEmissionState.AppendLine(sb, indent, $"{types.CType(decDecl.Methods.First(m => m.MethodName == "beginSeq").ReturnType)} sh_sr = ({sourceExpr}).vtable->{beginSeq}(({sourceExpr}).data);");
                CEmissionState.AppendLine(sb, indent, $"if (!sh_sr.is_ok) return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, sh_sr.error }};");
                CEmissionState.AppendLine(sb, indent, $"{types.CType(seqType)} sh_seq = sh_sr.value;");
                CEmissionState.AppendLine(sb, indent, $"{colImpl.MangledName}* sh_col = {ctorCall};");
                CEmissionState.AppendLine(sb, indent, $"while (sh_seq.vtable->{hasNextM.MangledSlotName}(sh_seq.data)) {{");
                CEmissionState.AppendLine(sb, indent + 1, $"{types.CType(nextSlot.ReturnType)} sh_ir = sh_seq.vtable->{nextSlot.MangledSlotName}(sh_seq.data, {GetSingletonExpr(elemAmb)});");
                CEmissionState.AppendLine(sb, indent + 1, "if (!sh_ir.is_ok) {");
                CEmissionState.AppendLine(sb, indent + 2, "SHARD_RELEASE(sh_col);");
                types.EmitReleaseStmt(sb, "sh_seq", seqType, indent + 2);
                CEmissionState.AppendLine(sb, indent + 2, $"return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, sh_ir.error }};");
                CEmissionState.AppendLine(sb, indent + 1, "}");
                CEmissionState.AppendLine(sb, indent + 1, $"{addM.MangledName}(sh_col, sh_ir.value);");
                types.EmitReleaseStmt(sb, "sh_ir.value", elemType, indent + 1);
                CEmissionState.AppendLine(sb, indent, "}");
                CEmissionState.AppendLine(sb, indent, $"{types.CType(decDecl.Methods.First(m => m.MethodName == "endSeq").ReturnType)} sh_er = ({sourceExpr}).vtable->{endSeq}(({sourceExpr}).data, sh_seq);");
                types.EmitReleaseStmt(sb, "sh_seq", seqType, indent);
                CEmissionState.AppendLine(sb, indent, "if (!sh_er.is_ok) {");
                CEmissionState.AppendLine(sb, indent + 1, "SHARD_RELEASE(sh_col);");
                CEmissionState.AppendLine(sb, indent + 1, $"return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, sh_er.error }};");
                CEmissionState.AppendLine(sb, indent, "}");
                string vtExpr = types.GetImplVTableCastExpr(new IrImplType(colImpl.ImplKey, colImpl.TypeArgs, colImpl.MangledName), colIfaceType);
                CEmissionState.AppendLine(sb, indent, $"return ({resCType}){{ true, (({colIfaceType.MangledName}){{ (void*)sh_col, {vtExpr} }}), {types.ZeroExpr(resType.ErrorType)} }};");
                return;
            }

            case IrCodecKind.Map when amb.ElementOrKeyType is not null && amb.ValueType is not null && amb.DefaultCollectionImplKey is not null && amb.Dependencies.Count >= 2:
            {
                string? beginMap = decSlot("beginMap");
                string? endMap = decSlot("endMap");
                string? mapDecKey = Symbols.FindBuiltinInterfaceKey("MapDecoder");
                string? mapKey = Symbols.FindBuiltinInterfaceKey("Map");
                var mapDecDecl = mapDecKey is not null ? Ir.FindInterface(mapDecKey) : null;
                var hasNextM = mapDecDecl?.Methods.FirstOrDefault(m => m.MethodName == "hasNext");
                var kType = amb.ElementOrKeyType;
                var vType = amb.ValueType;
                var nkSlot = mapDecDecl?.GenericSlots.FirstOrDefault(s =>
                    s.MethodName == "nextKey" && s.MethodTypeArgs.Count == 1 && s.MethodTypeArgs[0].Equals(kType));
                var nvSlot = mapDecDecl?.GenericSlots.FirstOrDefault(s =>
                    s.MethodName == "nextValue" && s.MethodTypeArgs.Count == 1 && s.MethodTypeArgs[0].Equals(vType));
                var kAmb = Ir.FindAmbient(amb.Dependencies[0]);
                var vAmb = Ir.FindAmbient(amb.Dependencies[1]);
                var colImpl = Ir.FindImpl(new IrImplType(amb.DefaultCollectionImplKey, [kType, vType], "").CanonicalKey);
                var setM = colImpl?.Methods.FirstOrDefault(m => m.MethodName == "set");
                if (beginMap is null || endMap is null || mapDecDecl is null || hasNextM is null || nkSlot is null || nvSlot is null || kAmb is null || vAmb is null || colImpl is null || setM is null || mapKey is null)
                {
                    CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(resType)};");
                    return;
                }

                var mdType = IrTypeConverter.MakeInterface(mapDecKey!, []);
                var colIfaceType = IrTypeConverter.MakeInterface(mapKey, [kType, vType]);
                string ctorCall = EmitCollectionCtorCall(colImpl, amb);
                CEmissionState.AppendLine(sb, indent, $"{types.CType(decDecl.Methods.First(m => m.MethodName == "beginMap").ReturnType)} sh_mr = ({sourceExpr}).vtable->{beginMap}(({sourceExpr}).data);");
                CEmissionState.AppendLine(sb, indent, $"if (!sh_mr.is_ok) return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, sh_mr.error }};");
                CEmissionState.AppendLine(sb, indent, $"{types.CType(mdType)} sh_map = sh_mr.value;");
                CEmissionState.AppendLine(sb, indent, $"{colImpl.MangledName}* sh_col = {ctorCall};");
                CEmissionState.AppendLine(sb, indent, $"while (sh_map.vtable->{hasNextM.MangledSlotName}(sh_map.data)) {{");
                CEmissionState.AppendLine(sb, indent + 1, $"{types.CType(nkSlot.ReturnType)} sh_kr = sh_map.vtable->{nkSlot.MangledSlotName}(sh_map.data, {GetSingletonExpr(kAmb)});");
                CEmissionState.AppendLine(sb, indent + 1, "if (!sh_kr.is_ok) {");
                CEmissionState.AppendLine(sb, indent + 2, "SHARD_RELEASE(sh_col);");
                types.EmitReleaseStmt(sb, "sh_map", mdType, indent + 2);
                CEmissionState.AppendLine(sb, indent + 2, $"return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, sh_kr.error }};");
                CEmissionState.AppendLine(sb, indent + 1, "}");
                CEmissionState.AppendLine(sb, indent + 1, $"{types.CType(nvSlot.ReturnType)} sh_vr = sh_map.vtable->{nvSlot.MangledSlotName}(sh_map.data, {GetSingletonExpr(vAmb)});");
                CEmissionState.AppendLine(sb, indent + 1, "if (!sh_vr.is_ok) {");
                types.EmitReleaseStmt(sb, "sh_kr.value", kType, indent + 2);
                CEmissionState.AppendLine(sb, indent + 2, "SHARD_RELEASE(sh_col);");
                types.EmitReleaseStmt(sb, "sh_map", mdType, indent + 2);
                CEmissionState.AppendLine(sb, indent + 2, $"return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, sh_vr.error }};");
                CEmissionState.AppendLine(sb, indent + 1, "}");
                CEmissionState.AppendLine(sb, indent + 1, $"{setM.MangledName}(sh_col, sh_kr.value, sh_vr.value);");
                types.EmitReleaseStmt(sb, "sh_kr.value", kType, indent + 1);
                types.EmitReleaseStmt(sb, "sh_vr.value", vType, indent + 1);
                CEmissionState.AppendLine(sb, indent, "}");
                CEmissionState.AppendLine(sb, indent, $"{types.CType(decDecl.Methods.First(m => m.MethodName == "endMap").ReturnType)} sh_er = ({sourceExpr}).vtable->{endMap}(({sourceExpr}).data, sh_map);");
                types.EmitReleaseStmt(sb, "sh_map", mdType, indent);
                CEmissionState.AppendLine(sb, indent, "if (!sh_er.is_ok) {");
                CEmissionState.AppendLine(sb, indent + 1, "SHARD_RELEASE(sh_col);");
                CEmissionState.AppendLine(sb, indent + 1, $"return ({resCType}){{ false, {types.ZeroExpr(resType.ValueType)}, sh_er.error }};");
                CEmissionState.AppendLine(sb, indent, "}");
                string vtExpr = types.GetImplVTableCastExpr(new IrImplType(colImpl.ImplKey, colImpl.TypeArgs, colImpl.MangledName), colIfaceType);
                CEmissionState.AppendLine(sb, indent, $"return ({resCType}){{ true, (({colIfaceType.MangledName}){{ (void*)sh_col, {vtExpr} }}), {types.ZeroExpr(resType.ErrorType)} }};");
                return;
            }

            default:
                CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(resType)};");
                return;
        }
    }

    private string EmitCollectionCtorCall(IrImplDecl colImpl, IrAmbientDecl amb)
    {
        var args = new List<string>();
        foreach (var cap in colImpl.UsesCaps)
        {
            if (Ir.FindAmbient(cap.CapabilityKey) is { } capAmb)
                args.Add(GetSingletonExpr(capAmb));
            else if (amb.Dependencies.Select(k => Ir.FindAmbient(k)).FirstOrDefault(a => a is not null && a.InterfaceType.CanonicalKey == cap.InterfaceType.CanonicalKey) is { } depAmb)
                args.Add(GetSingletonExpr(depAmb));
            else
                args.Add(types.ZeroExpr(cap.InterfaceType));
        }
        return $"{colImpl.MangledName}_new({string.Join(", ", args)})";
    }

    private IrType FindMapEntryType(IrType keyType, IrType valType)
    {
        string entryKey = Symbols.DataTypes.Keys.FirstOrDefault(k => ModulePathHelper.ShortName(k) == "MapEntry") ?? "MapEntry";
        return IrTypeConverter.MakeData(entryKey, [keyType, valType]);
    }
}
