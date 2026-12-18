namespace Shard.Compiler.Ast;

public abstract record Stmt : AstNode;

public sealed record BlockStmt(List<Stmt> Statements) : Stmt;

public sealed record VarDeclStmt(
    bool IsVar,
    TypeRef? ExplicitType,
    string Name,
    Expr? Initializer,
    bool IsMutable = false,
    bool IsInner = false) : Stmt;

public sealed record UseStmt(
    Expr Target,
    List<MemberDecl>? AnonymousImplMembers = null) : Stmt;

public sealed record RevokeStmt(string TargetName, TypeRef? TargetType = null) : Stmt;

public sealed record SelectStmt(Expr Target) : Stmt;

public sealed record AssignStmt(Expr Target, string Operator, Expr Value) : Stmt;

public sealed record IfStmt(Expr Condition, Stmt ThenBranch, Stmt? ElseBranch = null) : Stmt;

public sealed record WhileStmt(Expr Condition, Stmt Body) : Stmt;

public sealed record ForStmt(string VarName, Expr Range, Stmt Body) : Stmt;

public sealed record ForInStmt(string VarName, Expr Collection, Stmt Body) : Stmt;

public sealed record ForLoopStmt(Stmt? Init, Expr? Condition, Stmt? Step, Stmt Body) : Stmt;

public sealed record ReturnStmt(Expr? Value) : Stmt;
public sealed record BreakStmt() : Stmt;
public sealed record ContinueStmt() : Stmt;
public sealed record PlaceholderStmt() : Stmt;

public sealed record LocalFunctionStmt(FunctionDecl Function) : Stmt;
public sealed record TestStmt(TestNode Test) : Stmt;

public sealed record ExprStmt(Expr Expression) : Stmt;
