using System.Text;
using Shard.Backend.C.Adt;
using Shard.Backend.C.Ir;
using Shard.Backend.C.Statements;
using Shard.Compiler.Ast;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C;

/// <summary>
/// Emits function definitions, blocks, variable declarations, returns, and branching statements,
/// delegating loops/assignments to <see cref="CLoopAndAssignEmitter"/> and locals/tests/capabilities
/// to <see cref="CLocalAndTestEmitter"/>.
/// </summary>
internal sealed class CStatementEmitter
{
    private readonly CEmissionState _state;
    private readonly CTypeEmitter _types;
    private readonly CCallEmitter _calls;
    private readonly CExpressionEmitter _exprs;
    private readonly CLoopAndAssignEmitter _loopsAndAssign;
    private readonly CLocalAndTestEmitter _localsAndTests;

    public CStatementEmitter(
        CEmissionState state,
        CTypeEmitter types,
        CAmbientEmitter ambients,
        CCallEmitter calls,
        CExpressionEmitter exprs)
    {
        _state = state;
        _types = types;
        _calls = calls;
        _exprs = exprs;
        _loopsAndAssign = new CLoopAndAssignEmitter(state, types, ambients, calls, exprs, this);
        _localsAndTests = new CLocalAndTestEmitter(state, types, exprs, this);
    }

    public CImplAndLambdaEmitter ImplEmitter { get; set; } = null!;
    public CMatchEmitter MatchEmitter { get; set; } = null!;
    public Concurrency.CSelectEmitter SelectEmitter { get; set; } = null!;

    private IrProgram Ir => _state.Ir;
    private ISymbolTable Symbols => _state.Symbols;

    public void EmitFunctionForwardDecl(StringBuilder sb, IrFunctionDecl irFn)
    {
        if (irFn.IsIntrinsic || (irFn.IsLocalFunction && irFn.TypeArgs.Count == 0))
            return;
        sb.AppendLine($"{BuildFunctionSignature(irFn, irFn.MangledName)};");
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
        if (irFn.IsLocalFunction && Ir.Mode == CompileMode.Test && Symbols.FindBuiltinInterfaceKey("TestRunner") is { } trKey)
            scope.AddCapability(new CCapEntry(trKey, "TestRunner", IrTypeConverter.MakeInterface(trKey, []), null, "sh_rt_test_runner", true));

        sb.AppendLine($"{BuildFunctionSignature(irFn, irFn.MangledName)} {{");
        BindParametersAndCapabilities(sb, irFn, scope, registerAliasLocals: true);
        EmitBodyCore(sb, irFn.Decl.Body, irFn.ReturnType, scope, fnState, 1, irFn.Decl, irFn.Parameters);
        sb.AppendLine("}");
        sb.AppendLine();
    }

    internal string BuildFunctionSignature(IrFunctionDecl irFn, string cName, string? envParam = null) =>
        BuildCallableSignature(_types, irFn.Parameters, irFn.CapParams, irFn.ReturnType, irFn.UsesCompiler, cName, envParam);

    internal static string BuildCallableSignature(
        CTypeEmitter types,
        IReadOnlyList<IrParam> parameters,
        IReadOnlyList<IrCapParam> capParams,
        IrType returnType,
        bool usesCompiler,
        string cName,
        string? envParam = null)
    {
        var sig = new List<string>();
        if (envParam is not null)
            sig.Add(envParam);
        foreach (var p in parameters)
            sig.Add($"{types.CType(p.Type)} {p.MangledName}");
        foreach (var c in capParams)
            sig.Add($"{types.CType(c.InterfaceType)} {c.MangledName}");
        if (usesCompiler)
        {
            sig.Add("const char* const* sh_arg_names");
            sig.Add("const char* const* sh_arg_exprs");
            sig.Add("int64_t sh_arg_count");
        }
        return $"{types.CReturnType(returnType)} {cName}({(sig.Count == 0 ? "void" : string.Join(", ", sig))})";
    }

    internal void BindParametersAndCapabilities(StringBuilder sb, IrFunctionDecl irFn, CEmitterScope scope, bool registerAliasLocals) =>
        BindParametersAndCapabilities(sb, irFn.Parameters, irFn.CapParams, irFn.UsesCompiler, scope, registerAliasLocals);

    internal static void BindParametersAndCapabilities(
        StringBuilder sb,
        IReadOnlyList<IrParam> parameters,
        IReadOnlyList<IrCapParam> capParams,
        bool usesCompiler,
        CEmitterScope scope,
        bool registerAliasLocals)
    {
        foreach (var p in parameters)
        {
            scope.Locals[p.Name] = new CLocalVar(p.Name, p.MangledName, p.Type, false, false, p.IsMutable);
            sb.AppendLine($"    (void){p.MangledName};");
        }
        foreach (var c in capParams)
        {
            scope.AddCapability(new CCapEntry(c.CapabilityKey, ModulePathHelper.ShortName(c.InterfaceType.BaseCanonicalKey), c.InterfaceType, c.Alias, c.MangledName, c.IsMutable));
            if (registerAliasLocals && c.Alias is not null)
                scope.Locals[c.Alias] = new CLocalVar(c.Alias, c.MangledName, c.InterfaceType, false, false, c.IsMutable);
            sb.AppendLine($"    (void){c.MangledName};");
        }
        if (usesCompiler)
            sb.AppendLine("    (void)sh_arg_names; (void)sh_arg_exprs; (void)sh_arg_count;");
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
                _types.PopAndEmitCleanupReleases(sb, fnState, scope.CleanupStartDepth, indent);
                EmitDefaultReturn(sb, returnType, indent);
                break;

            case ExpressionBody eb:
                if (returnType is IrVoidType)
                    EmitExprStmt(sb, eb.Expression, scope, fnState, indent);
                else
                    EmitReturnStmt(sb, eb.Expression, scope, fnState, indent);
                break;

            case DelegatedBody db:
                EmitDelegatedBody(sb, db, returnType, scope, fnState, indent, fnDecl, parameters);
                break;
        }
    }

    private void EmitDelegatedBody(
        StringBuilder sb,
        DelegatedBody db,
        IrType returnType,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        FunctionDecl? fnDecl,
        IReadOnlyList<IrParam>? parameters)
    {
        if (fnDecl is null)
        {
            if (returnType is not IrVoidType)
                CEmissionState.AppendLine(sb, indent, $"return {_types.ZeroExpr(returnType)};");
            return;
        }

        int delDepth = fnState.Cleanups.Count;
        var targetVal = _exprs.EmitExpr(db.Target, sb, scope, fnState, indent);
        if (targetVal.Type is IrImplType delImplT
            && (Ir.FindImplByMangled(delImplT.MangledName) ?? Ir.FindImpl(delImplT.CanonicalKey)) is { } delImpl)
        {
            targetVal = _types.EmitConvert(sb, fnState, targetVal, delImpl.InterfaceType, indent);
        }

        var preArgs = (parameters ?? []).Select(p => new CExprResult(p.MangledName, p.Type, false)).ToList();
        var res = targetVal.Type is IrInterfaceType delIfaceT
            ? _calls.EmitInterfaceMethodCall(null, targetVal, delIfaceT, fnDecl.Name, sb, scope, fnState, indent, returnType, fnState.UsesCompiler, preArgs)
            : new CExprResult("", IrType.Void, false);

        if (returnType is IrVoidType)
        {
            DropOwnedResult(sb, res, fnState, indent);
            _types.PopAndEmitCleanupReleases(sb, fnState, delDepth, indent);
        }
        else if (!string.IsNullOrEmpty(res.Code))
        {
            res = _types.EnsureOwned(sb, fnState, _types.EmitConvert(sb, fnState, res, returnType, indent), indent);
            fnState.MarkCleanupMoved(res.Code);
            string retTmp = _types.HoistToTemp(sb, fnState, res, indent);
            _types.PopAndEmitCleanupReleases(sb, fnState, delDepth, indent);
            CEmissionState.AppendLine(sb, indent, $"return {retTmp};");
        }
        else
        {
            _types.PopAndEmitCleanupReleases(sb, fnState, delDepth, indent);
            CEmissionState.AppendLine(sb, indent, $"return {_types.ZeroExpr(returnType)};");
        }
    }

    public void EmitStaticInit(StringBuilder sb, string functionName = "__shard_static_init", Func<IrLibraryDecl, bool>? libraryFilter = null)
    {
        sb.AppendLine($"void {functionName}(void) {{");
        var fnState = new CFunctionState { CurrentReturnType = IrType.Void, UnwindEnabled = Ir.UsesUnwind, IsStaticInit = true };
        var scope = new CEmitterScope(null, 0);
        bool any = false;

        foreach (var lib in Ir.Libraries)
        {
            if (libraryFilter is not null && !libraryFilter(lib))
                continue;
            foreach (var f in lib.StaticFields.Where(f => f.Initializer is not null))
            {
                any = true;
                int stmtDepth = fnState.Cleanups.Count;
                var val = _exprs.EmitExpr(f.Initializer!, sb, scope, fnState, 1, f.Type);
                val = _types.EnsureOwned(sb, fnState, _types.EmitConvert(sb, fnState, val, f.Type, 1), 1);
                CEmissionState.AppendLine(sb, 1, $"{_state.GetStaticFieldCName(lib, f)} = {val.Code};");
                _types.PopAndEmitCleanupReleases(sb, fnState, stmtDepth, 1);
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
        _types.PopAndEmitCleanupReleases(sb, fnState, blockScope.CleanupStartDepth, indent + 1);
        CEmissionState.AppendLine(sb, indent, "}");
    }

    public void EmitStmt(StringBuilder sb, Stmt stmt, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        switch (stmt)
        {
            case BlockStmt block: EmitBlock(sb, block, scope, fnState, indent); break;
            case VarDeclStmt vd: EmitVarDecl(sb, vd, scope, fnState, indent); break;
            case AssignStmt assign: _loopsAndAssign.EmitAssignStmt(sb, assign, scope, fnState, indent); break;
            case ExprStmt es: EmitExprStmt(sb, es.Expression, scope, fnState, indent); break;
            case ReturnStmt ret: EmitReturnStmt(sb, ret.Value, scope, fnState, indent); break;
            case BreakStmt:
                if (fnState.LoopBreakDepth >= 0) _types.EmitCleanupReleases(sb, fnState, fnState.LoopBreakDepth, indent);
                CEmissionState.AppendLine(sb, indent, "break;");
                break;
            case ContinueStmt:
                if (fnState.LoopContinueDepth >= 0) _types.EmitCleanupReleases(sb, fnState, fnState.LoopContinueDepth, indent);
                CEmissionState.AppendLine(sb, indent, "continue;");
                break;
            case IfStmt ifStmt: EmitIfStmt(sb, ifStmt, scope, fnState, indent); break;
            case WhileStmt whileStmt: _loopsAndAssign.EmitWhileStmt(sb, whileStmt, scope, fnState, indent); break;
            case ForStmt forRange when forRange.Range is BinaryExpr { Operator: ".." } range:
                _loopsAndAssign.EmitForRangeStmt(sb, forRange.VarName, range, forRange.Body, scope, fnState, indent);
                break;
            case ForInStmt forIn: _loopsAndAssign.EmitForInStmt(sb, forIn, scope, fnState, indent); break;
            case ForLoopStmt forLoop: _loopsAndAssign.EmitForLoopStmt(sb, forLoop, scope, fnState, indent); break;
            case UseStmt useStmt: _localsAndTests.EmitUseStmt(sb, useStmt, scope, fnState, indent); break;
            case RevokeStmt rev: _localsAndTests.EmitRevokeStmt(rev, scope); break;
            case UselibStmt sel: _localsAndTests.EmitUselibStmt(sel, scope); break;
            case LocalFunctionStmt lf: _localsAndTests.EmitLocalFunctionStmt(sb, lf, scope, fnState, indent); break;
            case TestStmt testStmt: _localsAndTests.EmitNestedTestStmt(sb, testStmt, scope, fnState, indent); break;
        }
    }

    private void EmitVarDecl(StringBuilder sb, VarDeclStmt vd, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        IrType varType = vd.ExplicitType is not null
            ? _calls.ResolveIrType(ShardType.FromTypeRef(vd.ExplicitType, Symbols), scope, defaultFunctionScoped: false)
            : (vd.Initializer is not null ? _calls.ResolveIrType(Symbols.GetExprType(vd.Initializer), scope, defaultFunctionScoped: false) : IrType.Int64);
        if (varType is IrVoidType or IrNullType && vd.Initializer is not null)
            varType = _calls.ResolveIrType(Symbols.GetExprType(vd.Initializer), scope, defaultFunctionScoped: false);

        string cName = EnsureUniqueLocalCName(vd.Name, scope, fnState);
        int tempStart = fnState.Cleanups.Count;
        if (vd.Initializer is not null)
        {
            if (vd.ExplicitType is null && vd.Initializer is LambdaExpr le && Ir.IsScopedLambda(le))
                varType = _calls.ResolveIrType(Symbols.GetExprType(vd.Initializer), scope, defaultFunctionScoped: true);
            var initVal = _exprs.EmitExpr(vd.Initializer, sb, scope, fnState, indent, varType, allowScopedLambda: varType is IrFunctionType { IsScoped: true });
            if (vd.ExplicitType is null && varType is IrVoidType or IrNullType)
                varType = initVal.Type;
            if (vd.ExplicitType is null && initVal.Type is IrFunctionType { IsScoped: true } scopedFt)
                varType = scopedFt;
            initVal = _types.EnsureOwned(sb, fnState, _types.EmitConvert(sb, fnState, initVal, varType, indent), indent);
            fnState.MarkCleanupMoved(initVal.Code);
            _types.PopAndEmitCleanupReleases(sb, fnState, tempStart, indent);
            CEmissionState.AppendLine(sb, indent, $"{_types.CType(varType)} {cName} = {initVal.Code};");
        }
        else
        {
            CEmissionState.AppendLine(sb, indent, $"{_types.CType(varType)} {cName} = {_types.ZeroExpr(varType)};");
        }

        CEmissionState.AppendLine(sb, indent, $"(void){cName};");
        scope.Locals[vd.Name] = new CLocalVar(vd.Name, cName, varType, vd.IsVar, false, vd.IsMutable);
        fnState.PushCleanup(cName, varType, isTemp: false);
    }

    public void EmitLValueAssign(StringBuilder sb, Expr target, CExprResult rhs, CEmitterScope scope, CFunctionState fnState, int indent) =>
        _loopsAndAssign.EmitLValueAssign(sb, target, rhs, scope, fnState, indent);

    private void EmitExprStmt(StringBuilder sb, Expr expr, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        if (expr is SelectExpr selExpr)
        {
            SelectEmitter.EmitSelectStmt(selExpr, sb, scope, fnState, indent);
            return;
        }
        int tempStart = fnState.Cleanups.Count;
        DropOwnedResult(sb, _exprs.EmitExpr(expr, sb, scope, fnState, indent, IrType.Void), fnState, indent);
        _types.PopAndEmitCleanupReleases(sb, fnState, tempStart, indent);
    }

    private void DropOwnedResult(StringBuilder sb, CExprResult res, CFunctionState fnState, int indent)
    {
        if (!res.IsOwned || !res.Type.ContainsRef || string.IsNullOrEmpty(res.Code))
            return;
        string tmp = _types.HoistToTemp(sb, fnState, res, indent);
        _types.EmitReleaseStmt(sb, tmp, res.Type, indent);
    }

    public void EmitReturnStmt(StringBuilder sb, Expr? valueExpr, CEmitterScope scope, CFunctionState fnState, int indent, bool isExplicitReturn = true)
    {
        if (isExplicitReturn && fnState.IsAsyncScopeLambda)
            CEmissionState.AppendLine(sb, indent, "shard_scope_mark_early_return();");

        if (fnState.CurrentReturnType is IrVoidType)
        {
            if (valueExpr is not null) EmitExprStmt(sb, valueExpr, scope, fnState, indent);
            _types.EmitCleanupReleases(sb, fnState, 0, indent);
            CEmissionState.AppendLine(sb, indent, "return;");
            return;
        }
        if (valueExpr is null)
        {
            _types.EmitCleanupReleases(sb, fnState, 0, indent);
            EmitDefaultReturn(sb, fnState.CurrentReturnType, indent);
            return;
        }
        if (fnState.CurrentReturnType is IrResultType resRet)
        {
            EmitResultReturn(sb, valueExpr, resRet, scope, fnState, indent);
            return;
        }

        var retVal = _types.EnsureOwned(sb, fnState, _types.EmitConvert(sb, fnState, _exprs.EmitExpr(valueExpr, sb, scope, fnState, indent, fnState.CurrentReturnType), fnState.CurrentReturnType, indent), indent);
        string retTmp = _types.HoistToTemp(sb, fnState, retVal, indent);
        fnState.MarkCleanupMoved(retVal.Code);
        _types.EmitCleanupReleases(sb, fnState, 0, indent);
        CEmissionState.AppendLine(sb, indent, $"return {retTmp};");
    }

    private void EmitResultReturn(StringBuilder sb, Expr valueExpr, IrResultType resRet, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        var rawType = _calls.ResolveIrType(Symbols.GetExprType(valueExpr), scope, defaultFunctionScoped: false);
        bool isErrVal = rawType is IrErrorFamilyType err && err.BaseCanonicalKey == (resRet.ErrorType as IrErrorFamilyType)?.BaseCanonicalKey;
        IrType evalTarget = rawType is IrResultType ? resRet : (isErrVal ? resRet.ErrorType : resRet.ValueType);
        var val = _exprs.EmitExpr(valueExpr, sb, scope, fnState, indent, evalTarget);

        if (val.Type is IrResultType)
        {
            val = _types.EnsureOwned(sb, fnState, _types.EmitConvert(sb, fnState, val, resRet, indent), indent);
            string rTmp = _types.HoistToTemp(sb, fnState, val, indent);
            fnState.MarkCleanupMoved(val.Code);
            _types.EmitCleanupReleases(sb, fnState, 0, indent);
            CEmissionState.AppendLine(sb, indent, $"return {rTmp};");
            return;
        }

        bool wrapErr = isErrVal || (val.Type is IrErrorFamilyType e2 && e2.BaseCanonicalKey == (resRet.ErrorType as IrErrorFamilyType)?.BaseCanonicalKey);
        IrType payloadType = wrapErr ? resRet.ErrorType : resRet.ValueType;
        string field = wrapErr ? "error" : "value";
        val = _types.EnsureOwned(sb, fnState, _types.EmitConvert(sb, fnState, val, payloadType, indent), indent);
        string tmp = fnState.NextTemp(wrapErr ? "rerr" : "rok");
        CEmissionState.AppendLine(sb, indent, $"{_types.CType(resRet)} {tmp} = ({_types.CType(resRet)}){{ .is_ok = {(wrapErr ? "false" : "true")}, .{field} = {val.Code} }};");
        fnState.MarkCleanupMoved(val.Code);
        _types.EmitCleanupReleases(sb, fnState, 0, indent);
        CEmissionState.AppendLine(sb, indent, $"return {tmp};");
    }

    private void EmitDefaultReturn(StringBuilder sb, IrType returnType, int indent)
    {
        if (returnType is IrUnitType)
            CEmissionState.AppendLine(sb, indent, "return SHARD_UNIT;");
        else if (returnType is IrResultType rt && rt.ValueType is IrUnitType)
            CEmissionState.AppendLine(sb, indent, $"return ({_types.CType(rt)}){{ .is_ok = true, .value = SHARD_UNIT }};");
        else if (returnType is not IrVoidType)
            CEmissionState.AppendLine(sb, indent, $"return {_types.ZeroExpr(returnType)};");
    }

    private void EmitIfStmt(StringBuilder sb, IfStmt ifStmt, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        int condTempStart = fnState.Cleanups.Count;
        string condTmp = _types.HoistToTemp(sb, fnState, _exprs.EmitExpr(ifStmt.Condition, sb, scope, fnState, indent, IrType.Bool), indent);
        _types.PopAndEmitCleanupReleases(sb, fnState, condTempStart, indent);

        CEmissionState.AppendLine(sb, indent, $"if ({condTmp}) {{");
        var thenScope = new CEmitterScope(scope, fnState.Cleanups.Count);
        ApplyConditionNarrowing(ifStmt.Condition, thenScope, positive: true, scope);
        MatchEmitter.EmitIfPatternBindings(ifStmt.Condition, sb, thenScope, scope, fnState, indent + 1);
        EmitStmtOrBlockStatements(sb, ifStmt.ThenBranch, thenScope, fnState, indent + 1);
        _types.PopAndEmitCleanupReleases(sb, fnState, thenScope.CleanupStartDepth, indent + 1);

        if (ifStmt.ElseBranch is not null)
        {
            CEmissionState.AppendLine(sb, indent, "} else {");
            var elseScope = new CEmitterScope(scope, fnState.Cleanups.Count);
            ApplyConditionNarrowing(ifStmt.Condition, elseScope, positive: false, scope);
            EmitStmtOrBlockStatements(sb, ifStmt.ElseBranch, elseScope, fnState, indent + 1);
            _types.PopAndEmitCleanupReleases(sb, fnState, elseScope.CleanupStartDepth, indent + 1);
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

    internal void EmitStmtOrBlockStatements(StringBuilder sb, Stmt stmt, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        if (stmt is BlockStmt b)
            foreach (var inner in b.Statements) EmitStmt(sb, inner, scope, fnState, indent);
        else
            EmitStmt(sb, stmt, scope, fnState, indent);
    }

    public void EmitRootTestEntry(StringBuilder sb, IrTestEntry test, int index) =>
        _localsAndTests.EmitRootTestEntry(sb, test, index);

    internal string EnsureUniqueLocalCName(string name, CEmitterScope scope, CFunctionState fnState)
    {
        _ = scope;
        return $"{IrMangler.EscapeIdentifier(name)}_{fnState.NextTempId()}";
    }
}
