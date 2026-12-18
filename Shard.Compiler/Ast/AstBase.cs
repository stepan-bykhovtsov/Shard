namespace Shard.Compiler.Ast;

public abstract record AstNode;

public sealed record ImportItem(string FileName, string? Alias = null) : AstNode;

public sealed record ImportDecl(
    string Path,
    bool IsWildcard = false,
    List<ImportItem>? SelectedFiles = null,
    string? Alias = null) : AstNode;

public sealed record CompilationUnit(
    string FilePath,
    List<TopLevelDecl> Declarations,
    List<ImportDecl>? Imports = null) : AstNode;

public abstract record TypeArg : AstNode;
public sealed record TypeRefArg(TypeRef Type) : TypeArg;
public sealed record IntTypeArg(int Value) : TypeArg;

public sealed record TypeRef(
    string Name,
    List<TypeArg> TypeArgs,
    bool IsNullable = false,
    bool IsMutable = false,
    TypeRef? ErrorType = null,
    List<TypeRef>? FunctionParamTypes = null,
    TypeRef? FunctionReturnType = null,
    string? Namespace = null) : AstNode
{
    public bool IsFunctionType => FunctionParamTypes is not null && FunctionReturnType is not null;

    public static TypeRef Function(List<TypeRef> paramTypes, TypeRef returnType, bool isNullable = false) =>
        new("__fn", [], isNullable, IsMutable: false, ErrorType: null, FunctionParamTypes: paramTypes, FunctionReturnType: returnType);
}

public sealed record TypeParameter(string Name, TypeRef? Constraint = null) : AstNode;

public sealed record Parameter(TypeRef Type, string? Name) : AstNode;
public sealed record CapabilityRequirement(TypeRef Type, string? Alias, bool IsInner = false) : AstNode;
