using System.Text;
using Shard.Backend.C.Ir;
using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C.Concurrency;

/// <summary>
/// Emits C11 lowering for <see cref="SelectExpr"/> (both statement and expression forms)
/// using <c>shard_select(...)</c> with fairness, channel/timer/cancel/else arms,
/// cleanup of unselected send values, and direct <c>break</c>/<c>continue</c>/<c>return</c> support.
/// </summary>
internal sealed class CSelectEmitter(
    CEmissionState state,
    CTypeEmitter types,
    CCallEmitter calls,
    CExpressionEmitter exprs,
    CStatementEmitter stmts,
    CConcurrencyEmitter concurrency)
{
    private ISymbolTable Symbols => state.Symbols;

    public CExprResult EmitSelectExpr(
        SelectExpr sel,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType)
    {
        var resultType = expectedType is not null && expectedType is not IrVoidType
            ? expectedType
            : calls.ResolveIrType(Symbols.GetExprType(sel), scope);
        if (resultType is IrVoidType or IrNullType)
        {
            EmitSelectCore(sel, preamble, scope, fnState, indent, isStatement: true, resultVar: null, resultType: IrType.Void);
            return new CExprResult("", IrType.Void, false);
        }

        string resVar = fnState.NextTemp("selres");
        CEmissionState.AppendLine(preamble, indent, $"{types.CType(resultType)} {resVar} = {types.ZeroExpr(resultType)};");
        EmitSelectCore(sel, preamble, scope, fnState, indent, isStatement: false, resultVar: resVar, resultType: resultType);
        return new CExprResult(resVar, resultType, resultType.ContainsRef);
    }

    public void EmitSelectStmt(
        SelectExpr sel,
        StringBuilder sb,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        EmitSelectCore(sel, sb, scope, fnState, indent, isStatement: true, resultVar: null, resultType: IrType.Void);
    }

    private readonly record struct SelectArmMeta(string? ValVar, IrType? ElemType, bool IsSend, bool SendOwned, string? BindingName);

    private void EmitSelectCore(
        SelectExpr sel,
        StringBuilder sb,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        bool isStatement,
        string? resultVar,
        IrType resultType)
    {
        int n = sel.Arms.Count;
        int tempStart = fnState.Cleanups.Count;
        string opsVar = fnState.NextTemp("selops");
        CEmissionState.AppendLine(sb, indent, $"ShardSelectOp {opsVar}[{n}];");
        CEmissionState.AppendLine(sb, indent, $"memset({opsVar}, 0, sizeof({opsVar}));");

        var armMeta = new SelectArmMeta[n];
        for (int i = 0; i < n; i++)
            armMeta[i] = EmitSelectOp(sel.Arms[i], opsVar, i, sb, scope, fnState, indent);

        string capCancelExpr = concurrency.TryResolveActiveCancelExpr(scope, calls, sb, fnState, indent);
        string winVar = fnState.NextTemp("selwin");
        CEmissionState.AppendLine(sb, indent, $"int32_t {winVar} = shard_select({opsVar}, {n}, {capCancelExpr});");

        EmitUnselectedSendReleases(armMeta, opsVar, winVar, sb, indent);
        types.PopAndEmitCleanupReleases(sb, fnState, tempStart, indent);

        if (fnState.UnwindEnabled)
            calls.EmitUnwindReturn(sb, fnState, indent);

        // Use if / else if (NOT switch) so `break;` and `continue;` inside arm bodies hit the enclosing loop!
        for (int i = 0; i < n; i++)
            EmitSelectArmBranch(sel.Arms[i], armMeta[i], winVar, i, isStatement, resultVar, resultType, sb, scope, fnState, indent);
        CEmissionState.AppendLine(sb, indent, "}");
    }

    private (string Tmp, IrType Type) EmitHoistedOwnedExpr(Expr expr, StringBuilder sb, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        var val = exprs.EmitExpr(expr, sb, scope, fnState, indent);
        string tmp = types.HoistToTemp(sb, fnState, val, indent);
        if (val.IsOwned && val.Type.ContainsRef)
            fnState.PushCleanup(tmp, val.Type, isTemp: true);
        return (tmp, val.Type);
    }

    private SelectArmMeta EmitSelectOp(SelectArm arm, string opsVar, int index, StringBuilder sb, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        switch (arm)
        {
            case SelectRecvArm r:
            {
                var (chTmp, chType) = EmitHoistedOwnedExpr(r.ChannelExpr, sb, scope, fnState, indent);
                var elemType = (chType as IrInterfaceType)?.TypeArgs.FirstOrDefault() ?? IrType.Int64;
                string recvVar = fnState.NextTemp($"selr_{index}");
                CEmissionState.AppendLine(sb, indent, $"{types.CType(elemType)} {recvVar} = {types.ZeroExpr(elemType)};");
                CEmissionState.AppendLine(sb, indent, $"{opsVar}[{index}].kind = SHARD_SELECT_RECV;");
                CEmissionState.AppendLine(sb, indent, $"{opsVar}[{index}].chan = (ShardChannel*)({chTmp}).data;");
                CEmissionState.AppendLine(sb, indent, $"{opsVar}[{index}].value_ptr = &{recvVar};");
                return new SelectArmMeta(recvVar, elemType, false, false, r.BindingName);
            }
            case SelectSendArm s:
            {
                var (chTmp, chType) = EmitHoistedOwnedExpr(s.ChannelExpr, sb, scope, fnState, indent);
                var elemType = (chType as IrInterfaceType)?.TypeArgs.FirstOrDefault();
                var sendVal = exprs.EmitExpr(s.ValueExpr, sb, scope, fnState, indent, elemType);
                if (elemType is not null)
                    sendVal = types.EmitConvert(sb, fnState, sendVal, elemType, indent);
                sendVal = types.EnsureOwned(sb, fnState, sendVal, indent);
                string sendTmp = types.HoistToTemp(sb, fnState, sendVal, indent);
                CEmissionState.AppendLine(sb, indent, $"{opsVar}[{index}].kind = SHARD_SELECT_SEND;");
                CEmissionState.AppendLine(sb, indent, $"{opsVar}[{index}].chan = (ShardChannel*)({chTmp}).data;");
                CEmissionState.AppendLine(sb, indent, $"{opsVar}[{index}].value_ptr = &{sendTmp};");
                return new SelectArmMeta(sendTmp, sendVal.Type, true, sendVal.IsOwned, null);
            }
            case SelectAfterArm a:
            {
                var (durTmp, _) = EmitHoistedOwnedExpr(a.DurationExpr, sb, scope, fnState, indent);
                CEmissionState.AppendLine(sb, indent, $"{opsVar}[{index}].kind = SHARD_SELECT_AFTER;");
                CEmissionState.AppendLine(sb, indent, $"{opsVar}[{index}].duration_ms = ({durTmp} != NULL ? {durTmp}->millis : INT64_C(0));");
                return default;
            }
            case SelectCancelledArm:
                CEmissionState.AppendLine(sb, indent, $"{opsVar}[{index}].kind = SHARD_SELECT_CANCELLED;");
                return default;
            case SelectElseArm:
                CEmissionState.AppendLine(sb, indent, $"{opsVar}[{index}].kind = SHARD_SELECT_ELSE;");
                return default;
            default:
                return default;
        }
    }

    private void EmitUnselectedSendReleases(SelectArmMeta[] armMeta, string opsVar, string winVar, StringBuilder sb, int indent)
    {
        for (int i = 0; i < armMeta.Length; i++)
        {
            var meta = armMeta[i];
            if (!meta.IsSend || !meta.SendOwned || meta.ValVar is null || meta.ElemType is not { ContainsRef: true })
                continue;
            CEmissionState.AppendLine(sb, indent, $"if ({winVar} != {i} || shard_channel_is_shared({opsVar}[{i}].chan)) {{");
            types.EmitReleaseStmt(sb, meta.ValVar, meta.ElemType, indent + 1);
            CEmissionState.AppendLine(sb, indent, "}");
        }
    }

    private void EmitSelectArmBranch(
        SelectArm arm,
        SelectArmMeta meta,
        string winVar,
        int index,
        bool isStatement,
        string? resultVar,
        IrType resultType,
        StringBuilder sb,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        string cond = index == 0 ? $"if ({winVar} == {index}) {{" : $"}} else if ({winVar} == {index}) {{";
        CEmissionState.AppendLine(sb, indent, cond);
        int armCleanupStart = fnState.Cleanups.Count;
        var armScope = new CEmitterScope(scope, armCleanupStart);
        BindRecvArmValue(meta, armScope, fnState, sb, indent + 1);

        if (arm.BodyStmt is not null)
            stmts.EmitStmt(sb, arm.BodyStmt, armScope, fnState, indent + 1);
        else if (arm.BodyExpr is not null)
            EmitSelectArmExpr(arm.BodyExpr, isStatement, resultVar, resultType, sb, armScope, fnState, indent + 1);

        types.PopAndEmitCleanupReleases(sb, fnState, armCleanupStart, indent + 1);
    }

    private void BindRecvArmValue(SelectArmMeta meta, CEmitterScope armScope, CFunctionState fnState, StringBuilder sb, int indent)
    {
        if (meta.IsSend || meta.ValVar is null || meta.ElemType is null)
            return;
        if (meta.BindingName is not null)
        {
            armScope.Locals[meta.BindingName] = new CLocalVar(meta.BindingName, meta.ValVar, meta.ElemType, false, false, false);
            if (meta.ElemType.ContainsRef)
                fnState.PushCleanup(meta.ValVar, meta.ElemType);
        }
        else if (meta.ElemType.ContainsRef)
        {
            types.EmitReleaseStmt(sb, meta.ValVar, meta.ElemType, indent);
        }
    }

    private void EmitSelectArmExpr(Expr bodyExpr, bool isStatement, string? resultVar, IrType resultType, StringBuilder sb, CEmitterScope armScope, CFunctionState fnState, int indent)
    {
        if (isStatement || resultVar is null)
        {
            var br = exprs.EmitExpr(bodyExpr, sb, armScope, fnState, indent, IrType.Void);
            if (br.IsOwned && br.Type.ContainsRef && !string.IsNullOrEmpty(br.Code))
            {
                string tmp = types.HoistToTemp(sb, fnState, br, indent);
                types.EmitReleaseStmt(sb, tmp, br.Type, indent);
            }
            return;
        }
        var val = exprs.EmitExpr(bodyExpr, sb, armScope, fnState, indent, resultType);
        val = types.EmitConvert(sb, fnState, val, resultType, indent);
        val = types.EnsureOwned(sb, fnState, val, indent);
        fnState.MarkCleanupMoved(val.Code);
        CEmissionState.AppendLine(sb, indent, $"{resultVar} = {val.Code};");
    }
}
