using Shard.Compiler.Ast;

namespace Shard.Compiler.Semantics.Capabilities;

/// <summary>
/// Collects free identifier references and <c>this</c> usage inside statements, members,
/// and expressions for thread-spawn capture validation.
/// </summary>
internal static class FreeIdScanner
{
    public sealed class ScanResult
    {
        public HashSet<string> UsedIds { get; } = new(StringComparer.Ordinal);
        public bool UsesThis { get; set; }
    }

    public static ScanResult ScanLambdaBody(LambdaExpr lambda)
    {
        var result = new ScanResult();
        var excluded = new HashSet<string>(lambda.Parameters, StringComparer.Ordinal);
        foreach (var stmt in lambda.Body)
            ScanStmt(stmt, excluded, result);
        return result;
    }

    private static HashSet<string> CloneExcluded(HashSet<string> excluded, string? extra = null)
    {
        var copy = new HashSet<string>(excluded, StringComparer.Ordinal);
        if (extra is not null)
            copy.Add(extra);
        return copy;
    }

    private static void ScanCallableBody(IReadOnlyList<Parameter> parameters, FunctionBody? body, HashSet<string> excluded, ScanResult result)
    {
        var inner = CloneExcluded(excluded);
        foreach (var p in parameters)
        {
            if (p.Name is not null)
                inner.Add(p.Name);
        }
        if (body is BlockBody bb)
            ScanStmt(bb.Block, inner, result);
        else if (body is ExpressionBody eb)
            ScanExpr(eb.Expression, inner, result);
    }

    private static void ScanStmt(Stmt stmt, HashSet<string> excluded, ScanResult result)
    {
        switch (stmt)
        {
            case BlockStmt b:
                var inner = CloneExcluded(excluded);
                foreach (var s in b.Statements) ScanStmt(s, inner, result);
                break;
            case VarDeclStmt vd:
                if (vd.Initializer is not null) ScanExpr(vd.Initializer, excluded, result);
                excluded.Add(vd.Name);
                break;
            case AssignStmt a:
                ScanExpr(a.Target, excluded, result);
                ScanExpr(a.Value, excluded, result);
                break;
            case ExprStmt e:
                ScanExpr(e.Expression, excluded, result);
                break;
            case ReturnStmt r when r.Value is not null:
                ScanExpr(r.Value, excluded, result);
                break;
            case UseStmt u:
                ScanUseStmt(u, excluded, result);
                break;
            case IfStmt i:
                ScanIfStmt(i, excluded, result);
                break;
            case WhileStmt w:
                ScanExpr(w.Condition, excluded, result);
                ScanStmt(w.Body, CloneExcluded(excluded), result);
                break;
            case ForStmt f:
                ScanExpr(f.Range, excluded, result);
                ScanStmt(f.Body, CloneExcluded(excluded, f.VarName), result);
                break;
            case ForInStmt fi:
                ScanExpr(fi.Collection, excluded, result);
                ScanStmt(fi.Body, CloneExcluded(excluded, fi.VarName), result);
                break;
            case ForLoopStmt fl:
                ScanForLoopStmt(fl, excluded, result);
                break;
            case LocalFunctionStmt lf:
                excluded.Add(lf.Function.Name);
                ScanCallableBody(lf.Function.Parameters, lf.Function.Body, excluded, result);
                break;
        }
    }

    private static void ScanUseStmt(UseStmt u, HashSet<string> excluded, ScanResult result)
    {
        ScanExpr(u.Target, excluded, result);
        if (u.AnonymousImplMembers is null)
            return;
        foreach (var m in u.AnonymousImplMembers)
            ScanMember(m, excluded, result);
    }

    private static void ScanIfStmt(IfStmt i, HashSet<string> excluded, ScanResult result)
    {
        ScanExpr(i.Condition, excluded, result);
        ScanStmt(i.ThenBranch, CloneExcluded(excluded), result);
        if (i.ElseBranch is not null)
            ScanStmt(i.ElseBranch, CloneExcluded(excluded), result);
    }

    private static void ScanForLoopStmt(ForLoopStmt fl, HashSet<string> excluded, ScanResult result)
    {
        var loopEx = CloneExcluded(excluded);
        if (fl.Init is not null) ScanStmt(fl.Init, loopEx, result);
        if (fl.Condition is not null) ScanExpr(fl.Condition, loopEx, result);
        if (fl.Step is not null) ScanStmt(fl.Step, loopEx, result);
        ScanStmt(fl.Body, loopEx, result);
    }

    private static void ScanMember(MemberDecl member, HashSet<string> excluded, ScanResult result)
    {
        switch (member)
        {
            case MemberFieldDecl mf when mf.Field.Initializer is not null:
                ScanExpr(mf.Field.Initializer, excluded, result);
                break;
            case MemberVarDecl mv when mv.VarDecl.Initializer is not null:
                ScanExpr(mv.VarDecl.Initializer, excluded, result);
                break;
            case MemberAssignDecl ma:
                ScanExpr(ma.Value, excluded, result);
                break;
            case MemberMethodDecl mm:
                ScanCallableBody(mm.Method.Parameters, mm.Method.Body, excluded, result);
                break;
        }
    }

    private static void ScanExpr(Expr expr, HashSet<string> excluded, ScanResult result)
    {
        if (TryScanUnaryOrLeaf(expr, excluded, result) || TryScanBinaryOrCall(expr, excluded, result))
            return;
        ScanStructuredExpr(expr, excluded, result);
    }

    private static bool TryScanUnaryOrLeaf(Expr expr, HashSet<string> excluded, ScanResult result)
    {
        switch (expr)
        {
            case IdentifierExpr id:
                if (!excluded.Contains(id.Name))
                    result.UsedIds.Add(id.Name);
                return true;
            case ThisExpr:
                result.UsesThis = true;
                return true;
            case MemberAccessExpr ma:
                ScanExpr(ma.Target, excluded, result);
                return true;
            case StaticAccessExpr sa:
                ScanExpr(sa.Target, excluded, result);
                return true;
            case UnaryExpr un:
                ScanExpr(un.Operand, excluded, result);
                return true;
            case PostfixUnaryExpr post:
                ScanExpr(post.Operand, excluded, result);
                return true;
            case IsExpr isE:
                ScanExpr(isE.Target, excluded, result);
                return true;
            case AsExpr asE:
                ScanExpr(asE.Target, excluded, result);
                return true;
            case ReturnExpr ret:
                if (ret.Value is not null) ScanExpr(ret.Value, excluded, result);
                return true;
            default:
                return false;
        }
    }

    private static bool TryScanBinaryOrCall(Expr expr, HashSet<string> excluded, ScanResult result)
    {
        switch (expr)
        {
            case IndexExpr idx:
                ScanExpr(idx.Target, excluded, result);
                ScanExpr(idx.Index, excluded, result);
                return true;
            case BinaryExpr bin:
                ScanExpr(bin.Left, excluded, result);
                ScanExpr(bin.Right, excluded, result);
                return true;
            case OrElseExpr oe:
                ScanExpr(oe.Target, excluded, result);
                ScanExpr(oe.Handler, excluded, result);
                return true;
            case CallExpr call:
                ScanExpr(call.Callee, excluded, result);
                foreach (var a in call.Arguments) ScanExpr(a, excluded, result);
                return true;
            case IfExpr ie:
                ScanExpr(ie.Condition, excluded, result);
                ScanExpr(ie.ThenBranch, excluded, result);
                ScanExpr(ie.ElseBranch, excluded, result);
                return true;
            default:
                return false;
        }
    }

    private static void ScanStructuredExpr(Expr expr, HashSet<string> excluded, ScanResult result)
    {
        switch (expr)
        {
            case ArrayLiteralExpr arr:
                foreach (var el in arr.Elements) ScanExpr(el, excluded, result);
                break;
            case TypedObjectInitExpr init:
                foreach (var (_, v) in init.Fields) ScanExpr(v, excluded, result);
                break;
            case InterpolatedStringExpr interp:
                foreach (var p in interp.Parts.OfType<ExprPart>()) ScanExpr(p.Expression, excluded, result);
                break;
            case BlockExpr be:
                var bInner = CloneExcluded(excluded);
                foreach (var s in be.Statements) ScanStmt(s, bInner, result);
                if (be.ResultExpr is not null) ScanExpr(be.ResultExpr, bInner, result);
                break;
            case LambdaExpr lam:
                var lInner = CloneExcluded(excluded);
                foreach (var p in lam.Parameters) lInner.Add(p);
                foreach (var s in lam.Body) ScanStmt(s, lInner, result);
                break;
            case AnonImplExpr anon:
                foreach (var m in anon.Members) ScanMember(m, excluded, result);
                break;
            case MatchExpr me:
                ScanMatchExpr(me, excluded, result);
                break;
            case SelectExpr sel:
                ScanSelectExpr(sel, excluded, result);
                break;
        }
    }

    private static void ScanMatchExpr(MatchExpr me, HashSet<string> excluded, ScanResult result)
    {
        foreach (var scr in me.Scrutinees) ScanExpr(scr, excluded, result);
        foreach (var arm in me.Arms)
        {
            if (arm.Guard is not null) ScanExpr(arm.Guard, excluded, result);
            ScanExpr(arm.Body, excluded, result);
        }
    }

    private static void ScanSelectExpr(SelectExpr sel, HashSet<string> excluded, ScanResult result)
    {
        foreach (var arm in sel.Arms)
        {
            var inner = CloneExcluded(excluded);
            switch (arm)
            {
                case SelectRecvArm r:
                    ScanExpr(r.ChannelExpr, excluded, result);
                    if (r.BindingName is not null) inner.Add(r.BindingName);
                    break;
                case SelectSendArm s:
                    ScanExpr(s.ChannelExpr, excluded, result);
                    ScanExpr(s.ValueExpr, excluded, result);
                    break;
                case SelectAfterArm a:
                    ScanExpr(a.DurationExpr, excluded, result);
                    break;
            }
            if (arm.BodyExpr is not null) ScanExpr(arm.BodyExpr, inner, result);
            if (arm.BodyStmt is not null) ScanStmt(arm.BodyStmt, inner, result);
        }
    }
}
