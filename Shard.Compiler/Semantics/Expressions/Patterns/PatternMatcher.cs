using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Expressions.Patterns;

/// <summary>
/// Type-checks individual match/is patterns, validates binding consistency across <c>|</c>
/// alternatives, and destructures enum, union, and error variants.
/// </summary>
internal sealed class PatternMatcher(
    ISymbolTable symbols,
    ExpressionTypeAnalyzer expressions)
{
    public void AnalyzePattern(
        Pattern pattern,
        ShardType targetType,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        List<(string Name, ShardType Type)> bindings)
    {
        (symbols as SymbolTable)?.RecordPatternType(pattern, targetType);
        switch (pattern)
        {
            case WildcardPattern:
                return;
            case BindingPattern bp:
                bindings.Add((bp.Name, targetType));
                return;
            case LiteralPattern lit:
                AnalyzeLiteralPattern(lit, targetType, scope, diagnostics);
                return;
            case RangePattern range:
                AnalyzeRangePattern(range, targetType, scope, diagnostics);
                return;
            case VariantPattern vp:
                AnalyzeVariantPattern(vp, targetType, scope, diagnostics, bindings);
                return;
            case OrPattern orPat:
                AnalyzeOrAlternatives(orPat, (alt, altBindings) => AnalyzePattern(alt, targetType, scope, diagnostics, altBindings), diagnostics, bindings);
                return;
            case TuplePattern:
                diagnostics.Error("Tuple pattern is only allowed in multi-value 'match (a, b, ...)'.");
                return;
        }
    }

    public void AnalyzeMultiMatchPattern(
        Pattern pattern,
        IReadOnlyList<ShardType> scrutineeTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        List<(string Name, ShardType Type)> bindings)
    {
        (symbols as SymbolTable)?.RecordPatternType(pattern, ShardType.Unknown);
        if (pattern is WildcardPattern)
            return;
        if (pattern is OrPattern orPat)
        {
            AnalyzeOrAlternatives(orPat, (alt, altBindings) => AnalyzeMultiMatchPattern(alt, scrutineeTypes, scope, diagnostics, altBindings), diagnostics, bindings);
            return;
        }
        if (pattern is not TuplePattern tp)
        {
            diagnostics.Error($"Expected tuple pattern of arity {scrutineeTypes.Count} in multi-value match.");
            return;
        }
        if (tp.Elements.Count != scrutineeTypes.Count)
        {
            diagnostics.Error($"Tuple pattern has {tp.Elements.Count} element(s), but match has {scrutineeTypes.Count} scrutinee(s).");
            return;
        }
        for (int i = 0; i < tp.Elements.Count; i++)
            AnalyzePattern(tp.Elements[i], scrutineeTypes[i], scope, diagnostics, bindings);
    }

    private void AnalyzeOrAlternatives(
        OrPattern orPat,
        Action<Pattern, List<(string Name, ShardType Type)>> analyzeAlt,
        IDiagnosticSink diagnostics,
        List<(string Name, ShardType Type)> bindings)
    {
        List<(string Name, ShardType Type)>? firstBindings = null;
        foreach (var alt in orPat.Alternatives)
        {
            var altBindings = new List<(string Name, ShardType Type)>();
            analyzeAlt(alt, altBindings);
            VerifyOrBindings(ref firstBindings, altBindings, diagnostics);
        }
        if (firstBindings is not null)
            bindings.AddRange(firstBindings);
    }

    private void VerifyOrBindings(
        ref List<(string Name, ShardType Type)>? first,
        List<(string Name, ShardType Type)> current,
        IDiagnosticSink diagnostics)
    {
        if (first is null)
        {
            first = current;
            return;
        }

        var firstNames = first.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
        var curNames = current.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
        if (!firstNames.SetEquals(curNames))
        {
            diagnostics.Error("All alternatives of an '|' pattern must bind the exact same variable names.");
            return;
        }

        var updated = new List<(string Name, ShardType Type)>(first.Count);
        foreach (var (name, t1) in first)
        {
            var t2 = current.First(b => b.Name == name).Type;
            if (!TypeCompatibility.TryUnifyTypes(t1, t2, symbols, out var unified))
            {
                diagnostics.Error($"Incompatible binding types for '{name}' in '|' pattern: '{t1.DisplayName}' vs '{t2.DisplayName}'.");
                updated.Add((name, t1));
            }
            else
            {
                updated.Add((name, unified));
            }
        }
        first = updated;
    }

    private void AnalyzeLiteralPattern(LiteralPattern lit, ShardType targetType, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var litType = expressions.AnalyzeExprWithExpected(lit.Literal, targetType, scope, diagnostics);
        if (targetType is ShardType.UnknownType)
            return;
        if (!TypeCompatibility.IsAssignable(litType, targetType, symbols))
            diagnostics.Error($"Pattern literal of type '{litType.DisplayName}' is incompatible with '{targetType.DisplayName}'.");
    }

    private void AnalyzeRangePattern(RangePattern range, ShardType targetType, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var startType = expressions.AnalyzeExprWithExpected(range.Start, targetType, scope, diagnostics);
        var endType = expressions.AnalyzeExprWithExpected(range.End, targetType, scope, diagnostics);

        bool targetValid = targetType is ShardType.UnknownType
            || (targetType.AsNonNullable() is ShardType.NamedType tn
                && (NumericTypes.IsInteger(tn.Name) || tn.Name == "char"));
        if (!targetValid)
            diagnostics.Error($"Range pattern is only supported for integer types and 'char', got '{targetType.DisplayName}'.");

        if (!TypeCompatibility.IsAssignable(startType, targetType, symbols) || !TypeCompatibility.IsAssignable(endType, targetType, symbols))
            diagnostics.Error($"Range pattern bounds ('{startType.DisplayName}'..'{endType.DisplayName}') do not match '{targetType.DisplayName}'.");

        if (range.Start is CharLiteralExpr sc && range.End is CharLiteralExpr ec && sc.Value > ec.Value)
            diagnostics.Error($"Invalid character range '{sc.Value}'..'{ec.Value}': start is greater than end.");
        else if (TryConstInt(range.Start, out long si) && TryConstInt(range.End, out long ei) && si > ei)
            diagnostics.Error($"Invalid integer range {si}..{ei}: start is greater than end.");
    }

    private static bool TryConstInt(Expr expr, out long value)
    {
        if (expr is IntLiteralExpr il) { value = il.Value; return true; }
        if (expr is UnaryExpr { Operator: "-", Operand: IntLiteralExpr nl }) { value = -nl.Value; return true; }
        value = 0;
        return false;
    }

    private void AnalyzeVariantPattern(
        VariantPattern vp,
        ShardType targetType,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        List<(string Name, ShardType Type)> bindings)
    {
        string? ownerKey = ResolvePatternOwnerKey(vp, targetType, scope, diagnostics);
        if (ownerKey is null)
        {
            diagnostics.Error($"Cannot resolve contextual variant pattern '.{vp.VariantName}' for type '{targetType.DisplayName}'.");
            return;
        }

        if (symbols.Enums.TryGetValue(ownerKey, out var enumDecl))
            AnalyzeEnumVariantPattern(vp, ownerKey, enumDecl, targetType, diagnostics, bindings);
        else if (symbols.Unions.TryGetValue(ownerKey, out var unionDecl))
            AnalyzeUnionVariantPattern(vp, ownerKey, unionDecl, targetType, scope, diagnostics, bindings);
        else if (symbols.Errors.TryGetValue(ownerKey, out var errDecl))
            AnalyzeErrorVariantPattern(vp, ownerKey, errDecl, targetType, scope, diagnostics, bindings);
        else
            diagnostics.Error($"Type '{ownerKey}' is not an enum, union, or error type in pattern.");
    }

    private static string? ResolvePatternOwnerKey(VariantPattern vp, ShardType targetType, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (vp.TypeName is not null)
        {
            return scope.UnitScope?.ResolveSymbol(vp.Namespace, vp.TypeName, SymbolKindFilter.Type, diagnostics)
                ?? (vp.Namespace is not null ? ModulePathHelper.CanonicalName(vp.Namespace, vp.TypeName) : vp.TypeName);
        }
        return targetType.AsNonNullable() switch
        {
            ShardType.NamedType n => n.Name,
            ShardType.ErrorFamilyType ef => ef.Name,
            ShardType.ErrorVariantType ev => ev.ErrorName,
            _ => null
        };
    }

    private static bool MatchesNamedOwner(ShardType targetType, string ownerKey) =>
        targetType is ShardType.UnknownType
        || (targetType.AsNonNullable() is ShardType.NamedType tn && tn.Name == ownerKey);

    private void AnalyzeEnumVariantPattern(
        VariantPattern vp,
        string ownerKey,
        EnumDecl enumDecl,
        ShardType targetType,
        IDiagnosticSink diagnostics,
        List<(string Name, ShardType Type)> bindings)
    {
        (symbols as SymbolTable)?.RecordPatternType(vp, ShardType.Named(ownerKey));
        if (!MatchesNamedOwner(targetType, ownerKey))
            diagnostics.Error($"Enum pattern '{enumDecl.Name}.{vp.VariantName}' does not match '{targetType.DisplayName}'.");
        if (enumDecl.Variants.All(v => v.Name != vp.VariantName))
            diagnostics.Error($"Enum '{enumDecl.Name}' does not contain variant '{vp.VariantName}'.");
        if (vp.PositionalArgs is not null)
            diagnostics.Error($"Enum variant '{enumDecl.Name}.{vp.VariantName}' cannot have destructuring arguments.");
        if (vp.Alias is not null)
            bindings.Add((vp.Alias, ShardType.Named(ownerKey)));
    }

    private void AnalyzeUnionVariantPattern(
        VariantPattern vp,
        string ownerKey,
        UnionDecl unionDecl,
        ShardType targetType,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        List<(string Name, ShardType Type)> bindings)
    {
        if (!MatchesNamedOwner(targetType, ownerKey))
            diagnostics.Error($"Union pattern '{unionDecl.Name}.{vp.VariantName}' does not match '{targetType.DisplayName}'.");
        var resolvedTarget = targetType.AsNonNullable() is ShardType.NamedType un && un.Name == ownerKey
            ? un
            : (ShardType.NamedType)ShardType.Named(ownerKey);
        (symbols as SymbolTable)?.RecordPatternType(vp, resolvedTarget);
        var variant = unionDecl.Variants.FirstOrDefault(v => v.Name == vp.VariantName);
        if (variant is null)
        {
            diagnostics.Error($"Union '{unionDecl.Name}' does not contain variant '{vp.VariantName}'.");
            return;
        }
        if (vp.Alias is not null)
            bindings.Add((vp.Alias, ShardType.UnionVariant(ownerKey, vp.VariantName, targetType.IsMutableType, resolvedTarget.TypeArgs)));
        var typeMap = VariantMemberAnalyzer.BuildUnionTypeMap(unionDecl, resolvedTarget.TypeArgs);
        AnalyzeVariantSubpatterns(unionDecl.Name, variant, vp, typeMap, propagateMut: targetType.IsMutableType, scope, diagnostics, bindings);
    }

    private void AnalyzeErrorVariantPattern(
        VariantPattern vp,
        string ownerKey,
        ErrorDecl errDecl,
        ShardType targetType,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        List<(string Name, ShardType Type)> bindings)
    {
        var nonNullTarget = targetType.AsNonNullable();
        bool ok = targetType is ShardType.UnknownType
            || (nonNullTarget is ShardType.ErrorFamilyType ef && ef.Name == ownerKey)
            || (nonNullTarget is ShardType.ErrorVariantType ev && ev.ErrorName == ownerKey);
        if (!ok)
            diagnostics.Error($"Error pattern '{errDecl.Name}.{vp.VariantName}' does not match '{targetType.DisplayName}'.");
        (symbols as SymbolTable)?.RecordPatternType(vp, ShardType.ErrorVariant(ownerKey, vp.VariantName));
        var variant = errDecl.Variants.FirstOrDefault(v => v.Name == vp.VariantName);
        if (variant is null)
        {
            diagnostics.Error($"Error '{errDecl.Name}' does not contain variant '{vp.VariantName}'.");
            return;
        }
        if (vp.Alias is not null)
            bindings.Add((vp.Alias, ShardType.ErrorVariant(ownerKey, vp.VariantName)));
        AnalyzeVariantSubpatterns(errDecl.Name, variant, vp, null, propagateMut: false, scope, diagnostics, bindings);
    }

    private void AnalyzeVariantSubpatterns(
        string ownerName,
        ErrorVariantDecl variant,
        VariantPattern vp,
        IReadOnlyDictionary<string, ShardType>? typeMap,
        bool propagateMut,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        List<(string Name, ShardType Type)> bindings)
    {
        if (vp.PositionalArgs is not { } posArgs)
            return;
        if (posArgs.Count != variant.Fields.Count)
        {
            diagnostics.Error($"Variant '{ownerName}.{variant.Name}' expects {variant.Fields.Count} field(s), got {posArgs.Count}.");
            return;
        }
        for (int i = 0; i < posArgs.Count; i++)
        {
            var fieldType = VariantMemberAnalyzer.ResolveFieldType(symbols, variant.Fields[i].Type, typeMap, propagateMut);
            AnalyzePattern(posArgs[i], fieldType, scope, diagnostics, bindings);
        }
    }
}
