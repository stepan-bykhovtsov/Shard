using Shard.Compiler.Ast;
using Shard.Compiler.CodeGen;
using Shard.Compiler.CodeGen.Types;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.CodeGen.Statements;

public sealed class CaptureAnalyzer(ITypeMapper typeMapper) : ICaptureAnalyzer
{
    public CaptureAnalyzer() : this(new CSharpTypeMapper()) { }

    public IReadOnlyList<CapturedVar> CollectCapturedVars(
        IReadOnlyList<MemberDecl> members,
        EmitterScope outerScope,
        ISymbolTable symbols)
    {
        var ownMembers = CollectOwnMemberNames(members);
        var usedIds = CollectAllUsedIds(members, symbols);
        return BuildCapturedList(usedIds, ownMembers, outerScope);
    }

    private static HashSet<string> CollectOwnMemberNames(IReadOnlyList<MemberDecl> members)
    {
        var ownMembers = new HashSet<string>();
        foreach (var member in members)
        {
            string? name = member switch
            {
                MemberFieldDecl mf => mf.Field.Name,
                MemberVarDecl mv => mv.VarDecl.Name,
                MemberMethodDecl mm => mm.Method.Name,
                _ => null
            };
            if (name is not null)
                ownMembers.Add(name);
        }
        return ownMembers;
    }

    private static HashSet<string> CollectAllUsedIds(IReadOnlyList<MemberDecl> members, ISymbolTable symbols)
    {
        var usedIds = new HashSet<string>();
        var emptyExcluded = new HashSet<string>();
        foreach (var member in members)
            CollectMemberIds(member, usedIds, emptyExcluded, symbols);
        return usedIds;
    }

    private IReadOnlyList<CapturedVar> BuildCapturedList(
        HashSet<string> usedIds,
        HashSet<string> ownMembers,
        EmitterScope outerScope)
    {
        var outerLocals = outerScope.GetAllLocals();
        var captured = new List<CapturedVar>();
        var added = new HashSet<string>();

        foreach (var id in usedIds)
        {
            if (ownMembers.Contains(id) || !added.Add(id))
                continue;

            if (outerLocals.TryGetValue(id, out var binding))
                captured.Add(new CapturedVar(id, binding.TypeName, binding.CsExpression, $"__cap_local_{typeMapper.EscapeIdentifier(id)}", binding.FullType));
            else if (outerScope.FindProvider(id) is { } cap
                && !cap.CsVar.StartsWith("__Default_", StringComparison.Ordinal)
                && cap.CsVar != "__ShardTests.Runner")
            {
                string sanitized = CSharpTypeMapper.SanitizeCapabilityKey(id);
                captured.Add(new CapturedVar(id, id, cap.CsVar, $"__cap_ctx_{sanitized}"));
            }
        }

        return captured;
    }

    private static void CollectMemberIds(MemberDecl member, HashSet<string> ids, HashSet<string> excluded, ISymbolTable symbols)
    {
        switch (member)
        {
            case MemberFieldDecl mf when mf.Field.Initializer is not null:
                CollectExprIds(mf.Field.Initializer, ids, excluded, symbols);
                break;
            case MemberVarDecl mv when mv.VarDecl.Initializer is not null:
                CollectExprIds(mv.VarDecl.Initializer, ids, excluded, symbols);
                break;
            case MemberAssignDecl ma:
                CollectExprIds(ma.Value, ids, excluded, symbols);
                break;
            case DelegateAllDecl da:
                CollectExprIds(da.Target, ids, excluded, symbols);
                break;
            case DelegateMemberDecl dm:
                CollectExprIds(dm.Target, ids, excluded, symbols);
                break;
            case MemberMethodDecl mm:
                CollectMethodIds(mm.Method, ids, excluded, symbols);
                break;
        }
    }

    private static void CollectMethodIds(FunctionDecl method, HashSet<string> ids, HashSet<string> excluded, ISymbolTable symbols)
    {
        var localExclude = new HashSet<string>(excluded);
        foreach (var param in method.Parameters)
        {
            if (param.Name is not null)
                localExclude.Add(param.Name);
        }

        switch (method.Body)
        {
            case BlockBody bb:
                CollectBlockIds(bb.Block, ids, localExclude, symbols);
                break;
            case ExpressionBody eb:
                CollectExprIds(eb.Expression, ids, localExclude, symbols);
                break;
            case DelegatedBody db:
                CollectExprIds(db.Target, ids, localExclude, symbols);
                break;
        }
    }

    private static void CollectBlockIds(BlockStmt block, HashSet<string> ids, HashSet<string> excluded, ISymbolTable symbols)
    {
        var innerExcluded = new HashSet<string>(excluded);
        foreach (var stmt in block.Statements)
            CollectStmtInBlock(stmt, ids, innerExcluded, symbols);
    }

    private static void CollectScopedChildIds(Stmt stmt, HashSet<string> ids, HashSet<string> excluded, ISymbolTable symbols)
    {
        if (stmt is BlockStmt block)
            CollectBlockIds(block, ids, excluded, symbols);
        else
            CollectStmtInBlock(stmt, ids, new HashSet<string>(excluded), symbols);
    }

    private static void CollectStmtInBlock(Stmt stmt, HashSet<string> ids, HashSet<string> excluded, ISymbolTable symbols)
    {
        switch (stmt)
        {
            case VarDeclStmt vd:
                if (vd.Initializer is not null)
                    CollectExprIds(vd.Initializer, ids, excluded, symbols);
                excluded.Add(vd.Name);
                break;
            case AssignStmt a:
                CollectExprIds(a.Target, ids, excluded, symbols);
                CollectExprIds(a.Value, ids, excluded, symbols);
                break;
            case ExprStmt e:
                CollectExprIds(e.Expression, ids, excluded, symbols);
                break;
            case ReturnStmt r when r.Value is not null:
                CollectExprIds(r.Value, ids, excluded, symbols);
                break;
            case UseStmt u:
                CollectUseIds(u, ids, excluded, symbols);
                break;
            case BlockStmt b:
                CollectBlockIds(b, ids, excluded, symbols);
                break;
            case LocalFunctionStmt lf:
                CollectLocalFunctionIds(lf, ids, excluded, symbols);
                break;
            case TestStmt ts:
                if (ts.Test.Name is LiteralTestName lit)
                    CollectExprIds(lit.NameExpr, ids, excluded, symbols);
                CollectScopedChildIds(ts.Test.Body, ids, excluded, symbols);
                break;
            default:
                CollectControlFlowStmtIds(stmt, ids, excluded, symbols);
                break;
        }
    }

    private static void CollectLocalFunctionIds(
        LocalFunctionStmt localFn,
        HashSet<string> ids,
        HashSet<string> excluded,
        ISymbolTable symbols)
    {
        excluded.Add(localFn.Function.Name);
        var fnExcluded = new HashSet<string>(excluded);
        foreach (var p in localFn.Function.Parameters)
        {
            if (p.Name is not null)
                fnExcluded.Add(p.Name);
        }
        foreach (var c in localFn.Function.WithCapabilities)
        {
            if (c.Alias is not null)
                fnExcluded.Add(c.Alias);
        }

        if (localFn.Function.Body is BlockBody bb)
            CollectBlockIds(bb.Block, ids, fnExcluded, symbols);
        else if (localFn.Function.Body is ExpressionBody eb)
            CollectExprIds(eb.Expression, ids, fnExcluded, symbols);
    }

    private static void CollectUseIds(UseStmt useStmt, HashSet<string> ids, HashSet<string> excluded, ISymbolTable symbols)
    {
        CollectExprIds(useStmt.Target, ids, excluded, symbols);
        if (useStmt.AnonymousImplMembers is null)
            return;

        foreach (var member in useStmt.AnonymousImplMembers)
            CollectMemberIds(member, ids, excluded, symbols);
    }

    private static void CollectControlFlowStmtIds(Stmt stmt, HashSet<string> ids, HashSet<string> excluded, ISymbolTable symbols)
    {
        switch (stmt)
        {
            case IfStmt i:
                CollectExprIds(i.Condition, ids, excluded, symbols);
                CollectScopedChildIds(i.ThenBranch, ids, excluded, symbols);
                if (i.ElseBranch is not null)
                    CollectScopedChildIds(i.ElseBranch, ids, excluded, symbols);
                break;
            case WhileStmt w:
                CollectExprIds(w.Condition, ids, excluded, symbols);
                CollectScopedChildIds(w.Body, ids, excluded, symbols);
                break;
            case ForStmt f:
                CollectLoopWithVarIds(f.VarName, f.Range, f.Body, ids, excluded, symbols);
                break;
            case ForInStmt fi:
                CollectLoopWithVarIds(fi.VarName, fi.Collection, fi.Body, ids, excluded, symbols);
                break;
            case ForLoopStmt fl:
                CollectForLoopIds(fl, ids, excluded, symbols);
                break;
        }
    }

    private static void CollectLoopWithVarIds(
        string loopVar,
        Expr headerExpr,
        Stmt body,
        HashSet<string> ids,
        HashSet<string> excluded,
        ISymbolTable symbols)
    {
        CollectExprIds(headerExpr, ids, excluded, symbols);
        var loopExcluded = new HashSet<string>(excluded) { loopVar };
        CollectScopedChildIds(body, ids, loopExcluded, symbols);
    }

    private static void CollectForLoopIds(ForLoopStmt forLoop, HashSet<string> ids, HashSet<string> excluded, ISymbolTable symbols)
    {
        var loopExcluded = new HashSet<string>(excluded);
        if (forLoop.Init is not null)
            CollectStmtInBlock(forLoop.Init, ids, loopExcluded, symbols);
        if (forLoop.Condition is not null)
            CollectExprIds(forLoop.Condition, ids, loopExcluded, symbols);
        if (forLoop.Step is not null)
            CollectStmtInBlock(forLoop.Step, ids, loopExcluded, symbols);
        CollectScopedChildIds(forLoop.Body, ids, loopExcluded, symbols);
    }

    private static void CollectExprIds(Expr expr, HashSet<string> ids, HashSet<string> excluded, ISymbolTable symbols)
    {
        switch (expr)
        {
            case IdentifierExpr id:
                if (!excluded.Contains(id.Name))
                {
                    ids.Add(id.Name);
                    if (symbols.GetResolvedExprSymbol(id) is { } resolvedId
                        && symbols.Interfaces.ContainsKey(resolvedId))
                    {
                        ids.Add(resolvedId);
                    }
                }
                break;
            case QualifiedRefExpr qr:
                if (symbols.GetResolvedExprSymbol(qr) is { } resolvedQr
                    && symbols.Interfaces.ContainsKey(resolvedQr))
                {
                    ids.Add(resolvedQr);
                }
                break;
            case GenericRefExpr gen:
                var resolved = gen.TypeArgs.OfType<TypeRefArg>().Select(a => ShardType.FromTypeRef(a.Type, symbols)).ToList();
                string genName = symbols.GetResolvedExprSymbol(gen) ?? gen.Name;
                ids.Add(ShardType.Named(genName, typeArgs: resolved).ToCapabilityKey());
                break;
            case ThisExpr:
                break;
            case MemberAccessExpr ma:
                CollectExprIds(ma.Target, ids, excluded, symbols);
                break;
            case StaticAccessExpr sa:
                if (sa.Target is not IdentifierExpr and not QualifiedRefExpr and not ImplRefExpr)
                    CollectExprIds(sa.Target, ids, excluded, symbols);
                break;
            case IndexExpr idx:
                CollectExprIds(idx.Target, ids, excluded, symbols);
                CollectExprIds(idx.Index, ids, excluded, symbols);
                break;
            case UnaryExpr or PostfixUnaryExpr or BinaryExpr or AsExpr or IsExpr or ReturnExpr or OrElseExpr:
                CollectOperatorOrConversionIds(expr, ids, excluded, symbols);
                break;
            default:
                CollectAggregateExprIds(expr, ids, excluded, symbols);
                break;
        }
    }

    private static void CollectOperatorOrConversionIds(Expr expr, HashSet<string> ids, HashSet<string> excluded, ISymbolTable symbols)
    {
        switch (expr)
        {
            case UnaryExpr un:
                CollectExprIds(un.Operand, ids, excluded, symbols);
                break;
            case PostfixUnaryExpr post:
                CollectExprIds(post.Operand, ids, excluded, symbols);
                break;
            case BinaryExpr bin:
                if (symbols.GetEqualityResolution(bin) is { } eqRes)
                    ids.Add(eqRes.CapabilityKey);
                CollectExprIds(bin.Left, ids, excluded, symbols);
                CollectExprIds(bin.Right, ids, excluded, symbols);
                break;
            case AsExpr asExpr:
                CollectExprIds(asExpr.Target, ids, excluded, symbols);
                break;
            case IsExpr isExpr:
                CollectExprIds(isExpr.Target, ids, excluded, symbols);
                break;
            case ReturnExpr retExpr when retExpr.Value is not null:
                CollectExprIds(retExpr.Value, ids, excluded, symbols);
                break;
            case OrElseExpr orElse:
                CollectExprIds(orElse.Target, ids, excluded, symbols);
                var handlerExcluded = new HashSet<string>(excluded) { "error" };
                CollectExprIds(orElse.Handler, ids, handlerExcluded, symbols);
                break;
        }
    }

    private static void CollectAggregateExprIds(Expr expr, HashSet<string> ids, HashSet<string> excluded, ISymbolTable symbols)
    {
        switch (expr)
        {
            case BlockExpr blockExpr:
                var blockExcluded = new HashSet<string>(excluded);
                foreach (var s in blockExpr.Statements)
                    CollectStmtInBlock(s, ids, blockExcluded, symbols);
                if (blockExpr.ResultExpr is not null)
                    CollectExprIds(blockExpr.ResultExpr, ids, blockExcluded, symbols);
                break;
            case CallExpr call:
                CollectCallCapabilities(call, ids, symbols);
                CollectExprIds(call.Callee, ids, excluded, symbols);
                foreach (var arg in call.Arguments)
                    CollectExprIds(arg, ids, excluded, symbols);
                break;
            case InterpolatedStringExpr interp:
                foreach (var part in interp.Parts.OfType<ExprPart>())
                    CollectExprIds(part.Expression, ids, excluded, symbols);
                break;
            case ArrayLiteralExpr array:
                foreach (var element in array.Elements)
                    CollectExprIds(element, ids, excluded, symbols);
                break;
            case TypedObjectInitExpr init:
                CollectExprIds(init.TypeTarget, ids, excluded, symbols);
                foreach (var (_, value) in init.Fields)
                    CollectExprIds(value, ids, excluded, symbols);
                break;
            case LambdaExpr lambda:
                var lambdaExcluded = new HashSet<string>(excluded);
                foreach (var param in lambda.Parameters)
                    lambdaExcluded.Add(param);
                foreach (var stmt in lambda.Body)
                    CollectStmtInBlock(stmt, ids, lambdaExcluded, symbols);
                break;
            case AnonImplExpr anon:
                foreach (var member in anon.Members)
                    CollectMemberIds(member, ids, excluded, symbols);
                break;
            case IfExpr ifExpr:
                CollectExprIds(ifExpr.Condition, ids, excluded, symbols);
                CollectExprIds(ifExpr.ThenBranch, ids, excluded, symbols);
                CollectExprIds(ifExpr.ElseBranch, ids, excluded, symbols);
                break;
        }
    }

    private static void CollectCallCapabilities(CallExpr call, HashSet<string> ids, ISymbolTable symbols)
    {
        var target = symbols.GetResolvedCallTarget(call);
        if (target?.WithCapabilities is not { Count: > 0 } reqs)
            return;

        Dictionary<string, ShardType>? typeMap = null;
        if (call.Callee is MemberAccessExpr ma)
            typeMap = GenericTypeSubstitution.BuildMemberTypeMap(symbols.GetExprType(ma.Target), symbols, target.Name, target);

        if (target.TypeParams is { Count: > 0 } tps && symbols.GetCallTypeArgs(call) is { Count: > 0 } callTypeArgs)
        {
            typeMap ??= new Dictionary<string, ShardType>();
            int count = Math.Min(tps.Count, callTypeArgs.Count);
            for (int i = 0; i < count; i++)
                typeMap[tps[i].Name] = callTypeArgs[i];
        }

        foreach (var req in reqs)
        {
            var reqShard = ShardType.FromTypeRef(req.Type, symbols).AsReadOnly().AsNonNullable();
            if (typeMap is { Count: > 0 })
                reqShard = GenericTypeSubstitution.Substitute(reqShard, typeMap);
            ids.Add(reqShard.ToCapabilityKey());
        }
    }
}
