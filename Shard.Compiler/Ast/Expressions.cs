namespace Shard.Compiler.Ast;

public abstract record Expr : AstNode;

public sealed record IdentifierExpr(string Name) : Expr;
public sealed record QualifiedRefExpr(string Namespace, string Name) : Expr;
public sealed record ErrorVarExpr() : Expr;
public sealed record ThisExpr() : Expr;
public sealed record IntLiteralExpr(long Value) : Expr
{
    public string? RawText { get; init; }
}
public sealed record DoubleLiteralExpr(double Value) : Expr;
public sealed record CharLiteralExpr(char Value) : Expr;
public sealed record BoolLiteralExpr(bool Value) : Expr;
public sealed record NullLiteralExpr() : Expr;
public sealed record StringLiteralExpr(string Value) : Expr;

public abstract record InterpolatedPart;
public sealed record TextPart(string Text) : InterpolatedPart;
public sealed record ExprPart(Expr Expression) : InterpolatedPart;
public sealed record InterpolatedStringExpr(List<InterpolatedPart> Parts) : Expr;

public sealed record ArrayLiteralExpr(List<Expr> Elements) : Expr;
public sealed record GenericRefExpr(string Name, List<TypeArg> TypeArgs, string? Namespace = null) : Expr;
public sealed record ImplRefExpr(string ImplName, TypeRef InterfaceType, List<TypeArg>? TypeArgs = null, string? Namespace = null) : Expr;
public sealed record AnonImplExpr(TypeRef InterfaceType, List<MemberDecl> Members) : Expr;

public sealed record MemberAccessExpr(Expr Target, string MemberName, List<TypeArg>? TypeArgs = null) : Expr;
public sealed record StaticAccessExpr(Expr Target, string MemberName, List<TypeArg>? TypeArgs = null) : Expr;
public sealed record TypedObjectInitExpr(Expr TypeTarget, List<(string Field, Expr Value)> Fields) : Expr;
public sealed record IndexExpr(Expr Target, Expr Index) : Expr;
public sealed record CallExpr(Expr Callee, List<Expr> Arguments) : Expr
{
    public IReadOnlyList<string>? ArgumentExpressions { get; init; }
}

public sealed record LambdaExpr(
    List<string> Parameters,
    List<Stmt> Body,
    List<TypeRef?>? ParameterTypes = null) : Expr;

public sealed record UnaryExpr(string Operator, Expr Operand) : Expr;
public sealed record PostfixUnaryExpr(Expr Operand, string Operator) : Expr;
public sealed record BinaryExpr(Expr Left, string Operator, Expr Right) : Expr;
public sealed record IsExpr(Expr Target, bool IsNegated, Expr TypeOrNull) : Expr
{
    public Pattern? MatchPattern { get; init; }
}
public sealed record ReturnExpr(Expr? Value) : Expr;
public sealed record AsExpr(Expr Target, TypeRef TargetType) : Expr;
public sealed record OrElseExpr(Expr Target, Expr Handler) : Expr;
public sealed record BlockExpr(List<Stmt> Statements, Expr? ResultExpr) : Expr;
public sealed record IfExpr(Expr Condition, Expr ThenBranch, Expr ElseBranch) : Expr;
public sealed record MatchExpr(List<Expr> Scrutinees, List<MatchArm> Arms) : Expr;
public sealed record MatchArm(Pattern Pattern, Expr? Guard, Expr Body) : AstNode;
public sealed record ContextualVariantExpr(
    string VariantName,
    List<Expr>? PositionalArgs = null) : Expr;

public abstract record SelectArm(Expr? BodyExpr, Stmt? BodyStmt) : AstNode;

public sealed record SelectRecvArm(
    string? BindingName,
    bool IsMutable,
    TypeRef? ExplicitType,
    Expr ChannelExpr,
    Expr? BodyExpr,
    Stmt? BodyStmt) : SelectArm(BodyExpr, BodyStmt);

public sealed record SelectSendArm(
    Expr ChannelExpr,
    Expr ValueExpr,
    Expr? BodyExpr,
    Stmt? BodyStmt) : SelectArm(BodyExpr, BodyStmt);

public sealed record SelectAfterArm(
    Expr DurationExpr,
    Expr? BodyExpr,
    Stmt? BodyStmt) : SelectArm(BodyExpr, BodyStmt);

public sealed record SelectCancelledArm(
    Expr? BodyExpr,
    Stmt? BodyStmt) : SelectArm(BodyExpr, BodyStmt);

public sealed record SelectElseArm(
    Expr? BodyExpr,
    Stmt? BodyStmt) : SelectArm(BodyExpr, BodyStmt);

public sealed record SelectExpr(List<SelectArm> Arms) : Expr;
