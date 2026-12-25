using System.Text;
using Shard.Backend.C.Ir;
using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C.Expressions;

/// <summary>
/// Emits unary, postfix, binary, equality, elvis, <c>is</c>, <c>as</c>, <c>or else</c>,
/// block, and <c>if</c> expressions.
/// </summary>
internal sealed class COperatorAndControlEmitter(
    CEmissionState state,
    CTypeEmitter types,
    CAmbientEmitter ambients,
    CCallEmitter calls,
    CExpressionEmitter exprs,
    CAccessAndInitEmitter access)
{
    private IrProgram Ir => state.Ir;
    private ISymbolTable Symbols => state.Symbols;

    public CExprResult EmitUnary(UnaryExpr un, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent, IrType? expectedType)
    {
        if (un.Operator == "-" && un.Operand is IntLiteralExpr negLit)
        {
            var litType = exprs.ResolveIntLiteralIrType(negLit, expectedType, scope);
            if (Symbols.GetExprType(un) is { } semUn && calls.ResolveIrType(semUn, scope) is IrPrimitiveType unPrim && CNumericEmitter.IsSignedInteger(unPrim))
                litType = unPrim;
            return new CExprResult(CNumericEmitter.FormatNegatedIntLiteral(negLit, litType), litType, false);
        }

        var operand = exprs.EmitExpr(un.Operand, preamble, scope, fnState, indent);
        if (un.Operator == "-" && operand.Type is IrPrimitiveType p && CNumericEmitter.IsSignedInteger(p) && CNumericEmitter.IntegerHelperPrefix(p.Kind) is { } prefix)
            return new CExprResult($"{prefix}_neg({operand.Code})", operand.Type, false);

        return un.Operator switch
        {
            "!" => new CExprResult($"(!({operand.Code}))", IrType.Bool, false),
            "-" => new CExprResult($"(-({operand.Code}))", operand.Type, false),
            _ => operand
        };
    }

    public CExprResult EmitPostfixUnary(PostfixUnaryExpr post, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        if (post.Operator is "++" or "--")
        {
            bool isInc = post.Operator == "++";
            if (post.Operand is IndexExpr idx && TryEmitIndexedPostfix(idx, isInc, preamble, scope, fnState, indent) is { } idxRes)
                return idxRes;

            var cur = exprs.EmitExpr(post.Operand, preamble, scope, fnState, indent);
            string oldTmp = fnState.NextTemp("old");
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(cur.Type)} {oldTmp} = {cur.Code};");
            CEmissionState.AppendLine(preamble, indent, $"(void){oldTmp};");
            exprs.StmtEmitter.EmitLValueAssign(preamble, post.Operand, new CExprResult(CNumericEmitter.EmitIncrementExpr(oldTmp, cur.Type, isInc), cur.Type, false), scope, fnState, indent);
            return new CExprResult(oldTmp, cur.Type, false);
        }

        var inner = exprs.EmitExpr(post.Operand, preamble, scope, fnState, indent);
        if (post.Operator == "!" && inner.Type is IrOptionType opt)
        {
            string tmp = types.HoistToTemp(preamble, fnState, inner, indent);
            CEmissionState.AppendLine(preamble, indent, $"if ({types.IsNullExpr(tmp, opt)}) {{ shard_panic_cstr(\"unexpected null\"); }}");
            if (fnState.UnwindEnabled) calls.EmitUnwindReturn(preamble, fnState, indent);
            return new CExprResult(types.FormatUnwrapOption(tmp, opt), opt.InnerType, inner.IsOwned);
        }
        return inner;
    }

    private CExprResult? TryEmitIndexedPostfix(IndexExpr idx, bool isInc, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        var (targetTmp, targetType, idxTmp, idxType, _) = access.HoistIndexOperands(idx, preamble, scope, fnState, indent);
        if (targetType is IrRawArrayType arrType)
        {
            CEmissionState.AppendLine(preamble, indent, $"shard_check_bounds({idxTmp}, ({targetTmp})->length, \"RawArray index out of bounds\");");
            if (fnState.UnwindEnabled) calls.EmitUnwindReturn(preamble, fnState, indent);
            string oldVar = fnState.NextTemp("old");
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(arrType.ElementType)} {oldVar} = ({targetTmp})->data[{idxTmp}];");
            CEmissionState.AppendLine(preamble, indent, $"(void){oldVar};");
            CEmissionState.AppendLine(preamble, indent, $"({targetTmp})->data[{idxTmp}] = {CNumericEmitter.EmitIncrementExpr(oldVar, arrType.ElementType, isInc)};");
            return new CExprResult(oldVar, arrType.ElementType, false);
        }
        if (access.ResolveIndexedInterface(targetTmp, targetType, preamble, fnState, indent) is { } idxIf)
        {
            var idxArg = new CExprResult(idxTmp, idxType, false);
            var oldVal = calls.EmitInterfaceMethodCall(null, new CExprResult(idxIf.RecvExpr, idxIf.IfaceType, false), idxIf.IfaceType, "get", preamble, scope, fnState, indent, null, preEvaluatedArgs: [idxArg]);
            string nextVar = fnState.NextTemp("nxt");
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(oldVal.Type)} {nextVar} = {CNumericEmitter.EmitIncrementExpr(oldVal.Code, oldVal.Type, isInc)};");
            calls.EmitInterfaceMethodCall(null, new CExprResult(idxIf.RecvExpr, idxIf.IfaceType, false), idxIf.IfaceType, "set", preamble, scope, fnState, indent, IrType.Void, preEvaluatedArgs: [idxArg, new CExprResult(nextVar, oldVal.Type, false)]);
            return oldVal;
        }
        return null;
    }

    public CExprResult EmitBinary(BinaryExpr bin, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent, IrType? expectedType)
    {
        if (bin.Operator is "&&" or "||")
        {
            var left = exprs.EmitExpr(bin.Left, preamble, scope, fnState, indent, IrType.Bool);
            string resVar = fnState.NextTemp("sc");
            CEmissionState.AppendLine(preamble, indent, $"bool {resVar} = {left.Code};");
            CEmissionState.AppendLine(preamble, indent, bin.Operator == "&&" ? $"if ({resVar}) {{" : $"if (!{resVar}) {{");
            int branchDepth = fnState.Cleanups.Count;
            var right = exprs.EmitExpr(bin.Right, preamble, scope, fnState, indent + 1, IrType.Bool);
            CEmissionState.AppendLine(preamble, indent + 1, $"{resVar} = {right.Code};");
            types.PopAndEmitCleanupReleases(preamble, fnState, branchDepth, indent + 1);
            CEmissionState.AppendLine(preamble, indent, "}");
            return new CExprResult(resVar, IrType.Bool, false);
        }

        if (bin.Operator == "?:")
            return EmitElvis(bin, preamble, scope, fnState, indent, expectedType);

        var lVal = HoistBinaryOperand(bin.Left, preamble, scope, fnState, indent);
        var rVal = HoistBinaryOperand(bin.Right, preamble, scope, fnState, indent);

        if (bin.Operator is "===" or "!==")
            return EmitRefEquality(bin.Operator, lVal, rVal);
        if (bin.Operator is "==" or "!=")
            return EmitEquality(bin, lVal, rVal, preamble, scope, fnState, indent);
        if (bin.Operator == "+" && (lVal.Type is IrStringType || rVal.Type is IrStringType))
            return EmitStringConcat(lVal, rVal, preamble, fnState, indent);
        if (CNumericEmitter.TryEmitIntegerBinary(bin.Operator, lVal, rVal, preamble, fnState, calls, types, indent) is { } intBinResult)
            return intBinResult;

        if (bin.Operator is "<" or "<=" or ">" or ">=")
        {
            return lVal.Type is IrStringType && rVal.Type is IrStringType
                ? new CExprResult($"(shard_str_compare({lVal.Code}, {rVal.Code}) {bin.Operator} 0)", IrType.Bool, false)
                : new CExprResult($"(({lVal.Code}) {bin.Operator} ({rVal.Code}))", IrType.Bool, false);
        }

        if (bin.Operator is "+" or "-" or "*" or "/" or "%")
        {
            var resT = (lVal.Type is IrPrimitiveType { Kind: IrPrimitiveKind.Double } || rVal.Type is IrPrimitiveType { Kind: IrPrimitiveKind.Double })
                ? IrType.Double
                : lVal.Type;
            return new CExprResult($"(({lVal.Code}) {bin.Operator} ({rVal.Code}))", resT, false);
        }

        var fallbackT = calls.ResolveIrType(Symbols.GetExprType(bin), scope);
        return new CExprResult($"(({lVal.Code}) {bin.Operator} ({rVal.Code}))", fallbackT, false);
    }

    private CExprResult HoistBinaryOperand(Expr operand, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        var val = exprs.EmitExpr(operand, preamble, scope, fnState, indent);
        string tmp = types.HoistToTemp(preamble, fnState, val, indent);
        if (val.IsOwned && val.Type.ContainsRef) fnState.PushCleanup(tmp, val.Type, isTemp: true);
        return new CExprResult(tmp, val.Type, val.IsOwned);
    }

    private static CExprResult EmitRefEquality(string opToken, CExprResult lVal, CExprResult rVal)
    {
        if ((lVal.Type.IsValueType && lVal.Type is not IrFunctionType { IsScoped: true })
            || (rVal.Type.IsValueType && rVal.Type is not IrFunctionType { IsScoped: true }))
        {
            bool eqResult = lVal.Type is IrNullType && rVal.Type is IrNullType;
            if (opToken == "!==") eqResult = !eqResult;
            return new CExprResult(eqResult ? "true" : "false", IrType.Bool, false);
        }
        string lPtr = ExtractRefPointer(lVal);
        string rPtr = ExtractRefPointer(rVal);
        return new CExprResult($"(({lPtr}) {(opToken == "===" ? "==" : "!=")} ({rPtr}))", IrType.Bool, false);
    }

    private CExprResult EmitStringConcat(CExprResult lVal, CExprResult rVal, StringBuilder preamble, CFunctionState fnState, int indent)
    {
        if (lVal.Type is IrStringType && rVal.Type is IrStringType)
        {
            string sVar = fnState.NextTemp("cat");
            CEmissionState.AppendLine(preamble, indent, $"ShardString* {sVar} = shard_str_concat2({lVal.Code}, {rVal.Code});");
            return new CExprResult(sVar, IrType.String, true);
        }
        string sbVar = fnState.NextTemp("sb");
        string sOut = fnState.NextTemp("cat");
        CEmissionState.AppendLine(preamble, indent, $"ShardStringBuilder {sbVar};");
        CEmissionState.AppendLine(preamble, indent, $"shard_sb_init(&{sbVar});");
        ambients.EmitAppendInterpValue(preamble, sbVar, lVal.Code, lVal.Type, indent);
        ambients.EmitAppendInterpValue(preamble, sbVar, rVal.Code, rVal.Type, indent);
        CEmissionState.AppendLine(preamble, indent, $"ShardString* {sOut} = shard_sb_finish(&{sbVar});");
        return new CExprResult(sOut, IrType.String, true);
    }

    private static string ExtractRefPointer(CExprResult val) => val.Type switch
    {
        IrNullType => "NULL",
        IrInterfaceType => $"(void*)(({val.Code}).data)",
        IrOptionType { IsBareNullableRef: true } opt => ExtractRefPointer(val with { Type = opt.InnerType }),
        IrFunctionType { IsScoped: true } => $"(void*)(({val.Code}).env)",
        _ => $"(void*)({val.Code})"
    };

    private CExprResult EmitEquality(BinaryExpr bin, CExprResult lVal, CExprResult rVal, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        bool negated = bin.Operator == "!=";
        if (rVal.Type is IrNullType)
            return new CExprResult(negated ? types.IsNotNullExpr(lVal.Code, lVal.Type) : types.IsNullExpr(lVal.Code, lVal.Type), IrType.Bool, false);
        if (lVal.Type is IrNullType)
            return new CExprResult(negated ? types.IsNotNullExpr(rVal.Code, rVal.Type) : types.IsNullExpr(rVal.Code, rVal.Type), IrType.Bool, false);

        if (lVal.Type is IrOptionType { IsBareNullableRef: false } optL
            && rVal.Type is IrOptionType { IsBareNullableRef: false } optR
            && optL.CanonicalKey == optR.CanonicalKey)
        {
            return EmitNestedOptionEquality(bin, lVal, rVal, optL, negated, preamble, scope, fnState, indent);
        }

        if (Symbols.GetEqualityResolution(bin) is { } eqRes)
        {
            var (eqExpr, eqM) = ResolveEqMethod(eqRes.OperandType, scope, preamble, fnState, indent);
            if (eqM is not null)
            {
                var lConv = types.EmitConvert(preamble, fnState, lVal, eqM.Parameters[0].Type, indent, consumeOwnership: false);
                var rConv = types.EmitConvert(preamble, fnState, rVal, eqM.Parameters[1].Type, indent, consumeOwnership: false);
                string eqTmp = fnState.NextTemp("eq");
                CEmissionState.AppendLine(preamble, indent, $"bool {eqTmp} = ({eqExpr}).vtable->{eqM.MangledSlotName}(({eqExpr}).data, {lConv.Code}, {rConv.Code});");
                return new CExprResult(negated ? $"(!{eqTmp})" : eqTmp, IrType.Bool, false);
            }
        }

        if (lVal.Type is IrStringType && rVal.Type is IrStringType)
            return WrapNegated($"shard_str_eq({lVal.Code}, {rVal.Code})", negated);
        if (lVal.Type is IrPrimitiveType && rVal.Type is IrPrimitiveType)
            return WrapNegated($"(({lVal.Code}) == ({rVal.Code}))", negated);

        string outVar = fnState.NextTemp("eq");
        ambients.EmitEqBody(preamble, lVal.Type, lVal.Code, rVal.Code, outVar, indent);
        return WrapNegated(outVar, negated);
    }

    private CExprResult EmitNestedOptionEquality(BinaryExpr bin, CExprResult lVal, CExprResult rVal, IrOptionType optL, bool negated, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        string lOptTmp = types.HoistToTemp(preamble, fnState, lVal, indent);
        string rOptTmp = types.HoistToTemp(preamble, fnState, rVal, indent);
        string eqOptVar = fnState.NextTemp("eq");
        CEmissionState.AppendLine(preamble, indent, $"bool {eqOptVar} = false;");
        CEmissionState.AppendLine(preamble, indent, $"if (!({lOptTmp}).has_value && !({rOptTmp}).has_value) {{ {eqOptVar} = true; }}");
        CEmissionState.AppendLine(preamble, indent, $"else if (({lOptTmp}).has_value && ({rOptTmp}).has_value) {{");
        bool usedCap = false;
        if (Symbols.GetEqualityResolution(bin) is { } nestedEqRes)
        {
            var (eqExpr, eqM) = ResolveEqMethod(nestedEqRes.OperandType, scope, preamble, fnState, indent + 1);
            if (eqM is not null && eqM.Parameters[0].Type.CanonicalKey == optL.InnerType.CanonicalKey)
            {
                CEmissionState.AppendLine(preamble, indent + 1, $"{eqOptVar} = ({eqExpr}).vtable->{eqM.MangledSlotName}(({eqExpr}).data, ({lOptTmp}).value, ({rOptTmp}).value);");
                usedCap = true;
            }
        }
        if (!usedCap)
        {
            ambients.EmitEqBody(preamble, optL.InnerType, $"({lOptTmp}).value", $"({rOptTmp}).value", $"{eqOptVar}_i", indent + 1);
            CEmissionState.AppendLine(preamble, indent + 1, $"{eqOptVar} = {eqOptVar}_i;");
        }
        CEmissionState.AppendLine(preamble, indent, "}");
        return WrapNegated(eqOptVar, negated);
    }

    private (string EqExpr, IrInterfaceMethodDecl? EqMethod) ResolveEqMethod(ShardType operandType, CEmitterScope scope, StringBuilder preamble, CFunctionState fnState, int indent)
    {
        var capTarget = calls.ResolveIrType(operandType, scope, defaultFunctionScoped: false);
        var eqIface = IrTypeConverter.MakeInterface(Symbols.FindBuiltinInterfaceKey("Eq") ?? "Eq", [capTarget]);
        string eqExpr = calls.ResolveCapabilityExpr(eqIface.CanonicalKey, eqIface, scope, preamble, fnState, indent);
        return (eqExpr, Ir.FindInterface(eqIface.CanonicalKey)?.Methods.FirstOrDefault(m => m.MethodName == "eq"));
    }

    private static CExprResult WrapNegated(string expr, bool negated) =>
        new(negated ? $"(!{expr})" : expr, IrType.Bool, false);

    private CExprResult EmitElvis(BinaryExpr bin, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent, IrType? expectedType)
    {
        var lVal = exprs.EmitExpr(bin.Left, preamble, scope, fnState, indent);
        string lTmp = types.HoistToTemp(preamble, fnState, lVal, indent);
        if (lVal.IsOwned && lVal.Type.ContainsRef) fnState.PushCleanup(lTmp, lVal.Type, isTemp: true);

        IrType resultType = expectedType is not null and not IrVoidType and not IrNullType
            ? expectedType
            : calls.ResolveIrType(Symbols.GetExprType(bin), scope);
        if (resultType is IrVoidType && lVal.Type is IrOptionType optL)
            resultType = optL.InnerType;

        bool rhsExits = bin.Right is ReturnExpr || (bin.Right is CallExpr pc && calls.IsBuiltinPanicCall(pc, scope));
        if (rhsExits)
        {
            CEmissionState.AppendLine(preamble, indent, $"if ({types.IsNullExpr(lTmp, lVal.Type)}) {{");
            int brDepth = fnState.Cleanups.Count;
            _ = exprs.EmitExpr(bin.Right, preamble, scope, fnState, indent + 1, resultType);
            types.PopAndEmitCleanupReleases(preamble, fnState, brDepth, indent + 1);
            CEmissionState.AppendLine(preamble, indent, "}");
            if (lVal.Type is IrOptionType opt)
                return types.EmitConvert(preamble, fnState, new CExprResult(types.FormatUnwrapOption(lTmp, opt), opt.InnerType, false), resultType, indent, consumeOwnership: false);
            return new CExprResult(lTmp, resultType, false);
        }

        string outVar = fnState.NextTemp("elv");
        CEmissionState.AppendLine(preamble, indent, $"{types.CType(resultType)} {outVar} = {types.ZeroExpr(resultType)};");
        CEmissionState.AppendLine(preamble, indent, $"if ({types.IsNotNullExpr(lTmp, lVal.Type)}) {{");
        CExprResult unwrapped = lVal.Type is IrOptionType opt2
            ? new CExprResult(types.FormatUnwrapOption(lTmp, opt2), opt2.InnerType, false)
            : new CExprResult(lTmp, lVal.Type, false);
        var convL = types.EnsureOwned(preamble, fnState, types.EmitConvert(preamble, fnState, unwrapped, resultType, indent + 1, consumeOwnership: false), indent + 1);
        CEmissionState.AppendLine(preamble, indent + 1, $"{outVar} = {convL.Code};");
        CEmissionState.AppendLine(preamble, indent, "} else {");
        EmitAssignedBranch(bin.Right, outVar, resultType, preamble, scope, fnState, indent + 1);
        CEmissionState.AppendLine(preamble, indent, "}");
        return new CExprResult(outVar, resultType, resultType.ContainsRef);
    }

    public CExprResult EmitIsExpr(IsExpr isExpr, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        var target = exprs.EmitExpr(isExpr.Target, preamble, scope, fnState, indent);
        string targetTmp = types.HoistToTemp(preamble, fnState, target, indent);
        if (target.IsOwned && target.Type.ContainsRef) fnState.PushCleanup(targetTmp, target.Type, isTemp: true);

        if (isExpr.TypeOrNull is NullLiteralExpr)
            return new CExprResult(isExpr.IsNegated ? types.IsNotNullExpr(targetTmp, target.Type) : types.IsNullExpr(targetTmp, target.Type), IrType.Bool, false);

        string variantName = CAccessAndInitEmitter.ExtractTargetName(isExpr.TypeOrNull);
        if (variantName.Length > 0)
        {
            var optT = target.Type as IrOptionType;
            string valExpr = optT is not null ? types.FormatUnwrapOption(targetTmp, optT) : targetTmp;
            var effT = optT is not null ? optT.InnerType : target.Type;
            string? matchCheck = BuildVariantTagCheck(valExpr, effT, variantName);
            if (matchCheck is not null)
            {
                string fullCheck = optT is not null ? $"({types.IsNotNullExpr(targetTmp, optT)} && {matchCheck})" : matchCheck;
                return new CExprResult(isExpr.IsNegated ? $"(!({fullCheck}))" : fullCheck, IrType.Bool, false);
            }
        }
        return new CExprResult(isExpr.IsNegated ? "true" : "false", IrType.Bool, false);
    }

    private string? BuildVariantTagCheck(string valExpr, IrType effT, string variantName)
    {
        if (effT is IrErrorFamilyType errType && Ir.FindError(errType.BaseCanonicalKey)?.Variants.FirstOrDefault(v => v.Name == variantName) is { } errV)
            return $"(({valExpr}).tag == {errV.Tag})";
        if (effT is IrUnionType uType && Ir.FindUnion(uType.CanonicalKey)?.Variants.FirstOrDefault(v => v.Name == variantName) is { } uV)
            return uType.IsHeap ? $"(({valExpr}) != NULL && ({valExpr})->tag == {uV.Tag})" : $"(({valExpr}).tag == {uV.Tag})";
        if (effT is IrEnumType enType && Ir.FindEnum(enType.BaseCanonicalKey) is { } enDecl && enDecl.Variants.FirstOrDefault(v => v.Name == variantName) is { Name: not null } enV)
        {
            string lit = !enDecl.EnumType.IsStringEnum && enDecl.ValueType is not null ? exprs.AdtEmitter.FormatEnumConst(enDecl, enV.ValueExpr!) : enV.Ordinal.ToString();
            return $"(({valExpr}) == {lit})";
        }
        return null;
    }

    public CExprResult EmitAsExpr(AsExpr asExpr, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        var dstType = calls.ResolveIrType(ShardType.FromTypeRef(asExpr.TargetType, Symbols), scope);
        var src = exprs.EmitExpr(asExpr.Target, preamble, scope, fnState, indent, dstType);
        return types.EmitConvert(preamble, fnState, src, dstType, indent, consumeOwnership: src.IsOwned);
    }

    public CExprResult EmitOrElse(OrElseExpr oe, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        var res = Symbols.GetOrElseResolution(oe)
            ?? throw new InvalidOperationException("Missing OrElseResolution metadata from semantic analyzer.");
        var target = exprs.EmitExpr(oe.Target, preamble, scope, fnState, indent);
        string resTmp = types.HoistToTemp(preamble, fnState, target, indent);
        if (target.IsOwned && target.Type.ContainsRef) fnState.PushCleanup(resTmp, target.Type, isTemp: true);

        var valueIr = calls.ResolveIrType(res.ValueType, scope);
        var errIr = IrTypeConverter.MakeError(res.SourceErrorTypeName, Symbols);

        if (res.Kind == OrElseResolutionKind.ToNull)
            return EmitOrElseToNull(resTmp, target.Type, valueIr, preamble, fnState, indent);
        if (res.Kind == OrElseResolutionKind.Fallback)
            return EmitOrElseFallback(oe, resTmp, target.Type, valueIr, errIr, preamble, scope, fnState, indent);

        EmitOrElseExitingHandler(oe, res, resTmp, errIr, preamble, scope, fnState, indent);
        return valueIr is IrVoidType or IrUnitType
            ? new CExprResult("", IrType.Void, false)
            : new CExprResult($"{resTmp}.value", ((IrResultType)target.Type).ValueType, false);
    }

    private CExprResult EmitOrElseToNull(string resTmp, IrType targetType, IrType valueIr, StringBuilder preamble, CFunctionState fnState, int indent)
    {
        var optType = valueIr is IrOptionType o ? o : IrTypeConverter.MakeOption(valueIr);
        string outVar = fnState.NextTemp("orn");
        CEmissionState.AppendLine(preamble, indent, $"{types.CType(optType)} {outVar} = {types.NullExpr(optType)};");
        CEmissionState.AppendLine(preamble, indent, $"if ({resTmp}.is_ok) {{");
        var convOk = types.EnsureOwned(preamble, fnState, types.EmitConvert(preamble, fnState, new CExprResult($"{resTmp}.value", ((IrResultType)targetType).ValueType, false), optType, indent + 1, consumeOwnership: false), indent + 1);
        CEmissionState.AppendLine(preamble, indent + 1, $"{outVar} = {convOk.Code};");
        CEmissionState.AppendLine(preamble, indent, "}");
        return new CExprResult(outVar, optType, optType.ContainsRef);
    }

    private CExprResult EmitOrElseFallback(OrElseExpr oe, string resTmp, IrType targetType, IrType valueIr, IrErrorFamilyType errIr, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        bool isVoid = valueIr is IrVoidType;
        string? outVar = isVoid ? null : fnState.NextTemp("orv");
        if (!isVoid)
        {
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(valueIr)} {outVar} = {types.ZeroExpr(valueIr)};");
            CEmissionState.AppendLine(preamble, indent, $"(void){outVar};");
        }
        CEmissionState.AppendLine(preamble, indent, $"if (!{resTmp}.is_ok) {{");
        var hScope = BindOrElseErrorScope(oe.Handler, resTmp, errIr, preamble, scope, fnState, indent + 1, out _);
        EmitAssignedBranch(oe.Handler, outVar, valueIr, preamble, hScope, fnState, indent + 1);
        CEmissionState.AppendLine(preamble, indent, "}");
        if (isVoid || outVar is null)
            return new CExprResult("", IrType.Void, false);

        CEmissionState.AppendLine(preamble, indent, "else {");
        var okVal = types.EnsureOwned(preamble, fnState, types.EmitConvert(preamble, fnState, new CExprResult($"{resTmp}.value", ((IrResultType)targetType).ValueType, false), valueIr, indent + 1, consumeOwnership: false), indent + 1);
        CEmissionState.AppendLine(preamble, indent + 1, $"{outVar} = {okVal.Code};");
        CEmissionState.AppendLine(preamble, indent, "}");
        return new CExprResult(outVar, valueIr, valueIr.ContainsRef);
    }

    private void EmitOrElseExitingHandler(OrElseExpr oe, OrElseResolution res, string resTmp, IrErrorFamilyType errIr, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        CEmissionState.AppendLine(preamble, indent, $"if (!{resTmp}.is_ok) {{");
        var ehScope = BindOrElseErrorScope(oe.Handler, resTmp, errIr, preamble, scope, fnState, indent + 1, out var boundErrVar);
        int exitBrDepth = fnState.Cleanups.Count;
        switch (res.Kind)
        {
            case OrElseResolutionKind.EarlyReturn when oe.Handler is ReturnExpr ret:
                exprs.StmtEmitter.EmitReturnStmt(preamble, ret.Value, ehScope, fnState, indent + 1);
                break;
            case OrElseResolutionKind.Panic when oe.Handler is CallExpr panicCall:
                _ = calls.EmitPanicCall(panicCall, preamble, ehScope, fnState, indent + 1);
                break;
            case OrElseResolutionKind.PropagateError when oe.Handler is ErrorVarExpr:
            {
                var retResType = (IrResultType)fnState.CurrentReturnType;
                string errCode = boundErrVar ?? $"{resTmp}.error";
                types.EmitRetainStmt(preamble, errCode, errIr, indent + 1);
                EmitWrapErrorReturn(preamble, retResType, errCode, fnState, indent + 1);
                break;
            }
            default:
            {
                var retResType = (IrResultType)fnState.CurrentReturnType;
                var hErr = types.EnsureOwned(preamble, fnState, types.EmitConvert(preamble, fnState, exprs.EmitExpr(oe.Handler, preamble, ehScope, fnState, indent + 1, retResType.ErrorType), retResType.ErrorType, indent + 1), indent + 1);
                fnState.MarkCleanupMoved(hErr.Code);
                EmitWrapErrorReturn(preamble, retResType, hErr.Code, fnState, indent + 1);
                break;
            }
        }
        types.PopAndEmitCleanupReleases(preamble, fnState, exitBrDepth, indent + 1);
        CEmissionState.AppendLine(preamble, indent, "}");
    }

    private CEmitterScope BindOrElseErrorScope(Expr handler, string resTmp, IrErrorFamilyType errIr, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent, out string? boundErrVar)
    {
        var hScope = new CEmitterScope(scope, fnState.Cleanups.Count);
        boundErrVar = null;
        if (ErrorVarUsageAnalyzer.UsesErrorVar(handler))
        {
            boundErrVar = fnState.NextTemp("err");
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(errIr)} {boundErrVar} = {resTmp}.error;");
            CEmissionState.AppendLine(preamble, indent, $"(void){boundErrVar};");
            hScope.Locals["error"] = new CLocalVar("error", boundErrVar, errIr, false, false, false);
        }
        return hScope;
    }

    private void EmitWrapErrorReturn(StringBuilder preamble, IrResultType retResType, string errCode, CFunctionState fnState, int indent)
    {
        string wrap = fnState.NextTemp("rer");
        CEmissionState.AppendLine(preamble, indent, $"{types.CType(retResType)} {wrap} = ({types.CType(retResType)}){{ .is_ok = false, .error = {errCode} }};");
        types.EmitCleanupReleases(preamble, fnState, 0, indent);
        CEmissionState.AppendLine(preamble, indent, $"return {wrap};");
    }

    public CExprResult EmitBlockExpr(BlockExpr be, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent, IrType? expectedType)
    {
        var outType = expectedType is not null and not IrVoidType ? expectedType : calls.ResolveIrType(Symbols.GetExprType(be), scope);
        bool hasResult = be.ResultExpr is not null && outType is not IrVoidType;
        string? outVar = hasResult ? fnState.NextTemp("blk") : null;
        if (hasResult)
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(outType)} {outVar} = {types.ZeroExpr(outType)};");

        CEmissionState.AppendLine(preamble, indent, "{");
        var blockScope = new CEmitterScope(scope, fnState.Cleanups.Count);
        foreach (var s in be.Statements)
            exprs.StmtEmitter.EmitStmt(preamble, s, blockScope, fnState, indent + 1);
        if (be.ResultExpr is not null)
            EmitAssignedValue(be.ResultExpr, outVar, outType, preamble, blockScope, fnState, indent + 1);
        types.PopAndEmitCleanupReleases(preamble, fnState, blockScope.CleanupStartDepth, indent + 1);
        CEmissionState.AppendLine(preamble, indent, "}");
        return hasResult && outVar is not null ? new CExprResult(outVar, outType, outType.ContainsRef) : new CExprResult("", IrType.Void, false);
    }

    public CExprResult EmitIfExpr(IfExpr ie, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent, IrType? expectedType)
    {
        var outType = expectedType is not null and not IrVoidType ? expectedType : calls.ResolveIrType(Symbols.GetExprType(ie), scope);
        bool isVoid = outType is IrVoidType;
        var cond = exprs.EmitExpr(ie.Condition, preamble, scope, fnState, indent, IrType.Bool);
        string? outVar = isVoid ? null : fnState.NextTemp("ife");
        if (!isVoid)
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(outType)} {outVar} = {types.ZeroExpr(outType)};");

        CEmissionState.AppendLine(preamble, indent, $"if ({cond.Code}) {{");
        var thenScope = new CEmitterScope(scope, fnState.Cleanups.Count);
        exprs.StmtEmitter.ApplyConditionNarrowing(ie.Condition, thenScope, positive: true, scope);
        EmitAssignedBranch(ie.ThenBranch, outVar, outType, preamble, thenScope, fnState, indent + 1);
        CEmissionState.AppendLine(preamble, indent, "} else {");
        var elseScope = new CEmitterScope(scope, fnState.Cleanups.Count);
        exprs.StmtEmitter.ApplyConditionNarrowing(ie.Condition, elseScope, positive: false, scope);
        EmitAssignedBranch(ie.ElseBranch, outVar, outType, preamble, elseScope, fnState, indent + 1);
        CEmissionState.AppendLine(preamble, indent, "}");

        return !isVoid && outVar is not null ? new CExprResult(outVar, outType, outType.ContainsRef) : new CExprResult("", IrType.Void, false);
    }

    private void EmitAssignedBranch(Expr branchExpr, string? outVar, IrType outType, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        int start = fnState.Cleanups.Count;
        EmitAssignedValue(branchExpr, outVar, outType, preamble, scope, fnState, indent);
        types.PopAndEmitCleanupReleases(preamble, fnState, start, indent);
    }

    private void EmitAssignedValue(Expr valueExpr, string? outVar, IrType outType, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        bool hasOut = outVar is not null && outType is not IrVoidType;
        var val = exprs.EmitExpr(valueExpr, preamble, scope, fnState, indent, hasOut ? outType : IrType.Void);
        if (hasOut && outVar is not null && val.Type is not IrVoidType && !string.IsNullOrEmpty(val.Code))
        {
            val = types.EnsureOwned(preamble, fnState, types.EmitConvert(preamble, fnState, val, outType, indent), indent);
            CEmissionState.AppendLine(preamble, indent, $"{outVar} = {val.Code};");
        }
    }
}
