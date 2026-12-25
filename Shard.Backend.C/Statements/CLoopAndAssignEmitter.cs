using System.Text;
using Shard.Backend.C.Ir;
using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C.Statements;

/// <summary>
/// Emits assignments (including compound/index/member lvalues) and loop constructs
/// (<c>while</c>, range <c>for</c>, <c>for-in</c>, and C-style <c>for</c>).
/// </summary>
internal sealed class CLoopAndAssignEmitter(
    CEmissionState state,
    CTypeEmitter types,
    CAmbientEmitter ambients,
    CCallEmitter calls,
    CExpressionEmitter exprs,
    CStatementEmitter stmts)
{
    private IrProgram Ir => state.Ir;
    private ISymbolTable Symbols => state.Symbols;

    public void EmitAssignStmt(StringBuilder sb, AssignStmt assign, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        int tempStart = fnState.Cleanups.Count;
        bool isCompound = assign.Operator is "+=" or "-=" or "*=" or "/=" or "%=";

        if (assign.Target is IndexExpr idx && TryEmitIndexAssign(sb, idx, assign, isCompound, scope, fnState, indent))
        {
            types.PopAndEmitCleanupReleases(sb, fnState, tempStart, indent);
            return;
        }

        if (isCompound)
        {
            var cur = exprs.EmitExpr(assign.Target, sb, scope, fnState, indent);
            string curTmp = types.HoistToTemp(sb, fnState, cur, indent);
            var delta = exprs.EmitExpr(assign.Value, sb, scope, fnState, indent, cur.Type);
            var computed = ApplyCompoundOp(sb, assign.Operator, new CExprResult(curTmp, cur.Type, false), delta, fnState, indent);
            EmitLValueAssign(sb, assign.Target, computed, scope, fnState, indent);
        }
        else
        {
            IrType? targetType = InferLValueType(assign.Target, scope);
            var rhs = exprs.EmitExpr(assign.Value, sb, scope, fnState, indent, targetType);
            EmitLValueAssign(sb, assign.Target, rhs, scope, fnState, indent);
        }

        types.PopAndEmitCleanupReleases(sb, fnState, tempStart, indent);
    }

    private bool TryEmitIndexAssign(
        StringBuilder sb,
        IndexExpr idx,
        AssignStmt assign,
        bool isCompound,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        var target = exprs.EmitExpr(idx.Target, sb, scope, fnState, indent);
        string targetTmp = types.HoistToTemp(sb, fnState, target, indent);
        if (target.IsOwned && target.Type.ContainsRef) fnState.PushCleanup(targetTmp, target.Type, isTemp: true);
        var index = exprs.EmitExpr(idx.Index, sb, scope, fnState, indent);
        string idxTmp = types.HoistToTemp(sb, fnState, index, indent);
        if (index.IsOwned && index.Type.ContainsRef) fnState.PushCleanup(idxTmp, index.Type, isTemp: true);

        if (target.Type is IrRawArrayType arrType)
        {
            EmitRawArrayIndexAssign(sb, targetTmp, idxTmp, arrType, assign, isCompound, scope, fnState, indent);
            return true;
        }

        if (target.Type is IrImplType implTarget)
        {
            var irImpl = Ir.FindImplByMangled(implTarget.MangledName) ?? Ir.FindImpl(implTarget.CanonicalKey);
            if (irImpl is null)
                return false;
            var ifaceT = irImpl.InterfaceType;
            string vtExpr = types.GetImplVTableCastExpr(implTarget, ifaceT);
            string fatTmp = fnState.NextTemp("fat");
            CEmissionState.AppendLine(sb, indent, $"{types.CType(ifaceT)} {fatTmp} = ({types.CType(ifaceT)}){{ (void*){targetTmp}, {vtExpr} }};");
            EmitInterfaceIndexAssign(sb, fatTmp, ifaceT, idxTmp, index.Type, assign, isCompound, scope, fnState, indent);
            return true;
        }

        if (target.Type is IrInterfaceType ifaceType)
        {
            EmitInterfaceIndexAssign(sb, targetTmp, ifaceType, idxTmp, index.Type, assign, isCompound, scope, fnState, indent);
            return true;
        }

        return false;
    }

    private void EmitRawArrayIndexAssign(
        StringBuilder sb,
        string targetTmp,
        string idxTmp,
        IrRawArrayType arrType,
        AssignStmt assign,
        bool isCompound,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        CExprResult rhsVal;
        if (isCompound)
        {
            CEmissionState.AppendLine(sb, indent, $"shard_check_bounds({idxTmp}, ({targetTmp})->length, \"RawArray index out of bounds\");");
            if (fnState.UnwindEnabled) calls.EmitUnwindReturn(sb, fnState, indent);
            var curVal = new CExprResult($"({targetTmp})->data[{idxTmp}]", arrType.ElementType, false);
            var delta = exprs.EmitExpr(assign.Value, sb, scope, fnState, indent, arrType.ElementType);
            rhsVal = ApplyCompoundOp(sb, assign.Operator, curVal, delta, fnState, indent);
        }
        else
        {
            rhsVal = exprs.EmitExpr(assign.Value, sb, scope, fnState, indent, arrType.ElementType);
        }
        CEmissionState.AppendLine(sb, indent, $"shard_check_bounds({idxTmp}, ({targetTmp})->length, \"RawArray index out of bounds\");");
        if (fnState.UnwindEnabled) calls.EmitUnwindReturn(sb, fnState, indent);
        AssignSlot(sb, $"({targetTmp})->data[{idxTmp}]", arrType.ElementType, rhsVal, fnState, indent);
    }

    private void EmitInterfaceIndexAssign(
        StringBuilder sb,
        string recvExpr,
        IrInterfaceType ifaceType,
        string idxTmp,
        IrType idxType,
        AssignStmt assign,
        bool isCompound,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        var recv = new CExprResult(recvExpr, ifaceType, false);
        var idxArg = new CExprResult(idxTmp, idxType, false);
        CExprResult rhsVal;
        if (isCompound)
        {
            var curVal = calls.EmitInterfaceMethodCall(null, recv, ifaceType, "get", sb, scope, fnState, indent, null, preEvaluatedArgs: [idxArg]);
            var delta = exprs.EmitExpr(assign.Value, sb, scope, fnState, indent, curVal.Type);
            rhsVal = ApplyCompoundOp(sb, assign.Operator, curVal, delta, fnState, indent);
        }
        else
        {
            rhsVal = exprs.EmitExpr(assign.Value, sb, scope, fnState, indent);
        }
        calls.EmitInterfaceMethodCall(null, recv, ifaceType, "set", sb, scope, fnState, indent, IrType.Void, preEvaluatedArgs: [idxArg, rhsVal]);
    }

    public void EmitLValueAssign(StringBuilder sb, Expr target, CExprResult rhs, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        if (target is IdentifierExpr id)
        {
            if (scope.TryLookupLocal(id.Name) is { } local)
            {
                AssignSlot(sb, local.IsByRef ? $"(*{local.CName})" : local.CName, local.Type, rhs, fnState, indent);
                return;
            }
            if (exprs.TryResolveEnclosingImplMember(id.Name, scope.EnclosingImpl, scope.EnclosingThisCExpr) is { } encMem)
            {
                AssignSlot(sb, encMem.Code, encMem.Type, rhs, fnState, indent);
                return;
            }
            if (scope.EnclosingLibrary is { } encLib
                && encLib.StaticFields.FirstOrDefault(f => f.Name == id.Name) is { } sf)
            {
                AssignSlot(sb, state.GetStaticFieldCName(encLib, sf), sf.Type, rhs, fnState, indent);
            }
            return;
        }

        if (target is MemberAccessExpr ma)
            EmitMemberLValueAssign(sb, ma, rhs, scope, fnState, indent);
    }

    private void EmitMemberLValueAssign(StringBuilder sb, MemberAccessExpr ma, CExprResult rhs, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        var recv = exprs.EmitExpr(ma.Target, sb, scope, fnState, indent);
        string recvTmp = types.HoistToTemp(sb, fnState, recv, indent);
        if (recv.IsOwned && recv.Type.ContainsRef) fnState.PushCleanup(recvTmp, recv.Type, isTemp: true);
        var effType = recv.Type is IrOptionType { IsBareNullableRef: true } optBare ? optBare.InnerType : recv.Type;

        if (effType is IrDataType dataType && Ir.FindData(dataType.CanonicalKey)?.Fields.FirstOrDefault(f => f.Name == ma.MemberName) is { } df)
        {
            AssignSlot(sb, $"({recvTmp})->{df.MangledName}", df.Type, rhs, fnState, indent);
            return;
        }
        if (effType is IrImplType implType && (Ir.FindImplByMangled(implType.MangledName) ?? Ir.FindImpl(implType.CanonicalKey))?.Fields.FirstOrDefault(f => f.Name == ma.MemberName) is { } imf)
        {
            AssignSlot(sb, $"({recvTmp})->{imf.MangledName}", imf.Type, rhs, fnState, indent);
            return;
        }
        if (effType is IrInterfaceType ifaceType && Ir.FindInterface(ifaceType.CanonicalKey)?.Fields.FirstOrDefault(f => f.Name == ma.MemberName) is { SetterSlotName: not null } fSlot)
        {
            var conv = types.EmitConvert(sb, fnState, rhs, fSlot.Type, indent);
            string vTmp = types.HoistToTemp(sb, fnState, conv, indent);
            CEmissionState.AppendLine(sb, indent, $"({recvTmp}).vtable->{fSlot.SetterSlotName}(({recvTmp}).data, {vTmp});");
            if (conv.IsOwned) types.EmitReleaseStmt(sb, vTmp, fSlot.Type, indent);
        }
    }

    private void AssignSlot(StringBuilder sb, string lhsExpr, IrType lhsType, CExprResult rhs, CFunctionState fnState, int indent)
    {
        var conv = types.EmitConvert(sb, fnState, rhs, lhsType, indent);
        conv = types.EnsureOwned(sb, fnState, conv, indent);
        fnState.MarkCleanupMoved(conv.Code);
        if (lhsType.ContainsRef)
        {
            string oldTmp = fnState.NextTemp("old");
            CEmissionState.AppendLine(sb, indent, $"{types.CType(lhsType)} {oldTmp} = {lhsExpr};");
            CEmissionState.AppendLine(sb, indent, $"{lhsExpr} = {conv.Code};");
            types.EmitReleaseStmt(sb, oldTmp, lhsType, indent);
        }
        else
        {
            CEmissionState.AppendLine(sb, indent, $"{lhsExpr} = {conv.Code};");
        }
    }

    private IrType? InferLValueType(Expr target, CEmitterScope scope)
    {
        if (target is IdentifierExpr id)
        {
            if (scope.TryLookupLocal(id.Name) is { } l) return l.Type;
            if (scope.EnclosingImpl?.Fields.FirstOrDefault(f => f.Name == id.Name) is { } imf) return imf.Type;
            if (scope.EnclosingLibrary?.StaticFields.FirstOrDefault(f => f.Name == id.Name) is { } lf) return lf.Type;
        }
        return calls.ResolveIrType(Symbols.GetExprType(target), scope, defaultFunctionScoped: false);
    }

    private CExprResult ApplyCompoundOp(StringBuilder sb, string op, CExprResult lhs, CExprResult rhs, CFunctionState fnState, int indent)
    {
        if (op == "+=" && (lhs.Type is IrStringType || rhs.Type is IrStringType))
        {
            string sbVar = fnState.NextTemp("sb");
            string outVar = fnState.NextTemp("cat");
            CEmissionState.AppendLine(sb, indent, $"ShardStringBuilder {sbVar};");
            CEmissionState.AppendLine(sb, indent, $"shard_sb_init(&{sbVar});");
            ambients.EmitAppendInterpValue(sb, sbVar, lhs.Code, lhs.Type, indent);
            ambients.EmitAppendInterpValue(sb, sbVar, rhs.Code, rhs.Type, indent);
            CEmissionState.AppendLine(sb, indent, $"ShardString* {outVar} = shard_sb_finish(&{sbVar});");
            return new CExprResult(outVar, IrType.String, true);
        }

        if (lhs.Type is IrPrimitiveType lp && CNumericEmitter.IntegerHelperPrefix(lp.Kind) is { } prefix)
        {
            string fn = op switch
            {
                "+=" => $"{prefix}_add",
                "-=" => $"{prefix}_sub",
                "*=" => $"{prefix}_mul",
                "/=" => $"{prefix}_div",
                "%=" => $"{prefix}_mod",
                _ => $"{prefix}_add"
            };
            string tmp = fnState.NextTemp("cmp");
            CEmissionState.AppendLine(sb, indent, $"{types.CType(lp)} {tmp} = {fn}({lhs.Code}, {rhs.Code});");
            if (fnState.UnwindEnabled && op is "/=" or "%=")
                calls.EmitUnwindReturn(sb, fnState, indent);
            return new CExprResult(tmp, lp, false);
        }

        return new CExprResult($"(({lhs.Code}) {op[..1]} ({rhs.Code}))", lhs.Type, false);
    }

    public void EmitWhileStmt(StringBuilder sb, WhileStmt whileStmt, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        int prevBreak = fnState.LoopBreakDepth;
        int prevCont = fnState.LoopContinueDepth;
        int loopDepth = fnState.Cleanups.Count;
        fnState.LoopBreakDepth = loopDepth;
        fnState.LoopContinueDepth = loopDepth;

        CEmissionState.AppendLine(sb, indent, "while (true) {");
        int condTempStart = fnState.Cleanups.Count;
        var cond = exprs.EmitExpr(whileStmt.Condition, sb, scope, fnState, indent + 1, IrType.Bool);
        string condTmp = types.HoistToTemp(sb, fnState, cond, indent + 1);
        types.PopAndEmitCleanupReleases(sb, fnState, condTempStart, indent + 1);
        CEmissionState.AppendLine(sb, indent + 1, $"if (!({condTmp})) break;");

        var bodyScope = new CEmitterScope(scope, fnState.Cleanups.Count);
        stmts.ApplyConditionNarrowing(whileStmt.Condition, bodyScope, positive: true, scope);
        stmts.EmitStmtOrBlockStatements(sb, whileStmt.Body, bodyScope, fnState, indent + 1);
        types.PopAndEmitCleanupReleases(sb, fnState, bodyScope.CleanupStartDepth, indent + 1);
        CEmissionState.AppendLine(sb, indent, "}");

        fnState.LoopBreakDepth = prevBreak;
        fnState.LoopContinueDepth = prevCont;
    }

    public void EmitForRangeStmt(StringBuilder sb, string varName, BinaryExpr range, Stmt body, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        int tempStart = fnState.Cleanups.Count;
        string startTmp = types.HoistToTemp(sb, fnState, exprs.EmitExpr(range.Left, sb, scope, fnState, indent, IrType.Int64), indent);
        string endTmp = types.HoistToTemp(sb, fnState, exprs.EmitExpr(range.Right, sb, scope, fnState, indent, IrType.Int64), indent);
        types.PopAndEmitCleanupReleases(sb, fnState, tempStart, indent);

        string loopVar = stmts.EnsureUniqueLocalCName(varName, scope, fnState);
        string firstFlag = fnState.NextTemp("first");
        int prevBreak = fnState.LoopBreakDepth;
        int prevCont = fnState.LoopContinueDepth;
        int loopDepth = fnState.Cleanups.Count;

        CEmissionState.AppendLine(sb, indent, "{");
        CEmissionState.AppendLine(sb, indent + 1, $"int64_t {loopVar} = {startTmp};");
        CEmissionState.AppendLine(sb, indent + 1, $"bool {firstFlag} = true;");
        CEmissionState.AppendLine(sb, indent + 1, "while (true) {");
        CEmissionState.AppendLine(sb, indent + 2, $"if (!{firstFlag}) {{ {loopVar} = shard_i64_add({loopVar}, INT64_C(1)); }}");
        CEmissionState.AppendLine(sb, indent + 2, $"{firstFlag} = false;");
        CEmissionState.AppendLine(sb, indent + 2, $"if ({loopVar} > {endTmp}) break;");

        fnState.LoopBreakDepth = loopDepth;
        fnState.LoopContinueDepth = loopDepth;
        var bodyScope = new CEmitterScope(scope, fnState.Cleanups.Count);
        bodyScope.Locals[varName] = new CLocalVar(varName, loopVar, IrType.Int64, false, false, false);
        stmts.EmitStmtOrBlockStatements(sb, body, bodyScope, fnState, indent + 2);
        types.PopAndEmitCleanupReleases(sb, fnState, bodyScope.CleanupStartDepth, indent + 2);
        CEmissionState.AppendLine(sb, indent + 1, "}");
        CEmissionState.AppendLine(sb, indent, "}");

        fnState.LoopBreakDepth = prevBreak;
        fnState.LoopContinueDepth = prevCont;
    }

    public void EmitForInStmt(StringBuilder sb, ForInStmt forIn, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        CEmissionState.AppendLine(sb, indent, "{");
        int outerDepth = fnState.Cleanups.Count;
        var col = types.EnsureOwned(sb, fnState, exprs.EmitExpr(forIn.Collection, sb, scope, fnState, indent + 1), indent + 1);
        string colTmp = types.HoistToTemp(sb, fnState, col, indent + 1);
        fnState.PushCleanup(colTmp, col.Type, isTemp: true);

        int prevBreak = fnState.LoopBreakDepth;
        int prevCont = fnState.LoopContinueDepth;

        if (col.Type is IrRawArrayType arrType)
            EmitForInRawArray(sb, forIn, colTmp, arrType, scope, fnState, indent + 1);
        else if (col.Type is IrStringType)
            EmitForInString(sb, forIn, colTmp, scope, fnState, indent + 1);
        else if (col.Type is IrInterfaceType ifaceType)
            EmitForInIterable(sb, forIn, colTmp, ifaceType, scope, fnState, indent + 1);

        fnState.LoopBreakDepth = prevBreak;
        fnState.LoopContinueDepth = prevCont;
        types.PopAndEmitCleanupReleases(sb, fnState, outerDepth, indent + 1);
        CEmissionState.AppendLine(sb, indent, "}");
    }

    private void EmitForInRawArray(StringBuilder sb, ForInStmt forIn, string colTmp, IrRawArrayType arrType, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        string idxVar = fnState.NextTemp("idx");
        CEmissionState.AppendLine(sb, indent, $"for (int64_t {idxVar} = INT64_C(0); {idxVar} < {colTmp}->length; {idxVar}++) {{");
        EmitForInBody(sb, forIn, arrType.ElementType, $"{colTmp}->data[{idxVar}]", retainElem: true, scope, fnState, indent + 1);
        CEmissionState.AppendLine(sb, indent, "}");
    }

    private void EmitForInString(StringBuilder sb, ForInStmt forIn, string colTmp, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        string curVar = fnState.NextTemp("scur");
        string elemVar = stmts.EnsureUniqueLocalCName(forIn.VarName, scope, fnState);
        CEmissionState.AppendLine(sb, indent, $"ShardStrCursor {curVar} = shard_str_cursor_new({colTmp});");
        CEmissionState.AppendLine(sb, indent, $"shard_char {elemVar} = 0u;");
        CEmissionState.AppendLine(sb, indent, $"while (shard_str_cursor_next(&{curVar}, &{elemVar})) {{");
        int iterDepth = fnState.Cleanups.Count;
        fnState.LoopBreakDepth = iterDepth;
        fnState.LoopContinueDepth = iterDepth;
        var bodyScope = new CEmitterScope(scope, iterDepth);
        bodyScope.Locals[forIn.VarName] = new CLocalVar(forIn.VarName, elemVar, IrType.Char, false, false, false);
        stmts.EmitStmtOrBlockStatements(sb, forIn.Body, bodyScope, fnState, indent + 1);
        types.PopAndEmitCleanupReleases(sb, fnState, iterDepth, indent + 1);
        CEmissionState.AppendLine(sb, indent, "}");
    }

    private void EmitForInIterable(StringBuilder sb, ForInStmt forIn, string colTmp, IrInterfaceType ifaceType, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        string? itKey = Symbols.FindBuiltinInterfaceKey("Iterator");
        bool isIterator = itKey is not null && ModulePathHelper.ShortName(ifaceType.BaseCanonicalKey) == "Iterator";
        IrInterfaceType? itIface = null;
        string itVar = fnState.NextTemp("it");

        if (isIterator)
        {
            itIface = ifaceType;
            CEmissionState.AppendLine(sb, indent, $"{types.CType(itIface)} {itVar} = {colTmp};");
        }
        else if (Symbols.FindBuiltinInterfaceKey("Iterable") is not null
            && Ir.FindInterface(ifaceType.CanonicalKey)?.Methods.FirstOrDefault(m => m.MethodName == "iterator") is { ReturnType: IrInterfaceType retIt } iterM)
        {
            itIface = retIt;
            CEmissionState.AppendLine(sb, indent, $"{types.CType(itIface)} {itVar} = {colTmp}.vtable->{iterM.MangledSlotName}({colTmp}.data);");
            fnState.PushCleanup(itVar, itIface, isTemp: true);
        }

        if (itIface is null || Ir.FindInterface(itIface.CanonicalKey) is not { } itDecl)
            return;
        var hasNextM = itDecl.Methods.FirstOrDefault(m => m.MethodName == "hasNext");
        var nextM = itDecl.Methods.FirstOrDefault(m => m.MethodName == "next");
        if (hasNextM is null || nextM is null)
            return;

        CEmissionState.AppendLine(sb, indent, $"while ({itVar}.data != NULL && {itVar}.vtable->{hasNextM.MangledSlotName}({itVar}.data)) {{");
        EmitForInBody(sb, forIn, nextM.ReturnType, $"{itVar}.vtable->{nextM.MangledSlotName}({itVar}.data)", retainElem: false, scope, fnState, indent + 1);
        CEmissionState.AppendLine(sb, indent, "}");
    }

    private void EmitForInBody(
        StringBuilder sb,
        ForInStmt forIn,
        IrType elemType,
        string elemInitExpr,
        bool retainElem,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        int iterDepth = fnState.Cleanups.Count;
        fnState.LoopBreakDepth = iterDepth;
        fnState.LoopContinueDepth = iterDepth;
        string elemVar = stmts.EnsureUniqueLocalCName(forIn.VarName, scope, fnState);
        CEmissionState.AppendLine(sb, indent, $"{types.CType(elemType)} {elemVar} = {elemInitExpr};");
        if (retainElem)
            types.EmitRetainStmt(sb, elemVar, elemType, indent);
        fnState.PushCleanup(elemVar, elemType, isTemp: false);
        var bodyScope = new CEmitterScope(scope, iterDepth);
        bodyScope.Locals[forIn.VarName] = new CLocalVar(forIn.VarName, elemVar, elemType, false, false, false);
        stmts.EmitStmtOrBlockStatements(sb, forIn.Body, bodyScope, fnState, indent);
        types.PopAndEmitCleanupReleases(sb, fnState, iterDepth, indent);
    }

    public void EmitForLoopStmt(StringBuilder sb, ForLoopStmt forLoop, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        CEmissionState.AppendLine(sb, indent, "{");
        var loopScope = new CEmitterScope(scope, fnState.Cleanups.Count);
        if (forLoop.Init is not null)
            stmts.EmitStmt(sb, forLoop.Init, loopScope, fnState, indent + 1);

        int prevBreak = fnState.LoopBreakDepth;
        int prevCont = fnState.LoopContinueDepth;
        int loopDepth = fnState.Cleanups.Count;
        string firstFlag = fnState.NextTemp("first");
        CEmissionState.AppendLine(sb, indent + 1, $"bool {firstFlag} = true;");
        CEmissionState.AppendLine(sb, indent + 1, "while (true) {");
        if (forLoop.Step is not null)
        {
            CEmissionState.AppendLine(sb, indent + 2, $"if (!{firstFlag}) {{");
            stmts.EmitStmt(sb, forLoop.Step, loopScope, fnState, indent + 3);
            CEmissionState.AppendLine(sb, indent + 2, "}");
        }
        CEmissionState.AppendLine(sb, indent + 2, $"{firstFlag} = false;");
        if (forLoop.Condition is not null)
        {
            int cStart = fnState.Cleanups.Count;
            string cTmp = types.HoistToTemp(sb, fnState, exprs.EmitExpr(forLoop.Condition, sb, loopScope, fnState, indent + 2, IrType.Bool), indent + 2);
            types.PopAndEmitCleanupReleases(sb, fnState, cStart, indent + 2);
            CEmissionState.AppendLine(sb, indent + 2, $"if (!({cTmp})) break;");
        }

        fnState.LoopBreakDepth = loopDepth;
        fnState.LoopContinueDepth = loopDepth;
        var bodyScope = new CEmitterScope(loopScope, fnState.Cleanups.Count);
        stmts.EmitStmtOrBlockStatements(sb, forLoop.Body, bodyScope, fnState, indent + 2);
        types.PopAndEmitCleanupReleases(sb, fnState, bodyScope.CleanupStartDepth, indent + 2);
        CEmissionState.AppendLine(sb, indent + 1, "}");

        fnState.LoopBreakDepth = prevBreak;
        fnState.LoopContinueDepth = prevCont;
        types.PopAndEmitCleanupReleases(sb, fnState, loopScope.CleanupStartDepth, indent + 1);
        CEmissionState.AppendLine(sb, indent, "}");
    }
}
