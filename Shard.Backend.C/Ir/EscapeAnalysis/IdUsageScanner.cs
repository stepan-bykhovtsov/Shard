using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C.Ir.EscapeAnalysis;

/// <summary>
/// Scans AST members, statements, and expressions to collect free identifiers, mutated outer
/// variables, capability requirements, and implicit <c>this</c> references for capture analysis.
/// </summary>
internal sealed class IdUsageScanner(
    ISymbolTable symbols,
    HashSet<string> usedIds,
    HashSet<string> usedCaps,
    HashSet<string> mutatedIds,
    Action onThis)
{
    public void ScanMember(MemberDecl member, HashSet<string> excluded)
    {
        switch (member)
        {
            case MemberFieldDecl mf when mf.Field.Initializer is not null:
                ScanExpr(mf.Field.Initializer, excluded);
                break;
            case MemberVarDecl mv when mv.VarDecl.Initializer is not null:
                ScanExpr(mv.VarDecl.Initializer, excluded);
                break;
            case MemberAssignDecl ma:
                ScanExpr(ma.Value, excluded);
                break;
            case DelegateAllDecl da:
                ScanExpr(da.Target, excluded);
                break;
            case DelegateMemberDecl dm:
                ScanExpr(dm.Target, excluded);
                break;
            case MemberMethodDecl mm:
                ScanMethodMember(mm.Method, excluded);
                break;
        }
    }

    public void ScanStmt(Stmt stmt, HashSet<string> excluded)
    {
        switch (stmt)
        {
            case BlockStmt b:
                ScanBlock(b, excluded);
                break;
            case VarDeclStmt vd:
                if (vd.Initializer is not null)
                    ScanExpr(vd.Initializer, excluded);
                excluded.Add(vd.Name);
                break;
            case AssignStmt a:
                ScanAssignStmt(a, excluded);
                break;
            case ExprStmt e:
                ScanExpr(e.Expression, excluded);
                break;
            case ReturnStmt r when r.Value is not null:
                ScanExpr(r.Value, excluded);
                break;
            case UseStmt u:
                ScanUseStmt(u, excluded);
                break;
            case IfStmt i:
                ScanExpr(i.Condition, excluded);
                ScanStmt(i.ThenBranch, CloneSet(excluded));
                if (i.ElseBranch is not null)
                    ScanStmt(i.ElseBranch, CloneSet(excluded));
                break;
            case WhileStmt w:
                ScanExpr(w.Condition, excluded);
                ScanStmt(w.Body, CloneSet(excluded));
                break;
            case ForStmt f:
                ScanExpr(f.Range, excluded);
                ScanStmt(f.Body, CloneWith(excluded, f.VarName));
                break;
            case ForInStmt fi:
                ScanExpr(fi.Collection, excluded);
                ScanStmt(fi.Body, CloneWith(excluded, fi.VarName));
                break;
            case ForLoopStmt fl:
                ScanForLoopStmt(fl, excluded);
                break;
            case LocalFunctionStmt lf:
                excluded.Add(lf.Function.Name);
                ScanMethodMember(lf.Function, excluded);
                break;
            case TestStmt ts:
                if (ts.Test.Name is LiteralTestName lit)
                    ScanExpr(lit.NameExpr, excluded);
                ScanStmt(ts.Test.Body, CloneSet(excluded));
                break;
        }
    }

    private void ScanMethodMember(FunctionDecl method, HashSet<string> excluded)
    {
        var inner = CloneSet(excluded);
        foreach (var p in method.Parameters)
        {
            if (p.Name is not null)
                inner.Add(p.Name);
        }
        switch (method.Body)
        {
            case BlockBody bb:
                ScanBlock(bb.Block, inner);
                break;
            case ExpressionBody eb:
                ScanExpr(eb.Expression, inner);
                break;
            case DelegatedBody db:
                ScanExpr(db.Target, inner);
                break;
        }
    }

    private void ScanBlock(BlockStmt block, HashSet<string> outerExcluded)
    {
        var inner = CloneSet(outerExcluded);
        foreach (var stmt in block.Statements)
            ScanStmt(stmt, inner);
    }

    private void ScanAssignStmt(AssignStmt a, HashSet<string> excluded)
    {
        if (a.Target is IdentifierExpr id && !excluded.Contains(id.Name))
        {
            usedIds.Add(id.Name);
            mutatedIds.Add(id.Name);
        }
        else
        {
            ScanExpr(a.Target, excluded);
        }
        ScanExpr(a.Value, excluded);
    }

    private void ScanUseStmt(UseStmt u, HashSet<string> excluded)
    {
        ScanExpr(u.Target, excluded);
        if (u.AnonymousImplMembers is not null)
        {
            foreach (var m in u.AnonymousImplMembers)
                ScanMember(m, excluded);
        }
    }

    private void ScanForLoopStmt(ForLoopStmt fl, HashSet<string> excluded)
    {
        var loopEx = CloneSet(excluded);
        if (fl.Init is not null) ScanStmt(fl.Init, loopEx);
        if (fl.Condition is not null) ScanExpr(fl.Condition, loopEx);
        if (fl.Step is not null) ScanStmt(fl.Step, loopEx);
        ScanStmt(fl.Body, loopEx);
    }

    private void ScanExpr(Expr expr, HashSet<string> excluded)
    {
        switch (expr)
        {
            case IdentifierExpr id:
                ScanIdentifier(id, excluded);
                break;
            case ThisExpr:
                onThis();
                break;
            case MemberAccessExpr ma:
                ScanExpr(ma.Target, excluded);
                break;
            case StaticAccessExpr sa:
                if (sa.Target is not IdentifierExpr and not QualifiedRefExpr and not ImplRefExpr)
                    ScanExpr(sa.Target, excluded);
                break;
            case IndexExpr idx:
                ScanExpr(idx.Target, excluded);
                ScanExpr(idx.Index, excluded);
                break;
            case UnaryExpr un:
                ScanExpr(un.Operand, excluded);
                break;
            case PostfixUnaryExpr post:
                ScanPostfixUnary(post, excluded);
                break;
            case BinaryExpr bin:
                ScanBinary(bin, excluded);
                break;
            case IsExpr isExpr:
                ScanExpr(isExpr.Target, excluded);
                break;
            case AsExpr asExpr:
                ScanExpr(asExpr.Target, excluded);
                break;
            case ReturnExpr ret when ret.Value is not null:
                ScanExpr(ret.Value, excluded);
                break;
            case OrElseExpr oe:
                ScanExpr(oe.Target, excluded);
                ScanExpr(oe.Handler, CloneWith(excluded, "error"));
                break;
            case BlockExpr be:
                ScanBlockExpr(be, excluded);
                break;
            case IfExpr ie:
                ScanExpr(ie.Condition, excluded);
                ScanExpr(ie.ThenBranch, excluded);
                ScanExpr(ie.ElseBranch, excluded);
                break;
            case CallExpr call:
                ScanCallExpr(call, excluded);
                break;
            case InterpolatedStringExpr interp:
                foreach (var part in interp.Parts.OfType<ExprPart>())
                    ScanExpr(part.Expression, excluded);
                break;
            case ArrayLiteralExpr arr:
                ScanAllExprs(arr.Elements, excluded);
                break;
            case TypedObjectInitExpr init:
                ScanExpr(init.TypeTarget, excluded);
                foreach (var (_, val) in init.Fields)
                    ScanExpr(val, excluded);
                break;
            case LambdaExpr lam:
                ScanLambdaExpr(lam, excluded);
                break;
            case AnonImplExpr anon:
                foreach (var m in anon.Members)
                    ScanMember(m, excluded);
                break;
            case MatchExpr me:
                ScanMatchExpr(me, excluded);
                break;
            case SelectExpr sel:
                ScanSelectExpr(sel, excluded);
                break;
        }
    }

    private void ScanIdentifier(IdentifierExpr id, HashSet<string> excluded)
    {
        if (excluded.Contains(id.Name))
            return;
        usedIds.Add(id.Name);
        if (symbols.GetResolvedExprSymbol(id) is { } res && symbols.Interfaces.ContainsKey(res))
            usedIds.Add(res);
    }

    private void ScanPostfixUnary(PostfixUnaryExpr post, HashSet<string> excluded)
    {
        if (post.Operator is "++" or "--" && post.Operand is IdentifierExpr postId && !excluded.Contains(postId.Name))
        {
            usedIds.Add(postId.Name);
            mutatedIds.Add(postId.Name);
        }
        else
        {
            ScanExpr(post.Operand, excluded);
        }
    }

    private void ScanBinary(BinaryExpr bin, HashSet<string> excluded)
    {
        if (symbols.GetEqualityResolution(bin) is { } eqRes)
            usedIds.Add(eqRes.CapabilityKey);
        ScanExpr(bin.Left, excluded);
        ScanExpr(bin.Right, excluded);
    }

    private void ScanBlockExpr(BlockExpr be, HashSet<string> excluded)
    {
        var beEx = CloneSet(excluded);
        foreach (var s in be.Statements)
            ScanStmt(s, beEx);
        if (be.ResultExpr is not null)
            ScanExpr(be.ResultExpr, beEx);
    }

    private void ScanCallExpr(CallExpr call, HashSet<string> excluded)
    {
        CollectCallCapabilities(call);
        ScanExpr(call.Callee, excluded);
        ScanAllExprs(call.Arguments, excluded);
    }

    private void CollectCallCapabilities(CallExpr call)
    {
        if (symbols.GetResolvedCallTarget(call) is { } resolvedFn)
            AddCapabilityReqs(resolvedFn.WithCapabilities);
        else if (call.Callee is MemberAccessExpr ma
            && symbols.GetExprType(ma.Target)?.AsNonNullable().ToSymbolName() is { } recvKey)
            AddMemberCallCapabilities(recvKey, ma.MemberName, call.Arguments.Count);

        if (call.Callee is ImplRefExpr implRef)
            AddImplCtorCapabilities(implRef);

        if (call.Callee is StaticAccessExpr staticSa)
            AddStaticCancellationCapability(staticSa);
    }

    private void AddStaticCancellationCapability(StaticAccessExpr staticSa)
    {
        string targetName = symbols.GetResolvedExprSymbol(staticSa.Target)
            ?? (staticSa.Target as IdentifierExpr)?.Name
            ?? "";
        if (ModulePathHelper.ShortName(targetName) == "Cancellation"
            && staticSa.MemberName is "create" or "withTimeout")
        {
            usedCaps.Add(symbols.FindBuiltinInterfaceKey("Cancellation") ?? "Cancellation");
        }
    }

    private void ScanLambdaExpr(LambdaExpr lam, HashSet<string> excluded)
    {
        var lamEx = CloneSet(excluded);
        foreach (var p in lam.Parameters)
            lamEx.Add(p);
        foreach (var s in lam.Body)
            ScanStmt(s, lamEx);
    }

    private void ScanMatchExpr(MatchExpr me, HashSet<string> excluded)
    {
        ScanAllExprs(me.Scrutinees, excluded);
        foreach (var arm in me.Arms)
        {
            if (arm.Guard is not null)
                ScanExpr(arm.Guard, excluded);
            ScanExpr(arm.Body, excluded);
        }
    }

    private void ScanSelectExpr(SelectExpr sel, HashSet<string> excluded)
    {
        if (sel.Arms.Any(a => a is SelectCancelledArm or SelectRecvArm or SelectSendArm))
            usedCaps.Add(symbols.FindBuiltinInterfaceKey("Cancellation") ?? "Cancellation");
        foreach (var arm in sel.Arms)
            ScanSelectArm(arm, excluded);
    }

    private void ScanSelectArm(SelectArm arm, HashSet<string> excluded)
    {
        var armEx = CloneSet(excluded);
        switch (arm)
        {
            case SelectRecvArm r:
                ScanExpr(r.ChannelExpr, excluded);
                if (r.BindingName is not null)
                    armEx.Add(r.BindingName);
                break;
            case SelectSendArm s:
                ScanExpr(s.ChannelExpr, excluded);
                ScanExpr(s.ValueExpr, excluded);
                break;
            case SelectAfterArm a:
                ScanExpr(a.DurationExpr, excluded);
                break;
        }
        if (arm.BodyExpr is not null)
            ScanExpr(arm.BodyExpr, armEx);
        if (arm.BodyStmt is not null)
            ScanStmt(arm.BodyStmt, armEx);
    }

    private void ScanAllExprs(IEnumerable<Expr> exprs, HashSet<string> excluded)
    {
        foreach (var expr in exprs)
            ScanExpr(expr, excluded);
    }

    private void AddCapabilityReqs(IReadOnlyList<CapabilityRequirement> reqs)
    {
        foreach (var req in reqs)
            usedCaps.Add(symbols.ResolveTypeRefName(req.Type));
    }

    private void AddMemberCallCapabilities(string recvKey, string methodName, int argCount)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(recvKey);
        while (queue.Count > 0)
        {
            string key = queue.Dequeue();
            if (!visited.Add(key))
                continue;
            if (symbols.Interfaces.TryGetValue(key, out var ifaceDecl))
            {
                AddMatchingMethodCapabilities(ifaceDecl.Members, methodName, argCount);
                foreach (var baseRef in ifaceDecl.BaseInterfaces)
                    queue.Enqueue(symbols.ResolveTypeRefName(baseRef));
            }
            else if (symbols.Implementations.TryGetValue(key, out var implDecl))
            {
                AddMatchingMethodCapabilities(implDecl.Members, methodName, argCount);
            }
        }
    }

    private void AddMatchingMethodCapabilities(IReadOnlyList<MemberDecl> members, string methodName, int argCount)
    {
        foreach (var m in members.OfType<MemberMethodDecl>())
        {
            if (m.Method.Name == methodName && m.Method.Parameters.Count == argCount)
                AddCapabilityReqs(m.Method.WithCapabilities);
        }
    }

    private void AddImplCtorCapabilities(ImplRefExpr implRef)
    {
        var implDecl = ResolveImplDecl(implRef);
        if (implDecl is not null)
            AddCapabilityReqs(implDecl.UsesDependencies);
    }

    private ImplementationDecl? ResolveImplDecl(ImplRefExpr implRef)
    {
        string implName = symbols.GetResolvedExprSymbol(implRef) ?? implRef.ImplName;
        string ifaceName = symbols.ResolveTypeRefName(implRef.InterfaceType);
        string implKey = symbols.Implementations.ContainsKey(implName) || implName.Contains(':')
            ? implName
            : SymbolTable.ImplKey(implName, ifaceName);
        if (symbols.Implementations.TryGetValue(implKey, out var exact))
            return exact;
        return FindImplByShortNames(implName, ifaceName);
    }

    private ImplementationDecl? FindImplByShortNames(string implName, string ifaceName)
    {
        string shortImpl = ModulePathHelper.ShortName(implName);
        string shortIface = ModulePathHelper.ShortName(ifaceName);
        return symbols.Implementations.FirstOrDefault(kv =>
            SymbolTable.TryParseImplKey(kv.Key, out var p)
            && ModulePathHelper.ShortName(p.ImplName) == shortImpl
            && ModulePathHelper.ShortName(p.IfaceName) == shortIface).Value;
    }

    private static HashSet<string> CloneSet(HashSet<string> source) => new(source, StringComparer.Ordinal);

    private static HashSet<string> CloneWith(HashSet<string> source, string added)
    {
        var copy = CloneSet(source);
        copy.Add(added);
        return copy;
    }
}
