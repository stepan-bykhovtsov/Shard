using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Expressions;
using Shard.Compiler.Semantics.Statements;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Capabilities;

/// <summary>
/// Validates capability and library-selection statements: <c>use</c> (expression and anonymous),
/// <c>revoke</c>, and <c>select</c>.
/// </summary>
internal sealed class CapabilityStatementAnalyzer(
    ISymbolTable symbols,
    IExpressionTypeAnalyzer expressions,
    Lazy<IImplementationAnalyzer> implementations)
{
    public void AnalyzeRevoke(RevokeStmt revoke, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        string targetIfaceName = revoke.TargetName;
        if (revoke.TargetType is not null)
        {
            TypeCompatibility.ValidateTypeRef(revoke.TargetType, symbols, diagnostics, scope);
            targetIfaceName = symbols.ResolveTypeRefName(revoke.TargetType);
        }
        else if (scope.UnitScope is { } unitScope)
        {
            targetIfaceName = unitScope.ResolveSymbol(null, revoke.TargetName, SymbolKindFilter.Interface, diagnostics)
                ?? revoke.TargetName;
        }

        if (!CapabilityValidation.TryValidateInterface(
                symbols,
                targetIfaceName,
                $"Cannot revoke library '{revoke.TargetName}'.",
                $"Cannot revoke unknown capability '{revoke.TargetName}'.",
                diagnostics))
        {
            return;
        }

        string capKey = revoke.TargetType is not null
            ? ShardType.CapabilityKey(revoke.TargetType, symbols)
            : targetIfaceName;
        if (scope.Capabilities.FindProvider(capKey) is null
            && !scope.Capabilities.WasRevoked(capKey)
            && CodecSynthesizability.TryResolveSynthesizableCodecKey(capKey, symbols))
        {
            scope.Capabilities.SeedAmbient(symbols, capKey);
        }
        scope.Capabilities.TryRevoke(capKey, diagnostics.Error);
    }

    public void AnalyzeUselib(UselibStmt uselibStmt, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        switch (uselibStmt.Target)
        {
            case ImplRefExpr implRef:
                AnalyzeSelectImplRef(implRef, scope, diagnostics);
                break;

            case QualifiedRefExpr qr:
                AnalyzeSelectQualifiedRef(qr, scope, diagnostics);
                break;

            case IdentifierExpr id when (scope.UnitScope?.ResolveSymbol(null, id.Name, SymbolKindFilter.Interface) ?? id.Name) is var ifaceKey
                && symbols.Interfaces.TryGetValue(ifaceKey, out var iface) && iface.IsLibrary:
                diagnostics.Error($"Cannot 'uselib' library interface '{id.Name}' directly; specify a library implementation like '<Name>:{id.Name}'.");
                break;

            case IdentifierExpr id when (scope.UnitScope?.ResolveSymbol(null, id.Name, SymbolKindFilter.Library) ?? id.Name) is var libKey
                && symbols.FindLibrary(libKey) is not null:
                diagnostics.Error($"Library '{id.Name}' does not implement a 'library interface' and cannot be used with 'uselib'.");
                break;

            default:
                diagnostics.Error("'uselib' expects a '<Name>:<LibraryInterface>' library.");
                break;
        }
    }

    private void AnalyzeSelectImplRef(ImplRefExpr implRef, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        string? resolvedLibKey = scope.UnitScope?.ResolveImplKey(
            implRef.Namespace,
            implRef.ImplName,
            implRef.InterfaceType,
            isLibrary: true,
            scope,
            diagnostics);

        if (resolvedLibKey is null && (implRef.Namespace is null || implRef.InterfaceType.Namespace is not null))
            TypeCompatibility.ValidateTypeRef(implRef.InterfaceType, symbols, diagnostics, scope);

        string resolvedIfaceName = symbols.ResolveTypeRefName(implRef.InterfaceType);
        string libKey = resolvedLibKey ?? SymbolTable.ImplKey(implRef.ImplName, resolvedIfaceName);

        if (resolvedLibKey is not null && symbols.Libraries.TryGetValue(resolvedLibKey, out var resolvedLib))
        {
            string actualIface = symbols.ResolveTypeRefName(resolvedLib.InterfaceType!);
            RecordSelectedLibrary(implRef, resolvedLibKey, actualIface, scope, diagnostics);
            return;
        }

        if (symbols.FindLibrary(implRef.ImplName, resolvedIfaceName) is not null)
        {
            RecordSelectedLibrary(implRef, libKey, resolvedIfaceName, scope, diagnostics);
            return;
        }

        ReportInvalidSelectImplRef(implRef, resolvedIfaceName, libKey, scope, diagnostics);
    }

    private void RecordSelectedLibrary(
        ImplRefExpr implRef,
        string libKey,
        string ifaceKey,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        if (implRef.TypeArgs is { Count: > 0 } || implRef.InterfaceType.TypeArgs.Count > 0)
            diagnostics.Error($"Library '{libKey}' cannot take generic type arguments in 'uselib'.");
        (symbols as SymbolTable)?.RecordExprType(implRef, ShardType.Named(libKey));
        (symbols as SymbolTable)?.RecordResolvedExprSymbol(implRef, libKey);
        scope.SelectLibrary(ifaceKey, libKey);
    }

    private void ReportInvalidSelectImplRef(
        ImplRefExpr implRef,
        string resolvedIfaceName,
        string libKey,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        string? implMatchKey = scope.UnitScope?.ResolveImplKey(
            implRef.Namespace,
            implRef.ImplName,
            implRef.InterfaceType,
            isLibrary: false,
            scope,
            null) ?? libKey;

        if (symbols.Implementations.ContainsKey(implMatchKey))
            diagnostics.Error($"'{implMatchKey}' is an interface implementation, not a library; 'uselib' expects a 'library' implementing a 'library interface'.");
        else if (symbols.Interfaces.TryGetValue(resolvedIfaceName, out var iface) && !iface.IsLibrary)
            diagnostics.Error($"Cannot 'uselib' non-library interface '{iface.Name}'.");
        else
            diagnostics.Error($"Unknown library '{libKey}'.");
    }

    private void AnalyzeSelectQualifiedRef(QualifiedRefExpr qr, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        string? symKey = scope.UnitScope?.ResolveSymbol(qr.Namespace, qr.Name, SymbolKindFilter.Any, diagnostics);
        if (symKey is not null && symbols.Interfaces.TryGetValue(symKey, out var iface) && iface.IsLibrary)
            diagnostics.Error($"Cannot 'uselib' library interface '{qr.Name}' directly; specify a library implementation like '<Name>:{qr.Name}'.");
        else if (symKey is not null && symbols.Libraries.ContainsKey(symKey))
            diagnostics.Error($"Library '{qr.Name}' does not implement a 'library interface' and cannot be used with 'uselib'.");
        else
            diagnostics.Error("'uselib' expects a '<Name>:<LibraryInterface>' library.");
    }

    public void AnalyzeUse(UseStmt useStmt, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (useStmt.AnonymousImplMembers is not null)
            AnalyzeAnonymousUse(useStmt.Target, useStmt.AnonymousImplMembers, scope, diagnostics);
        else
            AnalyzeExpressionUse(useStmt.Target, scope, diagnostics);
    }

    private void AnalyzeAnonymousUse(
        Expr target,
        List<MemberDecl> members,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var ifaceType = target switch
        {
            IdentifierExpr id => new TypeRef(id.Name, []),
            QualifiedRefExpr qr => new TypeRef(qr.Name, [], Namespace: qr.Namespace),
            GenericRefExpr gen => new TypeRef(gen.Name, gen.TypeArgs, Namespace: gen.Namespace),
            _ => null
        };
        if (ifaceType is null)
        {
            diagnostics.Error("'use Interface { ... }' requires a valid interface name.");
            return;
        }

        string? capKey = AnalyzeAnonymousImpl(
            ifaceType,
            members,
            scope,
            symbols,
            implementations.Value,
            diagnostics,
            $"Cannot 'use' library interface '{ifaceType.Name}'.",
            "'use Interface { ... }' requires a valid interface name.");
        if (capKey is null)
            return;

        (symbols as SymbolTable)?.RecordResolvedExprSymbol(target, capKey);
        scope.Capabilities.TryUse(symbols, capKey, isMutable: true, diagnostics.Error, diagnostics.Warning);
    }

    public static string? AnalyzeAnonymousImpl(
        TypeRef ifaceType,
        List<MemberDecl> members,
        SemanticScope scope,
        ISymbolTable symbols,
        IImplementationAnalyzer implementations,
        IDiagnosticSink diagnostics,
        string? libraryMessage = null,
        string? unknownMessage = null)
    {
        TypeCompatibility.ValidateTypeRef(ifaceType, symbols, diagnostics, scope);
        string ifaceName = symbols.ResolveTypeRefName(ifaceType);
        if (!CapabilityValidation.TryValidateInterface(
                symbols,
                ifaceName,
                libraryMessage ?? $"Cannot instantiate library interface '{ifaceType.Name}'.",
                unknownMessage ?? $"Unknown interface '{ifaceType.Name}'.",
                diagnostics))
        {
            return null;
        }

        string capKey = ifaceName;
        var anonScope = scope.CreateChild();
        ShardType? anonTarget = null;
        if (ifaceType.TypeArgs.Count > 0 && symbols.Interfaces.TryGetValue(ifaceName, out var ifaceDecl))
        {
            var resolvedArgs = TypeArgumentHelper.ResolveTypeArgs(ifaceType.TypeArgs, symbols);
            TypeArgumentHelper.ValidateAndBuildTypeMap(
                ifaceDecl.TypeParams,
                resolvedArgs,
                symbols,
                scope: null,
                diagnostics,
                $"Interface '{ifaceName}'",
                $"anonymous '{ifaceName}'");
            anonTarget = ShardType.Named(ifaceName, typeArgs: resolvedArgs);
            capKey = anonTarget.ToCapabilityKey();
        }

        anonScope.ThisType = anonTarget ?? ShardType.Named(ifaceName);

        if (implementations is ImplementationAnalyzer concreteImpl)
        {
            concreteImpl.AnalyzeMembers(
                $"anonymous:{capKey}",
                ifaceName,
                members,
                anonScope,
                diagnostics,
                usesDependencies: null,
                ifaceTarget: anonTarget);
        }
        else
        {
            implementations.AnalyzeMembers(
                $"anonymous:{capKey}",
                ifaceName,
                members,
                anonScope,
                diagnostics);
        }

        return capKey;
    }

    private void AnalyzeExpressionUse(Expr target, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var targetType = expressions.AnalyzeShardType(target, scope, diagnostics);
        if (targetType is ShardType.ErrorUnionType)
        {
            diagnostics.Error($"Cannot 'use' error union '{targetType.DisplayName}'; handle the error with 'or' first.");
            return;
        }

        if (targetType.IsNullableType)
        {
            diagnostics.Error($"Cannot 'use' nullable value '{targetType.DisplayName}'.");
            return;
        }

        if (targetType.ToSymbolName() is not string targetTypeName)
            return;

        string ifaceType = targetType is ShardType.ImplType impl
            ? impl.InterfaceName
            : symbols.GetImplementationInterface(targetTypeName) ?? targetTypeName;

        if (!CapabilityValidation.TryValidateInterface(
                symbols,
                ifaceType,
                $"Cannot 'use' library '{ifaceType}'.",
                $"'use' expects an interface implementation, got '{targetType.DisplayName}'.",
                diagnostics))
        {
            return;
        }

        string capKey = ResolveExpressionUseCapabilityKey(targetType, ifaceType, symbols);
        scope.Capabilities.TryUse(symbols, capKey, isMutable: targetType.IsMutableType, diagnostics.Error, diagnostics.Warning);
    }

    public static string ResolveExpressionUseCapabilityKey(ShardType targetType, string ifaceType, ISymbolTable symbols)
    {
        if (targetType is ShardType.NamedType n && n.Name == ifaceType)
            return n.ToCapabilityKey();

        if (targetType is ShardType.ImplType impl
            && symbols.Implementations.TryGetValue(SymbolTable.ImplKey(impl.ImplName, impl.InterfaceName), out var implDecl))
        {
            if (impl.TypeArgs is { Count: > 0 } implArgs && implDecl.TypeParams is { Count: > 0 } implParams)
            {
                var typeMap = GenericTypeSubstitution.BuildTypeMap(implParams, implArgs);
                var ifaceArgs = implDecl.InterfaceType.TypeArgs
                    .OfType<TypeRefArg>()
                    .Select(a => GenericTypeSubstitution.Substitute(ShardType.FromTypeRef(a.Type, symbols), typeMap))
                    .ToList();
                return ShardType.Named(ifaceType, typeArgs: ifaceArgs).ToCapabilityKey();
            }
            return ShardType.CapabilityKey(implDecl.InterfaceType, symbols);
        }

        return ifaceType;
    }
}
