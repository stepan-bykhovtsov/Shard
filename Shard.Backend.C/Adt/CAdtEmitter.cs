using System.Text;
using Shard.Backend.C.Ir;
using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C.Adt;

internal sealed class CAdtEmitter(
    CEmissionState state,
    CTypeEmitter types,
    CAmbientEmitter ambients,
    CCallEmitter calls)
{
    public CExpressionEmitter ExprEmitter { get; set; } = null!;

    private IrProgram Ir => state.Ir;
    private ISymbolTable Symbols => state.Symbols;

    public void EmitEnumHelpers(StringBuilder sb)
    {
        if (Ir.Enums.Count == 0)
            return;

        sb.AppendLine("/* === Enum helpers === */");
        foreach (var en in Ir.Enums)
        {
            string ct = types.CType(en.EnumType);
            string m = en.MangledName;

            // ordinal
            if (!en.EnumType.IsStringEnum && en.ValueType is not null)
            {
                sb.AppendLine($"static inline int64_t {m}_ordinal({ct} sh_v) {{");
                sb.AppendLine("    switch (sh_v) {");
                foreach (var (name, ord, valExpr) in en.Variants)
                    sb.AppendLine($"        case {FormatEnumConst(en, valExpr!)}: return INT64_C({ord});");
                sb.AppendLine("        default: return INT64_C(-1);");
                sb.AppendLine("    }");
                sb.AppendLine("}");
            }
            else
            {
                sb.AppendLine($"static inline int64_t {m}_ordinal({ct} sh_v) {{ return (int64_t)sh_v; }}");
            }

            // name (for Display and plain-enum Encode)
            sb.AppendLine($"static inline ShardString* {m}_name({ct} sh_v) {{");
            sb.AppendLine("    switch (sh_v) {");
            foreach (var (name, ord, valExpr) in en.Variants)
            {
                string caseVal = !en.EnumType.IsStringEnum && en.ValueType is not null
                    ? FormatEnumConst(en, valExpr!)
                    : ord.ToString();
                sb.AppendLine($"        case {caseVal}: return {state.InternString(name)};");
            }
            sb.AppendLine($"        default: return {state.InternString("")};");
            sb.AppendLine("    }");
            sb.AppendLine("}");

            // value (for typed enums)
            if (en.EnumType.IsStringEnum)
            {
                sb.AppendLine($"static inline ShardString* {m}_value({ct} sh_v) {{");
                sb.AppendLine("    switch (sh_v) {");
                foreach (var (_, ord, valExpr) in en.Variants)
                {
                    string strVal = (valExpr as StringLiteralExpr)?.Value ?? "";
                    sb.AppendLine($"        case {ord}: return {state.InternString(strVal)};");
                }
                sb.AppendLine($"        default: return {state.InternString("")};");
                sb.AppendLine("    }");
                sb.AppendLine("}");
            }

            // fromOrdinal
            var optIr = IrTypeConverter.MakeOption(en.EnumType);
            string optCt = types.CType(optIr);
            sb.AppendLine($"static inline {optCt} {m}_from_ordinal(int64_t sh_ord) {{");
            sb.AppendLine("    switch (sh_ord) {");
            foreach (var (_, ord, valExpr) in en.Variants)
            {
                string lit = FormatEnumVariantLiteral(en, ord, valExpr);
                sb.AppendLine($"        case INT64_C({ord}): return {types.FormatWrapOption(lit, optIr)};");
            }
            sb.AppendLine($"        default: return {types.NullExpr(optIr)};");
            sb.AppendLine("    }");
            sb.AppendLine("}");

            // fromValue
            if (en.ValueType is not null)
            {
                string vCt = types.CType(en.ValueType);
                sb.AppendLine($"static inline {optCt} {m}_from_value({vCt} sh_val) {{");
                if (en.EnumType.IsStringEnum)
                {
                    foreach (var (_, ord, valExpr) in en.Variants)
                    {
                        string strVal = (valExpr as StringLiteralExpr)?.Value ?? "";
                        sb.AppendLine($"    if (shard_str_eq(sh_val, {state.InternString(strVal)})) return {types.FormatWrapOption($"(({ct}){ord})", optIr)};");
                    }
                    sb.AppendLine($"    return {types.NullExpr(optIr)};");
                }
                else
                {
                    sb.AppendLine("    switch (sh_val) {");
                    foreach (var (_, ord, valExpr) in en.Variants)
                    {
                        string lit = FormatEnumVariantLiteral(en, ord, valExpr);
                        sb.AppendLine($"        case {lit}: return {types.FormatWrapOption(lit, optIr)};");
                    }
                    sb.AppendLine($"        default: return {types.NullExpr(optIr)};");
                    sb.AppendLine("    }");
                }
                sb.AppendLine("}");
            }

            // values() -> List<E> if List<E> was instantiated
            if (Symbols.FindBuiltinInterfaceKey("List") is { } listKey
                && Ir.FindInterface(IrTypeConverter.MakeInterface(listKey, [en.EnumType]).CanonicalKey) is { } listDecl
                && Ir.FindImplsForInterface(listDecl.CanonicalKey).FirstOrDefault(i => i.CtorParams.Count == 0 && !i.IsAnonymous) is { } arrayImpl)
            {
                var addSlot = listDecl.Methods.FirstOrDefault(m2 => m2.MethodName == "add");
                var listIr = IrTypeConverter.MakeInterface(listKey, [en.EnumType]);
                string listCt = types.CType(listIr);
                string vtName = types.GetImplVTableName(arrayImpl, listDecl);
                sb.AppendLine($"static inline {listCt} {m}_values(void) {{");
                sb.AppendLine($"    {arrayImpl.MangledName}* sh_arr = {arrayImpl.MangledName}_new();");
                sb.AppendLine($"    {listCt} sh_list = ({listCt}){{ (void*)sh_arr, &{vtName} }};");
                if (addSlot is not null)
                {
                    foreach (var (_, ord, valExpr) in en.Variants)
                    {
                        string lit = FormatEnumVariantLiteral(en, ord, valExpr);
                        sb.AppendLine($"    sh_list.vtable->{addSlot.MangledSlotName}(sh_list.data, {lit});");
                    }
                }
                sb.AppendLine("    return sh_list;");
                sb.AppendLine("}");
            }
            sb.AppendLine();
        }
    }

    public string FormatEnumConst(IrEnumDecl en, Expr valExpr) =>
        FormatScalarConst(valExpr, en.ValueType);

    internal static string FormatScalarConst(Expr valExpr, IrType? valueType)
    {
        if (valExpr is CharLiteralExpr ch)
            return CEmissionState.FormatCharLiteral(ch.Value);
        if (valExpr is IntLiteralExpr il && valueType is IrPrimitiveType pt)
            return CNumericEmitter.FormatIntLiteral(il, pt);
        if (valExpr is UnaryExpr { Operator: "-", Operand: IntLiteralExpr nl } && valueType is IrPrimitiveType npt)
            return CNumericEmitter.FormatNegatedIntLiteral(nl, npt);
        return "0";
    }

    private string FormatEnumVariantLiteral(IrEnumDecl en, int ord, Expr? valExpr) =>
        !en.EnumType.IsStringEnum && en.ValueType is not null
            ? FormatScalarConst(valExpr!, en.ValueType)
            : $"(({types.CType(en.EnumType)}){ord})";

    private string ResolveStaticTargetKey(StaticAccessExpr sa) =>
        Symbols.GetResolvedExprSymbol(sa.Target) ?? (sa.Target is IdentifierExpr id ? id.Name : "");

    private static IrGenericSlot? FindFieldSlot(IrInterfaceDecl ifaceDecl, IrType fieldType) =>
        ifaceDecl.GenericSlots.FirstOrDefault(s =>
            s.MethodName == "field" && s.MethodTypeArgs.Count == 1 && s.MethodTypeArgs[0].Equals(fieldType));

    public CExprResult? TryEmitEnumOrUnionStaticAccess(StaticAccessExpr sa, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        string targetKey = ResolveStaticTargetKey(sa);

        if (Ir.FindEnum(targetKey) is { } irEnum)
        {
            var variant = irEnum.Variants.FirstOrDefault(v => v.Name == sa.MemberName);
            if (variant.Name is not null)
            {
                string expr = !irEnum.EnumType.IsStringEnum && irEnum.ValueType is not null
                    ? FormatEnumConst(irEnum, variant.ValueExpr!)
                    : $"(({types.CType(irEnum.EnumType)}){variant.Ordinal})";
                return new CExprResult(expr, irEnum.EnumType, false);
            }
        }

        if (Symbols.GetExprType(sa) is ShardType.NamedType uShard && Symbols.Unions.ContainsKey(uShard.Name))
        {
            var uIr = IrTypeConverter.FromShardType(uShard, null, Symbols, defaultFunctionScoped: false) as IrUnionType;
            var uDecl = uIr is not null ? Ir.FindUnion(uIr.CanonicalKey) : null;
            var v = uDecl?.Variants.FirstOrDefault(x => x.Name == sa.MemberName);
            if (uIr is not null && uDecl is not null && v is not null)
                return EmitUnionUnitInitWithPreamble(uIr, uDecl, v, preamble, scope, fnState, indent);
        }

        return null;
    }

    public CExprResult EmitContextualVariant(
        ContextualVariantExpr cv,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        var semType = Symbols.GetExprType(cv);
        if (semType is ShardType.ErrorVariantType ev)
        {
            var errIr = IrTypeConverter.MakeError(ev.ErrorName, Symbols);
            var errDecl = Ir.FindError(errIr.BaseCanonicalKey);
            var variant = errDecl?.Variants.FirstOrDefault(v => v.Name == ev.VariantName);
            if (errDecl is not null && variant is not null)
            {
                string errVar = fnState.NextTemp("ev");
                CEmissionState.AppendLine(preamble, indent, $"{errIr.MangledName} {errVar} = {types.ZeroExpr(errIr)};");
                CEmissionState.AppendLine(preamble, indent, $"{errVar}.tag = {variant.Tag};");
                EmitVariantFieldInits(errVar, isPtr: false, variant, cv.PositionalArgs, cv.NamedFields, preamble, scope, fnState, indent);
                return new CExprResult(errVar, errIr, errIr.ContainsRef);
            }
        }

        var irType = calls.ResolveIrType(semType, scope, defaultFunctionScoped: false);
        if (irType is IrEnumType enIr && Ir.FindEnum(enIr.BaseCanonicalKey) is { } enDecl)
        {
            var variant = enDecl.Variants.FirstOrDefault(v => v.Name == cv.VariantName);
            if (variant.Name is not null)
            {
                string expr = !enDecl.EnumType.IsStringEnum && enDecl.ValueType is not null
                    ? FormatEnumConst(enDecl, variant.ValueExpr!)
                    : $"(({types.CType(enIr)}){variant.Ordinal})";
                return new CExprResult(expr, enIr, false);
            }
        }

        if (irType is IrUnionType uIr && Ir.FindUnion(uIr.CanonicalKey) is { } uDecl)
        {
            var variant = uDecl.Variants.FirstOrDefault(v => v.Name == cv.VariantName);
            if (variant is not null)
                return EmitUnionVariantInit(uIr, uDecl, variant, cv.PositionalArgs, cv.NamedFields, preamble, scope, fnState, indent);
        }

        return new CExprResult(types.ZeroExpr(irType), irType, false);
    }

    public CExprResult? TryEmitEnumOrUnionStaticCall(
        CallExpr call,
        StaticAccessExpr sa,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        string targetKey = ResolveStaticTargetKey(sa);

        if (Ir.FindEnum(targetKey) is { } enDecl)
        {
            if (sa.MemberName == "fromOrdinal")
            {
                var arg = ExprEmitter.EmitExpr(call.Arguments[0], preamble, scope, fnState, indent, IrType.Int64);
                var opt = IrTypeConverter.MakeOption(enDecl.EnumType);
                return new CExprResult($"{enDecl.MangledName}_from_ordinal({arg.Code})", opt, false);
            }
            if (sa.MemberName == "fromValue" && enDecl.ValueType is not null)
            {
                var arg = ExprEmitter.EmitExpr(call.Arguments[0], preamble, scope, fnState, indent, enDecl.ValueType);
                string argTmp = types.HoistToTemp(preamble, fnState, arg, indent);
                var opt = IrTypeConverter.MakeOption(enDecl.EnumType);
                string tmp = fnState.NextTemp("efv");
                CEmissionState.AppendLine(preamble, indent, $"{types.CType(opt)} {tmp} = {enDecl.MangledName}_from_value({argTmp});");
                if (arg.IsOwned && arg.Type.ContainsRef)
                    types.EmitReleaseStmt(preamble, argTmp, arg.Type, indent);
                return new CExprResult(tmp, opt, false);
            }
            if (sa.MemberName == "values" && Symbols.FindBuiltinInterfaceKey("List") is { } listKey)
            {
                var listIr = IrTypeConverter.MakeInterface(listKey, [enDecl.EnumType]);
                string tmp = fnState.NextTemp("evals");
                CEmissionState.AppendLine(preamble, indent, $"{types.CType(listIr)} {tmp} = {enDecl.MangledName}_values();");
                return new CExprResult(tmp, listIr, true);
            }
        }

        if (Symbols.GetExprType(call) is ShardType.NamedType uShard && Symbols.Unions.ContainsKey(uShard.Name))
        {
            var uIr = calls.ResolveIrType(uShard, scope, defaultFunctionScoped: false) as IrUnionType;
            var uDecl = uIr is not null ? Ir.FindUnion(uIr.CanonicalKey) : null;
            var variant = uDecl?.Variants.FirstOrDefault(v => v.Name == sa.MemberName);
            if (uIr is not null && uDecl is not null && variant is not null)
                return EmitUnionVariantInit(uIr, uDecl, variant, call.Arguments, null, preamble, scope, fnState, indent);
        }

        return null;
    }

    public CExprResult? TryEmitUnionStructInit(
        TypedObjectInitExpr init,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        if (init.TypeTarget is not StaticAccessExpr sa)
            return null;
        if (Symbols.GetExprType(init) is not ShardType.NamedType uShard || !Symbols.Unions.ContainsKey(uShard.Name))
            return null;

        var uIr = calls.ResolveIrType(uShard, scope, defaultFunctionScoped: false) as IrUnionType;
        var uDecl = uIr is not null ? Ir.FindUnion(uIr.CanonicalKey) : null;
        var variant = uDecl?.Variants.FirstOrDefault(v => v.Name == sa.MemberName);
        if (uIr is null || uDecl is null || variant is null)
            return null;

        return EmitUnionVariantInit(uIr, uDecl, variant, null, init.Fields, preamble, scope, fnState, indent);
    }

    private CExprResult EmitUnionUnitInit(IrUnionType uIr, IrUnionDecl uDecl, IrErrorVariant v)
    {
        if (!uIr.IsHeap)
            return new CExprResult($"(({uIr.MangledName}){{ .tag = {v.Tag} }})", uIr, false);

        throw new InvalidOperationException("Heap union unit variant requires preamble; call EmitUnionVariantInit.");
    }

    public CExprResult EmitUnionUnitInitWithPreamble(IrUnionType uIr, IrUnionDecl uDecl, IrErrorVariant v, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent) =>
        uIr.IsHeap
            ? EmitUnionVariantInit(uIr, uDecl, v, null, null, preamble, scope, fnState, indent)
            : new CExprResult($"(({uIr.MangledName}){{ .tag = {v.Tag} }})", uIr, false);

    public CExprResult EmitUnionVariantInit(
        IrUnionType uIr,
        IrUnionDecl uDecl,
        IrErrorVariant v,
        IReadOnlyList<Expr>? posArgs,
        IReadOnlyList<(string Field, Expr Value)>? namedFields,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        string tmp = fnState.NextTemp("uv");
        if (uIr.IsHeap)
        {
            CEmissionState.AppendLine(preamble, indent, $"{uIr.MangledName}* {tmp} = SHARD_ALLOC({uIr.MangledName}, &{types.TypeInfoName(uIr.MangledName)});");
            CEmissionState.AppendLine(preamble, indent, $"{tmp}->tag = {v.Tag};");
            EmitVariantFieldInits(tmp, isPtr: true, v, posArgs, namedFields, preamble, scope, fnState, indent);
            return new CExprResult(tmp, uIr, true);
        }

        CEmissionState.AppendLine(preamble, indent, $"{uIr.MangledName} {tmp} = {{ 0 }};");
        CEmissionState.AppendLine(preamble, indent, $"{tmp}.tag = {v.Tag};");
        EmitVariantFieldInits(tmp, isPtr: false, v, posArgs, namedFields, preamble, scope, fnState, indent);
        return new CExprResult(tmp, uIr, uIr.ContainsRef);
    }

    private void EmitVariantFieldInits(
        string varName,
        bool isPtr,
        IrErrorVariant variant,
        IReadOnlyList<Expr>? posArgs,
        IReadOnlyList<(string Field, Expr Value)>? namedFields,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        string acc = isPtr ? $"{varName}->u.{variant.MangledName}" : $"{varName}.u.{variant.MangledName}";
        EmitVariantFieldList(acc, variant, namedFields, posArgs, preamble, scope, fnState, indent);
    }

    private void EmitVariantFieldList(
        string acc,
        IrErrorVariant variant,
        IReadOnlyList<(string Field, Expr Value)>? namedFields,
        IReadOnlyList<Expr>? posArgs,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        if (namedFields is not null)
        {
            foreach (var (fName, valExpr) in namedFields)
            {
                if (variant.Fields.FirstOrDefault(x => x.Name == fName) is { } f)
                    EmitSingleVariantFieldInit(acc, f, valExpr, preamble, scope, fnState, indent);
            }
            return;
        }
        if (posArgs is null)
            return;
        int count = Math.Min(posArgs.Count, variant.Fields.Count);
        for (int i = 0; i < count; i++)
            EmitSingleVariantFieldInit(acc, variant.Fields[i], posArgs[i], preamble, scope, fnState, indent);
    }

    private void EmitSingleVariantFieldInit(
        string acc,
        IrField f,
        Expr valExpr,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        var val = ExprEmitter.EmitExpr(valExpr, preamble, scope, fnState, indent, f.Type);
        val = types.EmitConvert(preamble, fnState, val, f.Type, indent);
        val = types.EnsureOwned(preamble, fnState, val, indent);
        fnState.MarkCleanupMoved(val.Code);
        CEmissionState.AppendLine(preamble, indent, $"{acc}.{f.MangledName} = {val.Code};");
    }

    public CExprResult? TryEmitStringCursorMemberCall(
        CallExpr call,
        MemberAccessExpr ma,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        var semTarget = Symbols.GetExprType(ma.Target)?.AsNonNullable();
        if (semTarget is not ShardType.NamedType { Name: "StringCursor" or "std/string#StringCursor" })
            return null;

        string ptrExpr;
        if (ma.Target is IdentifierExpr id && scope.TryLookupLocal(id.Name) is { } loc)
        {
            ptrExpr = loc.IsByRef ? loc.CName : $"&{loc.CName}";
        }
        else if (ma.Target is MemberAccessExpr innerMa && scope.EnclosingImpl is not null
            && innerMa.Target is ThisExpr && scope.EnclosingThisCExpr is not null
            && scope.EnclosingImpl.Fields.FirstOrDefault(f => f.Name == innerMa.MemberName) is { } mf)
        {
            ptrExpr = $"&({scope.EnclosingThisCExpr}->{mf.MangledName})";
        }
        else
        {
            var tVal = ExprEmitter.EmitExpr(ma.Target, preamble, scope, fnState, indent);
            string tTmp = types.HoistToTemp(preamble, fnState, tVal, indent);
            ptrExpr = $"&{tTmp}";
        }

        switch (ma.MemberName)
        {
            case "hasNext":
                return new CExprResult($"shard_str_cursor_has_next({ptrExpr})", IrType.Bool, false);
            case "bytePos":
                return new CExprResult($"((int64_t)shard_str_cursor_byte_pos({ptrExpr}))", IrType.Int64, false);
            case "charPos":
                return new CExprResult($"((int64_t)shard_str_cursor_char_pos({ptrExpr}))", IrType.Int64, false);
            case "peek" or "next" or "prev":
            {
                string fn = ma.MemberName switch
                {
                    "peek" => "shard_str_cursor_peek",
                    "next" => "shard_str_cursor_next",
                    _ => "shard_str_cursor_prev"
                };
                var opt = IrTypeConverter.MakeOption(IrType.Char);
                string cpVar = fnState.NextTemp("cp");
                string optVar = fnState.NextTemp("copt");
                CEmissionState.AppendLine(preamble, indent, $"uint32_t {cpVar} = 0u;");
                CEmissionState.AppendLine(preamble, indent, $"{types.CType(opt)} {optVar} = {fn}({ptrExpr}, &{cpVar}) ? {types.FormatWrapOption(cpVar, opt)} : {types.NullExpr(opt)};");
                return new CExprResult(optVar, opt, false);
            }
            default:
                return null;
        }
    }

    public void EmitUnionEqBody(IrUnionType uType, StringBuilder sb, string a, string b, string outVar, int indent, int depth)
    {
        var uDecl = Ir.FindUnion(uType.CanonicalKey);
        if (uDecl is null)
        {
            CEmissionState.AppendLine(sb, indent, $"bool {outVar} = true;");
            return;
        }
        string accA = uType.IsHeap ? $"({a})->" : $"({a}).";
        string accB = uType.IsHeap ? $"({b})->" : $"({b}).";
        CEmissionState.AppendLine(sb, indent, $"bool {outVar} = false;");
        if (uType.IsHeap)
        {
            CEmissionState.AppendLine(sb, indent, $"if (({a}) == ({b})) {{ {outVar} = true; }}");
            CEmissionState.AppendLine(sb, indent, $"else if (({a}) != NULL && ({b}) != NULL && {accA}tag == {accB}tag) {{");
        }
        else
        {
            CEmissionState.AppendLine(sb, indent, $"if ({accA}tag == {accB}tag) {{");
        }
        CEmissionState.AppendLine(sb, indent + 1, $"switch ({accA}tag) {{");
        foreach (var v in uDecl.Variants)
        {
            CEmissionState.AppendLine(sb, indent + 2, $"case {v.Tag}: {{");
            string vOk = $"{outVar}_v{v.Tag}_{depth}";
            CEmissionState.AppendLine(sb, indent + 3, $"bool {vOk} = true;");
            foreach (var f in v.Fields)
            {
                string fOut = $"{vOk}_{f.MangledName}";
                ambients.EmitEqBody(sb, f.Type, $"{accA}u.{v.MangledName}.{f.MangledName}", $"{accB}u.{v.MangledName}.{f.MangledName}", fOut, indent + 3, depth + 1);
                CEmissionState.AppendLine(sb, indent + 3, $"{vOk} = {vOk} && {fOut};");
            }
            CEmissionState.AppendLine(sb, indent + 3, $"{outVar} = {vOk}; break;");
            CEmissionState.AppendLine(sb, indent + 2, "}");
        }
        CEmissionState.AppendLine(sb, indent + 2, "default: break;");
        CEmissionState.AppendLine(sb, indent + 1, "}");
        CEmissionState.AppendLine(sb, indent, "}");
    }

    public void EmitUnionHashBody(IrUnionType uType, StringBuilder sb, string val, string outVar, int indent, int depth)
    {
        var uDecl = Ir.FindUnion(uType.CanonicalKey);
        if (uDecl is null)
        {
            CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = INT64_C(0);");
            return;
        }
        string acc = uType.IsHeap ? $"({val})->" : $"({val}).";
        CEmissionState.AppendLine(sb, indent, $"int64_t {outVar} = INT64_C(17);");
        if (uType.IsHeap)
            CEmissionState.AppendLine(sb, indent, $"if (({val}) != NULL) {{");
        int inner = uType.IsHeap ? indent + 1 : indent;
        CEmissionState.AppendLine(sb, inner, $"{outVar} = shard_hash_combine({outVar}, (int64_t){acc}tag);");
        if (uDecl.Variants.Any(v => v.Fields.Count > 0))
        {
            CEmissionState.AppendLine(sb, inner, $"switch ({acc}tag) {{");
            foreach (var v in uDecl.Variants.Where(v => v.Fields.Count > 0))
            {
                CEmissionState.AppendLine(sb, inner + 1, $"case {v.Tag}: {{");
                foreach (var f in v.Fields)
                {
                    string fOut = $"{outVar}_f{v.Tag}_{f.MangledName}_{depth}";
                    ambients.EmitHashBody(sb, f.Type, $"{acc}u.{v.MangledName}.{f.MangledName}", fOut, inner + 2, depth + 1);
                    CEmissionState.AppendLine(sb, inner + 2, $"{outVar} = shard_hash_combine({outVar}, {fOut});");
                }
                CEmissionState.AppendLine(sb, inner + 2, "break;");
                CEmissionState.AppendLine(sb, inner + 1, "}");
            }
            CEmissionState.AppendLine(sb, inner + 1, "default: break;");
            CEmissionState.AppendLine(sb, inner, "}");
        }
        if (uType.IsHeap)
            CEmissionState.AppendLine(sb, indent, "}");
    }

    public void EmitUnionDisplayAppend(IrUnionType uType, StringBuilder sb, string sbVar, string expr, int indent)
    {
        var uDecl = Ir.FindUnion(uType.CanonicalKey);
        if (uDecl is null)
            return;
        string acc = uType.IsHeap ? $"({expr})->" : $"({expr}).";
        if (uType.IsHeap)
            CEmissionState.AppendLine(sb, indent, $"if (({expr}) == NULL) {{ shard_sb_append_cstr(&{sbVar}, \"null\"); }} else {{");
        int inner = uType.IsHeap ? indent + 1 : indent;
        CEmissionState.AppendLine(sb, inner, $"switch ({acc}tag) {{");
        foreach (var v in uDecl.Variants)
        {
            CEmissionState.AppendLine(sb, inner + 1, $"case {v.Tag}: {{");
            CEmissionState.AppendLine(sb, inner + 2, $"shard_sb_append_cstr(&{sbVar}, {state.FormatCStringLiteral(v.Name)});");
            if (v.Fields.Count > 0)
            {
                if (v.IsStruct)
                {
                    CEmissionState.AppendLine(sb, inner + 2, $"shard_sb_append_cstr(&{sbVar}, \" {{ \");");
                    for (int i = 0; i < v.Fields.Count; i++)
                    {
                        if (i > 0) CEmissionState.AppendLine(sb, inner + 2, $"shard_sb_append_cstr(&{sbVar}, \", \");");
                        CEmissionState.AppendLine(sb, inner + 2, $"shard_sb_append_cstr(&{sbVar}, {state.FormatCStringLiteral(v.Fields[i].Name + " = ")});");
                        ambients.EmitAppendInterpValue(sb, sbVar, $"{acc}u.{v.MangledName}.{v.Fields[i].MangledName}", v.Fields[i].Type, inner + 2);
                    }
                    CEmissionState.AppendLine(sb, inner + 2, $"shard_sb_append_cstr(&{sbVar}, \" }}\");");
                }
                else
                {
                    CEmissionState.AppendLine(sb, inner + 2, $"shard_sb_append_cstr(&{sbVar}, \"(\");");
                    for (int i = 0; i < v.Fields.Count; i++)
                    {
                        if (i > 0) CEmissionState.AppendLine(sb, inner + 2, $"shard_sb_append_cstr(&{sbVar}, \", \");");
                        ambients.EmitAppendInterpValue(sb, sbVar, $"{acc}u.{v.MangledName}.{v.Fields[i].MangledName}", v.Fields[i].Type, inner + 2);
                    }
                    CEmissionState.AppendLine(sb, inner + 2, $"shard_sb_append_cstr(&{sbVar}, \")\");");
                }
            }
            CEmissionState.AppendLine(sb, inner + 2, "break;");
            CEmissionState.AppendLine(sb, inner + 1, "}");
        }
        CEmissionState.AppendLine(sb, inner + 1, "default: break;");
        CEmissionState.AppendLine(sb, inner, "}");
        if (uType.IsHeap)
            CEmissionState.AppendLine(sb, indent, "}");
    }

    public void EmitEnumDecodeBody(
        StringBuilder sb,
        IrEnumDecl enDecl,
        string sourceExpr,
        IrInterfaceDecl decDecl,
        IrResultType resType,
        int indent)
    {
        string resCt = types.CType(resType);
        string zeroVal = types.ZeroExpr(resType.ValueType);
        string zeroErr = types.ZeroExpr(resType.ErrorType);
        string m = enDecl.MangledName;
        var errDecl = resType.ErrorType is IrErrorFamilyType ef ? Ir.FindError(ef.BaseCanonicalKey) : null;
        var invVariant = errDecl?.Variants.FirstOrDefault(v => v.Name == "InvalidValue");

        void ReturnInvalid(string msg, int ind)
        {
            if (invVariant is not null && invVariant.Fields.Count == 1)
            {
                CEmissionState.AppendLine(sb, ind, $"{types.CType(resType.ErrorType)} sh_err = {zeroErr};");
                CEmissionState.AppendLine(sb, ind, $"sh_err.tag = {invVariant.Tag};");
                CEmissionState.AppendLine(sb, ind, $"sh_err.u.{invVariant.MangledName}.{invVariant.Fields[0].MangledName} = {state.InternString(msg)};");
                CEmissionState.AppendLine(sb, ind, $"return ({resCt}){{ false, {zeroVal}, sh_err }};");
            }
            else
            {
                CEmissionState.AppendLine(sb, ind, $"return ({resCt}){{ false, {zeroVal}, {zeroErr} }};");
            }
        }

        if (enDecl.ValueType is null || enDecl.EnumType.IsStringEnum)
        {
            var readStr = decDecl.Methods.FirstOrDefault(x => x.MethodName == "readString");
            if (readStr is null) { CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(resType)};"); return; }
            CEmissionState.AppendLine(sb, indent, $"{types.CType(readStr.ReturnType)} sh_sr = ({sourceExpr}).vtable->{readStr.MangledSlotName}(({sourceExpr}).data);");
            CEmissionState.AppendLine(sb, indent, $"if (!sh_sr.is_ok) return ({resCt}){{ false, {zeroVal}, sh_sr.error }};");
            if (enDecl.ValueType is null)
            {
                foreach (var (vName, ord, _) in enDecl.Variants)
                {
                    CEmissionState.AppendLine(sb, indent, $"if (shard_str_eq(sh_sr.value, {state.InternString(vName)})) {{ shard_str_release(sh_sr.value); return ({resCt}){{ true, (({types.CType(enDecl.EnumType)}){ord}), {zeroErr} }}; }}");
                }
            }
            else
            {
                var optIr = IrTypeConverter.MakeOption(enDecl.EnumType);
                CEmissionState.AppendLine(sb, indent, $"{types.CType(optIr)} sh_ev = {m}_from_value(sh_sr.value);");
                CEmissionState.AppendLine(sb, indent, "shard_str_release(sh_sr.value);");
                CEmissionState.AppendLine(sb, indent, $"if (sh_ev.has_value) return ({resCt}){{ true, sh_ev.value, {zeroErr} }};");
            }
            if (enDecl.ValueType is null)
                CEmissionState.AppendLine(sb, indent, "shard_str_release(sh_sr.value);");
            ReturnInvalid($"Invalid enum value for {enDecl.DisplayName}", indent);
            return;
        }

        if (enDecl.ValueType is IrPrimitiveType { Kind: IrPrimitiveKind.Char })
        {
            var readCh = decDecl.Methods.FirstOrDefault(x => x.MethodName == "readChar");
            if (readCh is null) { CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(resType)};"); return; }
            var optIr = IrTypeConverter.MakeOption(enDecl.EnumType);
            CEmissionState.AppendLine(sb, indent, $"{types.CType(readCh.ReturnType)} sh_cr = ({sourceExpr}).vtable->{readCh.MangledSlotName}(({sourceExpr}).data);");
            CEmissionState.AppendLine(sb, indent, $"if (!sh_cr.is_ok) return ({resCt}){{ false, {zeroVal}, sh_cr.error }};");
            CEmissionState.AppendLine(sb, indent, $"{types.CType(optIr)} sh_ev = {m}_from_value(sh_cr.value);");
            CEmissionState.AppendLine(sb, indent, $"if (sh_ev.has_value) return ({resCt}){{ true, sh_ev.value, {zeroErr} }};");
            ReturnInvalid($"Invalid enum char for {enDecl.DisplayName}", indent);
            return;
        }

        var readInt = decDecl.Methods.FirstOrDefault(x => x.MethodName == "readInt");
        if (readInt is null) { CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(resType)};"); return; }
        var optInt = IrTypeConverter.MakeOption(enDecl.EnumType);
        CEmissionState.AppendLine(sb, indent, $"{types.CType(readInt.ReturnType)} sh_ir = ({sourceExpr}).vtable->{readInt.MangledSlotName}(({sourceExpr}).data);");
        CEmissionState.AppendLine(sb, indent, $"if (!sh_ir.is_ok) return ({resCt}){{ false, {zeroVal}, sh_ir.error }};");
        CEmissionState.AppendLine(sb, indent, $"{types.CType(optInt)} sh_ev = {m}_from_value(({types.CType(enDecl.ValueType)})sh_ir.value);");
        CEmissionState.AppendLine(sb, indent, $"if (sh_ev.has_value) return ({resCt}){{ true, sh_ev.value, {zeroErr} }};");
        ReturnInvalid($"Invalid enum integer for {enDecl.DisplayName}", indent);
    }

    public void EmitUnionEncodeBody(
        StringBuilder sb,
        IrAmbientDecl amb,
        IrUnionType uType,
        string valExpr,
        string targetExpr,
        IrInterfaceDecl encDecl,
        int indent)
    {
        var uDecl = Ir.FindUnion(uType.CanonicalKey);
        string? beginStruct = encDecl.Methods.FirstOrDefault(m => m.MethodName == "beginStruct")?.MangledSlotName;
        string? endStruct = encDecl.Methods.FirstOrDefault(m => m.MethodName == "endStruct")?.MangledSlotName;
        string? structEncKey = Symbols.FindBuiltinInterfaceKey("StructEncoder");
        var structEncDecl = structEncKey is not null ? Ir.FindInterface(structEncKey) : null;
        var tagSlot = structEncDecl?.GenericSlots.FirstOrDefault(s =>
            s.MethodName == "field" && s.MethodTypeArgs.Count == 1 && s.MethodTypeArgs[0] is IrStringType);
        var strEncAmb = Symbols.FindBuiltinInterfaceKey("Encode") is { } eKey ? Ir.FindAmbient($"{eKey}<string>") : null;
        if (uDecl is null || beginStruct is null || endStruct is null || structEncDecl is null || tagSlot is null || strEncAmb is null)
            return;

        string acc = uType.IsHeap ? $"({valExpr})->" : $"({valExpr}).";
        CEmissionState.AppendLine(sb, indent, $"{types.CType(IrTypeConverter.MakeInterface(structEncKey!, []))} sh_s = ({targetExpr}).vtable->{beginStruct}(({targetExpr}).data, {state.InternString(uDecl.DisplayName)});");
        CEmissionState.AppendLine(sb, indent, $"switch ({acc}tag) {{");
        int depIdx = 0;
        foreach (var v in uDecl.Variants)
        {
            CEmissionState.AppendLine(sb, indent + 1, $"case {v.Tag}: {{");
            CEmissionState.AppendLine(sb, indent + 2, $"sh_s.vtable->{tagSlot.MangledSlotName}(sh_s.data, {state.InternString("tag")}, {state.InternString(v.Name)}, {ambients.GetSingletonExpr(strEncAmb)});");
            foreach (var f in v.Fields)
            {
                var fieldSlot = FindFieldSlot(structEncDecl, f.Type);
                var depAmb = depIdx < amb.Dependencies.Count ? Ir.FindAmbient(amb.Dependencies[depIdx]) : null;
                depIdx++;
                if (fieldSlot is not null && depAmb is not null)
                    CEmissionState.AppendLine(sb, indent + 2, $"sh_s.vtable->{fieldSlot.MangledSlotName}(sh_s.data, {state.InternString(v.IsStruct ? f.Name : "value")}, {acc}u.{v.MangledName}.{f.MangledName}, {ambients.GetSingletonExpr(depAmb)});");
            }
            CEmissionState.AppendLine(sb, indent + 2, "break;");
            CEmissionState.AppendLine(sb, indent + 1, "}");
        }
        CEmissionState.AppendLine(sb, indent + 1, "default: break;");
        CEmissionState.AppendLine(sb, indent, "}");
        CEmissionState.AppendLine(sb, indent, $"({targetExpr}).vtable->{endStruct}(({targetExpr}).data, sh_s);");
        types.EmitReleaseStmt(sb, "sh_s", IrTypeConverter.MakeInterface(structEncKey!, []), indent);
    }

    public void EmitUnionDecodeBody(
        StringBuilder sb,
        IrAmbientDecl amb,
        IrUnionType uType,
        string sourceExpr,
        IrInterfaceDecl decDecl,
        IrResultType resType,
        int indent)
    {
        var uDecl = Ir.FindUnion(uType.CanonicalKey);
        string? beginStruct = decDecl.Methods.FirstOrDefault(m => m.MethodName == "beginStruct")?.MangledSlotName;
        string? endStruct = decDecl.Methods.FirstOrDefault(m => m.MethodName == "endStruct")?.MangledSlotName;
        string? structDecKey = Symbols.FindBuiltinInterfaceKey("StructDecoder");
        var structDecDecl = structDecKey is not null ? Ir.FindInterface(structDecKey) : null;
        var tagSlot = structDecDecl?.GenericSlots.FirstOrDefault(s =>
            s.MethodName == "field" && s.MethodTypeArgs.Count == 1 && s.MethodTypeArgs[0] is IrStringType);
        var strDecAmb = Symbols.FindBuiltinInterfaceKey("Decode") is { } dKey ? Ir.FindAmbient($"{dKey}<string>") : null;
        string resCt = types.CType(resType);
        if (uDecl is null || beginStruct is null || endStruct is null || structDecDecl is null || tagSlot is null || strDecAmb is null)
        {
            CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(resType)};");
            return;
        }

        var beginM = decDecl.Methods.FirstOrDefault(m => m.MethodName == "beginStruct")!;
        string zeroVal = types.ZeroExpr(resType.ValueType);
        string zeroErr = types.ZeroExpr(resType.ErrorType);
        CEmissionState.AppendLine(sb, indent, $"{types.CType(beginM.ReturnType)} sh_sr = ({sourceExpr}).vtable->{beginStruct}(({sourceExpr}).data, {state.InternString(uDecl.DisplayName)});");
        CEmissionState.AppendLine(sb, indent, $"if (!sh_sr.is_ok) return ({resCt}){{ false, {zeroVal}, sh_sr.error }};");
        CEmissionState.AppendLine(sb, indent, $"{types.CType(tagSlot.ReturnType)} sh_tag = sh_sr.value.vtable->{tagSlot.MangledSlotName}(sh_sr.value.data, {state.InternString("tag")}, {ambients.GetSingletonExpr(strDecAmb)});");
        CEmissionState.AppendLine(sb, indent, $"if (!sh_tag.is_ok) {{ SHARD_RELEASE(sh_sr.value.data); return ({resCt}){{ false, {zeroVal}, sh_tag.error }}; }}");

        int depIdx = 0;
        foreach (var v in uDecl.Variants)
        {
            CEmissionState.AppendLine(sb, indent, $"if (shard_str_eq(sh_tag.value, {state.InternString(v.Name)})) {{");
            CEmissionState.AppendLine(sb, indent + 1, "shard_str_release(sh_tag.value);");
            string uvName = "sh_uv_" + v.Tag;
            if (uType.IsHeap)
            {
                CEmissionState.AppendLine(sb, indent + 1, $"{uType.MangledName}* {uvName} = SHARD_ALLOC({uType.MangledName}, &{types.TypeInfoName(uType.MangledName)});");
                CEmissionState.AppendLine(sb, indent + 1, $"{uvName}->tag = {v.Tag};");
            }
            else
            {
                CEmissionState.AppendLine(sb, indent + 1, $"{uType.MangledName} {uvName} = {{ 0 }};");
                CEmissionState.AppendLine(sb, indent + 1, $"{uvName}.tag = {v.Tag};");
            }
            string acc = uType.IsHeap ? $"{uvName}->u.{v.MangledName}" : $"{uvName}.u.{v.MangledName}";
            foreach (var f in v.Fields)
            {
                var fieldSlot = FindFieldSlot(structDecDecl, f.Type);
                var depAmb = depIdx < amb.Dependencies.Count ? Ir.FindAmbient(amb.Dependencies[depIdx]) : null;
                depIdx++;
                if (fieldSlot is not null && depAmb is not null)
                {
                    string fRes = $"sh_fr_{v.Tag}_{f.MangledName}";
                    CEmissionState.AppendLine(sb, indent + 1, $"{types.CType(fieldSlot.ReturnType)} {fRes} = sh_sr.value.vtable->{fieldSlot.MangledSlotName}(sh_sr.value.data, {state.InternString(v.IsStruct ? f.Name : "value")}, {ambients.GetSingletonExpr(depAmb)});");
                    CEmissionState.AppendLine(sb, indent + 1, $"if (!{fRes}.is_ok) {{ SHARD_RELEASE(sh_sr.value.data); return ({resCt}){{ false, {zeroVal}, {fRes}.error }}; }}");
                    CEmissionState.AppendLine(sb, indent + 1, $"{acc}.{f.MangledName} = {fRes}.value;");
                }
            }
            CEmissionState.AppendLine(sb, indent + 1, $"({sourceExpr}).vtable->{endStruct}(({sourceExpr}).data, sh_sr.value);");
            CEmissionState.AppendLine(sb, indent + 1, "SHARD_RELEASE(sh_sr.value.data);");
            CEmissionState.AppendLine(sb, indent + 1, $"return ({resCt}){{ true, {uvName}, {zeroErr} }};");
            CEmissionState.AppendLine(sb, indent, "}");
        }
        CEmissionState.AppendLine(sb, indent, "shard_str_release(sh_tag.value);");
        CEmissionState.AppendLine(sb, indent, "SHARD_RELEASE(sh_sr.value.data);");
        var errDecl = resType.ErrorType is IrErrorFamilyType ef ? Ir.FindError(ef.BaseCanonicalKey) : null;
        var invVariant = errDecl?.Variants.FirstOrDefault(v => v.Name == "InvalidValue");
        if (invVariant is not null && invVariant.Fields.Count == 1)
        {
            CEmissionState.AppendLine(sb, indent, $"{types.CType(resType.ErrorType)} sh_err = {zeroErr};");
            CEmissionState.AppendLine(sb, indent, $"sh_err.tag = {invVariant.Tag};");
            CEmissionState.AppendLine(sb, indent, $"sh_err.u.{invVariant.MangledName}.{invVariant.Fields[0].MangledName} = {state.InternString($"Unknown variant for {uDecl.DisplayName}")};");
            CEmissionState.AppendLine(sb, indent, $"return ({resCt}){{ false, {zeroVal}, sh_err }};");
        }
        else
        {
            CEmissionState.AppendLine(sb, indent, $"return ({resCt}){{ false, {zeroVal}, {zeroErr} }};");
        }
    }
}
