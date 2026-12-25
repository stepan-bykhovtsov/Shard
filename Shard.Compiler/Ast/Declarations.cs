namespace Shard.Compiler.Ast;

public abstract record TopLevelDecl : AstNode;

public sealed record InterfaceDecl(
    string Name,
    bool IsLibrary,
    List<TypeRef> BaseInterfaces,
    List<MemberDecl> Members,
    List<TypeParameter>? TypeParams = null) : TopLevelDecl;

public sealed record LibraryDecl(
    string Name,
    TypeRef? InterfaceType,
    List<MemberDecl> Members) : TopLevelDecl;

public sealed record DataDecl(
    string Name,
    List<FieldDecl> Fields,
    List<TypeParameter>? TypeParams = null) : TopLevelDecl;

public sealed record ErrorDecl(
    string Name,
    List<ErrorVariantDecl> Variants) : TopLevelDecl;

public sealed record ErrorVariantDecl(
    string Name,
    List<Parameter> Fields,
    bool IsStruct = false) : AstNode;

public sealed record EnumDecl(
    string Name,
    TypeRef? ValueType,
    List<EnumVariantDecl> Variants) : TopLevelDecl;

public sealed record EnumVariantDecl(
    string Name,
    Expr? Value = null) : AstNode;

public sealed record UnionDecl(
    string Name,
    List<ErrorVariantDecl> Variants,
    List<TypeParameter>? TypeParams = null) : TopLevelDecl;

public sealed record TypeAliasDecl(
    string Name,
    TypeRef TargetType,
    List<TypeParameter>? TypeParams = null) : TopLevelDecl;

public sealed record FieldDecl(
    TypeRef Type,
    string Name,
    Expr? Initializer = null,
    bool IsVar = false,
    bool IsInner = false) : AstNode;

public sealed record ImplementationDecl(
    string Name,
    TypeRef InterfaceType,
    List<Parameter> ConstructorParams,
    List<CapabilityRequirement> UsesDependencies,
    List<MemberDecl> Members,
    List<TypeParameter>? TypeParams = null) : TopLevelDecl;

public abstract record MemberDecl : AstNode;

public sealed record MemberFieldDecl(FieldDecl Field) : MemberDecl;
public sealed record MemberVarDecl(VarDeclStmt VarDecl) : MemberDecl;
public sealed record MemberAssignDecl(string Name, Expr Value) : MemberDecl;
public sealed record MemberMethodDecl(FunctionDecl Method) : MemberDecl;
public sealed record DelegateAllDecl(Expr Target) : MemberDecl;
public sealed record DelegateMemberDecl(TypeRef InterfaceType, Expr Target) : MemberDecl;

public sealed record FunctionDecl(
    TypeRef? ReturnType,
    string Name,
    List<Parameter> Parameters,
    List<CapabilityRequirement> WithCapabilities,
    FunctionBody? Body,
    bool IsMutable = false,
    List<TypeParameter>? TypeParams = null) : TopLevelDecl;

public abstract record FunctionBody : AstNode;
public sealed record BlockBody(BlockStmt Block) : FunctionBody;
public sealed record ExpressionBody(Expr Expression) : FunctionBody;
public sealed record DelegatedBody(Expr Target) : FunctionBody;

public abstract record TestName : AstNode;
public sealed record LiteralTestName(Expr NameExpr) : TestName;
public sealed record SourceTestName(string Text) : TestName;

public sealed record TestNode(TestName Name, Stmt Body, SourceSpan Span) : AstNode;

public sealed record TestDecl(TestNode Test) : TopLevelDecl;

public sealed record TopLevelUseDecl(Expr Target) : TopLevelDecl;
