using Shard.Compiler.Ast;

namespace Shard.Compiler.CodeGen.Statements;

internal static class ErrorVarUsageAnalyzer
{
    public static bool UsesErrorVar(Expr? expr) => expr switch
    {
        null => false,
        ErrorVarExpr => true,
        OrElseExpr oe => UsesErrorVar(oe.Target),
        BlockExpr be => be.Statements.Any(StmtUsesErrorVar) || UsesErrorVar(be.ResultExpr),
        CallExpr c => UsesErrorVar(c.Callee) || c.Arguments.Any(UsesErrorVar),
        BinaryExpr bin => UsesErrorVar(bin.Left) || UsesErrorVar(bin.Right),
        _ => UsesErrorVarCompound(expr)
    };

    private static bool UsesErrorVarCompound(Expr expr) => expr switch
    {
        MemberAccessExpr ma => UsesErrorVar(ma.Target),
        StaticAccessExpr sa => UsesErrorVar(sa.Target),
        IndexExpr idx => UsesErrorVar(idx.Target) || UsesErrorVar(idx.Index),
        UnaryExpr un => UsesErrorVar(un.Operand),
        PostfixUnaryExpr post => UsesErrorVar(post.Operand),
        IsExpr isE => UsesErrorVar(isE.Target),
        AsExpr asE => UsesErrorVar(asE.Target),
        ReturnExpr retE => UsesErrorVar(retE.Value),
        _ => UsesErrorVarAggregate(expr)
    };

    private static bool UsesErrorVarAggregate(Expr expr) => expr switch
    {
        InterpolatedStringExpr interp => interp.Parts.OfType<ExprPart>().Any(p => UsesErrorVar(p.Expression)),
        ArrayLiteralExpr arr => arr.Elements.Any(UsesErrorVar),
        TypedObjectInitExpr init => init.Fields.Any(f => UsesErrorVar(f.Value)),
        IfExpr ifE => UsesErrorVar(ifE.Condition) || UsesErrorVar(ifE.ThenBranch) || UsesErrorVar(ifE.ElseBranch),
        _ => false
    };

    private static bool StmtUsesErrorVar(Stmt stmt) => stmt switch
    {
        VarDeclStmt v => UsesErrorVar(v.Initializer),
        AssignStmt a => UsesErrorVar(a.Target) || UsesErrorVar(a.Value),
        ExprStmt e => UsesErrorVar(e.Expression),
        ReturnStmt r => UsesErrorVar(r.Value),
        BlockStmt b => b.Statements.Any(StmtUsesErrorVar),
        UseStmt u => UsesErrorVar(u.Target),
        _ => StmtUsesErrorVarControl(stmt)
    };

    private static bool StmtUsesErrorVarControl(Stmt stmt) => stmt switch
    {
        IfStmt i => UsesErrorVar(i.Condition) || StmtUsesErrorVar(i.ThenBranch) || (i.ElseBranch is not null && StmtUsesErrorVar(i.ElseBranch)),
        WhileStmt w => UsesErrorVar(w.Condition) || StmtUsesErrorVar(w.Body),
        ForStmt f => UsesErrorVar(f.Range) || StmtUsesErrorVar(f.Body),
        ForInStmt fi => UsesErrorVar(fi.Collection) || StmtUsesErrorVar(fi.Body),
        ForLoopStmt fl => (fl.Init is not null && StmtUsesErrorVar(fl.Init))
            || UsesErrorVar(fl.Condition)
            || (fl.Step is not null && StmtUsesErrorVar(fl.Step))
            || StmtUsesErrorVar(fl.Body),
        _ => false
    };
}
