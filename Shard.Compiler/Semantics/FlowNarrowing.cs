using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics;

/// <summary>
/// Pure flow-sensitive smart-cast narrowing and early-exit control-flow detection.
/// </summary>
internal static class FlowNarrowing
{
    public sealed record NarrowingSet(
        IReadOnlyList<(string Name, ShardType Type)> WhenTrue,
        IReadOnlyList<(string Name, ShardType Type)> WhenFalse)
    {
        public static readonly NarrowingSet Empty = new([], []);
    }

    public static NarrowingSet Collect(Expr condition, SemanticScope scope, ISymbolTable symbols) => condition switch
    {
        IsExpr isExpr => CollectFromIs(isExpr, scope, symbols),
        UnaryExpr { Operator: "!" } un => Swap(Collect(un.Operand, scope, symbols)),
        BinaryExpr { Operator: "&&" } andExpr => CombineAnd(andExpr, scope, symbols),
        BinaryExpr { Operator: "||" } orExpr => CombineOr(orExpr, scope, symbols),
        _ => NarrowingSet.Empty
    };

    public static void Apply(SemanticScope scope, IEnumerable<(string Name, ShardType Type)> narrowings)
    {
        foreach (var (name, type) in narrowings)
            scope.SetNarrowed(name, type);
    }

    public static bool AlwaysExits(Stmt stmt, ISymbolTable symbols) => stmt switch
    {
        ReturnStmt or BreakStmt or ContinueStmt => true,
        ExprStmt es => IsExitingExpr(es.Expression, symbols),
        BlockStmt block => block.Statements.Any(s => AlwaysExits(s, symbols)),
        IfStmt { ElseBranch: not null } ifs => AlwaysExits(ifs.ThenBranch, symbols) && AlwaysExits(ifs.ElseBranch, symbols),
        _ => false
    };

    private static bool IsExitingExpr(Expr expr, ISymbolTable symbols) =>
        expr is ReturnExpr
        || (expr is CallExpr { Callee: IdentifierExpr { Name: "panic" } })
        || (expr is SelectExpr sel && sel.Arms.Count > 0 && sel.Arms.Any(a => a is SelectElseArm) && sel.Arms.All(a => (a.BodyStmt is not null && AlwaysExits(a.BodyStmt, symbols)) || (a.BodyExpr is not null && IsExitingExpr(a.BodyExpr, symbols))))
        || symbols.GetExprType(expr) is ShardType.NeverType;

    private static NarrowingSet Swap(NarrowingSet set) => new(set.WhenFalse, set.WhenTrue);

    private static NarrowingSet CombineAnd(BinaryExpr andExpr, SemanticScope scope, ISymbolTable symbols)
    {
        var left = Collect(andExpr.Left, scope, symbols);
        var rightScope = scope.CreateChild();
        Apply(rightScope, left.WhenTrue);
        var right = Collect(andExpr.Right, rightScope, symbols);
        return new([.. left.WhenTrue, .. right.WhenTrue], []);
    }

    private static NarrowingSet CombineOr(BinaryExpr orExpr, SemanticScope scope, ISymbolTable symbols)
    {
        var left = Collect(orExpr.Left, scope, symbols);
        var rightScope = scope.CreateChild();
        Apply(rightScope, left.WhenFalse);
        var right = Collect(orExpr.Right, rightScope, symbols);
        return new([], [.. left.WhenFalse, .. right.WhenFalse]);
    }

    private static NarrowingSet CollectFromIs(IsExpr isExpr, SemanticScope scope, ISymbolTable symbols)
    {
        if (isExpr.Target is not IdentifierExpr id)
            return NarrowingSet.Empty;

        if (isExpr.TypeOrNull is NullLiteralExpr)
            return CollectNullCheck(id.Name, isExpr.IsNegated, scope);

        if (TryResolveErrorTargetType(isExpr.TypeOrNull, scope, symbols) is { } narrowedType)
            return isExpr.IsNegated ? new([], [(id.Name, narrowedType)]) : new([(id.Name, narrowedType)], []);

        if (TryResolveUnionTargetType(id.Name, isExpr.TypeOrNull, scope, symbols) is { } unionNarrowed)
            return isExpr.IsNegated ? new([], [(id.Name, unionNarrowed)]) : new([(id.Name, unionNarrowed)], []);

        return NarrowingSet.Empty;
    }

    private static ShardType? TryResolveUnionTargetType(string varName, Expr typeOrNull, SemanticScope scope, ISymbolTable symbols)
    {
        if (typeOrNull is not MemberAccessExpr ma)
            return null;
        if (scope.LookupLocalShardType(varName) is not ShardType.NamedType current)
            return null;
        string? unionKey = ma.Target switch
        {
            IdentifierExpr id => scope.UnitScope?.ResolveSymbol(null, id.Name, SymbolKindFilter.Type) ?? id.Name,
            QualifiedRefExpr qr => scope.UnitScope?.ResolveSymbol(qr.Namespace, qr.Name, SymbolKindFilter.Type)
                ?? ModulePathHelper.CanonicalName(qr.Namespace, qr.Name),
            _ => null
        };
        if (unionKey is null || unionKey != current.Name || !symbols.Unions.TryGetValue(unionKey, out var uDecl))
            return null;
        if (uDecl.Variants.All(v => v.Name != ma.MemberName))
            return null;
        return ShardType.UnionVariant(unionKey, ma.MemberName, current.IsMutable, current.TypeArgs);
    }

    private static NarrowingSet CollectNullCheck(string name, bool isNegated, SemanticScope scope)
    {
        if (scope.LookupLocalShardType(name) is not { IsNullableType: true } current)
            return NarrowingSet.Empty;

        var nonNull = current.UnwrapOptional();
        return isNegated ? new([(name, nonNull)], []) : new([], [(name, nonNull)]);
    }

    private static ShardType? TryResolveErrorTargetType(Expr typeOrNull, SemanticScope scope, ISymbolTable symbols)
    {
        if (typeOrNull is MemberAccessExpr ma)
        {
            string? resolvedErr = ResolveErrorKey(ma.Target, scope, symbols);
            if (resolvedErr is not null
                && symbols.Errors.TryGetValue(resolvedErr, out var errDecl)
                && errDecl.Variants.Any(v => v.Name == ma.MemberName))
            {
                return ShardType.ErrorVariant(resolvedErr, ma.MemberName);
            }
        }

        if (ResolveErrorKey(typeOrNull, scope, symbols) is { } directErr && symbols.Errors.ContainsKey(directErr))
            return ShardType.ErrorType(directErr);

        return null;
    }

    internal static string? ResolveErrorKey(Expr expr, SemanticScope scope, ISymbolTable symbols, bool fallbackToCanonical = false) => expr switch
    {
        QualifiedRefExpr qr => scope.UnitScope?.ResolveSymbol(qr.Namespace, qr.Name, SymbolKindFilter.Error)
            ?? symbols.GetResolvedExprSymbol(qr)
            ?? (fallbackToCanonical ? ModulePathHelper.CanonicalName(qr.Namespace, qr.Name) : null),
        IdentifierExpr id => scope.UnitScope?.ResolveSymbol(null, id.Name, SymbolKindFilter.Error)
            ?? (symbols.Errors.ContainsKey(id.Name) || fallbackToCanonical ? id.Name : null),
        _ => null
    };
}
