using System.Text;
using Shard.Compiler.Ast;
using Shard.Backend.C.Adt;
using Shard.Backend.C.Ir;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C;

internal sealed class CStatementEmitter(
    CEmissionState state,
    CTypeEmitter types,
    CAmbientEmitter ambients,
    CCallEmitter calls,
    CExpressionEmitter exprs)
{
    public CImplAndLambdaEmitter ImplEmitter { get; set; } = null!;
    public CMatchEmitter MatchEmitter { get; set; } = null!;
    public Concurrency.CSelectEmitter SelectEmitter { get; set; } = null!;

    private IrProgram Ir => state.Ir;
    private ISymbolTable Symbols => state.Symbols;

    public void EmitFunctionForwardDecl(StringBuilder sb, IrFunctionDecl irFn)
    {
        if (irFn.IsIntrinsic || (irFn.IsLocalFunction && irFn.TypeArgs.Count == 0))
            return;
        sb.AppendLine($"{BuildFunctionSignature(irFn)};");
    }

    public void EmitFunctionBody(StringBuilder sb, IrFunctionDecl irFn)
    {
        if (irFn.IsIntrinsic || (irFn.IsLocalFunction && irFn.TypeArgs.Count == 0) || irFn.Decl.Body is null)
            return;

        var fnState = new CFunctionState
        {
            CurrentReturnType = irFn.ReturnType,
            CurrentResultErrorType = (irFn.ReturnType as IrResultType)?.ErrorType,
            UsesCompiler = irFn.UsesCompiler,
            UnwindEnabled = Ir.UsesUnwind,
            CurrentFunctionName = irFn.MangledName
        };

        var scope = new CEmitterScope(null, 0)
        {
            TypeMap = irFn.TypeMap,
            EnclosingLibrary = irFn.OwnerLibraryKey is not null ? Ir.FindLibrary(irFn.OwnerLibraryKey) : null
        };
        if (irFn.IsLocalFunction && Ir.Mode == Shard.Compiler.Pipeline.CompileMode.Test && Symbols.FindBuiltinInterfaceKey("TestRunner") is { } trKey)
            scope.AddCapability(new CCapEntry(trKey, "TestRunner", IrTypeConverter.MakeInterface(trKey, []), null, "sh_rt_test_runner", true));

        sb.AppendLine($"{BuildFunctionSignature(irFn)} {{");
        foreach (var p in irFn.Parameters)
        {
            scope.Locals[p.Name] = new CLocalVar(p.Name, p.MangledName, p.Type, false, false, p.IsMutable);
            sb.AppendLine($"    (void){p.MangledName};");
        }
        foreach (var c in irFn.CapParams)
        {
            scope.AddCapability(new CCapEntry(c.CapabilityKey, ModulePathHelper.ShortName(c.InterfaceType.BaseCanonicalKey), c.InterfaceType, c.Alias, c.MangledName, c.IsMutable));
            if (c.Alias is not null)
                scope.Locals[c.Alias] = new CLocalVar(c.Alias, c.MangledName, c.InterfaceType, false, false, c.IsMutable);
            sb.AppendLine($"    (void){c.MangledName};");
        }
        if (irFn.UsesCompiler)
            sb.AppendLine("    (void)sh_arg_names; (void)sh_arg_exprs; (void)sh_arg_count;");

        EmitBodyCore(sb, irFn.Decl.Body, irFn.ReturnType, scope, fnState, 1, irFn.Decl, irFn.Parameters);
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private string BuildFunctionSignature(IrFunctionDecl irFn)
    {
        var sig = new List<string>();
        foreach (var p in irFn.Parameters)
            sig.Add($"{types.CType(p.Type)} {p.MangledName}");
        foreach (var c in irFn.CapParams)
            sig.Add($"{types.CType(c.InterfaceType)} {c.MangledName}");
        if (irFn.UsesCompiler)
        {
            sig.Add("const char* const* sh_arg_names");
            sig.Add("const char* const* sh_arg_exprs");
            sig.Add("int64_t sh_arg_count");
        }
        string paramList = sig.Count == 0 ? "void" : string.Join(", ", sig);
        return $"{types.CReturnType(irFn.ReturnType)} {irFn.MangledName}({paramList})";
    }

    public void EmitBodyCore(
        StringBuilder sb,
        FunctionBody body,
        IrType returnType,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        FunctionDecl? fnDecl = null,
        IReadOnlyList<IrParam>? parameters = null)
    {
        switch (body)
        {
            case BlockBody bb:
                foreach (var stmt in bb.Block.Statements)
                    EmitStmt(sb, stmt, scope, fnState, indent);
                types.PopAndEmitCleanupReleases(sb, fnState, scope.CleanupStartDepth, indent);
                if (returnType is IrUnitType)
                    CEmissionState.AppendLine(sb, indent, "return SHARD_UNIT;");
                else if (returnType is IrResultType rt && rt.ValueType is IrUnitType)
                    CEmissionState.AppendLine(sb, indent, $"return ({types.CType(rt)}){{ .is_ok = true, .value = SHARD_UNIT }};");
                else if (returnType is not IrVoidType)
                    CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(returnType)};");
                break;

            case ExpressionBody eb:
                if (returnType is IrVoidType)
                {
                    int exprDepth = fnState.Cleanups.Count;
                    var res = exprs.EmitExpr(eb.Expression, sb, scope, fnState, indent, IrType.Void);
                    if (res.IsOwned && res.Type.ContainsRef && !string.IsNullOrEmpty(res.Code))
                    {
                        string tmp = types.HoistToTemp(sb, fnState, res, indent);
                        types.EmitReleaseStmt(sb, tmp, res.Type, indent);
                    }
                    types.PopAndEmitCleanupReleases(sb, fnState, exprDepth, indent);
                }
                else
                {
                    EmitReturnStmt(sb, eb.Expression, scope, fnState, indent);
                }
                break;

            case DelegatedBody db:
                if (fnDecl is not null)
                {
                    int delDepth = fnState.Cleanups.Count;
                    var targetVal = exprs.EmitExpr(db.Target, sb, scope, fnState, indent);
                    if (targetVal.Type is IrImplType delImplT)
                    {
                        var delImpl = Ir.FindImplByMangled(delImplT.MangledName) ?? Ir.FindImpl(delImplT.CanonicalKey);
                        if (delImpl is not null)
                            targetVal = types.EmitConvert(sb, fnState, targetVal, delImpl.InterfaceType, indent);
                    }
                    var preArgs = (parameters ?? [])
                        .Select(p => new CExprResult(p.MangledName, p.Type, false))
                        .ToList();
                    CExprResult res = new("", IrType.Void, false);
                    if (targetVal.Type is IrInterfaceType delIfaceT)
                    {
                        res = calls.EmitInterfaceMethodCall(
                            null,
                            targetVal,
                            delIfaceT,
                            fnDecl.Name,
                            sb,
                            scope,
                            fnState,
                            indent,
                            returnType,
                            forwardCallerCompilerArgs: fnState.UsesCompiler,
                            preEvaluatedArgs: preArgs);
                    }
                    if (returnType is IrVoidType)
                    {
                        if (res.IsOwned && res.Type.ContainsRef && !string.IsNullOrEmpty(res.Code))
                        {
                            string tmp = types.HoistToTemp(sb, fnState, res, indent);
                            types.EmitReleaseStmt(sb, tmp, res.Type, indent);
                        }
                        types.PopAndEmitCleanupReleases(sb, fnState, delDepth, indent);
                    }
                    else if (!string.IsNullOrEmpty(res.Code))
                    {
                        res = types.EmitConvert(sb, fnState, res, returnType, indent);
                        res = types.EnsureOwned(sb, fnState, res, indent);
                        fnState.MarkCleanupMoved(res.Code);
                        string retTmp = types.HoistToTemp(sb, fnState, res, indent);
                        types.PopAndEmitCleanupReleases(sb, fnState, delDepth, indent);
                        CEmissionState.AppendLine(sb, indent, $"return {retTmp};");
                    }
                    else
                    {
                        types.PopAndEmitCleanupReleases(sb, fnState, delDepth, indent);
                        CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(returnType)};");
                    }
                }
                else if (returnType is not IrVoidType)
                {
                    CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(returnType)};");
                }
                break;
        }
    }

    public void EmitStaticInit(StringBuilder sb)
    {
        sb.AppendLine("void __shard_static_init(void) {");
        var fnState = new CFunctionState
        {
            CurrentReturnType = IrType.Void,
            UsesCompiler = false,
            UnwindEnabled = Ir.UsesUnwind,
            IsStaticInit = true
        };
        var scope = new CEmitterScope(null, 0);
        bool any = false;

        foreach (var lib in Ir.Libraries)
        {
            foreach (var f in lib.StaticFields)
            {
                if (f.Initializer is null)
                    continue;
                any = true;
                string cName = state.GetStaticFieldCName(lib, f);
                int stmtDepth = fnState.Cleanups.Count;
                var val = exprs.EmitExpr(f.Initializer, sb, scope, fnState, 1, f.Type);
                val = types.EmitConvert(sb, fnState, val, f.Type, 1);
                val = types.EnsureOwned(sb, fnState, val, 1);
                CEmissionState.AppendLine(sb, 1, $"{cName} = {val.Code};");
                types.PopAndEmitCleanupReleases(sb, fnState, stmtDepth, 1);
            }
        }

        if (!any)
            sb.AppendLine("    /* no static field initializers */");
        sb.AppendLine("}");
        sb.AppendLine();
    }

    public void EmitBlock(StringBuilder sb, BlockStmt block, CEmitterScope parentScope, CFunctionState fnState, int indent)
    {
        CEmissionState.AppendLine(sb, indent, "{");
        var blockScope = new CEmitterScope(parentScope, fnState.Cleanups.Count);
        foreach (var stmt in block.Statements)
            EmitStmt(sb, stmt, blockScope, fnState, indent + 1);
        types.PopAndEmitCleanupReleases(sb, fnState, blockScope.CleanupStartDepth, indent + 1);
        CEmissionState.AppendLine(sb, indent, "}");
    }

    public void EmitStmt(StringBuilder sb, Stmt stmt, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        switch (stmt)
        {
            case BlockStmt block:
                EmitBlock(sb, block, scope, fnState, indent);
                break;

            case VarDeclStmt vd:
                EmitVarDecl(sb, vd, scope, fnState, indent);
                break;

            case AssignStmt assign:
                EmitAssignStmt(sb, assign, scope, fnState, indent);
                break;

            case ExprStmt es:
                EmitExprStmt(sb, es.Expression, scope, fnState, indent);
                break;

            case ReturnStmt ret:
                EmitReturnStmt(sb, ret.Value, scope, fnState, indent);
                break;

            case BreakStmt:
                if (fnState.LoopBreakDepth >= 0)
                    types.EmitCleanupReleases(sb, fnState, fnState.LoopBreakDepth, indent);
                CEmissionState.AppendLine(sb, indent, "break;");
                break;

            case ContinueStmt:
                if (fnState.LoopContinueDepth >= 0)
                    types.EmitCleanupReleases(sb, fnState, fnState.LoopContinueDepth, indent);
                CEmissionState.AppendLine(sb, indent, "continue;");
                break;

            case IfStmt ifStmt:
                EmitIfStmt(sb, ifStmt, scope, fnState, indent);
                break;

            case WhileStmt whileStmt:
                EmitWhileStmt(sb, whileStmt, scope, fnState, indent);
                break;

            case ForStmt forRange when forRange.Range is BinaryExpr { Operator: ".." } range:
                EmitForRangeStmt(sb, forRange.VarName, range, forRange.Body, scope, fnState, indent);
                break;

            case ForInStmt forIn:
                EmitForInStmt(sb, forIn, scope, fnState, indent);
                break;

            case ForLoopStmt forLoop:
                EmitForLoopStmt(sb, forLoop, scope, fnState, indent);
                break;

            case UseStmt useStmt:
                EmitUseStmt(sb, useStmt, scope, fnState, indent);
                break;

            case RevokeStmt rev:
                EmitRevokeStmt(rev, scope);
                break;

            case UselibStmt sel:
                EmitUselibStmt(sel, scope);
                break;

            case LocalFunctionStmt lf:
                EmitLocalFunctionStmt(sb, lf, scope, fnState, indent);
                break;

            case TestStmt testStmt:
                EmitNestedTestStmt(sb, testStmt, scope, fnState, indent);
                break;
        }
    }

    private void EmitVarDecl(StringBuilder sb, VarDeclStmt vd, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        IrType varType = vd.ExplicitType is not null
            ? calls.ResolveIrType(ShardType.FromTypeRef(vd.ExplicitType, Symbols), scope, defaultFunctionScoped: false)
            : (vd.Initializer is not null ? calls.ResolveIrType(Symbols.GetExprType(vd.Initializer), scope, defaultFunctionScoped: false) : IrType.Int64);

        if (varType is IrVoidType || varType is IrNullType)
        {
            if (vd.Initializer is not null)
                varType = calls.ResolveIrType(Symbols.GetExprType(vd.Initializer), scope, defaultFunctionScoped: false);
        }

        string cName = EnsureUniqueLocalCName(vd.Name, scope, fnState);
        int tempStart = fnState.Cleanups.Count;

        if (vd.Initializer is not null)
        {
            // Check if initializer is a scoped lambda or anon impl!
            bool initIsScopedLambda = vd.ExplicitType is null && vd.Initializer is LambdaExpr le && Ir.IsScopedLambda(le);
            if (initIsScopedLambda)
                varType = calls.ResolveIrType(Symbols.GetExprType(vd.Initializer), scope, defaultFunctionScoped: true);
            bool allowScoped = varType is IrFunctionType { IsScoped: true };
            var initVal = exprs.EmitExpr(vd.Initializer, sb, scope, fnState, indent, varType, allowScopedLambda: allowScoped);
            if (vd.ExplicitType is null && varType is IrVoidType or IrNullType)
                varType = initVal.Type;
            // If initializer produced a scoped closure/impl without explicit type, match its scoped type!
            if (vd.ExplicitType is null && initVal.Type is IrFunctionType { IsScoped: true } scopedFt)
                varType = scopedFt;
            initVal = types.EmitConvert(sb, fnState, initVal, varType, indent);
            initVal = types.EnsureOwned(sb, fnState, initVal, indent);
            // If initVal came from a temp cleanup entry, mark moved so we transfer ownership cleanly!
            fnState.MarkCleanupMoved(initVal.Code);
            types.PopAndEmitCleanupReleases(sb, fnState, tempStart, indent);
            CEmissionState.AppendLine(sb, indent, $"{types.CType(varType)} {cName} = {initVal.Code};");
        }
        else
        {
            CEmissionState.AppendLine(sb, indent, $"{types.CType(varType)} {cName} = {types.ZeroExpr(varType)};");
        }

        CEmissionState.AppendLine(sb, indent, $"(void){cName};");
        scope.Locals[vd.Name] = new CLocalVar(vd.Name, cName, varType, vd.IsVar, false, vd.IsMutable);
        fnState.PushCleanup(cName, varType, isTemp: false);
    }

    private void EmitAssignStmt(StringBuilder sb, AssignStmt assign, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        int tempStart = fnState.Cleanups.Count;

        // Compound assignment: target += / -= / *= / /= / %= value
        bool isCompound = assign.Operator is "+=" or "-=" or "*=" or "/=" or "%=";
        if (assign.Target is IndexExpr idx)
        {
            var target = exprs.EmitExpr(idx.Target, sb, scope, fnState, indent);
            string targetTmp = types.HoistToTemp(sb, fnState, target, indent);
            if (target.IsOwned && target.Type.ContainsRef) fnState.PushCleanup(targetTmp, target.Type, isTemp: true);
            var index = exprs.EmitExpr(idx.Index, sb, scope, fnState, indent);
            string idxTmp = types.HoistToTemp(sb, fnState, index, indent);
            if (index.IsOwned && index.Type.ContainsRef) fnState.PushCleanup(idxTmp, index.Type, isTemp: true);

            if (target.Type is IrRawArrayType arrType)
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
                rhsVal = types.EmitConvert(sb, fnState, rhsVal, arrType.ElementType, indent);
                rhsVal = types.EnsureOwned(sb, fnState, rhsVal, indent);
                fnState.MarkCleanupMoved(rhsVal.Code);
                CEmissionState.AppendLine(sb, indent, $"shard_check_bounds({idxTmp}, ({targetTmp})->length, \"RawArray index out of bounds\");");
                if (fnState.UnwindEnabled) calls.EmitUnwindReturn(sb, fnState, indent);
                if (arrType.ElementType.ContainsRef)
                {
                    string oldTmp = fnState.NextTemp("old");
                    CEmissionState.AppendLine(sb, indent, $"{types.CType(arrType.ElementType)} {oldTmp} = ({targetTmp})->data[{idxTmp}];");
                    CEmissionState.AppendLine(sb, indent, $"({targetTmp})->data[{idxTmp}] = {rhsVal.Code};");
                    types.EmitReleaseStmt(sb, oldTmp, arrType.ElementType, indent);
                }
                else
                {
                    CEmissionState.AppendLine(sb, indent, $"({targetTmp})->data[{idxTmp}] = {rhsVal.Code};");
                }
                types.PopAndEmitCleanupReleases(sb, fnState, tempStart, indent);
                return;
            }

            if (target.Type is IrImplType implTarget)
            {
                var irImpl = Ir.FindImplByMangled(implTarget.MangledName) ?? Ir.FindImpl(implTarget.CanonicalKey);
                if (irImpl is not null)
                {
                    var ifaceT = irImpl.InterfaceType;
                    string vtExpr = types.GetImplVTableCastExpr(implTarget, ifaceT);
                    string fatTmp = fnState.NextTemp("fat");
                    CEmissionState.AppendLine(sb, indent, $"{types.CType(ifaceT)} {fatTmp} = ({types.CType(ifaceT)}){{ (void*){targetTmp}, {vtExpr} }};");
                    CExprResult rhsVal;
                    if (isCompound)
                    {
                        var curVal = calls.EmitInterfaceMethodCall(null, new CExprResult(fatTmp, ifaceT, false), ifaceT, "get", sb, scope, fnState, indent, null, preEvaluatedArgs: [new CExprResult(idxTmp, index.Type, false)]);
                        var delta = exprs.EmitExpr(assign.Value, sb, scope, fnState, indent, curVal.Type);
                        rhsVal = ApplyCompoundOp(sb, assign.Operator, curVal, delta, fnState, indent);
                    }
                    else
                    {
                        rhsVal = exprs.EmitExpr(assign.Value, sb, scope, fnState, indent);
                    }
                    calls.EmitInterfaceMethodCall(null, new CExprResult(fatTmp, ifaceT, false), ifaceT, "set", sb, scope, fnState, indent, IrType.Void, preEvaluatedArgs: [new CExprResult(idxTmp, index.Type, false), rhsVal]);
                    types.PopAndEmitCleanupReleases(sb, fnState, tempStart, indent);
                    return;
                }
            }

            if (target.Type is IrInterfaceType ifaceType)
            {
                CExprResult rhsVal;
                if (isCompound)
                {
                    var curVal = calls.EmitInterfaceMethodCall(null, new CExprResult(targetTmp, ifaceType, false), ifaceType, "get", sb, scope, fnState, indent, null, preEvaluatedArgs: [new CExprResult(idxTmp, index.Type, false)]);
                    var delta = exprs.EmitExpr(assign.Value, sb, scope, fnState, indent, curVal.Type);
                    rhsVal = ApplyCompoundOp(sb, assign.Operator, curVal, delta, fnState, indent);
                }
                else
                {
                    rhsVal = exprs.EmitExpr(assign.Value, sb, scope, fnState, indent);
                }
                calls.EmitInterfaceMethodCall(null, new CExprResult(targetTmp, ifaceType, false), ifaceType, "set", sb, scope, fnState, indent, IrType.Void, preEvaluatedArgs: [new CExprResult(idxTmp, index.Type, false), rhsVal]);
                types.PopAndEmitCleanupReleases(sb, fnState, tempStart, indent);
                return;
            }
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
            // Determine target type for accurate literal/null conversion
            IrType? targetType = InferLValueType(assign.Target, scope);
            var rhs = exprs.EmitExpr(assign.Value, sb, scope, fnState, indent, targetType);
            EmitLValueAssign(sb, assign.Target, rhs, scope, fnState, indent);
        }

        types.PopAndEmitCleanupReleases(sb, fnState, tempStart, indent);
    }

    public void EmitLValueAssign(StringBuilder sb, Expr target, CExprResult rhs, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        switch (target)
        {
            case IdentifierExpr id:
            {
                if (scope.TryLookupLocal(id.Name) is { } local)
                {
                    string lhs = local.IsByRef ? $"(*{local.CName})" : local.CName;
                    AssignSlot(sb, lhs, local.Type, rhs, fnState, indent);
                    return;
                }
                if (exprs.TryResolveEnclosingImplMember(id.Name, scope.EnclosingImpl, scope.EnclosingThisCExpr) is { } encMem)
                {
                    AssignSlot(sb, encMem.Code, encMem.Type, rhs, fnState, indent);
                    return;
                }
                if (scope.EnclosingLibrary is { } encLib)
                {
                    var sf = encLib.StaticFields.FirstOrDefault(f => f.Name == id.Name);
                    if (sf is not null)
                    {
                        AssignSlot(sb, state.GetStaticFieldCName(encLib, sf), sf.Type, rhs, fnState, indent);
                        return;
                    }
                }
                break;
            }
            case MemberAccessExpr ma:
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
                    return;
                }
                break;
            }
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
            if (fnState.UnwindEnabled && (op is "/=" or "%="))
                calls.EmitUnwindReturn(sb, fnState, indent);
            return new CExprResult(tmp, lp, false);
        }

        string binOp = op[..1];
        return new CExprResult($"(({lhs.Code}) {binOp} ({rhs.Code}))", lhs.Type, false);
    }

    private void EmitExprStmt(StringBuilder sb, Expr expr, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        if (expr is SelectExpr selExpr)
        {
            SelectEmitter.EmitSelectStmt(selExpr, sb, scope, fnState, indent);
            return;
        }
        int tempStart = fnState.Cleanups.Count;
        var res = exprs.EmitExpr(expr, sb, scope, fnState, indent, IrType.Void);
        if (res.IsOwned && res.Type.ContainsRef && !string.IsNullOrEmpty(res.Code))
        {
            string tmp = types.HoistToTemp(sb, fnState, res, indent);
            types.EmitReleaseStmt(sb, tmp, res.Type, indent);
        }
        types.PopAndEmitCleanupReleases(sb, fnState, tempStart, indent);
    }

    public void EmitReturnStmt(StringBuilder sb, Expr? valueExpr, CEmitterScope scope, CFunctionState fnState, int indent, bool isExplicitReturn = true)
    {
        if (isExplicitReturn && fnState.IsAsyncScopeLambda)
            CEmissionState.AppendLine(sb, indent, "shard_scope_mark_early_return();");
        if (fnState.CurrentReturnType is IrVoidType)
        {
            if (valueExpr is not null)
                EmitExprStmt(sb, valueExpr, scope, fnState, indent);
            types.EmitCleanupReleases(sb, fnState, 0, indent);
            CEmissionState.AppendLine(sb, indent, "return;");
            return;
        }

        if (valueExpr is null)
        {
            if (fnState.CurrentReturnType is IrResultType rt && rt.ValueType is IrUnitType)
            {
                types.EmitCleanupReleases(sb, fnState, 0, indent);
                CEmissionState.AppendLine(sb, indent, $"return ({types.CType(rt)}){{ .is_ok = true, .value = SHARD_UNIT }};");
                return;
            }
            if (fnState.CurrentReturnType is IrUnitType)
            {
                types.EmitCleanupReleases(sb, fnState, 0, indent);
                CEmissionState.AppendLine(sb, indent, "return SHARD_UNIT;");
                return;
            }
            types.EmitCleanupReleases(sb, fnState, 0, indent);
            CEmissionState.AppendLine(sb, indent, $"return {types.ZeroExpr(fnState.CurrentReturnType)};");
            return;
        }

        // If function returns `T or E`, wrap Ok/Err automatically!
        if (fnState.CurrentReturnType is IrResultType resRet)
        {
            var rawType = calls.ResolveIrType(Symbols.GetExprType(valueExpr), scope, defaultFunctionScoped: false);
            bool isResultVal = rawType is IrResultType;
            bool isErrVal = rawType is IrErrorFamilyType err && err.BaseCanonicalKey == (resRet.ErrorType as IrErrorFamilyType)?.BaseCanonicalKey;

            // Evaluate with appropriate target type
            IrType evalTarget = isResultVal ? resRet : (isErrVal ? resRet.ErrorType : resRet.ValueType);
            var val = exprs.EmitExpr(valueExpr, sb, scope, fnState, indent, evalTarget);
            if (val.Type is IrResultType)
            {
                val = types.EmitConvert(sb, fnState, val, resRet, indent);
                val = types.EnsureOwned(sb, fnState, val, indent);
                string rTmp = types.HoistToTemp(sb, fnState, val, indent);
                fnState.MarkCleanupMoved(val.Code);
                types.EmitCleanupReleases(sb, fnState, 0, indent);
                CEmissionState.AppendLine(sb, indent, $"return {rTmp};");
                return;
            }
            if (isErrVal || (val.Type is IrErrorFamilyType e2 && e2.BaseCanonicalKey == (resRet.ErrorType as IrErrorFamilyType)?.BaseCanonicalKey))
            {
                val = types.EmitConvert(sb, fnState, val, resRet.ErrorType, indent);
                val = types.EnsureOwned(sb, fnState, val, indent);
                string rTmp = fnState.NextTemp("rerr");
                CEmissionState.AppendLine(sb, indent, $"{types.CType(resRet)} {rTmp} = ({types.CType(resRet)}){{ .is_ok = false, .error = {val.Code} }};");
                fnState.MarkCleanupMoved(val.Code);
                types.EmitCleanupReleases(sb, fnState, 0, indent);
                CEmissionState.AppendLine(sb, indent, $"return {rTmp};");
                return;
            }
            val = types.EmitConvert(sb, fnState, val, resRet.ValueType, indent);
            val = types.EnsureOwned(sb, fnState, val, indent);
            string okTmp = fnState.NextTemp("rok");
            CEmissionState.AppendLine(sb, indent, $"{types.CType(resRet)} {okTmp} = ({types.CType(resRet)}){{ .is_ok = true, .value = {val.Code} }};");
            fnState.MarkCleanupMoved(val.Code);
            types.EmitCleanupReleases(sb, fnState, 0, indent);
            CEmissionState.AppendLine(sb, indent, $"return {okTmp};");
            return;
        }

        // Standard return
        var retVal = exprs.EmitExpr(valueExpr, sb, scope, fnState, indent, fnState.CurrentReturnType);
        retVal = types.EmitConvert(sb, fnState, retVal, fnState.CurrentReturnType, indent);
        retVal = types.EnsureOwned(sb, fnState, retVal, indent);
        string retTmp = types.HoistToTemp(sb, fnState, retVal, indent);
        fnState.MarkCleanupMoved(retVal.Code);
        types.EmitCleanupReleases(sb, fnState, 0, indent);
        CEmissionState.AppendLine(sb, indent, $"return {retTmp};");
    }

    private void EmitIfStmt(StringBuilder sb, IfStmt ifStmt, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        int condTempStart = fnState.Cleanups.Count;
        var cond = exprs.EmitExpr(ifStmt.Condition, sb, scope, fnState, indent, IrType.Bool);
        string condTmp = types.HoistToTemp(sb, fnState, cond, indent);
        types.PopAndEmitCleanupReleases(sb, fnState, condTempStart, indent);

        CEmissionState.AppendLine(sb, indent, $"if ({condTmp}) {{");
        var thenScope = new CEmitterScope(scope, fnState.Cleanups.Count);
        ApplyConditionNarrowing(ifStmt.Condition, thenScope, positive: true, scope);
        MatchEmitter.EmitIfPatternBindings(ifStmt.Condition, sb, thenScope, scope, fnState, indent + 1);
        EmitStmtOrBlockStatements(sb, ifStmt.ThenBranch, thenScope, fnState, indent + 1);
        types.PopAndEmitCleanupReleases(sb, fnState, thenScope.CleanupStartDepth, indent + 1);

        if (ifStmt.ElseBranch is not null)
        {
            CEmissionState.AppendLine(sb, indent, "} else {");
            var elseScope = new CEmitterScope(scope, fnState.Cleanups.Count);
            ApplyConditionNarrowing(ifStmt.Condition, elseScope, positive: false, scope);
            EmitStmtOrBlockStatements(sb, ifStmt.ElseBranch, elseScope, fnState, indent + 1);
            types.PopAndEmitCleanupReleases(sb, fnState, elseScope.CleanupStartDepth, indent + 1);
        }
        CEmissionState.AppendLine(sb, indent, "}");
    }

    public void ApplyConditionNarrowing(Expr condition, CEmitterScope targetScope, bool positive, CEmitterScope lookupScope)
    {
        if (condition is IsExpr { TypeOrNull: NullLiteralExpr, Target: IdentifierExpr id } isNull)
        {
            bool becomesNonNull = positive ? isNull.IsNegated : !isNull.IsNegated;
            if (becomesNonNull && lookupScope.TryLookupLocal(id.Name)?.Type is IrOptionType opt)
                targetScope.NarrowedVars[id.Name] = opt.InnerType;
        }
        else if (positive && condition is BinaryExpr { Operator: "&&" } andExpr)
        {
            ApplyConditionNarrowing(andExpr.Left, targetScope, true, lookupScope);
            ApplyConditionNarrowing(andExpr.Right, targetScope, true, lookupScope);
        }
    }

    private void EmitStmtOrBlockStatements(StringBuilder sb, Stmt stmt, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        if (stmt is BlockStmt b)
        {
            foreach (var inner in b.Statements)
                EmitStmt(sb, inner, scope, fnState, indent);
        }
        else
        {
            EmitStmt(sb, stmt, scope, fnState, indent);
        }
    }

    private void EmitWhileStmt(StringBuilder sb, WhileStmt whileStmt, CEmitterScope scope, CFunctionState fnState, int indent)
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
        ApplyConditionNarrowing(whileStmt.Condition, bodyScope, positive: true, scope);
        EmitStmtOrBlockStatements(sb, whileStmt.Body, bodyScope, fnState, indent + 1);
        types.PopAndEmitCleanupReleases(sb, fnState, bodyScope.CleanupStartDepth, indent + 1);
        CEmissionState.AppendLine(sb, indent, "}");

        fnState.LoopBreakDepth = prevBreak;
        fnState.LoopContinueDepth = prevCont;
    }

    private void EmitForRangeStmt(StringBuilder sb, string varName, BinaryExpr range, Stmt body, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        int tempStart = fnState.Cleanups.Count;
        var startVal = exprs.EmitExpr(range.Left, sb, scope, fnState, indent, IrType.Int64);
        string startTmp = types.HoistToTemp(sb, fnState, startVal, indent);
        var endVal = exprs.EmitExpr(range.Right, sb, scope, fnState, indent, IrType.Int64);
        string endTmp = types.HoistToTemp(sb, fnState, endVal, indent);
        types.PopAndEmitCleanupReleases(sb, fnState, tempStart, indent);

        string loopVar = EnsureUniqueLocalCName(varName, scope, fnState);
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
        EmitStmtOrBlockStatements(sb, body, bodyScope, fnState, indent + 2);
        types.PopAndEmitCleanupReleases(sb, fnState, bodyScope.CleanupStartDepth, indent + 2);
        CEmissionState.AppendLine(sb, indent + 1, "}");
        CEmissionState.AppendLine(sb, indent, "}");

        fnState.LoopBreakDepth = prevBreak;
        fnState.LoopContinueDepth = prevCont;
    }

    private void EmitForInStmt(StringBuilder sb, ForInStmt forIn, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        CEmissionState.AppendLine(sb, indent, "{");
        int outerDepth = fnState.Cleanups.Count;
        var col = exprs.EmitExpr(forIn.Collection, sb, scope, fnState, indent + 1);
        col = types.EnsureOwned(sb, fnState, col, indent + 1);
        string colTmp = types.HoistToTemp(sb, fnState, col, indent + 1);
        fnState.PushCleanup(colTmp, col.Type, isTemp: true);

        int prevBreak = fnState.LoopBreakDepth;
        int prevCont = fnState.LoopContinueDepth;

        if (col.Type is IrRawArrayType arrType)
        {
            string idxVar = fnState.NextTemp("idx");
            CEmissionState.AppendLine(sb, indent + 1, $"for (int64_t {idxVar} = INT64_C(0); {idxVar} < {colTmp}->length; {idxVar}++) {{");
            int iterDepth = fnState.Cleanups.Count;
            fnState.LoopBreakDepth = iterDepth;
            fnState.LoopContinueDepth = iterDepth;
            string elemVar = EnsureUniqueLocalCName(forIn.VarName, scope, fnState);
            CEmissionState.AppendLine(sb, indent + 2, $"{types.CType(arrType.ElementType)} {elemVar} = {colTmp}->data[{idxVar}];");
            types.EmitRetainStmt(sb, elemVar, arrType.ElementType, indent + 2);
            fnState.PushCleanup(elemVar, arrType.ElementType, isTemp: false);
            var bodyScope = new CEmitterScope(scope, iterDepth);
            bodyScope.Locals[forIn.VarName] = new CLocalVar(forIn.VarName, elemVar, arrType.ElementType, false, false, false);
            EmitStmtOrBlockStatements(sb, forIn.Body, bodyScope, fnState, indent + 2);
            types.PopAndEmitCleanupReleases(sb, fnState, iterDepth, indent + 2);
            CEmissionState.AppendLine(sb, indent + 1, "}");
        }
        else if (col.Type is IrStringType)
        {
            string curVar = fnState.NextTemp("scur");
            string elemVar = EnsureUniqueLocalCName(forIn.VarName, scope, fnState);
            CEmissionState.AppendLine(sb, indent + 1, $"ShardStrCursor {curVar} = shard_str_cursor_new({colTmp});");
            CEmissionState.AppendLine(sb, indent + 1, $"shard_char {elemVar} = 0u;");
            CEmissionState.AppendLine(sb, indent + 1, $"while (shard_str_cursor_next(&{curVar}, &{elemVar})) {{");
            int iterDepth = fnState.Cleanups.Count;
            fnState.LoopBreakDepth = iterDepth;
            fnState.LoopContinueDepth = iterDepth;
            var bodyScope = new CEmitterScope(scope, iterDepth);
            bodyScope.Locals[forIn.VarName] = new CLocalVar(forIn.VarName, elemVar, IrType.Char, false, false, false);
            EmitStmtOrBlockStatements(sb, forIn.Body, bodyScope, fnState, indent + 2);
            types.PopAndEmitCleanupReleases(sb, fnState, iterDepth, indent + 2);
            CEmissionState.AppendLine(sb, indent + 1, "}");
        }
        else if (col.Type is IrInterfaceType ifaceType)
        {
            string? itKey = Symbols.FindBuiltinInterfaceKey("Iterator");
            string? iterKey = Symbols.FindBuiltinInterfaceKey("Iterable");
            var colDecl = Ir.FindInterface(ifaceType.CanonicalKey);
            IrType? elemType = ifaceType.TypeArgs.Count == 1 ? ifaceType.TypeArgs[0] : null;
            bool isIterator = itKey is not null && ModulePathHelper.ShortName(ifaceType.BaseCanonicalKey) == "Iterator";

            IrInterfaceType? itIface = null;
            string itVar = fnState.NextTemp("it");
            if (isIterator)
            {
                itIface = ifaceType;
                CEmissionState.AppendLine(sb, indent + 1, $"{types.CType(itIface)} {itVar} = {colTmp};");
            }
            else if (iterKey is not null && colDecl is not null)
            {
                var iterM = colDecl.Methods.FirstOrDefault(m => m.MethodName == "iterator");
                if (iterM is not null && iterM.ReturnType is IrInterfaceType retIt)
                {
                    itIface = retIt;
                    elemType ??= retIt.TypeArgs.Count == 1 ? retIt.TypeArgs[0] : null;
                    CEmissionState.AppendLine(sb, indent + 1, $"{types.CType(itIface)} {itVar} = {colTmp}.vtable->{iterM.MangledSlotName}({colTmp}.data);");
                    fnState.PushCleanup(itVar, itIface, isTemp: true);
                }
            }

            if (itIface is not null && Ir.FindInterface(itIface.CanonicalKey) is { } itDecl)
            {
                var hasNextM = itDecl.Methods.FirstOrDefault(m => m.MethodName == "hasNext");
                var nextM = itDecl.Methods.FirstOrDefault(m => m.MethodName == "next");
                if (hasNextM is not null && nextM is not null)
                {
                    elemType ??= nextM.ReturnType;
                    CEmissionState.AppendLine(sb, indent + 1, $"while ({itVar}.data != NULL && {itVar}.vtable->{hasNextM.MangledSlotName}({itVar}.data)) {{");
                    int iterDepth = fnState.Cleanups.Count;
                    fnState.LoopBreakDepth = iterDepth;
                    fnState.LoopContinueDepth = iterDepth;
                    string elemVar = EnsureUniqueLocalCName(forIn.VarName, scope, fnState);
                    CEmissionState.AppendLine(sb, indent + 2, $"{types.CType(nextM.ReturnType)} {elemVar} = {itVar}.vtable->{nextM.MangledSlotName}({itVar}.data);");
                    fnState.PushCleanup(elemVar, nextM.ReturnType, isTemp: false);
                    var bodyScope = new CEmitterScope(scope, iterDepth);
                    bodyScope.Locals[forIn.VarName] = new CLocalVar(forIn.VarName, elemVar, nextM.ReturnType, false, false, false);
                    EmitStmtOrBlockStatements(sb, forIn.Body, bodyScope, fnState, indent + 2);
                    types.PopAndEmitCleanupReleases(sb, fnState, iterDepth, indent + 2);
                    CEmissionState.AppendLine(sb, indent + 1, "}");
                }
            }
        }

        fnState.LoopBreakDepth = prevBreak;
        fnState.LoopContinueDepth = prevCont;
        types.PopAndEmitCleanupReleases(sb, fnState, outerDepth, indent + 1);
        CEmissionState.AppendLine(sb, indent, "}");
    }

    private void EmitForLoopStmt(StringBuilder sb, ForLoopStmt forLoop, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        CEmissionState.AppendLine(sb, indent, "{");
        var loopScope = new CEmitterScope(scope, fnState.Cleanups.Count);
        if (forLoop.Init is not null)
            EmitStmt(sb, forLoop.Init, loopScope, fnState, indent + 1);

        int prevBreak = fnState.LoopBreakDepth;
        int prevCont = fnState.LoopContinueDepth;
        int loopDepth = fnState.Cleanups.Count;
        string firstFlag = fnState.NextTemp("first");
        CEmissionState.AppendLine(sb, indent + 1, $"bool {firstFlag} = true;");
        CEmissionState.AppendLine(sb, indent + 1, "while (true) {");
        if (forLoop.Step is not null)
        {
            CEmissionState.AppendLine(sb, indent + 2, $"if (!{firstFlag}) {{");
            EmitStmt(sb, forLoop.Step, loopScope, fnState, indent + 3);
            CEmissionState.AppendLine(sb, indent + 2, "}");
        }
        CEmissionState.AppendLine(sb, indent + 2, $"{firstFlag} = false;");
        if (forLoop.Condition is not null)
        {
            int cStart = fnState.Cleanups.Count;
            var cond = exprs.EmitExpr(forLoop.Condition, sb, loopScope, fnState, indent + 2, IrType.Bool);
            string cTmp = types.HoistToTemp(sb, fnState, cond, indent + 2);
            types.PopAndEmitCleanupReleases(sb, fnState, cStart, indent + 2);
            CEmissionState.AppendLine(sb, indent + 2, $"if (!({cTmp})) break;");
        }

        fnState.LoopBreakDepth = loopDepth;
        fnState.LoopContinueDepth = loopDepth;
        var bodyScope = new CEmitterScope(loopScope, fnState.Cleanups.Count);
        EmitStmtOrBlockStatements(sb, forLoop.Body, bodyScope, fnState, indent + 2);
        types.PopAndEmitCleanupReleases(sb, fnState, bodyScope.CleanupStartDepth, indent + 2);
        CEmissionState.AppendLine(sb, indent + 1, "}");

        fnState.LoopBreakDepth = prevBreak;
        fnState.LoopContinueDepth = prevCont;
        types.PopAndEmitCleanupReleases(sb, fnState, loopScope.CleanupStartDepth, indent + 1);
        CEmissionState.AppendLine(sb, indent, "}");
    }

    private void EmitUseStmt(StringBuilder sb, UseStmt useStmt, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        if (useStmt.AnonymousImplMembers is not null)
        {
            // Anonymous `use Interface { ... }` -> stack-allocated scoped impl!
            var irImpl = CImplAndLambdaEmitter.SelectMatchingImpl(Ir.FindUseStmtImpls(useStmt), scope);
            if (irImpl is not null)
            {
                string capVar = ImplEmitter.EmitScopedStackImpl(sb, irImpl, scope, fnState, indent);
                var ifaceType = irImpl.InterfaceType;
                string vtExpr = types.GetImplVTableCastExpr(new IrImplType(irImpl.ImplKey, irImpl.TypeArgs, irImpl.MangledName), ifaceType);
                string fatVar = fnState.NextTemp("use");
                CEmissionState.AppendLine(sb, indent, $"{types.CType(ifaceType)} {fatVar} = ({types.CType(ifaceType)}){{ (void*)&{capVar}, {vtExpr} }};");
                CEmissionState.AppendLine(sb, indent, $"(void){fatVar};");
                scope.AddCapability(new CCapEntry(ifaceType.CanonicalKey, ModulePathHelper.ShortName(ifaceType.BaseCanonicalKey), ifaceType, null, fatVar, IsMutable: true));
            }
            return;
        }

        var targetVal = exprs.EmitExpr(useStmt.Target, sb, scope, fnState, indent);
        if (targetVal.Type is IrImplType implType)
        {
            var irImpl = Ir.FindImplByMangled(implType.MangledName) ?? Ir.FindImpl(implType.CanonicalKey);
            if (irImpl is not null)
                targetVal = types.EmitConvert(sb, fnState, targetVal, irImpl.InterfaceType, indent);
        }
        if (targetVal.Type is IrInterfaceType ifaceT)
        {
            string capVar = fnState.NextTemp("use");
            targetVal = types.EnsureOwned(sb, fnState, targetVal, indent);
            fnState.MarkCleanupMoved(targetVal.Code);
            CEmissionState.AppendLine(sb, indent, $"{types.CType(ifaceT)} {capVar} = {targetVal.Code};");
            fnState.PushCleanup(capVar, ifaceT, isTemp: false);
            CEmissionState.AppendLine(sb, indent, $"(void){capVar};");
            scope.AddCapability(new CCapEntry(ifaceT.CanonicalKey, ModulePathHelper.ShortName(ifaceT.BaseCanonicalKey), ifaceT, null, capVar, IsMutable: true));
        }
    }

    private void EmitRevokeStmt(RevokeStmt rev, CEmitterScope scope)
    {
        string key = rev.TargetType is not null ? Symbols.ResolveTypeRefName(rev.TargetType) : rev.TargetName;
        scope.AddCapability(new CCapEntry(key, ModulePathHelper.ShortName(key), IrTypeConverter.MakeInterface(key, []), null, "__REVOKED__", false));
    }

    private void EmitUselibStmt(UselibStmt sel, CEmitterScope scope)
    {
        string libKey = Symbols.GetResolvedUsedLibraryKey(sel.Target)
            ?? Symbols.GetResolvedExprSymbol(sel.Target)
            ?? sel.Target switch
            {
                IdentifierExpr id => id.Name,
                QualifiedRefExpr qr => ModulePathHelper.CanonicalName(qr.Namespace, qr.Name),
                _ => ""
            };
        if (Symbols.Libraries.TryGetValue(libKey, out var libDecl) && libDecl.InterfaceType is { } ifaceRef)
        {
            string ifaceKey = Symbols.ResolveTypeRefName(ifaceRef);
            scope.SelectedLibraries[ifaceKey] = libKey;
            scope.SelectedLibraries[ModulePathHelper.ShortName(ifaceKey)] = libKey;
        }
    }

    private (List<IrCapturedVar> Captures, List<CLocalFnEntry> SiblingFns, List<CCapEntry> ForwardedCaps, List<(CCapEntry Entry, string FieldName)> CapturedCaps) CollectScopeCaptures(CEmitterScope scope)
    {
        var captures = new List<IrCapturedVar>();
        var siblingLocalFns = new List<CLocalFnEntry>();
        var forwardedCaps = new List<CCapEntry>();
        var capturedCaps = new List<(CCapEntry Entry, string FieldName)>();
        var seenCapKeys = new HashSet<string>(StringComparer.Ordinal);
        var revokedBaseNames = new HashSet<string>(StringComparer.Ordinal);
        for (var s = scope; s is not null; s = s.Parent)
        {
            foreach (var (name, loc) in s.Locals)
            {
                if (captures.Any(c => c.SourceName == name))
                    continue;
                bool byRef = loc.IsVar || loc.Type is IrStringCursorType;
                captures.Add(new IrCapturedVar(name, IrMangler.MangleFieldName(name), loc.Type, false, false, byRef, ByRef: byRef));
            }
            foreach (var (_, sib) in s.LocalFunctions)
            {
                if (siblingLocalFns.All(x => x.Name != sib.Name))
                    siblingLocalFns.Add(sib);
            }
            for (int i = s.Capabilities.Count - 1; i >= 0; i--)
            {
                var cap = s.Capabilities[i];
                if (seenCapKeys.Contains(cap.CapabilityKey) || revokedBaseNames.Contains(cap.BaseName))
                    continue;
                seenCapKeys.Add(cap.CapabilityKey);
                if (cap.CExpr == "__REVOKED__")
                {
                    revokedBaseNames.Add(cap.BaseName);
                    forwardedCaps.Add(cap);
                }
                else if (cap.CExpr.StartsWith("sh_rt_", StringComparison.Ordinal)
                    || cap.CExpr.StartsWith("sh_amb_", StringComparison.Ordinal))
                {
                    forwardedCaps.Add(cap);
                }
                else
                {
                    capturedCaps.Add((cap, $"sh_cap_{capturedCaps.Count}"));
                }
            }
        }
        return (captures, siblingLocalFns, forwardedCaps, capturedCaps);
    }

    private (string? EnvStruct, string? EnvVar) EmitCaptureEnv(
        StringBuilder sb,
        int id,
        string prefix,
        List<IrCapturedVar> captures,
        List<CLocalFnEntry> siblingLocalFns,
        List<(CCapEntry Entry, string FieldName)> capturedCaps,
        CEmitterScope scope,
        int indent)
    {
        bool hasEnv = captures.Count > 0 || siblingLocalFns.Any(s => s.EnvCName is not null) || capturedCaps.Count > 0;
        if (!hasEnv)
            return (null, null);

        string envStructName = $"sh_{prefix}env_{id}";
        string envVarName = $"sh_{prefix}envv_{id}";
        state.HoistedForwardDecls.AppendLine($"typedef struct {envStructName} {envStructName};");
        state.HoistedHelpers.AppendLine($"struct {envStructName} {{");
        foreach (var cv in captures)
            state.HoistedHelpers.AppendLine($"    {(cv.ByRef ? $"{types.CType(cv.Type)}*" : types.CType(cv.Type))} {cv.FieldName};");
        foreach (var (cap, fieldName) in capturedCaps)
            state.HoistedHelpers.AppendLine($"    {types.CType(cap.InterfaceType)} {fieldName};");
        foreach (var sib in siblingLocalFns.Where(x => x.EnvCName is not null))
            state.HoistedHelpers.AppendLine($"    void* sh_senv_{IrMangler.MangleSegment(sib.Name)};");
        state.HoistedHelpers.AppendLine("};");

        CEmissionState.AppendLine(sb, indent, $"{envStructName} {envVarName} = {{ 0 }};");
        CEmissionState.AppendLine(sb, indent, $"(void){envVarName};");
        foreach (var cv in captures)
        {
            var loc = scope.TryLookupLocal(cv.SourceName)!;
            string srcExpr = loc.IsByRef ? (cv.ByRef ? loc.CName : $"(*{loc.CName})") : (cv.ByRef ? $"&{loc.CName}" : loc.CName);
            CEmissionState.AppendLine(sb, indent, $"{envVarName}.{cv.FieldName} = {srcExpr};");
        }
        foreach (var (cap, fieldName) in capturedCaps)
            CEmissionState.AppendLine(sb, indent, $"{envVarName}.{fieldName} = {cap.CExpr};");
        foreach (var sib in siblingLocalFns.Where(x => x.EnvCName is not null))
        {
            string sibPtr = sib.EnvCName!.StartsWith("__RAW__", StringComparison.Ordinal)
                ? sib.EnvCName["__RAW__".Length..]
                : $"&{sib.EnvCName}";
            CEmissionState.AppendLine(sb, indent, $"{envVarName}.sh_senv_{IrMangler.MangleSegment(sib.Name)} = (void*){sibPtr};");
        }
        return (envStructName, envVarName);
    }

    private static void BindSiblingLocalFunctions(
        CEmitterScope targetScope,
        List<CLocalFnEntry> siblingLocalFns,
        string envPtrExpr)
    {
        foreach (var sib in siblingLocalFns)
        {
            string? sibEnvRef = sib.EnvCName is not null ? $"{envPtrExpr}->sh_senv_{IrMangler.MangleSegment(sib.Name)}" : null;
            targetScope.LocalFunctions[sib.Name] = sib with { EnvCName = sibEnvRef is not null ? $"__RAW__{sibEnvRef}" : null };
        }
    }

    private void EmitLocalFunctionStmt(StringBuilder sb, LocalFunctionStmt lf, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        var irFn = Ir.FindFunction(lf.Function);
        if (irFn is null)
            return;

        var (captures, siblingLocalFns, forwardedCaps, capturedCaps) = CollectScopeCaptures(scope);
        int id = state.NextLocalFnId();
        string cName = $"sh_lfn_{id}_{IrMangler.MangleSegment(lf.Function.Name)}";
        var (envStructName, envVarName) = EmitCaptureEnv(sb, id, "l", captures, siblingLocalFns, capturedCaps, scope, indent);

        var sig = new List<string>();
        if (envStructName is not null)
            sig.Add($"{envStructName}* sh_env");
        foreach (var p in irFn.Parameters)
            sig.Add($"{types.CType(p.Type)} {p.MangledName}");
        foreach (var c in irFn.CapParams)
            sig.Add($"{types.CType(c.InterfaceType)} {c.MangledName}");
        if (irFn.UsesCompiler)
        {
            sig.Add("const char* const* sh_arg_names");
            sig.Add("const char* const* sh_arg_exprs");
            sig.Add("int64_t sh_arg_count");
        }
        string sigStr = $"{types.CReturnType(irFn.ReturnType)} {cName}({(sig.Count == 0 ? "void" : string.Join(", ", sig))})";
        state.HoistedForwardDecls.AppendLine($"{sigStr};");

        var fnSb = new StringBuilder();
        var lState = new CFunctionState
        {
            CurrentReturnType = irFn.ReturnType,
            CurrentResultErrorType = (irFn.ReturnType as IrResultType)?.ErrorType,
            UsesCompiler = irFn.UsesCompiler,
            UnwindEnabled = Ir.UsesUnwind
        };
        var lScope = new CEmitterScope(null, 0) { TypeMap = irFn.TypeMap };
        if (envStructName is not null)
        {
            foreach (var cv in captures)
                lScope.Locals[cv.SourceName] = new CLocalVar(cv.SourceName, $"sh_env->{cv.FieldName}", cv.Type, cv.IsMutable, cv.ByRef, cv.IsMutable);
        }
        BindSiblingLocalFunctions(lScope, siblingLocalFns, "sh_env");
        // Carry forward active capabilities (runtime singletons, ambient singletons, revocations, and captured local `use`/param caps)
        for (int i = forwardedCaps.Count - 1; i >= 0; i--)
            lScope.AddCapability(forwardedCaps[i]);
        for (int i = capturedCaps.Count - 1; i >= 0; i--)
        {
            var (cap, fieldName) = capturedCaps[i];
            lScope.AddCapability(cap with { CExpr = $"sh_env->{fieldName}" });
        }
        // Register self for recursion and exact overload dispatch
        var selfEntry = new CLocalFnEntry(lf.Function.Name, cName, irFn, envStructName is not null ? "__RAW__sh_env" : null, captures);
        var outerEntry = new CLocalFnEntry(lf.Function.Name, cName, irFn, envVarName, captures);
        lScope.LocalFunctions[lf.Function.Name] = selfEntry;
        lScope.LocalFunctionsByDecl[lf.Function] = selfEntry;
        scope.LocalFunctions[lf.Function.Name] = outerEntry;
        scope.LocalFunctionsByDecl[lf.Function] = outerEntry;

        fnSb.AppendLine($"{sigStr} {{");
        if (envStructName is not null)
            fnSb.AppendLine("    (void)sh_env;");
        foreach (var p in irFn.Parameters)
        {
            lScope.Locals[p.Name] = new CLocalVar(p.Name, p.MangledName, p.Type, false, false, p.IsMutable);
            fnSb.AppendLine($"    (void){p.MangledName};");
        }
        foreach (var c in irFn.CapParams)
        {
            lScope.AddCapability(new CCapEntry(c.CapabilityKey, ModulePathHelper.ShortName(c.InterfaceType.BaseCanonicalKey), c.InterfaceType, c.Alias, c.MangledName, c.IsMutable));
            fnSb.AppendLine($"    (void){c.MangledName};");
        }
        if (irFn.UsesCompiler)
            fnSb.AppendLine("    (void)sh_arg_names; (void)sh_arg_exprs; (void)sh_arg_count;");
        if (irFn.Decl.Body is not null)
            EmitBodyCore(fnSb, irFn.Decl.Body, irFn.ReturnType, lScope, lState, 1, irFn.Decl, irFn.Parameters);
        fnSb.AppendLine("}");
        fnSb.AppendLine();
        state.HoistedHelpers.Append(fnSb);
    }

    public void EmitRootTestEntry(StringBuilder sb, IrTestEntry test, int index)
    {
        string fnName = $"sh_test_{index}";
        string nameLit = state.FormatCStringLiteral(test.Name);
        string locLit = state.FormatCStringLiteral(test.Location);
        var scope = new CEmitterScope(null, 0);
        if (Symbols.FindBuiltinInterfaceKey("TestRunner") is { } trKey)
        {
            var trType = IrTypeConverter.MakeInterface(trKey, []);
            scope.AddCapability(new CCapEntry(trKey, "TestRunner", trType, null, "sh_rt_test_runner", true));
        }

        sb.AppendLine($"void {fnName}(void* sh_env) {{");
        sb.AppendLine("    (void)sh_env;");
        var fnState = new CFunctionState { CurrentReturnType = IrType.Void, UnwindEnabled = true };
        EmitTestBody(sb, test.Body, scope, fnState, 1);
        types.PopAndEmitCleanupReleases(sb, fnState, 0, 1);
        sb.AppendLine("}");
        sb.AppendLine();
        _ = nameLit; _ = locLit;
    }

    private void EmitTestBody(StringBuilder sb, Stmt body, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        if (body is ExprStmt exprStmt && Symbols.GetExprType(exprStmt.Expression) is ShardType.ErrorUnionType)
        {
            int start = fnState.Cleanups.Count;
            var res = exprs.EmitExpr(exprStmt.Expression, sb, scope, fnState, indent);
            string tmp = types.HoistToTemp(sb, fnState, res, indent);
            if (res.IsOwned && res.Type.ContainsRef)
                fnState.PushCleanup(tmp, res.Type, isTemp: true);
            if (res.Type is IrResultType)
            {
                CEmissionState.AppendLine(sb, indent, $"if (!({tmp}).is_ok) {{");
                CEmissionState.AppendLine(sb, indent + 1, "shard_panic_cstr(\"error union returned error\");");
                types.EmitCleanupReleases(sb, fnState, 0, indent + 1);
                CEmissionState.AppendLine(sb, indent + 1, "return;");
                CEmissionState.AppendLine(sb, indent, "}");
            }
            types.PopAndEmitCleanupReleases(sb, fnState, start, indent);
            return;
        }
        EmitStmtOrBlockStatements(sb, body, scope, fnState, indent);
    }

    private void EmitNestedTestStmt(StringBuilder sb, TestStmt testStmt, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        var test = testStmt.Test;
        string nameExpr;
        if (test.Name is SourceTestName st)
            nameExpr = state.FormatCStringLiteral(st.Text);
        else if (test.Name is LiteralTestName lit)
        {
            var nVal = exprs.EmitExpr(lit.NameExpr, sb, scope, fnState, indent, IrType.String);
            nameExpr = $"{nVal.Code}->bytes";
        }
        else
            nameExpr = "\"<test>\"";

        string locLit = state.FormatCStringLiteral($"{test.Span.Line}");
        int id = state.NextLocalFnId();
        string fnName = $"sh_ntest_{id}";

        var (captures, siblingLocalFns, forwardedCaps, capturedCaps) = CollectScopeCaptures(scope);
        var (envStruct, envVar) = EmitCaptureEnv(sb, id, "t", captures, siblingLocalFns, capturedCaps, scope, indent);

        string sig = $"void {fnName}(void* sh_env)";
        state.HoistedForwardDecls.AppendLine($"{sig};");
        var tSb = new StringBuilder();
        tSb.AppendLine($"{sig} {{");
        if (envStruct is not null)
        {
            tSb.AppendLine($"    {envStruct}* sh_e = ({envStruct}*)sh_env;");
            tSb.AppendLine("    (void)sh_e;");
        }
        else
            tSb.AppendLine("    (void)sh_env;");
        var innerScope = new CEmitterScope(null, 0);
        if (Symbols.FindBuiltinInterfaceKey("TestRunner") is { } trKey)
        {
            var trType = IrTypeConverter.MakeInterface(trKey, []);
            innerScope.AddCapability(new CCapEntry(trKey, "TestRunner", trType, null, "sh_rt_test_runner", true));
        }
        if (envStruct is not null)
        {
            foreach (var cv in captures)
                innerScope.Locals[cv.SourceName] = new CLocalVar(cv.SourceName, $"sh_e->{cv.FieldName}", cv.Type, cv.IsMutable, cv.ByRef, cv.IsMutable);
        }
        BindSiblingLocalFunctions(innerScope, siblingLocalFns, "sh_e");
        // Carry forward active capabilities from enclosing scopes
        for (int i = forwardedCaps.Count - 1; i >= 0; i--)
            innerScope.AddCapability(forwardedCaps[i]);
        for (int i = capturedCaps.Count - 1; i >= 0; i--)
        {
            var (cap, fieldName) = capturedCaps[i];
            innerScope.AddCapability(cap with { CExpr = $"sh_e->{fieldName}" });
        }
        var tState = new CFunctionState { CurrentReturnType = IrType.Void, UnwindEnabled = true };
        EmitTestBody(tSb, test.Body, innerScope, tState, 1);
        types.PopAndEmitCleanupReleases(tSb, tState, 0, 1);
        tSb.AppendLine("}");
        tSb.AppendLine();
        state.HoistedHelpers.Append(tSb);

        CEmissionState.AppendLine(sb, indent, $"shard_tests_run({nameExpr}, {locLit}, {fnName}, {(envVar is not null ? $"&{envVar}" : "NULL")});");
    }

    private string EnsureUniqueLocalCName(string name, CEmitterScope scope, CFunctionState fnState)
    {
        string baseName = IrMangler.EscapeIdentifier(name);
        if (scope.TryLookupLocal(name) is null)
            return $"{baseName}_{fnState.NextTempId()}";
        return $"{baseName}_{fnState.NextTempId()}";
    }
}
