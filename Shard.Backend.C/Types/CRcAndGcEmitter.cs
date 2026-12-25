using System.Text;
using Shard.Backend.C.Ir;

namespace Shard.Backend.C.Types;

/// <summary>
/// Emits RC <c>retain</c>/<c>release</c>, Bacon–Rajan cycle-collector <c>trace_fn</c>/<c>drop_fn</c>,
/// and <c>ShardTypeInfo</c> metadata definitions.
/// </summary>
internal sealed class CRcAndGcEmitter(CEmissionState state, CTypeEmitter types)
{
    private IrProgram Ir => state.Ir;

    public void EmitRetainStmt(StringBuilder sb, string expr, IrType type, int indent) =>
        EmitRetainOrRelease(sb, expr, type, isRetain: true, releaseChildren: true, indent);

    public void EmitReleaseStmt(StringBuilder sb, string expr, IrType type, int indent, bool releaseChildren = true) =>
        EmitRetainOrRelease(sb, expr, type, isRetain: false, releaseChildren, indent);

    private void EmitRetainOrRelease(StringBuilder sb, string expr, IrType type, bool isRetain, bool releaseChildren, int indent)
    {
        if (!type.ContainsRef)
            return;
        string strOp = isRetain ? "shard_str_retain" : "shard_str_release";
        string rcOp = isRetain ? "SHARD_RETAIN" : "SHARD_RELEASE";

        switch (type)
        {
            case IrStringType:
                CEmissionState.AppendLine(sb, indent, $"{strOp}({expr});");
                break;
            case IrDataType or IrImplType or IrRawArrayType:
            case IrUnionType { IsHeap: true }:
            case IrFunctionType { IsScoped: false }:
                if (isRetain || releaseChildren)
                {
                    string op = !isRetain && state.Modular?.IsLocallyGreen(type) == true
                        ? "SHARD_RELEASE_GREEN"
                        : rcOp;
                    CEmissionState.AppendLine(sb, indent, $"{op}({expr});");
                }
                break;
            case IrUnionType { IsHeap: false } flatU:
                if (Ir.FindUnion(flatU.CanonicalKey) is { HasRefFields: true } uDecl)
                    EmitTaggedVariantRc(sb, expr, uDecl.Variants, isRetain, releaseChildren, indent);
                break;
            case IrInterfaceType:
                if (isRetain || releaseChildren)
                    CEmissionState.AppendLine(sb, indent, $"{rcOp}(({expr}).data);");
                break;
            case IrOptionType { IsBareNullableRef: true } opt:
                EmitRetainOrRelease(sb, expr, opt.InnerType, isRetain, releaseChildren, indent);
                break;
            case IrOptionType { IsBareNullableRef: false } opt when opt.InnerType.ContainsRef:
                CEmissionState.AppendLine(sb, indent, $"if (({expr}).has_value) {{");
                EmitRetainOrRelease(sb, $"({expr}).value", opt.InnerType, isRetain, releaseChildren, indent + 1);
                CEmissionState.AppendLine(sb, indent, "}");
                break;
            case IrResultType res:
                EmitResultRc(sb, expr, res, isRetain, releaseChildren, indent);
                break;
            case IrErrorFamilyType err:
                if (Ir.FindError(err.BaseCanonicalKey) is { HasRefFields: true } errDecl)
                    EmitTaggedVariantRc(sb, expr, errDecl.Variants, isRetain, releaseChildren, indent);
                break;
        }
    }

    private void EmitResultRc(StringBuilder sb, string expr, IrResultType res, bool isRetain, bool releaseChildren, int indent)
    {
        bool valRef = res.ValueType.ContainsRef;
        bool errRef = res.ErrorType.ContainsRef;
        if (valRef && errRef)
        {
            CEmissionState.AppendLine(sb, indent, $"if (({expr}).is_ok) {{");
            EmitRetainOrRelease(sb, $"({expr}).value", res.ValueType, isRetain, releaseChildren, indent + 1);
            CEmissionState.AppendLine(sb, indent, "} else {");
            EmitRetainOrRelease(sb, $"({expr}).error", res.ErrorType, isRetain, releaseChildren, indent + 1);
            CEmissionState.AppendLine(sb, indent, "}");
        }
        else if (valRef)
        {
            CEmissionState.AppendLine(sb, indent, $"if (({expr}).is_ok) {{");
            EmitRetainOrRelease(sb, $"({expr}).value", res.ValueType, isRetain, releaseChildren, indent + 1);
            CEmissionState.AppendLine(sb, indent, "}");
        }
        else if (errRef)
        {
            CEmissionState.AppendLine(sb, indent, $"if (!({expr}).is_ok) {{");
            EmitRetainOrRelease(sb, $"({expr}).error", res.ErrorType, isRetain, releaseChildren, indent + 1);
            CEmissionState.AppendLine(sb, indent, "}");
        }
    }

    private void EmitTaggedVariantRc(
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
        EmitVariantSwitch(sb, expr, refVariants, f => f.Type.ContainsRef,
            (fExpr, fType, ind) => EmitRetainOrRelease(sb, fExpr, fType, isRetain, releaseChildren, ind), indent);
    }

    public void EmitTraceFieldStmt(StringBuilder sb, string expr, IrType type, int indent)
    {
        if (!type.ContainsRef || type is IrStringType)
            return;

        switch (type)
        {
            case IrDataType or IrImplType or IrRawArrayType or IrUnionType { IsHeap: true } or IrFunctionType { IsScoped: false }:
                CEmissionState.AppendLine(sb, indent, $"visit((ShardRcHeader*)({expr}), stack);");
                break;
            case IrUnionType { IsHeap: false } flatU:
                if (Ir.FindUnion(flatU.CanonicalKey) is { HasRefFields: true } uDecl)
                    EmitVariantSwitch(sb, expr, uDecl.Variants, f => ContainsNonStringRcRef(f.Type), EmitTraceFieldStmtAction(sb), indent);
                break;
            case IrInterfaceType:
                CEmissionState.AppendLine(sb, indent, $"visit((ShardRcHeader*)(({expr}).data), stack);");
                break;
            case IrOptionType { IsBareNullableRef: true } opt:
                EmitTraceFieldStmt(sb, expr, opt.InnerType, indent);
                break;
            case IrOptionType { IsBareNullableRef: false } opt when ContainsNonStringRcRef(opt.InnerType):
                CEmissionState.AppendLine(sb, indent, $"if (({expr}).has_value) {{");
                EmitTraceFieldStmt(sb, $"({expr}).value", opt.InnerType, indent + 1);
                CEmissionState.AppendLine(sb, indent, "}");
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
                if (Ir.FindError(errType.BaseCanonicalKey) is { HasRefFields: true } errDecl)
                    EmitVariantSwitch(sb, expr, errDecl.Variants, f => ContainsNonStringRcRef(f.Type), EmitTraceFieldStmtAction(sb), indent);
                break;
        }
    }

    private Action<string, IrType, int> EmitTraceFieldStmtAction(StringBuilder sb) =>
        (fExpr, fType, ind) => EmitTraceFieldStmt(sb, fExpr, fType, ind);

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

    public void EmitTypeInfoAndTraceDrop(StringBuilder sb)
    {
        sb.AppendLine("/* === ShardTypeInfo + trace_fn / drop_fn === */");
        foreach (var d in Ir.DataTypes) EmitTraceDropForward(sb, d.MangledName, d.IsCyclic);
        foreach (var u in Ir.Unions.Where(u => u.IsHeap)) EmitTraceDropForward(sb, u.MangledName, u.IsCyclic);
        foreach (var arr in Ir.RawArrays) EmitTraceDropForward(sb, arr.MangledName, Ir.IsCyclic(arr.MangledName));
        foreach (var im in Ir.Implementations.Where(i => !(i.IsScoped && i.IsAnonymous))) EmitTraceDropForward(sb, im.MangledName, im.IsCyclic);
        foreach (var lam in Ir.Lambdas.Where(l => !l.IsScoped)) EmitTraceDropForward(sb, lam.MangledName, lam.IsCyclic);
        sb.AppendLine();

        foreach (var d in Ir.DataTypes)
            EmitFieldListTypeInfo(sb, d.MangledName, d.DisplayName, d.IsCyclic, d.Fields.Select(f => (f.MangledName, f.Type)).ToList());

        foreach (var u in Ir.Unions.Where(u => u.IsHeap))
            EmitUnionTypeInfo(sb, u);

        foreach (var arr in Ir.RawArrays)
            EmitRawArrayTypeInfo(sb, arr);

        foreach (var im in Ir.Implementations.Where(i => !(i.IsScoped && i.IsAnonymous)))
            EmitFieldListTypeInfo(sb, im.MangledName, im.DisplayName, im.IsCyclic, CollectImplGcFields(im));

        foreach (var lam in Ir.Lambdas.Where(l => !l.IsScoped))
            EmitFieldListTypeInfo(sb, lam.MangledName, lam.MangledName, lam.IsCyclic, lam.CapturedVars.Where(c => !c.ByRef).Select(c => (c.FieldName, c.Type)).ToList());

        sb.AppendLine();
    }

    private void EmitFieldListTypeInfo(StringBuilder sb, string mangledName, string displayName, bool isCyclic, List<(string Name, IrType Type)> fields)
    {
        if (isCyclic)
        {
            sb.AppendLine($"void {types.TraceFnName(mangledName)}(ShardRcHeader* sh_obj, ShardVisitFn visit, ShardObjStack* stack) {{");
            sb.AppendLine($"    {mangledName}* self = ({mangledName}*)sh_obj;");
            var traceFields = fields.Where(f => ContainsNonStringRcRef(f.Type)).ToList();
            if (traceFields.Count == 0)
                sb.AppendLine("    (void)self; (void)visit; (void)stack;");
            else
                foreach (var (name, type) in traceFields) EmitTraceFieldStmt(sb, $"self->{name}", type, 1);
            sb.AppendLine("}");
        }

        sb.AppendLine($"void {types.DropFnName(mangledName)}(ShardRcHeader* sh_obj, bool release_children) {{");
        sb.AppendLine($"    {mangledName}* self = ({mangledName}*)sh_obj;");
        var dropFields = fields.Where(f => f.Type.ContainsRef).ToList();
        sb.AppendLine(dropFields.Count == 0 ? "    (void)self; (void)release_children;" : "    (void)release_children;");
        foreach (var (name, type) in dropFields)
            EmitDropFieldStmt(sb, $"self->{name}", type, 1);
        sb.AppendLine("}");
        EmitTypeInfoDef(sb, mangledName, displayName, isCyclic);
    }

    private void EmitUnionTypeInfo(StringBuilder sb, IrUnionDecl u)
    {
        if (u.IsCyclic)
        {
            sb.AppendLine($"void {types.TraceFnName(u.MangledName)}(ShardRcHeader* sh_obj, ShardVisitFn visit, ShardObjStack* stack) {{");
            sb.AppendLine($"    {u.MangledName}* self = ({u.MangledName}*)sh_obj;");
            if (!EmitVariantSwitch(sb, "(*self)", u.Variants, f => ContainsNonStringRcRef(f.Type), EmitTraceFieldStmtAction(sb), 1))
                sb.AppendLine("    (void)self; (void)visit; (void)stack;");
            sb.AppendLine("}");
        }

        sb.AppendLine($"void {types.DropFnName(u.MangledName)}(ShardRcHeader* sh_obj, bool release_children) {{");
        sb.AppendLine($"    {u.MangledName}* self = ({u.MangledName}*)sh_obj;");
        bool any = EmitVariantSwitch(sb, "(*self)", u.Variants, f => f.Type.ContainsRef,
            (fExpr, fType, ind) => EmitDropFieldStmt(sb, fExpr, fType, ind), 1);
        sb.AppendLine(any ? "    (void)release_children;" : "    (void)self; (void)release_children;");
        sb.AppendLine("}");
        EmitTypeInfoDef(sb, u.MangledName, u.DisplayName, u.IsCyclic);
    }

    private void EmitRawArrayTypeInfo(StringBuilder sb, IrRawArrayType arr)
    {
        bool isCyclic = Ir.IsCyclic(arr.MangledName);
        if (isCyclic)
        {
            sb.AppendLine($"void {types.TraceFnName(arr.MangledName)}(ShardRcHeader* sh_obj, ShardVisitFn visit, ShardObjStack* stack) {{");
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

        sb.AppendLine($"void {types.DropFnName(arr.MangledName)}(ShardRcHeader* sh_obj, bool release_children) {{");
        sb.AppendLine($"    {arr.MangledName}* self = ({arr.MangledName}*)sh_obj;");
        if (arr.ElementType.ContainsRef)
        {
            sb.AppendLine("    for (int64_t sh_i = 0; sh_i < self->length; sh_i++) {");
            EmitDropFieldStmt(sb, "self->data[sh_i]", arr.ElementType, 2);
            sb.AppendLine("    }");
        }
        else
        {
            sb.AppendLine("    (void)self;");
        }
        sb.AppendLine("    (void)release_children;");
        sb.AppendLine("}");
        EmitTypeInfoDef(sb, arr.MangledName, arr.DisplayName, isCyclic);
    }

    private void EmitDropFieldStmt(StringBuilder sb, string fieldExpr, IrType type, int indent)
    {
        if (!type.ContainsRef)
            return;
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
            if (Ir.FindError(err.BaseCanonicalKey) is { HasRefFields: true } errDecl)
                EmitVariantSwitch(sb, fieldExpr, errDecl.Variants, f => f.Type.ContainsRef,
                    (fExpr, fType, ind) => EmitDropFieldStmt(sb, fExpr, fType, ind), indent);
            return;
        }

        CEmissionState.AppendLine(sb, indent, "if (release_children) {");
        EmitReleaseStmt(sb, fieldExpr, type, indent + 1, releaseChildren: true);
        CEmissionState.AppendLine(sb, indent, "}");
        CEmissionState.AppendLine(sb, indent, $"{fieldExpr} = {types.ZeroExpr(type)};");
    }

    private static bool EmitVariantSwitch(
        StringBuilder sb,
        string expr,
        IReadOnlyList<IrErrorVariant> variants,
        Func<IrField, bool> includeField,
        Action<string, IrType, int> emitField,
        int indent)
    {
        var matching = variants.Where(v => v.Fields.Any(includeField)).ToList();
        if (matching.Count == 0)
            return false;

        string targetPrefix = expr == "(*self)" ? "self->" : $"({expr}).";
        CEmissionState.AppendLine(sb, indent, $"switch ({targetPrefix}tag) {{");
        foreach (var v in matching)
        {
            CEmissionState.AppendLine(sb, indent + 1, $"case {v.Tag}: {{");
            foreach (var f in v.Fields.Where(includeField))
                emitField($"{targetPrefix}u.{v.MangledName}.{f.MangledName}", f.Type, indent + 2);
            CEmissionState.AppendLine(sb, indent + 2, "break;");
            CEmissionState.AppendLine(sb, indent + 1, "}");
        }
        CEmissionState.AppendLine(sb, indent + 1, "default: break;");
        CEmissionState.AppendLine(sb, indent, "}");
        return true;
    }

    private static List<(string Name, IrType Type)> CollectImplGcFields(IrImplDecl im)
    {
        var list = new List<(string, IrType)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cap in im.UsesCaps)
            if (seen.Add(cap.MangledName)) list.Add((cap.MangledName, cap.InterfaceType));
        foreach (var cv in im.CapturedVars.Where(c => !c.ByRef))
            if (seen.Add(cv.FieldName)) list.Add((cv.FieldName, cv.Type));
        foreach (var del in im.Delegates)
        {
            if (del.InterfaceType is null) continue;
            string delField = del.IsDelegateAll ? "sh_delegate" : $"sh_del_{IrMangler.MangleSegment(del.InterfaceType.CanonicalKey)}";
            if (seen.Add(delField)) list.Add((delField, del.InterfaceType));
        }
        foreach (var f in im.Fields.Where(f => !f.IsScopedField))
            if (seen.Add(f.MangledName)) list.Add((f.MangledName, f.Type));
        return list;
    }

    private void EmitTraceDropForward(StringBuilder sb, string mangledName, bool isCyclic)
    {
        if (isCyclic)
            sb.AppendLine($"void {types.TraceFnName(mangledName)}(ShardRcHeader* obj, ShardVisitFn visit, ShardObjStack* stack);");
        sb.AppendLine($"void {types.DropFnName(mangledName)}(ShardRcHeader* obj, bool release_children);");
    }

    private void EmitTypeInfoDef(StringBuilder sb, string mangledName, string displayName, bool isCyclic)
    {
        if (state.Modular?.IsModule == true)
        {
            sb.AppendLine($"extern const ShardTypeInfo {types.TypeInfoName(mangledName)};");
            return;
        }
        string traceRef = isCyclic ? types.TraceFnName(mangledName) : "NULL";
        sb.AppendLine($"const ShardTypeInfo {types.TypeInfoName(mangledName)} = {{ \"{IrMangler.EscapeCString(displayName)}\", {(isCyclic ? "1u" : "0u")}, {traceRef}, {types.DropFnName(mangledName)} }};");
    }

    public void EmitModularExternalTypeInfoDef(StringBuilder sb, string mangledName, string displayName, bool isCyclic, bool hasExternalTrace)
    {
        if (isCyclic && hasExternalTrace)
            sb.AppendLine($"extern void {types.TraceFnName(mangledName)}(ShardRcHeader* obj, ShardVisitFn visit, ShardObjStack* stack);");
        sb.AppendLine($"extern void {types.DropFnName(mangledName)}(ShardRcHeader* obj, bool release_children);");
        string traceRef = isCyclic && hasExternalTrace ? types.TraceFnName(mangledName) : "NULL";
        sb.AppendLine($"const ShardTypeInfo {types.TypeInfoName(mangledName)} = {{ \"{IrMangler.EscapeCString(displayName)}\", {(isCyclic ? "1u" : "0u")}, {traceRef}, {types.DropFnName(mangledName)} }};");
    }

    public void EmitModularOwnedTraceDrop(
        StringBuilder sb,
        string mangledName,
        bool emitTrace,
        List<(string Name, IrType Type)> fields)
    {
        if (emitTrace)
        {
            sb.AppendLine($"void {types.TraceFnName(mangledName)}(ShardRcHeader* sh_obj, ShardVisitFn visit, ShardObjStack* stack) {{");
            sb.AppendLine($"    {mangledName}* self = ({mangledName}*)sh_obj;");
            var traceFields = fields.Where(f => ContainsNonStringRcRef(f.Type)).ToList();
            if (traceFields.Count == 0)
                sb.AppendLine("    (void)self; (void)visit; (void)stack;");
            else
                foreach (var (name, type) in traceFields) EmitTraceFieldStmt(sb, $"self->{name}", type, 1);
            sb.AppendLine("}");
            state.Modular?.EmittedTraceTypes.Add(mangledName);
        }

        sb.AppendLine($"void {types.DropFnName(mangledName)}(ShardRcHeader* sh_obj, bool release_children) {{");
        sb.AppendLine($"    {mangledName}* self = ({mangledName}*)sh_obj;");
        var dropFields = fields.Where(f => f.Type.ContainsRef).ToList();
        sb.AppendLine(dropFields.Count == 0 ? "    (void)self; (void)release_children;" : "    (void)release_children;");
        foreach (var (name, type) in dropFields)
            EmitDropFieldStmt(sb, $"self->{name}", type, 1);
        sb.AppendLine("}");
        state.Modular?.EmittedDropTypes.Add(mangledName);
    }

    public void EmitModularUnionTraceDrop(StringBuilder sb, IrUnionDecl u, bool emitTrace)
    {
        if (emitTrace)
        {
            sb.AppendLine($"void {types.TraceFnName(u.MangledName)}(ShardRcHeader* sh_obj, ShardVisitFn visit, ShardObjStack* stack) {{");
            sb.AppendLine($"    {u.MangledName}* self = ({u.MangledName}*)sh_obj;");
            if (!EmitVariantSwitch(sb, "(*self)", u.Variants, f => ContainsNonStringRcRef(f.Type), EmitTraceFieldStmtAction(sb), 1))
                sb.AppendLine("    (void)self; (void)visit; (void)stack;");
            sb.AppendLine("}");
            state.Modular?.EmittedTraceTypes.Add(u.MangledName);
        }

        sb.AppendLine($"void {types.DropFnName(u.MangledName)}(ShardRcHeader* sh_obj, bool release_children) {{");
        sb.AppendLine($"    {u.MangledName}* self = ({u.MangledName}*)sh_obj;");
        bool any = EmitVariantSwitch(sb, "(*self)", u.Variants, f => f.Type.ContainsRef,
            (fExpr, fType, ind) => EmitDropFieldStmt(sb, fExpr, fType, ind), 1);
        sb.AppendLine(any ? "    (void)release_children;" : "    (void)self; (void)release_children;");
        sb.AppendLine("}");
        state.Modular?.EmittedDropTypes.Add(u.MangledName);
    }

    internal static List<(string Name, IrType Type)> GetImplGcFields(IrImplDecl im) => CollectImplGcFields(im);
}
