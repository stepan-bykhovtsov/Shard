namespace Shard.Compiler.Ast;

public abstract record AstNode;

public sealed record CompilationUnit(string FilePath, List<TopLevelDecl> Declarations) : AstNode;

public abstract record TypeArg : AstNode;
public sealed record TypeRefArg(TypeRef Type) : TypeArg;
public sealed record IntTypeArg(int Value) : TypeArg;

public sealed record TypeRef(
    string Name,
    List<TypeArg> TypeArgs,
    bool IsNullable = false,
    bool IsMutable = false,
    TypeRef? ErrorType = null) : AstNode;

public sealed record TypeParameter(string Name, TypeRef? Constraint = null) : AstNode;

public sealed record Parameter(TypeRef Type, string? Name) : AstNode;
public sealed record CapabilityRequirement(TypeRef Type, string? Alias, bool IsInner = false) : AstNode;
