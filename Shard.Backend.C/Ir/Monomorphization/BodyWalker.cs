using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C.Ir.Monomorphization;

/// <summary>
/// Walks function bodies, statements, expressions, patterns, lambdas, and <c>select</c>
/// expressions to discover all reachable IR types, calls, lambdas, and anonymous impls.
/// </summary>
internal sealed class BodyWalker(MonomorphizerState state)
{
    private ISymbolTable Symbols => state.Symbols;
    private IrProgram Program => state.Program;

    public void WalkFunctionBody(FunctionBody body, BodyContext ctx)
    {
        switch (body)
        {
            case BlockBody bb:
                WalkBlock(bb.Block, ctx);
                break;
            case ExpressionBody eb:
                WalkExpr(eb.Expression, ctx);
                break;
            case DelegatedBody db:
                WalkExpr(db.Target, ctx);
                break;
        }
    }

    private void WalkBlock(BlockStmt block, BodyContext ctx)
    {
        var childCtx = ctx with
        {
            Locals = new Dictionary<string, IrScopeLocal>(ctx.Locals, StringComparer.Ordinal),
            LocalFunctions = new Dictionary<string, FunctionDecl>(ctx.LocalFunctions, StringComparer.Ordinal),
            Capabilities = new List<IrCapParam>(ctx.Capabilities)
        };
        foreach (var stmt in block.Statements)
            WalkStmt(stmt, childCtx);
    }

    public void WalkStmt(Stmt stmt, BodyContext ctx)
    {
        switch (stmt)
        {
            case BlockStmt b:
                WalkBlock(b, ctx);
                break;
            case VarDeclStmt vd:
                WalkVarDecl(vd, ctx);
                break;
            case AssignStmt a:
                WalkExpr(a.Target, ctx);
                WalkExpr(a.Value, ctx);
                break;
            case ExprStmt e:
                WalkExpr(e.Expression, ctx);
                break;
            case ReturnStmt r when r.Value is not null:
                WalkExpr(r.Value, ctx);
                break;
            case UseStmt u:
                WalkUseStmt(u, ctx);
                break;
            case UselibStmt s:
                WalkExpr(s.Target, ctx);
                break;
            case IfStmt i:
                WalkIfStmt(i, ctx);
                break;
            case WhileStmt w:
                WalkExpr(w.Condition, ctx);
                WalkStmt(w.Body, ctx);
                break;
            case ForStmt f:
                WalkForStmt(f, ctx);
                break;
            case ForInStmt fi:
                WalkForInStmt(fi, ctx);
                break;
            case ForLoopStmt fl:
                WalkForLoopStmt(fl, ctx);
                break;
            case LocalFunctionStmt lf:
                WalkLocalFunctionStmt(lf, ctx);
                break;
            case TestStmt ts:
                if (ts.Test.Name is LiteralTestName lit)
                    WalkExpr(lit.NameExpr, ctx);
                WalkStmt(ts.Test.Body, ctx);
                break;
        }
    }

    private void WalkVarDecl(VarDeclStmt vd, BodyContext ctx)
    {
        if (vd.Initializer is not null)
            WalkExpr(vd.Initializer, ctx);
        var vType = state.InferVarDeclType(vd, ctx);
        state.RecordType(vType, ctx.Depth);
        ctx.Locals[vd.Name] = new IrScopeLocal(vd.Name, vType, vd.IsVar, vd.IsMutable, vd.IsInner, IsParam: false);
    }

    private void WalkUseStmt(UseStmt u, BodyContext ctx)
    {
        WalkExpr(u.Target, ctx);
        if (u.AnonymousImplMembers is not null && ResolveUseTargetInterface(u.Target, ctx) is { } useIface)
        {
            state.Impls.CreateAnonymousImpl(anonExpr: null, useStmt: u, useIface, u.AnonymousImplMembers, ctx);
            ctx.Capabilities.Add(new IrCapParam(useIface.CanonicalKey, useIface, null, $"use_{ModulePathHelper.ShortName(useIface.BaseCanonicalKey)}", IsMutable: true, IsInner: false));
        }
        else if (IrTypeConverter.FromShardType(state.ResolveExprShardType(u.Target, ctx), ctx.TypeMap, Symbols) is IrInterfaceType usedIface)
        {
            state.RecordType(usedIface, ctx.Depth);
            ctx.Capabilities.Add(new IrCapParam(usedIface.CanonicalKey, usedIface, null, $"use_{ModulePathHelper.ShortName(usedIface.BaseCanonicalKey)}", IsMutable: true, IsInner: false));
        }
    }

    private void WalkIfStmt(IfStmt i, BodyContext ctx)
    {
        WalkExpr(i.Condition, ctx);
        var thenCtx = ctx;
        var patBindings = CollectIfPatternBindings(i.Condition);
        if (patBindings.Count > 0)
        {
            var thenLocals = new Dictionary<string, IrScopeLocal>(ctx.Locals, StringComparer.Ordinal);
            foreach (var (name, bType) in patBindings)
            {
                var irT = IrTypeConverter.FromShardType(bType, ctx.TypeMap, Symbols, defaultFunctionScoped: false);
                state.RecordType(irT, ctx.Depth);
                thenLocals[name] = new IrScopeLocal(name, irT, IsVar: false, IsMutable: bType.IsMutableType, IsInner: false, IsParam: false);
            }
            thenCtx = ctx with { Locals = thenLocals };
        }
        WalkStmt(i.ThenBranch, thenCtx);
        if (i.ElseBranch is not null)
            WalkStmt(i.ElseBranch, ctx);
    }

    private void WalkForStmt(ForStmt f, BodyContext ctx)
    {
        WalkExpr(f.Range, ctx);
        var forCtx = ctx with { Locals = new Dictionary<string, IrScopeLocal>(ctx.Locals, StringComparer.Ordinal) };
        forCtx.Locals[f.VarName] = new IrScopeLocal(f.VarName, IrType.Int64, IsVar: false, IsMutable: false, IsInner: false, IsParam: false);
        WalkStmt(f.Body, forCtx);
    }

    private void WalkForInStmt(ForInStmt fi, BodyContext ctx)
    {
        WalkExpr(fi.Collection, ctx);
        var colType = IrTypeConverter.FromShardType(state.ResolveExprShardType(fi.Collection, ctx), null, Symbols);
        state.RecordType(colType, ctx.Depth);
        var elemType = ResolveForInElementType(fi.Collection, colType, ctx);
        var fiCtx = ctx with { Locals = new Dictionary<string, IrScopeLocal>(ctx.Locals, StringComparer.Ordinal) };
        fiCtx.Locals[fi.VarName] = new IrScopeLocal(fi.VarName, elemType, IsVar: false, IsMutable: false, IsInner: false, IsParam: false);
        WalkStmt(fi.Body, fiCtx);
    }

    private IrType ResolveForInElementType(Expr collection, IrType colType, BodyContext ctx)
    {
        if (colType is IrRawArrayType rawArr)
            return rawArr.ElementType;
        if (colType is IrStringType)
            return IrType.Char;

        IrType elemType = IrType.Int64;
        if (Symbols.FindBuiltinInterfaceKey("Iterable") is { } iterKey)
        {
            var colShard = state.ResolveExprShardType(collection, ctx);
            var matches = GenericTypeSubstitution.FindInterfaceInstantiations(colShard, iterKey, Symbols);
            if (matches.Count == 1 && matches[0].TypeArgs is [var eShard])
                elemType = IrTypeConverter.FromShardType(eShard, null, Symbols, defaultFunctionScoped: false);
            state.Types.EnqueueInterface(iterKey, [elemType], ctx.Depth);
            if (Symbols.FindBuiltinInterfaceKey("Iterator") is { } itKey)
                state.Types.EnqueueInterface(itKey, [elemType], ctx.Depth);
        }
        return elemType;
    }

    private void WalkForLoopStmt(ForLoopStmt fl, BodyContext ctx)
    {
        var flCtx = ctx with { Locals = new Dictionary<string, IrScopeLocal>(ctx.Locals, StringComparer.Ordinal) };
        if (fl.Init is not null) WalkStmt(fl.Init, flCtx);
        if (fl.Condition is not null) WalkExpr(fl.Condition, flCtx);
        if (fl.Step is not null) WalkStmt(fl.Step, flCtx);
        WalkStmt(fl.Body, flCtx);
    }

    private void WalkLocalFunctionStmt(LocalFunctionStmt lf, BodyContext ctx)
    {
        ctx.LocalFunctions[lf.Function.Name] = lf.Function;
        if (lf.Function.TypeParams is null or { Count: 0 })
            state.Types.EnqueueFunction(lf.Function, [], ctx.TypeMap, ctx.Depth, isLocalFunction: true, enclosingLocalCtx: ctx);
    }

    public void WalkExpr(Expr expr, BodyContext ctx)
    {
        if (Symbols.GetExprType(expr) is { } exprShard
            && !IrTypeConverter.ContainsUnboundTypeParam(MonomorphizerState.Substitute(exprShard, ctx.TypeMap), Symbols))
        {
            state.RecordType(IrTypeConverter.FromShardType(exprShard, ctx.TypeMap, Symbols, defaultFunctionScoped: expr is LambdaExpr), ctx.Depth);
        }

        switch (expr)
        {
            case IdentifierExpr id:
                if (MonomorphizerState.IsCompilerIdentifier(id.Name))
                    Program.MarkDirectCompilerUse(ctx.Owner);
                break;
            case QualifiedRefExpr qr:
                if (Symbols.GetResolvedExprSymbol(qr) is { } res && MonomorphizerState.IsCompilerInterface(res))
                    Program.MarkDirectCompilerUse(ctx.Owner);
                break;
            case GenericRefExpr gen:
                WalkGenericRef(gen, ctx);
                break;
            case ImplRefExpr implRef:
                WalkImplRef(implRef, ctx);
                break;
            case AnonImplExpr anon:
                if (IrTypeConverter.FromTypeRef(anon.InterfaceType, ctx.TypeMap, Symbols) is IrInterfaceType anonIface)
                    state.Impls.CreateAnonymousImpl(anon, useStmt: null, anonIface, anon.Members, ctx);
                break;
            case LambdaExpr lambda:
                WalkLambda(lambda, ctx);
                break;
            case MemberAccessExpr ma:
                WalkMemberAccess(ma, ctx);
                break;
            case StaticAccessExpr sa:
                WalkStaticAccess(sa, ctx);
                break;
            case TypedObjectInitExpr init:
                WalkExpr(init.TypeTarget, ctx);
                foreach (var (_, val) in init.Fields)
                    WalkExpr(val, ctx);
                break;
            case IndexExpr idx:
                Program.MarkDirectPanic(ctx.Owner);
                WalkExpr(idx.Target, ctx);
                WalkExpr(idx.Index, ctx);
                break;
            case UnaryExpr un:
                WalkExpr(un.Operand, ctx);
                break;
            case PostfixUnaryExpr post:
                if (post.Operator == "!")
                    Program.MarkDirectPanic(ctx.Owner);
                WalkExpr(post.Operand, ctx);
                break;
            case BinaryExpr bin:
                WalkBinaryExpr(bin, ctx);
                break;
            case IsExpr isExpr:
                WalkExpr(isExpr.Target, ctx);
                if (isExpr.MatchPattern is not null)
                    WalkPattern(isExpr.MatchPattern, ctx);
                break;
            case MatchExpr matchExpr:
                WalkMatchExpr(matchExpr, ctx);
                break;
            case SelectExpr selectExpr:
                WalkSelectExpr(selectExpr, ctx);
                break;
            case ContextualVariantExpr cv when cv.PositionalArgs is not null:
                foreach (var a in cv.PositionalArgs) WalkExpr(a, ctx);
                break;
            case AsExpr asExpr:
                WalkExpr(asExpr.Target, ctx);
                state.RecordType(IrTypeConverter.FromTypeRef(asExpr.TargetType, ctx.TypeMap, Symbols, defaultFunctionScoped: false), ctx.Depth);
                break;
            case ReturnExpr ret when ret.Value is not null:
                WalkExpr(ret.Value, ctx);
                break;
            case OrElseExpr orElse:
                WalkExpr(orElse.Target, ctx);
                WalkExpr(orElse.Handler, ctx);
                break;
            case BlockExpr blockExpr:
                WalkBlockExpr(blockExpr, ctx);
                break;
            case IfExpr ifExpr:
                WalkExpr(ifExpr.Condition, ctx);
                WalkExpr(ifExpr.ThenBranch, ctx);
                WalkExpr(ifExpr.ElseBranch, ctx);
                break;
            case InterpolatedStringExpr interp:
                foreach (var part in interp.Parts.OfType<ExprPart>())
                    WalkExpr(part.Expression, ctx);
                break;
            case ArrayLiteralExpr arr:
                WalkArrayLiteral(arr, ctx);
                break;
            case CallExpr call:
                state.Calls.WalkCallExpr(call, ctx);
                break;
        }
    }

    private void WalkGenericRef(GenericRefExpr gen, BodyContext ctx)
    {
        var genName = Symbols.GetResolvedExprSymbol(gen) ?? gen.Name;
        var typeArgs = gen.TypeArgs.OfType<TypeRefArg>()
            .Select(a => IrTypeConverter.FromTypeRef(a.Type, ctx.TypeMap, Symbols, defaultFunctionScoped: false))
            .ToList();
        if (Symbols.DataTypes.ContainsKey(genName))
            state.Types.EnqueueData(genName, typeArgs, ctx.Depth);
        else if (Symbols.Interfaces.ContainsKey(genName))
            state.Types.EnqueueInterface(genName, typeArgs, ctx.Depth);
    }

    private void WalkImplRef(ImplRefExpr implRef, BodyContext ctx)
    {
        string ifaceName = Symbols.ResolveTypeRefName(implRef.InterfaceType);
        string implKey = Symbols.GetResolvedExprSymbol(implRef) is { } resolvedImpl && Symbols.Implementations.ContainsKey(resolvedImpl)
            ? resolvedImpl
            : SymbolTable.ImplKey(implRef.ImplName, ifaceName);
        state.Impls.EnqueueNamedImpl(implKey, state.ResolveTypeArgs(implRef.TypeArgs, ctx.TypeMap), ctx.Depth);
    }

    private void WalkMemberAccess(MemberAccessExpr ma, BodyContext ctx)
    {
        if (ma.Target is IdentifierExpr or QualifiedRefExpr or GenericRefExpr
            && Symbols.GetResolvedExprSymbol(ma.Target) is { } maSym)
        {
            if (Symbols.Enums.ContainsKey(maSym))
                state.Types.EnqueueEnum(maSym, ctx.Depth);
            else if (Symbols.Unions.ContainsKey(maSym))
                state.RecordType(IrTypeConverter.FromShardType(state.ResolveExprShardType(ma, ctx), ctx.TypeMap, Symbols, defaultFunctionScoped: false), ctx.Depth);
        }
        WalkExpr(ma.Target, ctx);
    }

    private void WalkStaticAccess(StaticAccessExpr sa, BodyContext ctx)
    {
        if (sa.Target is IdentifierExpr or QualifiedRefExpr or GenericRefExpr
            && Symbols.GetResolvedExprSymbol(sa.Target) is { } resSym
            && Symbols.Enums.ContainsKey(resSym))
        {
            if (sa.MemberName == "values")
                state.EnqueueEnumValuesList(resSym, ctx.Depth);
            else
                state.Types.EnqueueEnum(resSym, ctx.Depth);
        }
        WalkExpr(sa.Target, ctx);
        state.Calls.CheckAmbientStaticAccess(sa, ctx);
    }

    private void WalkBlockExpr(BlockExpr blockExpr, BodyContext ctx)
    {
        var blockCtx = ctx with
        {
            Locals = new Dictionary<string, IrScopeLocal>(ctx.Locals, StringComparer.Ordinal),
            LocalFunctions = new Dictionary<string, FunctionDecl>(ctx.LocalFunctions, StringComparer.Ordinal)
        };
        foreach (var s in blockExpr.Statements)
            WalkStmt(s, blockCtx);
        if (blockExpr.ResultExpr is not null)
            WalkExpr(blockExpr.ResultExpr, blockCtx);
    }

    private void WalkArrayLiteral(ArrayLiteralExpr arr, BodyContext ctx)
    {
        foreach (var el in arr.Elements)
            WalkExpr(el, ctx);
        if (Symbols.GetExprType(arr) is not { } arrShard)
            return;

        var arrIr = IrTypeConverter.FromShardType(arrShard, ctx.TypeMap, Symbols, defaultFunctionScoped: false);
        state.RecordType(arrIr, ctx.Depth);
        if (arrIr is IrInterfaceType { TypeArgs: [var listElem] } li && ModulePathHelper.ShortName(li.BaseCanonicalKey) == "List")
        {
            var arrayImplKey = Symbols.Implementations.Keys.FirstOrDefault(k =>
                SymbolTable.TryParseImplKey(k, out var p)
                && ModulePathHelper.ShortName(p.ImplName) == "Array"
                && p.IfaceName == li.BaseCanonicalKey);
            if (arrayImplKey is not null)
                state.Impls.EnqueueNamedImpl(arrayImplKey, [listElem], ctx.Depth);
        }
    }

    private void WalkMatchExpr(MatchExpr matchExpr, BodyContext ctx)
    {
        foreach (var scr in matchExpr.Scrutinees)
            WalkExpr(scr, ctx);
        foreach (var arm in matchExpr.Arms)
        {
            var armLocals = new Dictionary<string, IrScopeLocal>(ctx.Locals, StringComparer.Ordinal);
            WalkPattern(arm.Pattern, ctx, armLocals);
            var armCtx = ctx with { Locals = armLocals };
            if (arm.Guard is not null)
                WalkExpr(arm.Guard, armCtx);
            WalkExpr(arm.Body, armCtx);
        }
    }

    private void WalkPattern(Pattern pat, BodyContext ctx, Dictionary<string, IrScopeLocal>? locals = null)
    {
        if (Symbols.GetPatternType(pat) is { } pShard && pShard is not ShardType.UnknownType)
            state.RecordType(IrTypeConverter.FromShardType(pShard, ctx.TypeMap, Symbols, defaultFunctionScoped: false), ctx.Depth);

        switch (pat)
        {
            case BindingPattern bp when locals is not null && Symbols.GetPatternType(bp) is { } bType:
                BindPatternLocal(bp.Name, bType, ctx, locals);
                break;
            case LiteralPattern lp:
                WalkExpr(lp.Literal, ctx);
                break;
            case RangePattern rp:
                WalkExpr(rp.Start, ctx);
                WalkExpr(rp.End, ctx);
                break;
            case VariantPattern vp:
                if (vp.Alias is not null && locals is not null && Symbols.GetPatternType(vp) is { } vpType)
                    BindPatternLocal(vp.Alias, vpType, ctx, locals);
                if (vp.PositionalArgs is not null)
                    foreach (var a in vp.PositionalArgs) WalkPattern(a, ctx, locals);
                break;
            case OrPattern op:
                foreach (var alt in op.Alternatives) WalkPattern(alt, ctx, locals);
                break;
            case TuplePattern tp:
                foreach (var el in tp.Elements) WalkPattern(el, ctx, locals);
                break;
        }
    }

    private void BindPatternLocal(string name, ShardType type, BodyContext ctx, Dictionary<string, IrScopeLocal> locals)
    {
        var irT = IrTypeConverter.FromShardType(type, ctx.TypeMap, Symbols, defaultFunctionScoped: false);
        state.RecordType(irT, ctx.Depth);
        locals[name] = new IrScopeLocal(name, irT, IsVar: false, IsMutable: type.IsMutableType, IsInner: false, IsParam: false);
    }

    private List<(string Name, ShardType Type)> CollectIfPatternBindings(Expr cond)
    {
        var result = new List<(string Name, ShardType Type)>();
        CollectBindings(cond, result);
        return result;
    }

    private void CollectBindings(Expr e, List<(string Name, ShardType Type)> result)
    {
        if (e is IsExpr { IsNegated: false } isExpr)
        {
            result.AddRange(Symbols.GetIsPatternBindings(isExpr));
        }
        else if (e is BinaryExpr { Operator: "&&" } andExpr)
        {
            CollectBindings(andExpr.Left, result);
            CollectBindings(andExpr.Right, result);
        }
    }

    private void WalkBinaryExpr(BinaryExpr bin, BodyContext ctx)
    {
        if (bin.Operator is "/" or "%")
            Program.MarkDirectPanic(ctx.Owner);

        if (Symbols.GetEqualityResolution(bin) is { } eqRes)
        {
            var operandShard = MonomorphizerState.Substitute(eqRes.OperandType, ctx.TypeMap);
            if (!IrTypeConverter.ContainsUnboundTypeParam(operandShard, Symbols))
            {
                var (capName, _) = SymbolTable.ParseGenericKey(eqRes.CapabilityKey);
                string key = $"{capName}<{operandShard.AsReadOnly().ToCapabilityKey()}>";
                Program.RegisterDirectAmbient(ctx.Owner, key);
                state.Ambients.EnqueueAmbient(key, ctx.Depth);
            }
        }

        WalkExpr(bin.Left, ctx);
        WalkExpr(bin.Right, ctx);
    }

    private void WalkLambda(LambdaExpr lambda, BodyContext ctx)
    {
        var fnType = ResolveLambdaFunctionType(lambda, ctx);
        var irLambda = new IrLambdaDecl
        {
            SourceExpr = lambda,
            MangledName = IrMangler.MangleTypeName("lam", $"lam_{state.NextLambdaId()}"),
            FunctionType = fnType,
            TypeMap = ctx.TypeMap,
            EnclosingImplKey = ctx.EnclosingImplKey,
            EnclosingThisType = ctx.EnclosingThisType,
            EnclosingFunctionKey = ctx.EnclosingFunctionKey,
            IsScoped = true
        };

        Program.Lambdas.Add(irLambda);
        if (!Program.LambdasByExpr.TryGetValue(lambda, out var list))
        {
            list = [];
            Program.LambdasByExpr[lambda] = list;
        }
        list.Add(irLambda);

        Program.EnclosingLocals[irLambda] = new Dictionary<string, IrScopeLocal>(ctx.Locals, StringComparer.Ordinal);
        Program.EnclosingImplMembers[irLambda] = new HashSet<string>(ctx.ImplMembers, StringComparer.Ordinal);
        Program.EnclosingCapabilities[irLambda] = ctx.Capabilities.ToList();
        state.RecordType(fnType, ctx.Depth);

        var lamLocals = new Dictionary<string, IrScopeLocal>(ctx.Locals, StringComparer.Ordinal);
        for (int i = 0; i < lambda.Parameters.Count; i++)
        {
            var pType = i < fnType.ParamTypes.Count ? fnType.ParamTypes[i] : IrType.Int64;
            lamLocals[lambda.Parameters[i]] = new IrScopeLocal(lambda.Parameters[i], pType, IsVar: false, IsMutable: false, IsInner: false, IsParam: true);
        }

        var lamCtx = ctx with { Owner = irLambda, Locals = lamLocals };
        foreach (var stmt in lambda.Body)
            WalkStmt(stmt, lamCtx);
    }

    private IrFunctionType ResolveLambdaFunctionType(LambdaExpr lambda, BodyContext ctx)
    {
        if (Symbols.GetExprType(lambda) is { } lambdaShard
            && IrTypeConverter.FromShardType(lambdaShard, ctx.TypeMap, Symbols, defaultFunctionScoped: true) is IrFunctionType ft)
        {
            return ft;
        }

        var paramTypes = new List<IrType>(lambda.Parameters.Count);
        for (int i = 0; i < lambda.Parameters.Count; i++)
        {
            var pRef = lambda.ParameterTypes is not null && i < lambda.ParameterTypes.Count ? lambda.ParameterTypes[i] : null;
            paramTypes.Add(pRef is not null ? IrTypeConverter.FromTypeRef(pRef, ctx.TypeMap, Symbols) : IrType.Int64);
        }
        return IrTypeConverter.MakeFunction(paramTypes, IrType.Void, isScoped: true);
    }

    private IrInterfaceType? ResolveUseTargetInterface(Expr target, BodyContext ctx)
    {
        if (target is GenericRefExpr gen && TryResolveGenericUseInterface(gen, ctx) is { } genIface)
            return genIface;
        if (Symbols.GetResolvedExprSymbol(target) is { } sym && Symbols.Interfaces.ContainsKey(sym))
            return IrTypeConverter.MakeInterface(sym, []);
        if (target is IdentifierExpr id && Symbols.Interfaces.ContainsKey(id.Name))
            return IrTypeConverter.MakeInterface(id.Name, []);
        if (target is QualifiedRefExpr qr)
        {
            string qKey = ModulePathHelper.CanonicalName(qr.Namespace, qr.Name);
            if (Symbols.Interfaces.ContainsKey(qKey))
                return IrTypeConverter.MakeInterface(qKey, []);
        }
        return IrTypeConverter.FromShardType(state.ResolveExprShardType(target, ctx), ctx.TypeMap, Symbols) as IrInterfaceType;
    }

    private IrInterfaceType? TryResolveGenericUseInterface(GenericRefExpr gen, BodyContext ctx)
    {
        string rawGenName = Symbols.GetResolvedExprSymbol(gen)
            ?? Symbols.ResolveTypeRefName(new TypeRef(gen.Name, gen.TypeArgs, Namespace: gen.Namespace));
        string genName = SymbolTable.ParseGenericKey(rawGenName).Name;
        if (!Symbols.Interfaces.ContainsKey(genName) && gen.Namespace is not null)
        {
            string cand = ModulePathHelper.CanonicalName(gen.Namespace, gen.Name);
            if (Symbols.Interfaces.ContainsKey(cand))
                genName = cand;
        }
        if (!Symbols.Interfaces.ContainsKey(genName) && Symbols.FindBuiltinInterfaceKey(gen.Name) is { } bKey)
            genName = bKey;
        if (!Symbols.Interfaces.ContainsKey(genName))
            return null;

        var args = gen.TypeArgs.OfType<TypeRefArg>()
            .Select(a => IrTypeConverter.FromTypeRef(a.Type, ctx.TypeMap, Symbols, defaultFunctionScoped: false))
            .ToList();
        return IrTypeConverter.MakeInterface(genName, args);
    }

    private void WalkSelectExpr(SelectExpr sel, BodyContext ctx)
    {
        Program.UsesConcurrency = true;
        Program.UsesUnwind = true;
        Program.MarkDirectPanic(ctx.Owner);
        foreach (var arm in sel.Arms)
            WalkSelectArm(arm, ctx);
    }

    private void WalkSelectArm(SelectArm arm, BodyContext ctx)
    {
        var armCtx = ctx with
        {
            Locals = new Dictionary<string, IrScopeLocal>(ctx.Locals, StringComparer.Ordinal),
            LocalFunctions = new Dictionary<string, FunctionDecl>(ctx.LocalFunctions, StringComparer.Ordinal)
        };
        switch (arm)
        {
            case SelectRecvArm r:
                WalkExpr(r.ChannelExpr, ctx);
                if (TryExtractChannelElem(r.ChannelExpr, ctx) is { } elemIr && r.BindingName is not null)
                    armCtx.Locals[r.BindingName] = new IrScopeLocal(r.BindingName, elemIr, false, r.IsMutable, false, false);
                break;
            case SelectSendArm s:
                WalkExpr(s.ChannelExpr, ctx);
                WalkExpr(s.ValueExpr, ctx);
                TryExtractChannelElem(s.ChannelExpr, ctx);
                break;
            case SelectAfterArm a:
                WalkExpr(a.DurationExpr, ctx);
                break;
        }
        if (arm.BodyExpr is not null)
            WalkExpr(arm.BodyExpr, armCtx);
        if (arm.BodyStmt is not null)
            WalkStmt(arm.BodyStmt, armCtx);
    }

    private IrType? TryExtractChannelElem(Expr chanExpr, BodyContext ctx)
    {
        var chanIr = IrTypeConverter.FromShardType(state.ResolveExprShardType(chanExpr, ctx), ctx.TypeMap, Symbols);
        if (chanIr is not IrInterfaceType { TypeArgs: [var elemIr] })
            return null;
        state.RecordType(elemIr, ctx.Depth);
        Program.RegisterDeepCopyType(elemIr);
        return elemIr;
    }
}
