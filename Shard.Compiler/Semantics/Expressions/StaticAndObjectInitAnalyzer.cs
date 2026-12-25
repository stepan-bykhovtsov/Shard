using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Expressions;

/// <summary>
/// Resolves static library targets (<c>Lib::Member</c>, <c>Impl:Iface::Member</c>)
/// and validates typed <c>data</c> object initializers.
/// </summary>
internal sealed class StaticAndObjectInitAnalyzer(
    ISymbolTable symbols,
    ExpressionTypeAnalyzer expressions)
{
    public bool TryResolveStaticLibraryTarget(
        Expr target,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        out LibraryDecl? library,
        out InterfaceDecl? unselectedLibInterface,
        out string displayName)
    {
        unselectedLibInterface = null;
        library = null;

        switch (target)
        {
            case ImplRefExpr implRef:
            {
                string? libKey = scope.UnitScope?.ResolveImplKey(
                    implRef.Namespace,
                    implRef.ImplName,
                    implRef.InterfaceType,
                    isLibrary: true,
                    scope,
                    diagnostics);
                if (libKey is not null && symbols.Libraries.TryGetValue(libKey, out library))
                {
                    displayName = RecordStaticTarget(target, libKey);
                    return true;
                }
                library = symbols.FindLibrary(implRef.ImplName, symbols.ResolveTypeRefName(implRef.InterfaceType));
                if (library is not null)
                {
                    displayName = RecordStaticTarget(target, symbols.GetCanonicalKey(library));
                    return true;
                }
                break;
            }
            case QualifiedRefExpr qr:
            {
                string? resolvedKey = scope.UnitScope?.ResolveSymbol(qr.Namespace, qr.Name, SymbolKindFilter.Library, diagnostics);
                if (resolvedKey is not null && TryResolveLibraryByKey(target, resolvedKey, scope, out library, out unselectedLibInterface, out displayName))
                    return true;
                break;
            }
            case IdentifierExpr id:
            {
                string? resolvedKey = scope.UnitScope?.ResolveSymbol(null, id.Name, SymbolKindFilter.Library, diagnostics) ?? id.Name;
                if (TryResolveLibraryByKey(target, resolvedKey, scope, out library, out unselectedLibInterface, out displayName))
                    return true;
                break;
            }
        }

        displayName = target switch
        {
            ImplRefExpr impl => SymbolTable.ImplKey(impl.ImplName, impl.InterfaceType.Name),
            QualifiedRefExpr qr => $"{qr.Namespace}#{qr.Name}",
            IdentifierExpr id => id.Name,
            _ => target.ToString() ?? "unknown"
        };
        return false;
    }

    public ShardType AnalyzeStaticAccess(StaticAccessExpr sa, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (expressions.MatchAndPatterns.TryAnalyzeEnumOrUnionStaticAccess(sa, scope, diagnostics, out var adtResult))
            return adtResult;

        if (TryResolveStaticLibraryTarget(sa.Target, scope, diagnostics, out var lib, out var libIface, out string displayName))
        {
            if (lib is not null)
                return ResolveStaticLibraryMember(lib, sa.MemberName, displayName, scope, diagnostics);

            if (libIface is not null)
            {
                diagnostics.Error($"Cannot access '{sa.MemberName}' directly on library interface '{libIface.Name}'; use '<Lib>:{libIface.Name}::{sa.MemberName}' or 'select <Lib>:{libIface.Name}'.");
                return ShardType.Unknown;
            }
        }

        if (sa.Target is ImplRefExpr or IdentifierExpr || (sa.Target is QualifiedRefExpr && scope.UnitScope is null))
        {
            diagnostics.Error($"Unknown library '{displayName}'.");
            return ShardType.Unknown;
        }

        if (sa.Target is not QualifiedRefExpr)
        {
            expressions.AnalyzeExpr(sa.Target, scope, diagnostics);
            diagnostics.Error($"'{displayName}' is not a library.");
        }
        return ShardType.Unknown;
    }

    public ShardType AnalyzeTypedObjectInit(TypedObjectInitExpr init, SemanticScope scope, IDiagnosticSink diagnostics) =>
        AnalyzeTypedObjectInit(init, null, scope, diagnostics);

    public ShardType AnalyzeTypedObjectInit(TypedObjectInitExpr init, ShardType? expectedType, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (expressions.MatchAndPatterns.TryAnalyzeVariantStructInit(init, expectedType, scope, diagnostics, out var variantResult))
            return variantResult;

        if (init.TypeTarget is IdentifierExpr or QualifiedRefExpr)
        {
            string? resolvedKey = init.TypeTarget switch
            {
                IdentifierExpr dataId => scope.UnitScope?.ResolveSymbol(null, dataId.Name, SymbolKindFilter.Data, diagnostics) ?? dataId.Name,
                QualifiedRefExpr qData => scope.UnitScope?.ResolveSymbol(qData.Namespace, qData.Name, SymbolKindFilter.Data, diagnostics),
                _ => null
            };
            if (resolvedKey is not null && symbols.DataTypes.TryGetValue(resolvedKey, out var dataDecl))
            {
                var resultType = ShardType.Named(resolvedKey, isMutable: true);
                (symbols as SymbolTable)?.RecordExprType(init.TypeTarget, resultType);
                (symbols as SymbolTable)?.RecordResolvedExprSymbol(init.TypeTarget, resolvedKey);
                ValidateObjectInitFields(dataDecl, init.Fields, scope, diagnostics);
                return resultType;
            }
        }
        else if (init.TypeTarget is GenericRefExpr gen)
        {
            string? resolvedKey = scope.UnitScope?.ResolveSymbol(gen.Namespace, gen.Name, SymbolKindFilter.Data, diagnostics)
                ?? (gen.Namespace is null ? gen.Name : null);
            if (resolvedKey is not null && symbols.DataTypes.TryGetValue(resolvedKey, out var genDataDecl))
            {
                (symbols as SymbolTable)?.RecordResolvedExprSymbol(gen, resolvedKey);
                var resolvedArgs = TypeArgumentHelper.ResolveTypeArgs(gen.TypeArgs, symbols, scope, diagnostics);
                var typeMap = TypeArgumentHelper.ValidateAndBuildTypeMap(
                    genDataDecl.TypeParams,
                    resolvedArgs,
                    symbols,
                    scope,
                    diagnostics,
                    $"Data type '{gen.Name}'",
                    $"data type '{gen.Name}'",
                    buildMapOnCountMismatch: true);
                ValidateObjectInitFields(genDataDecl, init.Fields, scope, diagnostics, typeMap);
                return ShardType.Named(resolvedKey, isMutable: true, typeArgs: resolvedArgs);
            }
        }

        foreach (var (_, val) in init.Fields)
            expressions.AnalyzeExpr(val, scope, diagnostics);

        if (init.TypeTarget is IdentifierExpr unknownId)
            diagnostics.Error($"Unknown data type '{unknownId.Name}'.");

        return init.TypeTarget is GenericRefExpr genFallback ? ShardType.Named(genFallback.Name, isMutable: true) : ShardType.Unknown;
    }

    private bool TryResolveLibraryByKey(
        Expr target,
        string resolvedKey,
        SemanticScope scope,
        out LibraryDecl? library,
        out InterfaceDecl? unselectedLibInterface,
        out string displayName)
    {
        unselectedLibInterface = null;
        if (scope.LookupSelectedLibrary(resolvedKey) is string selectedKey
            && symbols.Libraries.TryGetValue(selectedKey, out library))
        {
            displayName = RecordStaticTarget(target, selectedKey);
            return true;
        }

        if (symbols.Libraries.TryGetValue(resolvedKey, out library))
        {
            displayName = RecordStaticTarget(target, resolvedKey);
            return true;
        }

        if (symbols.Interfaces.TryGetValue(resolvedKey, out var iface) && iface.IsLibrary)
        {
            unselectedLibInterface = iface;
            displayName = RecordStaticTarget(target, resolvedKey);
            return true;
        }

        displayName = resolvedKey;
        return false;
    }

    private string RecordStaticTarget(Expr target, string key)
    {
        (symbols as SymbolTable)?.RecordExprType(target, ShardType.Named(key));
        (symbols as SymbolTable)?.RecordResolvedExprSymbol(target, key);
        return key;
    }

    private ShardType ResolveStaticLibraryMember(
        LibraryDecl lib,
        string memberName,
        string displayName,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var (field, varDecl) = symbols.FindLibraryField(lib, memberName);
        if (field is not null)
            return ShardType.FromTypeRef(field.Type, symbols);

        if (varDecl is not null)
        {
            if (varDecl.ExplicitType is not null)
                return ShardType.FromTypeRef(varDecl.ExplicitType, symbols);
            if (varDecl.Initializer is not null)
                return symbols.GetExprType(varDecl.Initializer) ?? expressions.AnalyzeExpr(varDecl.Initializer, scope, diagnostics);
            return ShardType.Unknown;
        }

        if (symbols.FindLibraryMethod(lib, memberName) is not null)
            diagnostics.Error($"Method '{displayName}::{memberName}' must be called with '()'.");
        else
            diagnostics.Error($"Library '{displayName}' does not have member '{memberName}'.");
        return ShardType.Unknown;
    }

    private void ValidateObjectInitFields(
        DataDecl dataDecl,
        List<(string Field, Expr Value)> fields,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        IReadOnlyDictionary<string, ShardType>? typeMap = null)
    {
        var providedFields = new HashSet<string>();
        foreach (var (fieldName, valExpr) in fields)
        {
            providedFields.Add(fieldName);
            var declField = dataDecl.Fields.FirstOrDefault(f => f.Name == fieldName);
            if (declField is null)
            {
                expressions.AnalyzeExpr(valExpr, scope, diagnostics);
                diagnostics.Error($"Data type '{dataDecl.Name}' does not contain field '{fieldName}'.");
                continue;
            }

            var expected = ShardType.FromTypeRef(declField.Type, symbols);
            if (typeMap is { Count: > 0 })
                expected = GenericTypeSubstitution.Substitute(expected, typeMap);
            var valType = expressions.AnalyzeExprWithExpected(valExpr, expected, scope, diagnostics);
            if (!TypeCompatibility.IsAssignable(valType, expected, symbols))
                diagnostics.Error($"Field '{fieldName}' of '{dataDecl.Name}' expects '{expected.DisplayName}', got '{valType.DisplayName}'.");
        }

        foreach (var declField in dataDecl.Fields)
        {
            if (declField.Initializer is null && !declField.Type.IsNullable && !providedFields.Contains(declField.Name))
                diagnostics.Error($"Required field '{declField.Name}' of data type '{dataDecl.Name}' must be initialized.");
        }
    }
}
