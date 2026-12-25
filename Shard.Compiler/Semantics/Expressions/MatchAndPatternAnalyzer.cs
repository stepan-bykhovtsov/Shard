using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Expressions.Patterns;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Expressions;

/// <summary>
/// Coordinates <c>match</c>, pattern <c>is</c>, contextual variant construction, and enum/union
/// member analysis via <see cref="VariantMemberAnalyzer"/>, <see cref="PatternMatcher"/>,
/// and <see cref="PatternExhaustivenessChecker"/>.
/// </summary>
internal sealed class MatchAndPatternAnalyzer(
    ISymbolTable symbols,
    ExpressionTypeAnalyzer expressions)
{
    private readonly VariantMemberAnalyzer _variants = new(symbols, expressions);
    private readonly PatternMatcher _patterns = new(symbols, expressions);
    private readonly PatternExhaustivenessChecker _exhaustiveness = new(symbols);

    public ShardType AnalyzeContextualVariant(ContextualVariantExpr expr, ShardType? expectedType, SemanticScope scope, IDiagnosticSink diagnostics) =>
        _variants.AnalyzeContextualVariant(expr, expectedType, scope, diagnostics);

    public bool TryAnalyzeEnumOrUnionMemberAccess(MemberAccessExpr ma, SemanticScope scope, IDiagnosticSink diagnostics, out ShardType result) =>
        _variants.TryAnalyzeEnumOrUnionMemberAccess(ma, scope, diagnostics, out result);

    public ShardType ResolveUnionVariantField(ShardType.UnionVariantType uv, string fieldName, IDiagnosticSink diagnostics) =>
        _variants.ResolveUnionVariantField(uv, fieldName, diagnostics);

    public bool TryAnalyzeUnionVariantCall(
        CallExpr call,
        MemberAccessExpr ma,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        out ShardType result) =>
        _variants.TryAnalyzeUnionVariantCall(ma, arguments, argTypes, expectedType, scope, diagnostics, out result);

    public bool TryAnalyzeEnumOrUnionStaticAccess(StaticAccessExpr sa, SemanticScope scope, IDiagnosticSink diagnostics, out ShardType result) =>
        _variants.TryAnalyzeEnumOrUnionStaticAccess(sa, scope, diagnostics, out result);

    public bool TryAnalyzeEnumOrUnionStaticCall(
        CallExpr call,
        StaticAccessExpr sa,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        out ShardType result) =>
        _variants.TryAnalyzeEnumOrUnionStaticCall(sa, arguments, argTypes, scope, diagnostics, out result);

    public static bool LooksLikeEnumOrUnionStaticTarget(Expr target, SemanticScope scope, ISymbolTable symbols) =>
        VariantMemberAnalyzer.LooksLikeEnumOrUnionStaticTarget(target, scope, symbols);

    public ShardType AnalyzeMatchExpr(
        MatchExpr matchExpr,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var scrutineeTypes = new List<ShardType>(matchExpr.Scrutinees.Count);
        foreach (var scr in matchExpr.Scrutinees)
        {
            var st = expressions.AnalyzeExpr(scr, scope, diagnostics);
            ExpressionTypeAnalyzer.RejectErrorUnion(st, "match", diagnostics);
            scrutineeTypes.Add(st);
        }

        bool isMulti = scrutineeTypes.Count > 1;
        ShardType? unified = null;
        bool hasWildcard = false;
        var covered = new HashSet<string>(StringComparer.Ordinal);
        IReadOnlyList<string>? finiteCases = _exhaustiveness.ComputeFiniteCases(scrutineeTypes);

        foreach (var arm in matchExpr.Arms)
            unified = AnalyzeMatchArm(arm, scrutineeTypes, isMulti, expectedType, finiteCases, covered, ref hasWildcard, unified, scope, diagnostics);

        if (!hasWildcard)
            ReportNonExhaustive(finiteCases, covered, diagnostics);

        return unified ?? ShardType.Void;
    }

    private ShardType AnalyzeMatchArm(
        MatchArm arm,
        IReadOnlyList<ShardType> scrutineeTypes,
        bool isMulti,
        ShardType? expectedType,
        IReadOnlyList<string>? finiteCases,
        HashSet<string> covered,
        ref bool hasWildcard,
        ShardType? unified,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        int prevLine = diagnostics.CurrentLine;
        int line = AstSourceMap.GetLine(arm);
        if (line > 0) diagnostics.CurrentLine = line;
        try
        {
            bool isUnguardedWildcard = arm.Guard is null && PatternExhaustivenessChecker.IsCatchAllPattern(arm.Pattern, isMulti);
            if (hasWildcard || (finiteCases is { Count: > 0 } && covered.Count >= finiteCases.Count && arm.Guard is null && arm.Pattern is WildcardPattern))
                diagnostics.Error("Unreachable match arm: all cases are already covered.");

            var armScope = scope.CreateChild();
            var bindings = new List<(string Name, ShardType Type)>();
            if (isMulti)
                _patterns.AnalyzeMultiMatchPattern(arm.Pattern, scrutineeTypes, armScope, diagnostics, bindings);
            else
                _patterns.AnalyzePattern(arm.Pattern, scrutineeTypes[0], armScope, diagnostics, bindings);

            foreach (var (name, bType) in bindings)
                armScope.SetLocal(name, bType, isVar: false);

            if (arm.Guard is not null)
            {
                var guardType = expressions.AnalyzeExpr(arm.Guard, armScope, diagnostics);
                if (guardType is not (ShardType.UnknownType or ShardType.NamedType { Name: "bool", IsNullable: false }))
                    diagnostics.Error($"Match guard must be 'bool', got '{guardType.DisplayName}'.");
            }
            else if (isUnguardedWildcard)
            {
                hasWildcard = true;
            }
            else if (finiteCases is not null)
            {
                _exhaustiveness.CollectCoveredCases(arm.Pattern, scrutineeTypes, covered);
            }

            var bodyType = expressions.AnalyzeExprWithExpected(arm.Body, expectedType, armScope, diagnostics);
            return unified is null ? bodyType : UnifyMatchBranch(unified, bodyType, diagnostics);
        }
        finally
        {
            diagnostics.CurrentLine = prevLine;
        }
    }

    private static void ReportNonExhaustive(IReadOnlyList<string>? finiteCases, HashSet<string> covered, IDiagnosticSink diagnostics)
    {
        if (finiteCases is null)
        {
            diagnostics.Error("Non-exhaustive match: add an 'else' branch to cover remaining cases.");
            return;
        }
        var missing = finiteCases.Where(c => !covered.Contains(c)).ToList();
        if (missing.Count > 0)
            diagnostics.Error($"Non-exhaustive match: missing case(s): {string.Join(", ", missing.Take(8))}{(missing.Count > 8 ? ", ..." : "")}.");
    }

    public ShardType AnalyzePatternIsExpr(IsExpr isExpr, ShardType sourceType, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (sourceType is ShardType.NamedType sNamed && symbols.Interfaces.ContainsKey(sNamed.Name))
        {
            diagnostics.Error($"Operator 'is' is forbidden for interfaces ('{sNamed.Name}'); it is only allowed for 'enum', 'union', 'error', primitives, and 'null'.");
            return ShardType.Named("bool");
        }
        if (sourceType is ShardType.ImplType)
        {
            diagnostics.Error($"Operator 'is' cannot be used on interface implementation type '{sourceType.DisplayName}'.");
            return ShardType.Named("bool");
        }

        var bindings = new List<(string Name, ShardType Type)>();
        _patterns.AnalyzePattern(isExpr.MatchPattern!, sourceType, scope, diagnostics, bindings);
        if (isExpr.IsNegated && bindings.Count > 0)
            diagnostics.Error("Cannot introduce pattern bindings inside negated 'is not'.");
        if (bindings.Count > 0)
            (symbols as SymbolTable)?.RecordIsPatternBindings(isExpr, bindings);

        return ShardType.Named("bool");
    }

    public void AnalyzePattern(Pattern pattern, ShardType targetType, SemanticScope scope, IDiagnosticSink diagnostics, List<(string Name, ShardType Type)> bindings) =>
        _patterns.AnalyzePattern(pattern, targetType, scope, diagnostics, bindings);

    private ShardType UnifyMatchBranch(ShardType current, ShardType branch, IDiagnosticSink diagnostics)
    {
        if (TypeCompatibility.TryUnifyTypes(current, branch, symbols, out var unified))
            return unified;
        diagnostics.Error($"Incompatible match arm types: '{current.DisplayName}' and '{branch.DisplayName}'.");
        return current;
    }
}
