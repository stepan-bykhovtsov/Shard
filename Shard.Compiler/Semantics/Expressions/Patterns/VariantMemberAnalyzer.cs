using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Expressions.Patterns;

/// <summary>
/// Resolves contextual variants (<c>.Variant</c>), enum/union static members and calls,
/// and union variant field lookups.
/// </summary>
internal sealed class VariantMemberAnalyzer(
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
            diagnostics.Error($"Cannot infer target type for contextual variant '.{expr.VariantName}'.");
            return ShardType.Unknown;
        }

        // Inside `return .Variant` for `T or E`, match either E or T.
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
                return AnalyzeContextualEnumVariant(expr, named.Name, enumDecl, diagnostics);
            if (symbols.Unions.TryGetValue(named.Name, out var unionDecl))
                return AnalyzeContextualUnionVariant(expr, named, unionDecl, scope, diagnostics);
        }

        AnalyzeContextualArgsFallback(expr, scope, diagnostics);
        diagnostics.Error($"Contextual variant '.{expr.VariantName}' is not valid for expected type '{expectedType.DisplayName}'.");
        return ShardType.Unknown;
    }

    private static ShardType AnalyzeContextualEnumVariant(
        ContextualVariantExpr expr,
        string enumKey,
        EnumDecl enumDecl,
        IDiagnosticSink diagnostics)
    {
        if (expr.PositionalArgs is not null)
            diagnostics.Error($"Enum variant '{enumDecl.Name}.{expr.VariantName}' does not accept arguments.");
        if (enumDecl.Variants.All(v => v.Name != expr.VariantName))
            diagnostics.Error($"Enum '{enumDecl.Name}' does not contain variant '{expr.VariantName}'.");
        return ShardType.Named(enumKey);
    }

    private ShardType AnalyzeContextualUnionVariant(
        ContextualVariantExpr expr,
        ShardType.NamedType named,
        UnionDecl unionDecl,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var typeMap = BuildUnionTypeMap(unionDecl, named.TypeArgs);
        var variant = unionDecl.Variants.FirstOrDefault(v => v.Name == expr.VariantName);
        if (variant is null)
        {
            diagnostics.Error($"Union '{unionDecl.Name}' does not contain variant '{expr.VariantName}'.");
            AnalyzeContextualArgsFallback(expr, scope, diagnostics);
            return named with { IsNullable = false, ExplicitNullableDepth = null };
        }
        ValidateVariantConstruction(unionDecl.Name, variant, expr.PositionalArgs, typeMap, scope, diagnostics);
        return named with { IsNullable = false, ExplicitNullableDepth = null };
    }

    public bool TryAnalyzeEnumOrUnionMemberAccess(
        MemberAccessExpr ma,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        out ShardType result)
    {
        result = ShardType.Unknown;
        if (!TryResolveEnumOrUnionTarget(ma.Target, scope, diagnostics, out string? key, out var targetTypeArgs, out bool isEnum))
            return false;

        (symbols as SymbolTable)?.RecordResolvedExprSymbol(ma.Target, key!);
        if (isEnum)
        {
            var enumDecl = symbols.Enums[key!];
            if (enumDecl.Variants.Any(v => v.Name == ma.MemberName))
            {
                result = ShardType.Named(key!);
                (symbols as SymbolTable)?.RecordExprType(ma.Target, result);
                return true;
            }
            if (IsEnumStaticMethodName(enumDecl, ma.MemberName))
                diagnostics.Error($"Enum static method '{enumDecl.Name}::{ma.MemberName}()' must be accessed with '::'.");
            else
                diagnostics.Error($"Enum '{enumDecl.Name}' does not contain variant '{ma.MemberName}'.");
            result = ShardType.Named(key!);
            return true;
        }

        var unionDecl = symbols.Unions[key!];
        var typeArgs = targetTypeArgs ?? InferDefaultTypeArgs(unionDecl.TypeParams);
        var variant = unionDecl.Variants.FirstOrDefault(v => v.Name == ma.MemberName);
        if (variant is null)
        {
            diagnostics.Error($"Union '{unionDecl.Name}' does not contain variant '{ma.MemberName}'.");
            result = ShardType.Named(key!, typeArgs: typeArgs);
            return true;
        }

        if (variant.Fields.Count > 0)
            diagnostics.Error($"Union variant '{unionDecl.Name}.{ma.MemberName}' requires {variant.Fields.Count} argument(s).");

        result = ShardType.Named(key!, typeArgs: typeArgs, isMutable: true);
        (symbols as SymbolTable)?.RecordExprType(ma.Target, result);
        return true;
    }

    public ShardType ResolveUnionVariantField(
        ShardType.UnionVariantType uv,
        string fieldName,
        IDiagnosticSink diagnostics)
    {
        if (!symbols.Unions.TryGetValue(uv.UnionName, out var unionDecl))
            return ShardType.Unknown;
        var variant = unionDecl.Variants.FirstOrDefault(v => v.Name == uv.VariantName);
        var field = variant?.Fields.FirstOrDefault(f => (f.Name ?? "value") == fieldName);
        if (field is null)
        {
            diagnostics.Error($"Union variant '{uv.DisplayName}' does not contain field '{fieldName}'.");
            return ShardType.Unknown;
        }
        var typeMap = BuildUnionTypeMap(unionDecl, uv.TypeArgs);
        return ResolveFieldType(symbols, field.Type, typeMap, uv.IsMutable);
    }

    public bool TryAnalyzeUnionVariantCall(
        MemberAccessExpr ma,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        out ShardType result)
    {
        result = ShardType.Unknown;
        if (!TryResolveEnumOrUnionTarget(ma.Target, scope, diagnostics, out string? key, out var explicitTypeArgs, out bool isEnum))
            return false;

        (symbols as SymbolTable)?.RecordResolvedExprSymbol(ma.Target, key!);
        if (isEnum)
        {
            diagnostics.Error($"Enum '{symbols.Enums[key!].Name}' variant or method '{ma.MemberName}' cannot be called with '.'; use '::' for static methods.");
            result = ShardType.Named(key!);
            return true;
        }

        result = AnalyzeUnionVariantCall(key!, symbols.Unions[key!], ma.MemberName, explicitTypeArgs, arguments, argTypes, expectedType, scope, diagnostics);
        return true;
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
                diagnostics.Error($"Use '.' to access enum variant '{enumDecl.Name}.{sa.MemberName}' ('::' is reserved for static methods).");
            else if (IsEnumStaticMethodName(enumDecl, sa.MemberName))
                diagnostics.Error($"Enum method '{enumDecl.Name}::{sa.MemberName}' must be called with '()'.");
            else
                diagnostics.Error($"Enum '{enumDecl.Name}' does not have static method '{sa.MemberName}'.");
            result = ShardType.Named(key!);
            return true;
        }

        var unionDecl = symbols.Unions[key!];
        var typeArgs = targetTypeArgs ?? InferDefaultTypeArgs(unionDecl.TypeParams);
        if (unionDecl.Variants.Any(v => v.Name == sa.MemberName))
            diagnostics.Error($"Use '.' to access union variant '{unionDecl.Name}.{sa.MemberName}' ('::' is reserved for static methods).");
        else
            diagnostics.Error($"Union '{unionDecl.Name}' does not have static member '{sa.MemberName}'.");
        result = ShardType.Named(key!, typeArgs: typeArgs);
        return true;
    }

    public bool TryAnalyzeEnumOrUnionStaticCall(
        StaticAccessExpr sa,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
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

        var unionDecl = symbols.Unions[key!];
        if (unionDecl.Variants.Any(v => v.Name == sa.MemberName))
            diagnostics.Error($"Use '.' to construct union variant '{unionDecl.Name}.{sa.MemberName}(...)' ('::' is reserved for static methods).");
        else
            diagnostics.Error($"Union '{unionDecl.Name}' does not have static method '{sa.MemberName}'.");
        result = ShardType.Named(key!, typeArgs: explicitTypeArgs);
        return true;
    }

    public static bool LooksLikeEnumOrUnionStaticTarget(Expr target, SemanticScope scope, ISymbolTable symbols)
    {
        string? key = ResolveTargetSymbolKey(target, scope);
        return key is not null && (symbols.Enums.ContainsKey(key) || symbols.Unions.ContainsKey(key));
    }

    internal static IReadOnlyDictionary<string, ShardType>? BuildUnionTypeMap(UnionDecl unionDecl, IReadOnlyList<ShardType>? typeArgs)
    {
        if (unionDecl.TypeParams is not { Count: > 0 } tps || typeArgs is null || typeArgs.Count == 0)
            return null;
        return GenericTypeSubstitution.BuildTypeMap(tps, typeArgs);
    }

    internal static ShardType ResolveFieldType(
        ISymbolTable symbols,
        TypeRef fieldTypeRef,
        IReadOnlyDictionary<string, ShardType>? typeMap,
        bool propagateMut)
    {
        var resolved = ShardType.FromTypeRef(fieldTypeRef, symbols);
        if (typeMap is { Count: > 0 })
            resolved = GenericTypeSubstitution.Substitute(resolved, typeMap);
        if (resolved is ShardType.NamedType n && !NumericTypes.IsPrimitive(n.Name) && !symbols.Enums.ContainsKey(n.Name))
            resolved = propagateMut ? n.AsMutable(true) : n.AsReadOnly();
        return resolved;
    }

    private static bool IsEnumStaticMethodName(EnumDecl enumDecl, string memberName) =>
        memberName is "fromOrdinal" or "values" || (memberName == "fromValue" && enumDecl.ValueType is not null);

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
        ValidateVariantConstruction(errDecl.Name, variant, expr.PositionalArgs, null, scope, diagnostics);
        return ShardType.ErrorVariant(errorKey, expr.VariantName);
    }

    private void ValidateVariantConstruction(
        string ownerName,
        ErrorVariantDecl variant,
        IReadOnlyList<Expr>? posArgs,
        IReadOnlyDictionary<string, ShardType>? typeMap,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var args = posArgs ?? [];
        if (args.Count != variant.Fields.Count)
        {
            diagnostics.Error($"Variant '{ownerName}.{variant.Name}' expects {variant.Fields.Count} argument(s), got {args.Count}.");
            foreach (var a in args) expressions.AnalyzeExpr(a, scope, diagnostics);
            return;
        }
        for (int i = 0; i < args.Count; i++)
        {
            var fType = ResolveFieldType(symbols, variant.Fields[i].Type, typeMap, propagateMut: false);
            var valType = expressions.AnalyzeExprWithExpected(args[i], fType, scope, diagnostics);
            if (!TypeCompatibility.IsAssignable(valType, fType, symbols))
                diagnostics.Error($"Argument {i + 1} for '{ownerName}.{variant.Name}' has type '{valType.DisplayName}', expected '{fType.DisplayName}'.");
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

    private ShardType AnalyzeUnionVariantCall(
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
        ValidateVariantConstruction(unionDecl.Name, variant, arguments, typeMap, scope, diagnostics);
        return ShardType.Named(key, isMutable: true, typeArgs: resolvedArgs);
    }

    private static string? ResolveTargetSymbolKey(Expr target, SemanticScope scope) => target switch
    {
        IdentifierExpr id => scope.UnitScope?.ResolveSymbol(null, id.Name, SymbolKindFilter.Type) ?? id.Name,
        QualifiedRefExpr qr => scope.UnitScope?.ResolveSymbol(qr.Namespace, qr.Name, SymbolKindFilter.Type)
            ?? ModulePathHelper.CanonicalName(qr.Namespace, qr.Name),
        GenericRefExpr gen => scope.UnitScope?.ResolveSymbol(gen.Namespace, gen.Name, SymbolKindFilter.Type)
            ?? (gen.Namespace is null ? gen.Name : ModulePathHelper.CanonicalName(gen.Namespace, gen.Name)),
        _ => null
    };

    private bool TryResolveEnumOrUnionTarget(
        Expr target,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        out string? key,
        out IReadOnlyList<ShardType>? typeArgs,
        out bool isEnum)
    {
        key = ResolveTargetSymbolKey(target, scope);
        typeArgs = null;
        isEnum = false;
        if (key is null)
            return false;

        if (target is GenericRefExpr gen)
            typeArgs = TypeArgumentHelper.ResolveTypeArgs(gen.TypeArgs, symbols, scope, diagnostics);

        if (symbols.Enums.ContainsKey(key))
        {
            isEnum = true;
            return true;
        }
        return symbols.Unions.ContainsKey(key);
    }

    private static IReadOnlyList<ShardType>? InferDefaultTypeArgs(IReadOnlyList<TypeParameter>? tps) =>
        tps is { Count: > 0 } ? tps.Select(_ => ShardType.Unknown).ToList() : null;

    private void AnalyzeContextualArgsFallback(ContextualVariantExpr expr, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (expr.PositionalArgs is not null)
            foreach (var a in expr.PositionalArgs) expressions.AnalyzeExpr(a, scope, diagnostics);
    }
}
