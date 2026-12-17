using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;

namespace Shard.Compiler.CodeGen;

public sealed class CaptureAnalyzer(ITypeMapper typeMapper) : ICaptureAnalyzer
{
    public CaptureAnalyzer() : this(new CSharpTypeMapper()) { }

    public IReadOnlyList<CapturedVar> CollectCapturedVars(
        IReadOnlyList<MemberDecl> members,
        EmitterScope outerScope,
        ISymbolTable symbols)
    {
        var ownMembers = CollectOwnMemberNames(members);
        var usedIds = CollectAllUsedIds(members);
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

    private static HashSet<string> CollectAllUsedIds(IReadOnlyList<MemberDecl> members)
    {
        var usedIds = new HashSet<string>();
        var emptyExcluded = new HashSet<string>();
        foreach (var member in members)
            CollectMemberIds(member, usedIds, emptyExcluded);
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
                captured.Add(new CapturedVar(id, binding.TypeName, binding.CsExpression, $"__cap_local_{typeMapper.EscapeIdentifier(id)}"));
            else if (outerScope.FindProvider(id) is { } cap)
                captured.Add(new CapturedVar(id, id, cap.CsVar, $"__cap_ctx_{id}"));
        }

        return captured;
    }

    private static void CollectMemberIds(MemberDecl member, HashSet<string> ids, HashSet<string> excluded)
    {
        switch (member)
        {
            case MemberFieldDecl mf when mf.Field.Initializer is not null:
                CollectExprIds(mf.Field.Initializer, ids, excluded);
                break;
            case MemberVarDecl mv when mv.VarDecl.Initializer is not null:
                CollectExprIds(mv.VarDecl.Initializer, ids, excluded);
                break;
            case MemberAssignDecl ma:
                CollectExprIds(ma.Value, ids, excluded);
                break;
            case DelegateAllDecl da:
                CollectExprIds(da.Target, ids, excluded);
                break;
            case DelegateMemberDecl dm:
                CollectExprIds(dm.Target, ids, excluded);
                break;
            case MemberMethodDecl mm:
                CollectMethodIds(mm.Method, ids, excluded);
                break;
        }
    }

    private static void CollectMethodIds(FunctionDecl method, HashSet<string> ids, HashSet<string> excluded)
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
                CollectBlockIds(bb.Block, ids, localExclude);
                break;
            case ExpressionBody eb:
                CollectExprIds(eb.Expression, ids, localExclude);
                break;
            case DelegatedBody db:
                CollectExprIds(db.Target, ids, localExclude);
                break;
        }
    }

    private static void CollectBlockIds(BlockStmt block, HashSet<string> ids, HashSet<string> excluded)
    {
        var innerExcluded = new HashSet<string>(excluded);
        foreach (var stmt in block.Statements)
            CollectStmtInBlock(stmt, ids, innerExcluded);
    }

    private static void CollectScopedChildIds(Stmt stmt, HashSet<string> ids, HashSet<string> excluded)
    {
        if (stmt is BlockStmt block)
            CollectBlockIds(block, ids, excluded);
        else
            CollectStmtInBlock(stmt, ids, new HashSet<string>(excluded));
    }

    private static void CollectStmtInBlock(Stmt stmt, HashSet<string> ids, HashSet<string> excluded)
    {
        switch (stmt)
        {
            case VarDeclStmt vd:
                if (vd.Initializer is not null)
                    CollectExprIds(vd.Initializer, ids, excluded);
                excluded.Add(vd.Name);
                break;
            case AssignStmt a:
                CollectExprIds(a.Target, ids, excluded);
                CollectExprIds(a.Value, ids, excluded);
                break;
            case ExprStmt e:
                CollectExprIds(e.Expression, ids, excluded);
                break;
            case ReturnStmt r when r.Value is not null:
                CollectExprIds(r.Value, ids, excluded);
                break;
            case UseStmt u:
                CollectUseIds(u, ids, excluded);
                break;
            case BlockStmt b:
                CollectBlockIds(b, ids, excluded);
                break;
            default:
                CollectControlFlowStmtIds(stmt, ids, excluded);
                break;
        }
    }

    private static void CollectUseIds(UseStmt useStmt, HashSet<string> ids, HashSet<string> excluded)
    {
        CollectExprIds(useStmt.Target, ids, excluded);
        if (useStmt.AnonymousImplMembers is null)
            return;

        foreach (var member in useStmt.AnonymousImplMembers)
            CollectMemberIds(member, ids, excluded);
    }

    private static void CollectControlFlowStmtIds(Stmt stmt, HashSet<string> ids, HashSet<string> excluded)
    {
        switch (stmt)
        {
            case IfStmt i:
                CollectExprIds(i.Condition, ids, excluded);
                CollectScopedChildIds(i.ThenBranch, ids, excluded);
                if (i.ElseBranch is not null)
                    CollectScopedChildIds(i.ElseBranch, ids, excluded);
                break;
            case WhileStmt w:
                CollectExprIds(w.Condition, ids, excluded);
                CollectScopedChildIds(w.Body, ids, excluded);
                break;
            case ForStmt f:
                CollectLoopWithVarIds(f.VarName, f.Range, f.Body, ids, excluded);
                break;
            case ForInStmt fi:
                CollectLoopWithVarIds(fi.VarName, fi.Collection, fi.Body, ids, excluded);
                break;
            case ForLoopStmt fl:
                CollectForLoopIds(fl, ids, excluded);
                break;
        }
    }

    private static void CollectLoopWithVarIds(
        string loopVar,
        Expr headerExpr,
        Stmt body,
        HashSet<string> ids,
        HashSet<string> excluded)
    {
        CollectExprIds(headerExpr, ids, excluded);
        var loopExcluded = new HashSet<string>(excluded) { loopVar };
        CollectScopedChildIds(body, ids, loopExcluded);
    }

    private static void CollectForLoopIds(ForLoopStmt forLoop, HashSet<string> ids, HashSet<string> excluded)
    {
        var loopExcluded = new HashSet<string>(excluded);
        if (forLoop.Init is not null)
            CollectStmtInBlock(forLoop.Init, ids, loopExcluded);
        if (forLoop.Condition is not null)
            CollectExprIds(forLoop.Condition, ids, loopExcluded);
        if (forLoop.Step is not null)
            CollectStmtInBlock(forLoop.Step, ids, loopExcluded);
        CollectScopedChildIds(forLoop.Body, ids, loopExcluded);
    }

    private static void CollectExprIds(Expr expr, HashSet<string> ids, HashSet<string> excluded)
    {
        switch (expr)
        {
            case IdentifierExpr id:
                if (!excluded.Contains(id.Name))
                    ids.Add(id.Name);
                break;
            case MemberAccessExpr ma:
                CollectExprIds(ma.Target, ids, excluded);
                break;
            case StaticAccessExpr sa:
                CollectExprIds(sa.Target, ids, excluded);
                break;
            case IndexExpr idx:
                CollectExprIds(idx.Target, ids, excluded);
                CollectExprIds(idx.Index, ids, excluded);
                break;
            case UnaryExpr or PostfixUnaryExpr or BinaryExpr or AsExpr or IsExpr or ReturnExpr or OrElseExpr:
                CollectOperatorOrConversionIds(expr, ids, excluded);
                break;
            default:
                CollectAggregateExprIds(expr, ids, excluded);
                break;
        }
    }

    private static void CollectOperatorOrConversionIds(Expr expr, HashSet<string> ids, HashSet<string> excluded)
    {
        switch (expr)
        {
            case UnaryExpr un:
                CollectExprIds(un.Operand, ids, excluded);
                break;
            case PostfixUnaryExpr post:
                CollectExprIds(post.Operand, ids, excluded);
                break;
            case BinaryExpr bin:
                CollectExprIds(bin.Left, ids, excluded);
                CollectExprIds(bin.Right, ids, excluded);
                break;
            case AsExpr asExpr:
                CollectExprIds(asExpr.Target, ids, excluded);
                break;
            case IsExpr isExpr:
                CollectExprIds(isExpr.Target, ids, excluded);
                break;
            case ReturnExpr retExpr when retExpr.Value is not null:
                CollectExprIds(retExpr.Value, ids, excluded);
                break;
            case OrElseExpr orElse:
                CollectExprIds(orElse.Target, ids, excluded);
                var handlerExcluded = new HashSet<string>(excluded) { "error" };
                CollectExprIds(orElse.Handler, ids, handlerExcluded);
                break;
        }
    }

    private static void CollectAggregateExprIds(Expr expr, HashSet<string> ids, HashSet<string> excluded)
    {
        switch (expr)
        {
            case BlockExpr blockExpr:
                var blockExcluded = new HashSet<string>(excluded);
                foreach (var s in blockExpr.Statements)
                    CollectStmtInBlock(s, ids, blockExcluded);
                if (blockExpr.ResultExpr is not null)
                    CollectExprIds(blockExpr.ResultExpr, ids, blockExcluded);
                break;
            case CallExpr call:
                CollectExprIds(call.Callee, ids, excluded);
                foreach (var arg in call.Arguments)
                    CollectExprIds(arg, ids, excluded);
                break;
            case InterpolatedStringExpr interp:
                foreach (var part in interp.Parts.OfType<ExprPart>())
                    CollectExprIds(part.Expression, ids, excluded);
                break;
            case ArrayLiteralExpr array:
                foreach (var element in array.Elements)
                    CollectExprIds(element, ids, excluded);
                break;
            case TypedObjectInitExpr init:
                CollectExprIds(init.TypeTarget, ids, excluded);
                foreach (var (_, value) in init.Fields)
                    CollectExprIds(value, ids, excluded);
                break;
            case LambdaExpr lambda:
                var lambdaExcluded = new HashSet<string>(excluded);
                foreach (var param in lambda.Parameters)
                    lambdaExcluded.Add(param);
                foreach (var stmt in lambda.Body)
                    CollectStmtInBlock(stmt, ids, lambdaExcluded);
                break;
        }
    }
}
