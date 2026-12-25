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

        var armMeta = new (string? ValVar, IrType? ElemType, bool IsSend, bool SendOwned, string? BindingName)[n];

        for (int i = 0; i < n; i++)
        {
            switch (sel.Arms[i])
            {
                case SelectRecvArm r:
                {
                    var chVal = exprs.EmitExpr(r.ChannelExpr, sb, scope, fnState, indent);
                    string chTmp = types.HoistToTemp(sb, fnState, chVal, indent);
                    if (chVal.IsOwned && chVal.Type.ContainsRef)
                        fnState.PushCleanup(chTmp, chVal.Type, isTemp: true);
                    var elemType = (chVal.Type as IrInterfaceType)?.TypeArgs.FirstOrDefault() ?? IrType.Int64;
                    string recvVar = fnState.NextTemp($"selr_{i}");
                    CEmissionState.AppendLine(sb, indent, $"{types.CType(elemType)} {recvVar} = {types.ZeroExpr(elemType)};");
                    CEmissionState.AppendLine(sb, indent, $"{opsVar}[{i}].kind = SHARD_SELECT_RECV;");
                    CEmissionState.AppendLine(sb, indent, $"{opsVar}[{i}].chan = (ShardChannel*)({chTmp}).data;");
                    CEmissionState.AppendLine(sb, indent, $"{opsVar}[{i}].value_ptr = &{recvVar};");
                    armMeta[i] = (recvVar, elemType, false, false, r.BindingName);
                    break;
                }
                case SelectSendArm s:
                {
                    var chVal = exprs.EmitExpr(s.ChannelExpr, sb, scope, fnState, indent);
                    string chTmp = types.HoistToTemp(sb, fnState, chVal, indent);
                    if (chVal.IsOwned && chVal.Type.ContainsRef)
                        fnState.PushCleanup(chTmp, chVal.Type, isTemp: true);
                    var elemType = (chVal.Type as IrInterfaceType)?.TypeArgs.FirstOrDefault();
                    var sendVal = exprs.EmitExpr(s.ValueExpr, sb, scope, fnState, indent, elemType);
                    if (elemType is not null)
                        sendVal = types.EmitConvert(sb, fnState, sendVal, elemType, indent);
                    sendVal = types.EnsureOwned(sb, fnState, sendVal, indent);
                    string sendTmp = types.HoistToTemp(sb, fnState, sendVal, indent);
                    CEmissionState.AppendLine(sb, indent, $"{opsVar}[{i}].kind = SHARD_SELECT_SEND;");
                    CEmissionState.AppendLine(sb, indent, $"{opsVar}[{i}].chan = (ShardChannel*)({chTmp}).data;");
                    CEmissionState.AppendLine(sb, indent, $"{opsVar}[{i}].value_ptr = &{sendTmp};");
                    armMeta[i] = (sendTmp, sendVal.Type, true, sendVal.IsOwned, null);
                    break;
                }
                case SelectAfterArm a:
                {
                    var durVal = exprs.EmitExpr(a.DurationExpr, sb, scope, fnState, indent);
                    string durTmp = types.HoistToTemp(sb, fnState, durVal, indent);
                    if (durVal.IsOwned && durVal.Type.ContainsRef)
                        fnState.PushCleanup(durTmp, durVal.Type, isTemp: true);
                    CEmissionState.AppendLine(sb, indent, $"{opsVar}[{i}].kind = SHARD_SELECT_AFTER;");
                    CEmissionState.AppendLine(sb, indent, $"{opsVar}[{i}].duration_ms = ({durTmp} != NULL ? {durTmp}->millis : INT64_C(0));");
                    break;
                }
                case SelectCancelledArm:
                    CEmissionState.AppendLine(sb, indent, $"{opsVar}[{i}].kind = SHARD_SELECT_CANCELLED;");
                    break;
                case SelectElseArm:
                    CEmissionState.AppendLine(sb, indent, $"{opsVar}[{i}].kind = SHARD_SELECT_ELSE;");
                    break;
            }
        }

        string capCancelExpr = concurrency.TryResolveActiveCancelExpr(scope, calls, sb, fnState, indent);
        string winVar = fnState.NextTemp("selwin");
        CEmissionState.AppendLine(sb, indent, $"int32_t {winVar} = shard_select({opsVar}, {n}, {capCancelExpr});");

        // Release send values belonging to non-winning arms (or winning arm if channel deep-copied it!).
        for (int i = 0; i < n; i++)
        {
            var meta = armMeta[i];
            if (meta.IsSend && meta.SendOwned && meta.ValVar is not null && meta.ElemType is { ContainsRef: true })
            {
                CEmissionState.AppendLine(sb, indent, $"if ({winVar} != {i} || shard_channel_is_shared({opsVar}[{i}].chan)) {{");
                types.EmitReleaseStmt(sb, meta.ValVar, meta.ElemType, indent + 1);
                CEmissionState.AppendLine(sb, indent, "}");
            }
        }

        // Release hoisted channel / duration temporaries after shard_select finishes.
        types.PopAndEmitCleanupReleases(sb, fnState, tempStart, indent);

        if (fnState.UnwindEnabled)
            calls.EmitUnwindReturn(sb, fnState, indent);

        // Use if / else if (NOT switch) so `break;` and `continue;` inside arm bodies hit the enclosing loop!
        for (int i = 0; i < n; i++)
        {
            var arm = sel.Arms[i];
            var meta = armMeta[i];
            string cond = i == 0 ? $"if ({winVar} == {i}) {{" : $"}} else if ({winVar} == {i}) {{";
            CEmissionState.AppendLine(sb, indent, cond);
            int armCleanupStart = fnState.Cleanups.Count;
            var armScope = new CEmitterScope(scope, armCleanupStart);
            if (!meta.IsSend && meta.ValVar is not null && meta.ElemType is not null)
            {
                if (meta.BindingName is not null)
                {
                    armScope.Locals[meta.BindingName] = new CLocalVar(meta.BindingName, meta.ValVar, meta.ElemType, false, false, false);
                    if (meta.ElemType.ContainsRef)
                        fnState.PushCleanup(meta.ValVar, meta.ElemType);
                }
                else if (meta.ElemType.ContainsRef)
                {
                    types.EmitReleaseStmt(sb, meta.ValVar, meta.ElemType, indent + 1);
                }
            }

            if (arm.BodyStmt is not null)
            {
                stmts.EmitStmt(sb, arm.BodyStmt, armScope, fnState, indent + 1);
            }
            else if (arm.BodyExpr is not null)
            {
                if (isStatement || resultVar is null)
                {
                    var br = exprs.EmitExpr(arm.BodyExpr, sb, armScope, fnState, indent + 1, IrType.Void);
                    if (br.IsOwned && br.Type.ContainsRef && !string.IsNullOrEmpty(br.Code))
                    {
                        string tmp = types.HoistToTemp(sb, fnState, br, indent + 1);
                        types.EmitReleaseStmt(sb, tmp, br.Type, indent + 1);
                    }
                }
                else
                {
                    var br = exprs.EmitExpr(arm.BodyExpr, sb, armScope, fnState, indent + 1, resultType);
                    br = types.EmitConvert(sb, fnState, br, resultType, indent + 1);
                    br = types.EnsureOwned(sb, fnState, br, indent + 1);
                    fnState.MarkCleanupMoved(br.Code);
                    CEmissionState.AppendLine(sb, indent + 1, $"{resultVar} = {br.Code};");
                }
            }

            types.PopAndEmitCleanupReleases(sb, fnState, armCleanupStart, indent + 1);
        }
        CEmissionState.AppendLine(sb, indent, "}");
    }
}
