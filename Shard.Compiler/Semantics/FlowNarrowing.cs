using Shard.Compiler.Ast;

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

        return NarrowingSet.Empty;
    }

    private static NarrowingSet CollectNullCheck(string name, bool isNegated, SemanticScope scope)
    {
        if (scope.LookupLocalShardType(name) is not { IsNullableType: true } current)
            return NarrowingSet.Empty;

        var nonNull = current.AsNonNullable();
        return isNegated ? new([(name, nonNull)], []) : new([], [(name, nonNull)]);
    }

    private static ShardType? TryResolveErrorTargetType(Expr typeOrNull, SemanticScope scope, ISymbolTable symbols)
    {
        if (typeOrNull is MemberAccessExpr ma)
        {
            string? resolvedErr = ma.Target switch
            {
                QualifiedRefExpr qr => scope.UnitScope?.ResolveSymbol(qr.Namespace, qr.Name, SymbolKindFilter.Error)
                    ?? symbols.GetResolvedExprSymbol(qr),
                IdentifierExpr errId => scope.UnitScope?.ResolveSymbol(null, errId.Name, SymbolKindFilter.Error)
                    ?? (symbols.Errors.ContainsKey(errId.Name) ? errId.Name : null),
                _ => null
            };
            if (resolvedErr is not null
                && symbols.Errors.TryGetValue(resolvedErr, out var errDecl)
                && errDecl.Variants.Any(v => v.Name == ma.MemberName))
            {
                return ShardType.ErrorVariant(resolvedErr, ma.MemberName);
            }
        }

        if (typeOrNull is QualifiedRefExpr qErr)
        {
            string? resolvedErr = scope.UnitScope?.ResolveSymbol(qErr.Namespace, qErr.Name, SymbolKindFilter.Error)
                ?? symbols.GetResolvedExprSymbol(qErr);
            if (resolvedErr is not null && symbols.Errors.ContainsKey(resolvedErr))
                return ShardType.ErrorType(resolvedErr);
        }

        if (typeOrNull is IdentifierExpr typeId)
        {
            string? resolvedErr = scope.UnitScope?.ResolveSymbol(null, typeId.Name, SymbolKindFilter.Error)
                ?? (symbols.Errors.ContainsKey(typeId.Name) ? typeId.Name : null);
            if (resolvedErr is not null && symbols.Errors.ContainsKey(resolvedErr))
                return ShardType.ErrorType(resolvedErr);
        }

        return null;
    }
}
