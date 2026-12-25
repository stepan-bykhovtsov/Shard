using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Statements;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Expressions;

/// <summary>
/// Analyzes identifiers, qualified/generic/implementation references, anonymous implementations,
/// member accesses, and index expressions.
/// </summary>
internal sealed class ExpressionAccessAnalyzer(
    ISymbolTable symbols,
    ExpressionTypeAnalyzer expressions,
    CapabilityCheckHelper capabilities)
{
    public ShardType AnalyzeThis(SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (scope.ThisType is null)
        {
            diagnostics.Error("'this' can only be used inside an implementation.");
            return ShardType.Unknown;
        }

        return scope.ThisType;
    }

    public ShardType AnalyzeIdentifier(IdentifierExpr id, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (scope.LookupLocalShardType(id.Name) is { } localType)
        {
            if (scope.IsNarrowed(id.Name))
                (symbols as SymbolTable)?.RecordNarrowedIdentifier(id, localType);
            if (scope.IsInsideImpl && !scope.IsInsideMutableMethod && scope.IsMemberField(id.Name) && !scope.IsInnerBinding(id.Name))
                return localType.AsReadOnly();
            return localType;
        }

        if (scope.LookupLocalFunction(id.Name) is { } localFn)
        {
            (symbols as SymbolTable)?.RecordResolvedExprSymbol(id, localFn.CsName);
            return ShardType.Named(localFn.CsName);
        }

        if (scope.Capabilities.FindProvider(id.Name) is { } entry)
        {
            capabilities.MarkRead(entry);
            return ShardType.Named(id.Name, isMutable: entry.IsMutable);
        }

        return ResolveNonLocalIdentifier(id, scope, diagnostics);
    }

    public ShardType AnalyzeQualifiedRef(QualifiedRefExpr qr, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        string? resolved = scope.UnitScope?.ResolveSymbol(qr.Namespace, qr.Name, SymbolKindFilter.Any, diagnostics);
        if (resolved is null)
        {
            if (scope.UnitScope is null)
                diagnostics.Error($"Unknown qualified symbol '{qr.Namespace}#{qr.Name}'.");
            return ShardType.Unknown;
        }

        (symbols as SymbolTable)?.RecordResolvedExprSymbol(qr, resolved);
        return ResolveCanonicalSymbolExpr(resolved, qr.Name, scope, diagnostics);
    }

    private ShardType ResolveNonLocalIdentifier(IdentifierExpr id, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        string name = id.Name;
        string? resolved = scope.UnitScope?.ResolveSymbol(null, name, SymbolKindFilter.Any, diagnostics) ?? name;
        if (scope.UnitScope is not null && !IsAnyKnownGlobalSymbol(resolved))
        {
            diagnostics.Error($"Unknown identifier '{name}'.");
            return ShardType.Unknown;
        }

        (symbols as SymbolTable)?.RecordResolvedExprSymbol(id, resolved);
        return ResolveCanonicalSymbolExpr(resolved, name, scope, diagnostics);
    }

    private bool IsAnyKnownGlobalSymbol(string key) =>
        symbols.Interfaces.ContainsKey(key)
        || symbols.Errors.ContainsKey(key)
        || symbols.Functions.ContainsKey(key)
        || symbols.DataTypes.ContainsKey(key)
        || symbols.Libraries.ContainsKey(key);

    private ShardType ResolveCanonicalSymbolExpr(string resolvedKey, string displayName, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (scope.Capabilities.FindProvider(resolvedKey) is { } capEntry)
        {
            capabilities.MarkRead(capEntry);
            return ShardType.Named(resolvedKey, isMutable: capEntry.IsMutable);
        }

        if (scope.Capabilities.WasRevoked(resolvedKey))
        {
            diagnostics.Error($"Capability '{displayName}' was revoked and is no longer available in this scope.");
            return ShardType.Unknown;
        }

        if (symbols.Interfaces.ContainsKey(resolvedKey))
        {
            diagnostics.Error($"Capability '{displayName}' is not available in the current context (missing 'use' or 'with').");
            return ShardType.Unknown;
        }

        if (symbols.Errors.TryGetValue(resolvedKey, out var errDecl))
        {
            if (errDecl.Variants.Count > 0)
                diagnostics.Error($"Error family '{displayName}' cannot be instantiated directly; specify a variant.");
            return ShardType.ErrorType(resolvedKey);
        }

        if (symbols.Functions.ContainsKey(resolvedKey) || symbols.DataTypes.ContainsKey(resolvedKey) || symbols.Libraries.ContainsKey(resolvedKey))
            return ShardType.Named(resolvedKey);

        diagnostics.Error($"Unknown identifier '{displayName}'.");
        return ShardType.Unknown;
    }

    public ShardType AnalyzeImplRef(ImplRefExpr implRef, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        string? resolvedKey = scope.UnitScope?.ResolveImplKey(
            implRef.Namespace,
            implRef.ImplName,
            implRef.InterfaceType,
            isLibrary: false,
            scope,
            diagnostics);

        if (resolvedKey is not null)
            (symbols as SymbolTable)?.RecordResolvedExprSymbol(implRef, resolvedKey);

        string resolvedIface = symbols.ResolveTypeRefName(implRef.InterfaceType);
        string displayKey = resolvedKey ?? SymbolTable.ImplKey(implRef.ImplName, resolvedIface);
        ImplementationDecl? implDecl = null;
        bool found = resolvedKey is not null
            ? symbols.Implementations.TryGetValue(resolvedKey, out implDecl)
            : TryGetImplementation(implRef.ImplName, resolvedIface, out implDecl);

        if (!found || implDecl is null)
        {
            diagnostics.Error($"Unknown implementation '{SymbolTable.ImplKey(implRef.ImplName, implRef.InterfaceType.Name)}'.");
            return ShardType.Named(resolvedIface);
        }

        string actualKey = symbols.GetCanonicalKey(implDecl);
        if (!string.IsNullOrEmpty(actualKey))
        {
            (symbols as SymbolTable)?.RecordResolvedExprSymbol(implRef, actualKey);
            displayKey = actualKey;
        }

        SymbolTable.TryParseImplKey(displayKey, out var parsedKey);
        IReadOnlyList<ShardType>? resolvedArgs = null;
        Dictionary<string, ShardType>? typeMap = null;
        if (implDecl.TypeParams is { Count: > 0 } typeParams)
        {
            var rawArgs = implRef.TypeArgs ?? implRef.InterfaceType.TypeArgs;
            resolvedArgs = TypeArgumentHelper.ResolveTypeArgs(rawArgs, symbols, scope, diagnostics);
            typeMap = TypeArgumentHelper.ValidateAndBuildTypeMap(
                typeParams,
                resolvedArgs,
                symbols,
                scope,
                diagnostics,
                $"Implementation '{displayKey}'",
                $"implementation '{displayKey}'");
        }

        capabilities.CheckRequiredCapabilities(implDecl.UsesDependencies, scope, $"Implementation '{displayKey}'", diagnostics, typeMap);
        return ShardType.Impl(
            string.IsNullOrEmpty(parsedKey.ImplName) ? implRef.ImplName : parsedKey.ImplName,
            string.IsNullOrEmpty(parsedKey.IfaceName) ? resolvedIface : parsedKey.IfaceName,
            isMutable: true,
            typeArgs: resolvedArgs);
    }

    public ShardType AnalyzeAnonImpl(AnonImplExpr anon, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (expressions.Implementations is null)
            return ShardType.Unknown;

        if (StatementAnalyzer.AnalyzeAnonymousImpl(anon.InterfaceType, anon.Members, scope, symbols, expressions.Implementations, diagnostics) is null)
            return ShardType.Unknown;

        var resolvedArgs = TypeArgumentHelper.ResolveTypeArgs(anon.InterfaceType.TypeArgs, symbols);
        return ShardType.Named(
            symbols.ResolveTypeRefName(anon.InterfaceType),
            isMutable: true,
            typeArgs: resolvedArgs.Count > 0 ? resolvedArgs : null);
    }

    public ShardType AnalyzeGenericRefExpr(GenericRefExpr gen, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        string? resolvedName = scope.UnitScope?.ResolveSymbol(gen.Namespace, gen.Name, SymbolKindFilter.Interface, diagnostics)
            ?? (gen.Namespace is null ? gen.Name : null);
        if (resolvedName is null)
            return ShardType.Unknown;

        (symbols as SymbolTable)?.RecordResolvedExprSymbol(gen, resolvedName);
        var resolvedArgs = TypeArgumentHelper.ResolveTypeArgs(gen.TypeArgs, symbols, scope, diagnostics);
        string capKey = ShardType.Named(resolvedName, typeArgs: resolvedArgs).ToCapabilityKey();

        var entry = capabilities.FindOrSeedCapability(capKey, scope);
        if (entry is not null)
        {
            capabilities.MarkRead(entry);
            return ShardType.Named(resolvedName, isMutable: entry.IsMutable, typeArgs: resolvedArgs);
        }

        if (scope.Capabilities.WasRevoked(capKey))
            diagnostics.Error($"Capability '{capKey}' was revoked and is no longer available in this scope.");
        else if (symbols.Interfaces.ContainsKey(resolvedName))
            diagnostics.Error($"Capability '{capKey}' is not available in the current context (missing 'use' or 'with').");
        else
            diagnostics.Error($"Unknown generic identifier '{gen.Name}'.");

        return ShardType.Unknown;
    }

    public ShardType AnalyzeMemberAccess(MemberAccessExpr ma, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (TryResolveErrorQualifier(ma.Target, scope, out var errDecl, out var errTarget, out var errCanonicalKey))
            return AnalyzeErrorVariantValueAccess(errTarget!, errCanonicalKey!, errDecl!, ma.MemberName, diagnostics);

        if (scope.LookupLocalShardType((ma.Target as IdentifierExpr)?.Name ?? "") is null
            && expressions.MatchAndPatterns.TryAnalyzeEnumOrUnionMemberAccess(ma, scope, diagnostics, out var adtMemberResult))
        {
            return adtMemberResult;
        }

        var targetType = expressions.AnalyzeExpr(ma.Target, scope, diagnostics);
        if (targetType is ShardType.ErrorVariantType variant)
            return ResolveErrorVariantField(variant, ma.MemberName, diagnostics);
        if (targetType is ShardType.UnionVariantType uv)
            return expressions.MatchAndPatterns.ResolveUnionVariantField(uv, ma.MemberName, diagnostics);

        if (TryResolveTargetTypeName(targetType, "contain member", ma.MemberName, diagnostics) is not string typeName)
            return ShardType.Unknown;

        if (scope.LookupTypeParam(typeName) is { Constraint: { } constraintRef })
            typeName = symbols.ResolveTypeRefName(constraintRef);

        var memberType = ResolveMemberAccessType(typeName, ma.MemberName, targetType.IsMutableType, ma.Target is ThisExpr, scope, diagnostics);
        if (targetType is ShardType.NamedType { TypeArgs: { Count: > 0 } targetArgs }
            && symbols.DataTypes.TryGetValue(typeName, out var dataDecl)
            && dataDecl.TypeParams is { Count: > 0 } dataTypeParams)
        {
            var typeMap = GenericTypeSubstitution.BuildTypeMap(dataTypeParams, targetArgs);
            return GenericTypeSubstitution.Substitute(memberType, typeMap);
        }
        return memberType;
    }

    private ShardType AnalyzeErrorVariantValueAccess(
        Expr errTarget,
        string errCanonicalKey,
        ErrorDecl errDecl,
        string variantName,
        IDiagnosticSink diagnostics)
    {
        (symbols as SymbolTable)?.RecordExprType(errTarget, ShardType.ErrorType(errCanonicalKey));
        (symbols as SymbolTable)?.RecordResolvedExprSymbol(errTarget, errCanonicalKey);
        var variant = errDecl.Variants.FirstOrDefault(v => v.Name == variantName);
        if (variant is null)
        {
            diagnostics.Error($"Error type '{errDecl.Name}' does not contain variant '{variantName}'.");
            return ShardType.Unknown;
        }

        if (variant.Fields.Count > 0)
            diagnostics.Error($"Error variant '{errDecl.Name}.{variantName}' requires {variant.Fields.Count} argument(s).");

        return ShardType.ErrorVariant(errCanonicalKey, variantName);
    }

    private ShardType ResolveErrorVariantField(
        ShardType.ErrorVariantType variant,
        string fieldName,
        IDiagnosticSink diagnostics)
    {
        var field = symbols.FindErrorVariantField(variant.ErrorName, variant.VariantName, fieldName);
        if (field is null)
        {
            diagnostics.Error($"Error variant '{variant.DisplayName}' does not contain field '{fieldName}'.");
            return ShardType.Unknown;
        }

        return ShardType.FromTypeRef(field.Type, symbols);
    }

    private ShardType ResolveMemberAccessType(string typeName, string memberName, bool isTargetMutable, bool isThisTarget, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (symbols.FindField(typeName, memberName) is { } field)
        {
            var fieldType = ShardType.FromTypeRef(field.Type, symbols);
            return isTargetMutable || (isThisTarget && field.IsInner) ? fieldType : fieldType.AsReadOnly();
        }

        if (symbols.FindMethod(typeName, memberName) is { } method)
            return ShardType.FromTypeRef(method.ReturnType, symbols);

        if (isThisTarget && scope.IsMemberField(memberName) && scope.LookupDeclaredShardType(memberName) is { } ownFieldType)
            return isTargetMutable || scope.IsInnerBinding(memberName) ? ownFieldType : ownFieldType.AsReadOnly();

        if (symbols.ResolveMemberType(typeName, memberName) is { } legacyMember)
            return ShardType.FromExternalName(legacyMember);

        diagnostics.Error($"Type '{typeName}' does not contain member '{memberName}'.");
        return ShardType.Unknown;
    }

    public ShardType AnalyzeIndex(IndexExpr idx, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var targetType = expressions.AnalyzeExpr(idx.Target, scope, diagnostics);
        var indexType = expressions.AnalyzeExpr(idx.Index, scope, diagnostics);
        ExpressionTypeAnalyzer.RejectErrorUnionOrNullable(targetType, "indexing", diagnostics);
        ExpressionTypeAnalyzer.RejectErrorUnionOrNullable(indexType, "index", diagnostics);

        if (targetType.AsNonNullable() is ShardType.UnknownType)
            return ShardType.Unknown;

        if (targetType.AsNonNullable() is ShardType.NamedType { Name: var rawName, TypeArgs: [var elemType] }
            && symbols.IsRawArrayName(rawName))
        {
            return elemType;
        }

        if (targetType.AsNonNullable().ToSymbolName() is not string rawTypeName)
        {
            diagnostics.Error($"Type '{targetType.DisplayName}' does not support indexing.");
            return ShardType.Unknown;
        }

        var (typeName, effectiveTarget) = ExpressionTypeAnalyzer.ResolveEffectiveTarget(targetType, rawTypeName, scope, symbols);
        var getMethod = symbols.FindMethod(typeName, "get");
        if (getMethod is null)
        {
            diagnostics.Error($"Type '{targetType.DisplayName}' does not support indexing (missing 'get' method).");
            return ShardType.Unknown;
        }

        if (getMethod.Parameters.Count != 1)
        {
            diagnostics.Error($"Indexer 'get' on '{typeName}' must take exactly 1 parameter.");
            return ShardType.Unknown;
        }

        var typeMap = GenericTypeSubstitution.BuildMemberTypeMap(effectiveTarget, symbols, "get");
        var expectedKey = ShardType.FromTypeRef(getMethod.Parameters[0].Type, symbols);
        if (typeMap is not null)
            expectedKey = GenericTypeSubstitution.Substitute(expectedKey, typeMap);
        if (idx.Index is IntLiteralExpr or UnaryExpr { Operator: "-", Operand: IntLiteralExpr } && expectedKey is not ShardType.UnknownType)
            indexType = expressions.AnalyzeExprWithExpected(idx.Index, expectedKey, scope, diagnostics);
        if (indexType is not ShardType.UnknownType && !TypeCompatibility.IsAssignable(indexType, expectedKey, symbols))
            diagnostics.Error($"Index of '{typeName}' expects '{expectedKey.DisplayName}', got '{indexType.DisplayName}'.");

        if (getMethod.IsMutable && !targetType.IsMutableType)
            diagnostics.Error($"Cannot index read-only '{targetType.DisplayName}' (method 'get' is 'mut').");

        capabilities.CheckRequiredCapabilities(getMethod.WithCapabilities, scope, $"Indexer '{typeName}[...]'", diagnostics, typeMap);
        var retType = ShardType.FromTypeRef(getMethod.ReturnType, symbols);
        return typeMap is not null ? GenericTypeSubstitution.Substitute(retType, typeMap) : retType;
    }

    public bool TryResolveErrorQualifier(
        Expr target,
        SemanticScope scope,
        out ErrorDecl? errDecl,
        out Expr? errTarget,
        out string? errCanonicalKey)
    {
        errDecl = null;
        errTarget = null;
        errCanonicalKey = null;

        if (target is QualifiedRefExpr qr)
        {
            string? key = scope.UnitScope?.ResolveSymbol(qr.Namespace, qr.Name, SymbolKindFilter.Error);
            if (key is not null && symbols.Errors.TryGetValue(key, out errDecl))
            {
                errTarget = qr;
                errCanonicalKey = key;
                return true;
            }
            return false;
        }

        if (target is IdentifierExpr errId && scope.LookupLocalShardType(errId.Name) is null)
        {
            string? key = scope.UnitScope?.ResolveSymbol(null, errId.Name, SymbolKindFilter.Error) ?? errId.Name;
            if (symbols.Errors.TryGetValue(key, out errDecl))
            {
                errTarget = errId;
                errCanonicalKey = key;
                return true;
            }
        }

        return false;
    }

    public static string? TryResolveTargetTypeName(
        ShardType targetType,
        string missingVerb,
        string memberName,
        IDiagnosticSink diagnostics)
    {
        if (targetType is ShardType.UnknownType)
            return null;

        if (targetType is ShardType.ErrorUnionType)
        {
            diagnostics.Error($"Cannot access '{memberName}' on error union '{targetType.DisplayName}'; handle the error with 'or' first.");
            return null;
        }

        if (targetType is ShardType.NullType)
        {
            diagnostics.Error($"Type 'null' does not {missingVerb} '{memberName}'.");
            return null;
        }

        if (targetType.IsNullableType)
        {
            diagnostics.Error($"Cannot {missingVerb} '{memberName}' on nullable type '{targetType.DisplayName}'.");
            return null;
        }

        if (targetType.ToSymbolName() is string typeName)
            return typeName;

        diagnostics.Error($"Type '{targetType.DisplayName}' does not {missingVerb} '{memberName}'.");
        return null;
    }

    public bool TryResolveImplementationDecl(ImplRefExpr implRef, SemanticScope scope, out ImplementationDecl? impl)
    {
        if (scope.UnitScope is { } unitScope)
        {
            string? key = unitScope.ResolveImplKey(implRef.Namespace, implRef.ImplName, implRef.InterfaceType, isLibrary: false, scope, null);
            if (key is not null && symbols.Implementations.TryGetValue(key, out impl))
                return true;
        }
        return TryGetImplementation(implRef.ImplName, symbols.ResolveTypeRefName(implRef.InterfaceType), out impl);
    }

    public bool TryGetImplementation(string implName, string interfaceName, out ImplementationDecl? impl)
    {
        if (symbols is SymbolTable concrete)
            return concrete.TryGetImplementation(implName, interfaceName, out impl);

        return symbols.Implementations.TryGetValue(SymbolTable.ImplKey(implName, interfaceName), out impl);
    }
}
