using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Expressions;

internal sealed class MatchAndPatternAnalyzer(
    ISymbolTable symbols,
    ExpressionTypeAnalyzer expressions)
{
    public ShardType AnalyzeContextualVariant(
        ContextualVariantExpr expr,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        if (expectedType is null or ShardType.UnknownType)
        {
            AnalyzeContextualArgsFallback(expr, scope, diagnostics);
            diagnostics.Error($"Cannot infer target type for contextual variant '::{expr.VariantName}'.");
            return ShardType.Unknown;
        }

        // Inside `return ::Variant` for `T or E`, match either E or T.
        if (expectedType is ShardType.ErrorUnionType eu)
        {
            if (symbols.Errors.TryGetValue(eu.ErrorTypeName, out var euErr)
                && euErr.Variants.Any(v => v.Name == expr.VariantName))
            {
                return AnalyzeErrorVariantConstruction(expr, eu.ErrorTypeName, euErr, scope, diagnostics);
            }
            return AnalyzeContextualVariant(expr, eu.ValueType, scope, diagnostics);
        }

        var target = expectedType.AsNonNullable();
        if (target is ShardType.ErrorFamilyType ef && symbols.Errors.TryGetValue(ef.Name, out var errDecl))
            return AnalyzeErrorVariantConstruction(expr, ef.Name, errDecl, scope, diagnostics);

        if (target is ShardType.ErrorVariantType ev && symbols.Errors.TryGetValue(ev.ErrorName, out var evErr))
            return AnalyzeErrorVariantConstruction(expr, ev.ErrorName, evErr, scope, diagnostics);

        if (target is ShardType.NamedType named)
        {
            if (symbols.Enums.TryGetValue(named.Name, out var enumDecl))
            {
                if (expr.PositionalArgs is not null || expr.NamedFields is not null)
                    diagnostics.Error($"Enum variant '{enumDecl.Name}::{expr.VariantName}' does not accept arguments.");
                if (enumDecl.Variants.All(v => v.Name != expr.VariantName))
                    diagnostics.Error($"Enum '{enumDecl.Name}' does not contain variant '{expr.VariantName}'.");
                return ShardType.Named(named.Name);
            }

            if (symbols.Unions.TryGetValue(named.Name, out var unionDecl))
            {
                var typeMap = BuildUnionTypeMap(unionDecl, named.TypeArgs);
                var variant = unionDecl.Variants.FirstOrDefault(v => v.Name == expr.VariantName);
                if (variant is null)
                {
                    diagnostics.Error($"Union '{unionDecl.Name}' does not contain variant '{expr.VariantName}'.");
                    AnalyzeContextualArgsFallback(expr, scope, diagnostics);
                    return target;
                }
                ValidateVariantConstruction(unionDecl.Name, variant, expr.PositionalArgs, expr.NamedFields, typeMap, scope, diagnostics);
                return named with { IsNullable = false, ExplicitNullableDepth = null };
            }
        }

        AnalyzeContextualArgsFallback(expr, scope, diagnostics);
        diagnostics.Error($"Contextual variant '::{expr.VariantName}' is not valid for expected type '{expectedType.DisplayName}'.");
        return ShardType.Unknown;
    }

    public bool TryAnalyzeEnumOrUnionStaticAccess(
        StaticAccessExpr sa,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        out ShardType result)
    {
        result = ShardType.Unknown;
        if (!TryResolveEnumOrUnionTarget(sa.Target, scope, diagnostics, out string? key, out var targetTypeArgs, out bool isEnum))
            return false;

        (symbols as SymbolTable)?.RecordResolvedExprSymbol(sa.Target, key!);
        if (isEnum)
        {
            var enumDecl = symbols.Enums[key!];
            if (enumDecl.Variants.Any(v => v.Name == sa.MemberName))
            {
                result = ShardType.Named(key!);
                (symbols as SymbolTable)?.RecordExprType(sa.Target, result);
                return true;
            }
            if (sa.MemberName is "fromOrdinal" or "values" || (sa.MemberName == "fromValue" && enumDecl.ValueType is not null))
                diagnostics.Error($"Enum method '{enumDecl.Name}::{sa.MemberName}' must be called with '()'.");
            else
                diagnostics.Error($"Enum '{enumDecl.Name}' does not contain variant '{sa.MemberName}'.");
            result = ShardType.Named(key!);
            return true;
        }

        var unionDecl = symbols.Unions[key!];
        var typeArgs = targetTypeArgs ?? InferDefaultTypeArgs(unionDecl.TypeParams);
        var variant = unionDecl.Variants.FirstOrDefault(v => v.Name == sa.MemberName);
        if (variant is null)
        {
            diagnostics.Error($"Union '{unionDecl.Name}' does not contain variant '{sa.MemberName}'.");
            result = ShardType.Named(key!, typeArgs: typeArgs);
            return true;
        }

        if (variant.Fields.Count > 0)
            diagnostics.Error($"Union variant '{unionDecl.Name}::{sa.MemberName}' requires {(variant.IsStruct ? "named fields '{ ... }'" : "argument '(...)'")}.");

        result = ShardType.Named(key!, typeArgs: typeArgs, isMutable: true);
        (symbols as SymbolTable)?.RecordExprType(sa.Target, result);
        return true;
    }

    public bool TryAnalyzeEnumOrUnionStaticCall(
        CallExpr call,
        StaticAccessExpr sa,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        out ShardType result)
    {
        result = ShardType.Unknown;
        if (!TryResolveEnumOrUnionTarget(sa.Target, scope, diagnostics, out string? key, out var explicitTypeArgs, out bool isEnum))
            return false;

        (symbols as SymbolTable)?.RecordResolvedExprSymbol(sa.Target, key!);
        if (isEnum)
        {
            result = AnalyzeEnumStaticCall(key!, symbols.Enums[key!], sa.MemberName, arguments, argTypes, diagnostics);
            return true;
        }

        result = AnalyzeUnionStaticCall(key!, symbols.Unions[key!], sa.MemberName, explicitTypeArgs, arguments, argTypes, expectedType, scope, diagnostics);
        return true;
    }

    public bool TryAnalyzeVariantStructInit(
        TypedObjectInitExpr init,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        out ShardType result)
    {
        result = ShardType.Unknown;
        if (init.TypeTarget is not StaticAccessExpr sa)
            return false;

        if (TryResolveEnumOrUnionTarget(sa.Target, scope, diagnostics, out string? key, out var targetTypeArgs, out bool isEnum))
        {
            if (isEnum)
            {
                diagnostics.Error($"Enum '{symbols.Enums[key!].Name}' variants cannot be initialized with '{{ ... }}'.");
                foreach (var (_, val) in init.Fields)
                    expressions.AnalyzeExpr(val, scope, diagnostics);
                result = ShardType.Named(key!);
                return true;
            }

            var unionDecl = symbols.Unions[key!];
            var variant = unionDecl.Variants.FirstOrDefault(v => v.Name == sa.MemberName);
            if (variant is null)
            {
                diagnostics.Error($"Union '{unionDecl.Name}' does not contain variant '{sa.MemberName}'.");
                foreach (var (_, val) in init.Fields)
                    expressions.AnalyzeExpr(val, scope, diagnostics);
                result = ShardType.Named(key!, typeArgs: targetTypeArgs);
                return true;
            }

            var resolvedArgs = targetTypeArgs
                ?? (expectedType?.AsNonNullable() is ShardType.NamedType en && en.Name == key ? en.TypeArgs : null);
            var typeMap = BuildUnionTypeMap(unionDecl, resolvedArgs);
            ValidateVariantConstruction(unionDecl.Name, variant, null, init.Fields, typeMap, scope, diagnostics);
            if (resolvedArgs is null && unionDecl.TypeParams is { Count: > 0 } utps)
                resolvedArgs = InferUnionTypeArgsFromStructFields(utps, variant, init.Fields, scope);

            result = ShardType.Named(key!, isMutable: true, typeArgs: resolvedArgs);
            (symbols as SymbolTable)?.RecordResolvedExprSymbol(sa.Target, key!);
            (symbols as SymbolTable)?.RecordExprType(sa.Target, result);
            (symbols as SymbolTable)?.RecordExprType(sa, result);
            return true;
        }

        return false;
    }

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
        IReadOnlyList<string>? finiteCases = ComputeFiniteCases(scrutineeTypes);

        foreach (var arm in matchExpr.Arms)
        {
            int prevLine = diagnostics.CurrentLine;
            int line = AstSourceMap.GetLine(arm);
            if (line > 0) diagnostics.CurrentLine = line;
            try
            {
                bool isUnguardedWildcard = arm.Guard is null && IsCatchAllPattern(arm.Pattern, isMulti);
                if (hasWildcard || (finiteCases is not null && finiteCases.Count > 0 && covered.Count >= finiteCases.Count && arm.Guard is null && arm.Pattern is WildcardPattern))
                    diagnostics.Error("Unreachable match arm: all cases are already covered.");

                var armScope = scope.CreateChild();
                var bindings = new List<(string Name, ShardType Type)>();
                if (isMulti)
                    AnalyzeMultiMatchPattern(arm.Pattern, scrutineeTypes, armScope, diagnostics, bindings);
                else
                    AnalyzePattern(arm.Pattern, scrutineeTypes[0], armScope, diagnostics, bindings);

                foreach (var (name, bType) in bindings)
                    armScope.SetLocal(name, bType, isVar: false);

                if (arm.Guard is not null)
                {
                    var guardType = expressions.AnalyzeExpr(arm.Guard, armScope, diagnostics);
                    if (guardType is not (ShardType.UnknownType or ShardType.NamedType { Name: "bool", IsNullable: false }))
                        diagnostics.Error($"Match guard must be 'bool', got '{guardType.DisplayName}'.");
                }
                else
                {
                    if (isUnguardedWildcard)
                        hasWildcard = true;
                    else if (finiteCases is not null)
                        CollectCoveredCases(arm.Pattern, scrutineeTypes, covered);
                }

                var bodyType = expressions.AnalyzeExprWithExpected(arm.Body, expectedType, armScope, diagnostics);
                unified = unified is null
                    ? bodyType
                    : UnifyMatchBranch(unified, bodyType, diagnostics);
            }
            finally
            {
                diagnostics.CurrentLine = prevLine;
            }
        }

        if (!hasWildcard)
        {
            if (finiteCases is not null)
            {
                var missing = finiteCases.Where(c => !covered.Contains(c)).ToList();
                if (missing.Count > 0)
                    diagnostics.Error($"Non-exhaustive match: missing case(s): {string.Join(", ", missing.Take(8))}{(missing.Count > 8 ? ", ..." : "")}.");
            }
            else
            {
                diagnostics.Error("Non-exhaustive match: add an 'else' branch to cover remaining cases.");
            }
        }

        return unified ?? ShardType.Void;
    }

    public ShardType AnalyzePatternIsExpr(
        IsExpr isExpr,
        ShardType sourceType,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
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
        AnalyzePattern(isExpr.MatchPattern!, sourceType, scope, diagnostics, bindings);
        if (isExpr.IsNegated && bindings.Count > 0)
            diagnostics.Error("Cannot introduce pattern bindings inside negated 'is not'.");
        if (bindings.Count > 0)
            (symbols as SymbolTable)?.RecordIsPatternBindings(isExpr, bindings);

        return ShardType.Named("bool");
    }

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
                AnalyzeOrPattern(orPat, targetType, scope, diagnostics, bindings);
                return;

            case TuplePattern:
                diagnostics.Error("Tuple pattern is only allowed in multi-value 'match (a, b, ...)'.");
                return;
        }
    }

    private void AnalyzeMultiMatchPattern(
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
            AnalyzeMultiOrPattern(orPat, scrutineeTypes, scope, diagnostics, bindings);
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

    private void AnalyzeMultiOrPattern(
        OrPattern orPat,
        IReadOnlyList<ShardType> scrutineeTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        List<(string Name, ShardType Type)> bindings) =>
        AnalyzeOrAlternatives(orPat, (alt, altBindings) => AnalyzeMultiMatchPattern(alt, scrutineeTypes, scope, diagnostics, altBindings), diagnostics, bindings);

    private void AnalyzeOrPattern(
        OrPattern orPat,
        ShardType targetType,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        List<(string Name, ShardType Type)> bindings) =>
        AnalyzeOrAlternatives(orPat, (alt, altBindings) => AnalyzePattern(alt, targetType, scope, diagnostics, altBindings), diagnostics, bindings);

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
        string? ownerKey = null;
        if (vp.TypeName is null)
        {
            ownerKey = targetType.AsNonNullable() switch
            {
                ShardType.NamedType n => n.Name,
                ShardType.ErrorFamilyType ef => ef.Name,
                ShardType.ErrorVariantType ev => ev.ErrorName,
                _ => null
            };
        }
        else
        {
            ownerKey = scope.UnitScope?.ResolveSymbol(vp.Namespace, vp.TypeName, SymbolKindFilter.Type, diagnostics)
                ?? (vp.Namespace is not null ? ModulePathHelper.CanonicalName(vp.Namespace, vp.TypeName) : vp.TypeName);
        }

        if (ownerKey is null)
        {
            diagnostics.Error($"Cannot resolve contextual variant pattern '::{vp.VariantName}' for type '{targetType.DisplayName}'.");
            return;
        }

        if (symbols.Enums.TryGetValue(ownerKey, out var enumDecl))
        {
            (symbols as SymbolTable)?.RecordPatternType(vp, ShardType.Named(ownerKey));
            if (targetType is not ShardType.UnknownType && targetType.AsNonNullable() is not ShardType.NamedType { Name: var en } || (targetType is not ShardType.UnknownType && targetType.AsNonNullable() is ShardType.NamedType tn2 && tn2.Name != ownerKey))
                diagnostics.Error($"Enum pattern '{enumDecl.Name}::{vp.VariantName}' does not match '{targetType.DisplayName}'.");
            if (enumDecl.Variants.All(v => v.Name != vp.VariantName))
                diagnostics.Error($"Enum '{enumDecl.Name}' does not contain variant '{vp.VariantName}'.");
            if (vp.PositionalArgs is not null || vp.FieldArgs is not null)
                diagnostics.Error($"Enum variant '{enumDecl.Name}::{vp.VariantName}' cannot have destructuring arguments.");
            return;
        }

        if (symbols.Unions.TryGetValue(ownerKey, out var unionDecl))
        {
            var nonNullTarget = targetType.AsNonNullable();
            if (targetType is not ShardType.UnknownType && (nonNullTarget is not ShardType.NamedType un || un.Name != ownerKey))
                diagnostics.Error($"Union pattern '{unionDecl.Name}::{vp.VariantName}' does not match '{targetType.DisplayName}'.");
            var resolvedTarget = nonNullTarget is ShardType.NamedType un2 && un2.Name == ownerKey
                ? un2
                : (ShardType.NamedType)ShardType.Named(ownerKey);
            (symbols as SymbolTable)?.RecordPatternType(vp, resolvedTarget);
            var variant = unionDecl.Variants.FirstOrDefault(v => v.Name == vp.VariantName);
            if (variant is null)
            {
                diagnostics.Error($"Union '{unionDecl.Name}' does not contain variant '{vp.VariantName}'.");
                return;
            }
            var typeMap = BuildUnionTypeMap(unionDecl, resolvedTarget.TypeArgs);
            AnalyzeVariantSubpatterns(unionDecl.Name, variant, vp, typeMap, propagateMut: targetType.IsMutableType, scope, diagnostics, bindings);
            return;
        }

        if (symbols.Errors.TryGetValue(ownerKey, out var errDecl))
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
            AnalyzeVariantSubpatterns(errDecl.Name, variant, vp, null, propagateMut: false, scope, diagnostics, bindings);
            return;
        }

        diagnostics.Error($"Type '{ownerKey}' is not an enum, union, or error type in pattern.");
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
        if (vp.PositionalArgs is { } posArgs)
        {
            if (posArgs.Count != variant.Fields.Count)
            {
                diagnostics.Error($"Variant '{ownerName}::{variant.Name}' expects {variant.Fields.Count} field(s), got {posArgs.Count}.");
                return;
            }
            for (int i = 0; i < posArgs.Count; i++)
            {
                var fieldType = ResolveFieldType(variant.Fields[i].Type, typeMap, propagateMut);
                AnalyzePattern(posArgs[i], fieldType, scope, diagnostics, bindings);
            }
            return;
        }

        if (vp.FieldArgs is { } fieldArgs)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var fp in fieldArgs)
            {
                if (!seen.Add(fp.Name))
                {
                    diagnostics.Error($"Duplicate field '{fp.Name}' in pattern for '{ownerName}::{variant.Name}'.");
                    continue;
                }
                var field = variant.Fields.FirstOrDefault(f => f.Name == fp.Name);
                if (field is null)
                {
                    diagnostics.Error($"Variant '{ownerName}::{variant.Name}' does not have field '{fp.Name}'.");
                    continue;
                }
                var fieldType = ResolveFieldType(field.Type, typeMap, propagateMut);
                AnalyzePattern(fp.Value, fieldType, scope, diagnostics, bindings);
            }
            if (!vp.HasRest)
            {
                foreach (var f in variant.Fields)
                {
                    if (!seen.Contains(f.Name ?? "value"))
                        diagnostics.Error($"Pattern for '{ownerName}::{variant.Name}' is missing field '{f.Name}'; bind it or add '..'.");
                }
            }
        }
    }

    private ShardType ResolveFieldType(TypeRef fieldTypeRef, IReadOnlyDictionary<string, ShardType>? typeMap, bool propagateMut)
    {
        var resolved = ShardType.FromTypeRef(fieldTypeRef, symbols);
        if (typeMap is { Count: > 0 })
            resolved = GenericTypeSubstitution.Substitute(resolved, typeMap);
        if (resolved is ShardType.NamedType n && !NumericTypes.IsPrimitive(n.Name) && !symbols.Enums.ContainsKey(n.Name))
            resolved = propagateMut ? n.AsMutable(true) : n.AsReadOnly();
        return resolved;
    }

    private ShardType AnalyzeErrorVariantConstruction(
        ContextualVariantExpr expr,
        string errorKey,
        ErrorDecl errDecl,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var variant = errDecl.Variants.FirstOrDefault(v => v.Name == expr.VariantName);
        if (variant is null)
        {
            diagnostics.Error($"Error type '{errDecl.Name}' does not contain variant '{expr.VariantName}'.");
            AnalyzeContextualArgsFallback(expr, scope, diagnostics);
            return ShardType.ErrorType(errorKey);
        }
        ValidateVariantConstruction(errDecl.Name, variant, expr.PositionalArgs, expr.NamedFields, null, scope, diagnostics);
        return ShardType.ErrorVariant(errorKey, expr.VariantName);
    }

    private void ValidateVariantConstruction(
        string ownerName,
        ErrorVariantDecl variant,
        IReadOnlyList<Expr>? posArgs,
        IReadOnlyList<(string Field, Expr Value)>? namedFields,
        IReadOnlyDictionary<string, ShardType>? typeMap,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        if (namedFields is not null)
        {
            if (posArgs is not null)
                diagnostics.Error($"Variant '{ownerName}::{variant.Name}' cannot mix positional and named fields.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (fieldName, valExpr) in namedFields)
            {
                if (!seen.Add(fieldName))
                    diagnostics.Error($"Duplicate field '{fieldName}' in '{ownerName}::{variant.Name}'.");
                var field = variant.Fields.FirstOrDefault(f => f.Name == fieldName);
                if (field is null)
                {
                    expressions.AnalyzeExpr(valExpr, scope, diagnostics);
                    diagnostics.Error($"Variant '{ownerName}::{variant.Name}' does not have field '{fieldName}'.");
                    continue;
                }
                var fType = ResolveFieldType(field.Type, typeMap, propagateMut: false);
                var valType = expressions.AnalyzeExprWithExpected(valExpr, fType, scope, diagnostics);
                if (!TypeCompatibility.IsAssignable(valType, fType, symbols))
                    diagnostics.Error($"Cannot initialize field '{fieldName}' of '{ownerName}::{variant.Name}' with value of type '{valType.DisplayName}', expected '{fType.DisplayName}'.");
            }
            foreach (var f in variant.Fields)
            {
                if (!seen.Contains(f.Name ?? "value"))
                    diagnostics.Error($"Missing required field '{f.Name}' in '{ownerName}::{variant.Name}'.");
            }
            return;
        }

        var args = posArgs ?? [];
        if (variant.IsStruct && args.Count > 0)
        {
            diagnostics.Error($"Struct variant '{ownerName}::{variant.Name}' must be constructed with '{{ ... }}'.");
            foreach (var a in args) expressions.AnalyzeExpr(a, scope, diagnostics);
            return;
        }
        if (args.Count != variant.Fields.Count)
        {
            diagnostics.Error($"Variant '{ownerName}::{variant.Name}' expects {variant.Fields.Count} argument(s), got {args.Count}.");
            foreach (var a in args) expressions.AnalyzeExpr(a, scope, diagnostics);
            return;
        }
        for (int i = 0; i < args.Count; i++)
        {
            var fType = ResolveFieldType(variant.Fields[i].Type, typeMap, propagateMut: false);
            var valType = expressions.AnalyzeExprWithExpected(args[i], fType, scope, diagnostics);
            if (!TypeCompatibility.IsAssignable(valType, fType, symbols))
                diagnostics.Error($"Argument {i + 1} for '{ownerName}::{variant.Name}' has type '{valType.DisplayName}', expected '{fType.DisplayName}'.");
        }
    }

    private ShardType AnalyzeEnumStaticCall(
        string key,
        EnumDecl enumDecl,
        string methodName,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        IDiagnosticSink diagnostics)
    {
        if (methodName == "fromOrdinal")
        {
            if (arguments.Count != 1 || !TypeCompatibility.IsAssignable(argTypes[0], ShardType.Named("int"), symbols))
                diagnostics.Error($"'{enumDecl.Name}::fromOrdinal' expects 1 argument of type 'int'.");
            return ShardType.Named(key, isNullable: true);
        }
        if (methodName == "values")
        {
            if (arguments.Count != 0)
                diagnostics.Error($"'{enumDecl.Name}::values' expects 0 arguments.");
            string listKey = symbols.FindBuiltinInterfaceKey("List") ?? "List";
            return ShardType.Named(listKey, typeArgs: [ShardType.Named(key)]);
        }
        if (methodName == "fromValue" && enumDecl.ValueType is not null)
        {
            var valType = ShardType.FromTypeRef(enumDecl.ValueType, symbols);
            if (arguments.Count != 1 || !TypeCompatibility.IsAssignable(argTypes[0], valType, symbols))
                diagnostics.Error($"'{enumDecl.Name}::fromValue' expects 1 argument of type '{valType.DisplayName}'.");
            return ShardType.Named(key, isNullable: true);
        }

        diagnostics.Error($"Enum '{enumDecl.Name}' does not have static method '{methodName}'.");
        return ShardType.Named(key);
    }

    private ShardType AnalyzeUnionStaticCall(
        string key,
        UnionDecl unionDecl,
        string variantName,
        IReadOnlyList<ShardType>? explicitTypeArgs,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var variant = unionDecl.Variants.FirstOrDefault(v => v.Name == variantName);
        if (variant is null)
        {
            diagnostics.Error($"Union '{unionDecl.Name}' does not contain variant '{variantName}'.");
            return ShardType.Named(key, typeArgs: explicitTypeArgs);
        }

        var resolvedArgs = explicitTypeArgs
            ?? (expectedType?.AsNonNullable() is ShardType.NamedType en && en.Name == key ? en.TypeArgs : null);
        if (resolvedArgs is null && unionDecl.TypeParams is { Count: > 0 } tps && variant.Fields.Count > 0)
        {
            var inferred = GenericTypeSubstitution.InferTypeArgs(tps, variant.Fields, argTypes, symbols, scope);
            if (tps.All(tp => inferred.ContainsKey(tp.Name)))
                resolvedArgs = tps.Select(tp => inferred[tp.Name]).ToList();
        }
        var typeMap = BuildUnionTypeMap(unionDecl, resolvedArgs);
        ValidateVariantConstruction(unionDecl.Name, variant, arguments, null, typeMap, scope, diagnostics);
        return ShardType.Named(key, isMutable: true, typeArgs: resolvedArgs);
    }

    public static bool LooksLikeEnumOrUnionStaticTarget(Expr target, SemanticScope scope, ISymbolTable symbols)
    {
        string? key = target switch
        {
            IdentifierExpr id => scope.UnitScope?.ResolveSymbol(null, id.Name, SymbolKindFilter.Type) ?? id.Name,
            QualifiedRefExpr qr => scope.UnitScope?.ResolveSymbol(qr.Namespace, qr.Name, SymbolKindFilter.Type)
                ?? ModulePathHelper.CanonicalName(qr.Namespace, qr.Name),
            GenericRefExpr gen => scope.UnitScope?.ResolveSymbol(gen.Namespace, gen.Name, SymbolKindFilter.Type)
                ?? (gen.Namespace is null ? gen.Name : ModulePathHelper.CanonicalName(gen.Namespace, gen.Name)),
            _ => null
        };
        return key is not null && (symbols.Enums.ContainsKey(key) || symbols.Unions.ContainsKey(key));
    }

    private bool TryResolveEnumOrUnionTarget(
        Expr target,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        out string? key,
        out IReadOnlyList<ShardType>? typeArgs,
        out bool isEnum)
    {
        key = null;
        typeArgs = null;
        isEnum = false;
        switch (target)
        {
            case IdentifierExpr id:
                key = scope.UnitScope?.ResolveSymbol(null, id.Name, SymbolKindFilter.Type) ?? id.Name;
                break;
            case QualifiedRefExpr qr:
                key = scope.UnitScope?.ResolveSymbol(qr.Namespace, qr.Name, SymbolKindFilter.Type)
                    ?? ModulePathHelper.CanonicalName(qr.Namespace, qr.Name);
                break;
            case GenericRefExpr gen:
                key = scope.UnitScope?.ResolveSymbol(gen.Namespace, gen.Name, SymbolKindFilter.Type)
                    ?? (gen.Namespace is null ? gen.Name : ModulePathHelper.CanonicalName(gen.Namespace, gen.Name));
                typeArgs = TypeArgumentHelper.ResolveTypeArgs(gen.TypeArgs, symbols, scope, diagnostics);
                break;
            default:
                return false;
        }

        if (symbols.Enums.ContainsKey(key))
        {
            isEnum = true;
            return true;
        }
        return symbols.Unions.ContainsKey(key);
    }

    private IReadOnlyDictionary<string, ShardType>? BuildUnionTypeMap(UnionDecl unionDecl, IReadOnlyList<ShardType>? typeArgs)
    {
        if (unionDecl.TypeParams is not { Count: > 0 } tps || typeArgs is null || typeArgs.Count == 0)
            return null;
        return GenericTypeSubstitution.BuildTypeMap(tps, typeArgs);
    }

    private IReadOnlyList<ShardType>? InferUnionTypeArgsFromStructFields(
        IReadOnlyList<TypeParameter> tps,
        ErrorVariantDecl variant,
        IReadOnlyList<(string Field, Expr Value)> fields,
        SemanticScope scope)
    {
        var paramsList = new List<Parameter>();
        var argTypes = new List<ShardType>();
        foreach (var (fName, valExpr) in fields)
        {
            var f = variant.Fields.FirstOrDefault(x => x.Name == fName);
            if (f is null) continue;
            paramsList.Add(f);
            argTypes.Add(symbols.GetExprType(valExpr) ?? ShardType.Unknown);
        }
        var map = GenericTypeSubstitution.InferTypeArgs(tps, paramsList, argTypes, symbols, scope);
        return tps.All(tp => map.ContainsKey(tp.Name)) ? tps.Select(tp => map[tp.Name]).ToList() : null;
    }

    private static IReadOnlyList<ShardType>? InferDefaultTypeArgs(IReadOnlyList<TypeParameter>? tps) =>
        tps is { Count: > 0 } ? tps.Select(_ => ShardType.Unknown).ToList() : null;

    private void AnalyzeContextualArgsFallback(ContextualVariantExpr expr, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (expr.PositionalArgs is not null)
            foreach (var a in expr.PositionalArgs) expressions.AnalyzeExpr(a, scope, diagnostics);
        if (expr.NamedFields is not null)
            foreach (var (_, v) in expr.NamedFields) expressions.AnalyzeExpr(v, scope, diagnostics);
    }

    private ShardType UnifyMatchBranch(ShardType current, ShardType branch, IDiagnosticSink diagnostics)
    {
        if (TypeCompatibility.TryUnifyTypes(current, branch, symbols, out var unified))
            return unified;
        diagnostics.Error($"Incompatible match arm types: '{current.DisplayName}' and '{branch.DisplayName}'.");
        return current;
    }

    private static bool IsCatchAllPattern(Pattern pat, bool isMulti) => pat switch
    {
        WildcardPattern or BindingPattern => true,
        OrPattern orP => orP.Alternatives.Any(a => IsCatchAllPattern(a, isMulti)),
        TuplePattern tp when isMulti => tp.Elements.All(e => IsCatchAllPattern(e, false)),
        _ => false
    };

    private IReadOnlyList<string>? ComputeFiniteCases(IReadOnlyList<ShardType> scrutineeTypes)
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

    private void CollectCoveredCases(Pattern pat, IReadOnlyList<ShardType> scrutineeTypes, HashSet<string> covered)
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

        if (pat is TuplePattern tp && tp.Elements.Count == scrutineeTypes.Count)
        {
            IReadOnlyList<string> acc = [""];
            for (int i = 0; i < tp.Elements.Count; i++)
            {
                var expanded = ExpandPatternCases(tp.Elements[i], scrutineeTypes[i]);
                if (expanded.Count == 0)
                    return;
                var next = new List<string>(acc.Count * expanded.Count);
                foreach (var p in acc)
                    foreach (var e in expanded)
                        next.Add(p.Length == 0 ? e : $"{p},{e}");
                acc = next;
            }
            foreach (var item in acc)
                covered.Add(item);
        }
    }

    private IReadOnlyList<string> ExpandPatternCases(Pattern pat, ShardType type) => pat switch
    {
        WildcardPattern or BindingPattern => GetSingleFiniteCases(type) ?? [],
        LiteralPattern { Literal: BoolLiteralExpr b } => [b.Value ? "true" : "false"],
        VariantPattern vp when IsShallowVariantMatch(vp) => [vp.VariantName],
        OrPattern orP => orP.Alternatives.SelectMany(a => ExpandPatternCases(a, type)).ToList(),
        _ => []
    };

    private static bool IsShallowVariantMatch(VariantPattern vp)
    {
        if (vp.PositionalArgs is { } pos)
            return pos.All(p => p is WildcardPattern or BindingPattern);
        if (vp.FieldArgs is { } fields)
            return fields.All(f => f.Value is WildcardPattern or BindingPattern);
        return true;
    }
}
