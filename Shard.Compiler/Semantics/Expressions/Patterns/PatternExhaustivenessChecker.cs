using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Expressions.Patterns;

/// <summary>
/// Checks exhaustiveness and catch-all coverage for single- and multi-scrutinee <c>match</c> expressions.
/// </summary>
internal sealed class PatternExhaustivenessChecker(ISymbolTable symbols)
{
    public static bool IsCatchAllPattern(Pattern pat, bool isMulti) => pat switch
    {
        WildcardPattern or BindingPattern => true,
        OrPattern orP => orP.Alternatives.Any(a => IsCatchAllPattern(a, isMulti)),
        TuplePattern tp when isMulti => tp.Elements.All(e => IsCatchAllPattern(e, false)),
        _ => false
    };

    public IReadOnlyList<string>? ComputeFiniteCases(IReadOnlyList<ShardType> scrutineeTypes)
    {
        if (scrutineeTypes.Count == 1)
            return GetSingleFiniteCases(scrutineeTypes[0]);

        var parts = new List<IReadOnlyList<string>>();
        long product = 1;
        foreach (var st in scrutineeTypes)
        {
            var cases = GetSingleFiniteCases(st);
            if (cases is null || cases.Count == 0)
                return null;
            product *= cases.Count;
            if (product > 64)
                return null;
            parts.Add(cases);
        }

        return BuildCartesianCases(parts);
    }

    public void CollectCoveredCases(Pattern pat, IReadOnlyList<ShardType> scrutineeTypes, HashSet<string> covered)
    {
        if (scrutineeTypes.Count == 1)
        {
            foreach (var c in ExpandPatternCases(pat, scrutineeTypes[0]))
                covered.Add(c);
            return;
        }

        if (pat is OrPattern orP)
        {
            foreach (var alt in orP.Alternatives)
                CollectCoveredCases(alt, scrutineeTypes, covered);
            return;
        }

        if (pat is not TuplePattern tp || tp.Elements.Count != scrutineeTypes.Count)
            return;

        var parts = new List<IReadOnlyList<string>>(tp.Elements.Count);
        for (int i = 0; i < tp.Elements.Count; i++)
        {
            var expanded = ExpandPatternCases(tp.Elements[i], scrutineeTypes[i]);
            if (expanded.Count == 0)
                return;
            parts.Add(expanded);
        }
        foreach (var item in BuildCartesianCases(parts))
            covered.Add(item);
    }

    private static IReadOnlyList<string> BuildCartesianCases(IReadOnlyList<IReadOnlyList<string>> parts)
    {
        IReadOnlyList<string> acc = [""];
        foreach (var part in parts)
        {
            var next = new List<string>(acc.Count * part.Count);
            foreach (var prefix in acc)
                foreach (var item in part)
                    next.Add(prefix.Length == 0 ? item : $"{prefix},{item}");
            acc = next;
        }
        return acc;
    }

    private IReadOnlyList<string>? GetSingleFiniteCases(ShardType type)
    {
        if (type.IsNullableType)
            return null;
        return type switch
        {
            ShardType.NamedType { Name: "bool" } => ["true", "false"],
            ShardType.NamedType n when symbols.Enums.TryGetValue(n.Name, out var en) => en.Variants.Select(v => v.Name).ToList(),
            ShardType.NamedType n when symbols.Unions.TryGetValue(n.Name, out var un) => un.Variants.Select(v => v.Name).ToList(),
            ShardType.ErrorFamilyType ef when symbols.Errors.TryGetValue(ef.Name, out var err) => err.Variants.Select(v => v.Name).ToList(),
            ShardType.ErrorVariantType ev when symbols.Errors.TryGetValue(ev.ErrorName, out var err) => err.Variants.Select(v => v.Name).ToList(),
            _ => null
        };
    }

    private IReadOnlyList<string> ExpandPatternCases(Pattern pat, ShardType type) => pat switch
    {
        WildcardPattern or BindingPattern => GetSingleFiniteCases(type) ?? [],
        LiteralPattern { Literal: BoolLiteralExpr b } => [b.Value ? "true" : "false"],
        VariantPattern vp when IsShallowVariantMatch(vp) => [vp.VariantName],
        OrPattern orP => orP.Alternatives.SelectMany(a => ExpandPatternCases(a, type)).ToList(),
        _ => []
    };

    private static bool IsShallowVariantMatch(VariantPattern vp) =>
        vp.PositionalArgs is not { } pos || pos.All(p => p is WildcardPattern or BindingPattern);
}
