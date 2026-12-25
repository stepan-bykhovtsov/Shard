namespace Shard.Compiler.Ast;

public abstract record Pattern : AstNode;

public sealed record WildcardPattern() : Pattern;
public sealed record BindingPattern(string Name) : Pattern;
public sealed record LiteralPattern(Expr Literal) : Pattern;
public sealed record RangePattern(Expr Start, Expr End) : Pattern;

public sealed record VariantPattern(
    string? TypeName,
    string? Namespace,
    string VariantName,
    List<Pattern>? PositionalArgs = null,
    string? Alias = null) : Pattern;

public sealed record OrPattern(List<Pattern> Alternatives) : Pattern;
public sealed record TuplePattern(List<Pattern> Elements) : Pattern;
