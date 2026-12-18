using Shard.Compiler.Ast;

namespace Shard.Compiler.Semantics;

public sealed class ExpressionTypeAnalyzer : IExpressionTypeAnalyzer
{
    private static readonly HashSet<string> EqualityOperators = ["==", "!=", "===", "!=="];
    private static readonly HashSet<string> OrderingOperators = ["<", "<=", ">", ">="];

    private static readonly Dictionary<Type, Func<ExpressionTypeAnalyzer, Expr, SemanticScope, IDiagnosticSink, ShardType>> ExprAnalyzers = new()
    {
        [typeof(IntLiteralExpr)] = static (_, _, _, _) => ShardType.Named("int"),
        [typeof(DoubleLiteralExpr)] = static (_, _, _, _) => ShardType.Named("double"),
        [typeof(CharLiteralExpr)] = static (_, _, _, _) => ShardType.Named("char"),
        [typeof(BoolLiteralExpr)] = static (_, _, _, _) => ShardType.Named("bool"),
        [typeof(NullLiteralExpr)] = static (_, _, _, _) => ShardType.Null,
        [typeof(StringLiteralExpr)] = static (_, _, _, _) => ShardType.Named("string"),
        [typeof(InterpolatedStringExpr)] = static (self, e, s, d) => self.AnalyzeInterpolatedString((InterpolatedStringExpr)e, s, d),
        [typeof(IdentifierExpr)] = static (self, e, s, d) => self.AnalyzeIdentifier((IdentifierExpr)e, s, d),
        [typeof(GenericRefExpr)] = static (self, e, s, d) => self.AnalyzeGenericRefExpr((GenericRefExpr)e, s, d),
        [typeof(ErrorVarExpr)] = static (self, _, s, d) => self.AnalyzeErrorVar(s, d),
        [typeof(ImplRefExpr)] = static (self, e, s, d) => self.AnalyzeImplRef((ImplRefExpr)e, s, d),
        [typeof(AnonImplExpr)] = static (self, e, s, d) => self.AnalyzeAnonImpl((AnonImplExpr)e, s, d),
        [typeof(AsExpr)] = static (self, e, s, d) => self.AnalyzeAsExpr((AsExpr)e, s, d),
        [typeof(IsExpr)] = static (self, e, s, d) => self.AnalyzeIsExpr((IsExpr)e, s, d),
        [typeof(MemberAccessExpr)] = static (self, e, s, d) => self.AnalyzeMemberAccess((MemberAccessExpr)e, s, d),
        [typeof(StaticAccessExpr)] = static (self, e, s, d) => self.AnalyzeStaticAccess((StaticAccessExpr)e, s, d),
        [typeof(TypedObjectInitExpr)] = static (self, e, s, d) => self.AnalyzeTypedObjectInit((TypedObjectInitExpr)e, s, d),
        [typeof(CallExpr)] = static (self, e, s, d) => self.AnalyzeCall((CallExpr)e, s, d),
        [typeof(IndexExpr)] = static (self, e, s, d) => self.AnalyzeIndex((IndexExpr)e, s, d),
        [typeof(LambdaExpr)] = static (self, e, s, d) => self.AnalyzeLambda((LambdaExpr)e, s, d),
        [typeof(UnaryExpr)] = static (self, e, s, d) => self.AnalyzeUnary((UnaryExpr)e, s, d),
        [typeof(PostfixUnaryExpr)] = static (self, e, s, d) => self.AnalyzePostfixUnary((PostfixUnaryExpr)e, s, d),
        [typeof(BinaryExpr)] = static (self, e, s, d) => self.AnalyzeBinary((BinaryExpr)e, s, d),
        [typeof(ReturnExpr)] = static (self, e, s, d) => self.AnalyzeReturnExpr((ReturnExpr)e, s, d),
        [typeof(OrElseExpr)] = static (self, e, s, d) => self._orElse.Analyze((OrElseExpr)e, s, d),
        [typeof(BlockExpr)] = static (self, e, s, d) => self.AnalyzeBlockExpr((BlockExpr)e, null, s, d),
        [typeof(IfExpr)] = static (self, e, s, d) => self.AnalyzeIfExpr((IfExpr)e, null, s, d),
    };

    private readonly ISymbolTable _symbols;
    private readonly OrElseAnalyzer _orElse;

    internal IStatementAnalyzer? Statements { get; set; }
    internal IImplementationAnalyzer? Implementations { get; set; }

    public ExpressionTypeAnalyzer(ISymbolTable symbols)
    {
        _symbols = symbols;
        _orElse = new OrElseAnalyzer(symbols, this);
    }

    public string? Analyze(Expr expr, SemanticScope scope, IDiagnosticSink diagnostics) =>
        AnalyzeExpr(expr, scope, diagnostics).ToSymbolName();

    internal ShardType AnalyzeExpr(Expr expr, SemanticScope scope, IDiagnosticSink diagnostics) =>
        AnalyzeExprWithExpected(expr, null, scope, diagnostics);

    internal ShardType AnalyzeExprWithExpected(
        Expr expr,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var result = expr switch
        {
            LambdaExpr lambda => AnalyzeLambdaWithExpected(lambda, expectedType, scope, diagnostics),
            IfExpr ifExpr => AnalyzeIfExpr(ifExpr, expectedType, scope, diagnostics),
            BlockExpr blockExpr => AnalyzeBlockExpr(blockExpr, expectedType, scope, diagnostics),
            _ when ExprAnalyzers.TryGetValue(expr.GetType(), out var handler) => handler(this, expr, scope, diagnostics),
            _ => ShardType.Unknown
        };
        (_symbols as SymbolTable)?.RecordExprType(expr, result);
        return result;
    }

    public void CheckRequiredCapabilities(
        IReadOnlyList<CapabilityRequirement> requirements,
        SemanticScope scope,
        string ownerDisplay,
        IDiagnosticSink diagnostics,
        IReadOnlyDictionary<string, ShardType>? typeMap = null)
    {
        foreach (var req in requirements)
            CheckSingleCapability(req, scope, ownerDisplay, diagnostics, typeMap);
    }

    private void CheckSingleCapability(
        CapabilityRequirement req,
        SemanticScope scope,
        string ownerDisplay,
        IDiagnosticSink diagnostics,
        IReadOnlyDictionary<string, ShardType>? typeMap = null)
    {
        var reqShard = ShardType.FromTypeRef(req.Type with { IsMutable = false, IsNullable = false }, _symbols);
        if (typeMap is { Count: > 0 })
            reqShard = GenericTypeSubstitution.Substitute(reqShard, typeMap);
        string requiredKey = reqShard.ToCapabilityKey();

        var provider = scope.Capabilities.FindProvider(requiredKey);
        if (provider is null && !scope.Capabilities.WasRevoked(requiredKey))
        {
            if (AmbientCapabilities.TryResolveSynthesizableGenericDataKey(requiredKey, _symbols))
            {
                scope.Capabilities.SeedAmbient(_symbols, requiredKey);
                provider = scope.Capabilities.FindProvider(requiredKey);
            }
            else if (reqShard is ShardType.NamedType { Name: "Eq", TypeArgs: [ShardType eqArg] } && eqArg.IsNullableType)
            {
                string baseKey = $"Eq<{eqArg.AsNonNullable().ToCapabilityKey()}>";
                provider = scope.Capabilities.FindProvider(baseKey);
                if (provider is null
                    && !scope.Capabilities.WasRevoked(baseKey)
                    && AmbientCapabilities.TryResolveSynthesizableGenericDataKey(baseKey, _symbols))
                {
                    scope.Capabilities.SeedAmbient(_symbols, baseKey);
                    provider = scope.Capabilities.FindProvider(baseKey);
                }
            }
        }

        if (provider is not null)
        {
            provider.WasRead = true;
            if (AmbientCapabilities.EnumerateAmbientKeys(_symbols).Contains(provider.Key)
                || AmbientCapabilities.TryResolveSynthesizableGenericDataKey(provider.Key, _symbols))
            {
                (_symbols as SymbolTable)?.RecordUsedAmbientKey(provider.Key);
            }
            if (req.Type.IsMutable && !provider.IsMutable)
                diagnostics.Error($"{ownerDisplay} requires mutable capability 'mut {requiredKey}', but '{requiredKey}' in scope is read-only.");
            return;
        }

        var atomicParts = _symbols.GetAtomicParts(requiredKey).ToList();
        if (atomicParts.Count > 1 && atomicParts.All(p => scope.Capabilities.FindProvider(p) is not null))
        {
            diagnostics.Error($"{ownerDisplay} requires composite '{requiredKey}', which cannot be implicitly assembled from separate capabilities ({string.Join(", ", atomicParts)}). Assemble it explicitly using delegation.");
            return;
        }

        string reason = scope.Capabilities.WasRevoked(requiredKey) ? "was revoked" : "is not active";
        diagnostics.Error($"{ownerDisplay} requires capability '{requiredKey}', which {reason}.");
    }

    private ShardType AnalyzeInterpolatedString(InterpolatedStringExpr interp, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        foreach (var part in interp.Parts.OfType<ExprPart>())
        {
            var partType = AnalyzeExpr(part.Expression, scope, diagnostics);
            if (partType is ShardType.ErrorUnionType)
                diagnostics.Error($"Cannot interpolate error union '{partType.DisplayName}' directly; handle the error with 'or' first.");
        }

        return ShardType.Named("string");
    }

    private ShardType AnalyzeErrorVar(SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (scope.ErrorVarType is { } errorType)
            return errorType;

        diagnostics.Error("Implicit 'error' variable can only be used on the right-hand side of an 'or' expression.");
        return ShardType.Unknown;
    }

    private ShardType AnalyzeIdentifier(IdentifierExpr id, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (scope.LookupLocalShardType(id.Name) is { } localType)
        {
            if (scope.IsNarrowed(id.Name))
                (_symbols as SymbolTable)?.RecordNarrowedIdentifier(id, localType);
            if (scope.IsInsideImpl && !scope.IsInsideMutableMethod && scope.IsMemberField(id.Name) && !scope.IsInnerBinding(id.Name))
                return localType.AsReadOnly();
            return localType;
        }

        if (scope.Capabilities.FindProvider(id.Name) is { } entry)
        {
            entry.WasRead = true;
            return ShardType.Named(id.Name, isMutable: entry.IsMutable);
        }

        return ResolveNonLocalIdentifier(id.Name, scope, diagnostics);
    }

    private ShardType ResolveNonLocalIdentifier(string name, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (scope.Capabilities.WasRevoked(name))
        {
            diagnostics.Error($"Capability '{name}' was revoked and is no longer available in this scope.");
            return ShardType.Unknown;
        }

        if (_symbols.Interfaces.ContainsKey(name))
        {
            diagnostics.Error($"Capability '{name}' is not available in the current context (missing 'use' or 'with').");
            return ShardType.Unknown;
        }

        if (_symbols.Errors.TryGetValue(name, out var errDecl))
        {
            if (errDecl.Variants.Count > 0)
                diagnostics.Error($"Error family '{name}' cannot be instantiated directly; specify a variant.");
            return ShardType.ErrorType(name);
        }

        if (_symbols.Functions.ContainsKey(name) || _symbols.DataTypes.ContainsKey(name) || _symbols.Libraries.ContainsKey(name))
            return ShardType.Named(name);

        diagnostics.Error($"Unknown identifier '{name}'.");
        return ShardType.Unknown;
    }

    private ShardType AnalyzeImplRef(ImplRefExpr implRef, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        string displayKey = SymbolTable.ImplKey(implRef.ImplName, implRef.InterfaceType.Name);
        if (!TryGetImplementation(implRef.ImplName, implRef.InterfaceType.Name, out var implDecl) || implDecl is null)
        {
            diagnostics.Error($"Unknown implementation '{displayKey}'.");
            return ShardType.Named(implRef.InterfaceType.Name);
        }

        IReadOnlyList<ShardType>? resolvedArgs = null;
        var rawArgs = implRef.TypeArgs ?? implRef.InterfaceType.TypeArgs;
        Dictionary<string, ShardType>? typeMap = null;
        if (implDecl.TypeParams is { Count: > 0 } typeParams)
        {
            resolvedArgs = rawArgs.OfType<TypeRefArg>().Select(a => ShardType.FromTypeRef(a.Type, _symbols)).ToList();
            if (resolvedArgs.Count != typeParams.Count)
                diagnostics.Error($"Implementation '{displayKey}' expects {typeParams.Count} type argument(s), got {resolvedArgs.Count}.");
            else
            {
                GenericTypeSubstitution.ValidateConstraints(typeParams, resolvedArgs, _symbols, diagnostics, $"implementation '{displayKey}'");
                typeMap = GenericTypeSubstitution.BuildTypeMap(typeParams, resolvedArgs);
            }
        }

        CheckRequiredCapabilities(implDecl.UsesDependencies, scope, $"Implementation '{displayKey}'", diagnostics, typeMap);
        return ShardType.Impl(implRef.ImplName, implRef.InterfaceType.Name, isMutable: true, typeArgs: resolvedArgs);
    }

    private ShardType AnalyzeAnonImpl(AnonImplExpr anon, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (Implementations is null)
            return ShardType.Unknown;

        if (StatementAnalyzer.AnalyzeAnonymousImpl(anon.InterfaceType, anon.Members, scope, _symbols, Implementations, diagnostics) is null)
            return ShardType.Unknown;

        var resolvedArgs = anon.InterfaceType.TypeArgs
            .OfType<TypeRefArg>()
            .Select(a => ShardType.FromTypeRef(a.Type, _symbols))
            .ToList();
        return ShardType.Named(
            anon.InterfaceType.Name,
            isMutable: true,
            typeArgs: resolvedArgs.Count > 0 ? resolvedArgs : null);
    }

    private ShardType AnalyzeGenericRefExpr(GenericRefExpr gen, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var resolvedArgs = gen.TypeArgs.OfType<TypeRefArg>().Select(a => ShardType.FromTypeRef(a.Type, _symbols)).ToList();
        var capShard = ShardType.Named(gen.Name, typeArgs: resolvedArgs);
        string capKey = capShard.ToCapabilityKey();

        var entry = scope.Capabilities.FindProvider(capKey);
        if (entry is null
            && !scope.Capabilities.WasRevoked(capKey)
            && AmbientCapabilities.TryResolveSynthesizableGenericDataKey(capKey, _symbols))
        {
            scope.Capabilities.SeedAmbient(_symbols, capKey);
            entry = scope.Capabilities.FindProvider(capKey);
        }

        if (entry is not null)
        {
            entry.WasRead = true;
            if (AmbientCapabilities.EnumerateAmbientKeys(_symbols).Contains(entry.Key)
                || AmbientCapabilities.TryResolveSynthesizableGenericDataKey(entry.Key, _symbols))
            {
                (_symbols as SymbolTable)?.RecordUsedAmbientKey(entry.Key);
            }
            return ShardType.Named(gen.Name, isMutable: entry.IsMutable, typeArgs: resolvedArgs);
        }

        if (scope.Capabilities.WasRevoked(capKey))
            diagnostics.Error($"Capability '{capKey}' was revoked and is no longer available in this scope.");
        else if (_symbols.Interfaces.ContainsKey(gen.Name))
            diagnostics.Error($"Capability '{capKey}' is not available in the current context (missing 'use' or 'with').");
        else
            diagnostics.Error($"Unknown generic identifier '{gen.Name}'.");

        return ShardType.Unknown;
    }

    private ShardType AnalyzeAsExpr(AsExpr asExpr, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var sourceType = AnalyzeExpr(asExpr.Target, scope, diagnostics);
        string targetType = asExpr.TargetType.Name;
        TypeCompatibility.ValidateTypeRef(asExpr.TargetType, _symbols, diagnostics);

        if (!_symbols.IsKnownType(targetType))
        {
            diagnostics.Error($"Unknown target type '{targetType}' in 'as' cast.");
            return ShardType.Named(targetType);
        }

        if (sourceType is ShardType.ErrorUnionType)
            diagnostics.Error($"Cannot cast error union '{sourceType.DisplayName}' with 'as'; handle the error with 'or' first.");
        else if (sourceType is not ShardType.UnknownType && !sourceType.IsMutableType && asExpr.TargetType.IsMutable)
            diagnostics.Error($"Cannot cast read-only '{sourceType.DisplayName}' to mutable 'mut {targetType}' with 'as'.");
        else if (sourceType is not ShardType.UnknownType && !CanCastUp(sourceType, targetType))
            ReportInvalidCast(sourceType, targetType, diagnostics);

        return ShardType.FromTypeRef(asExpr.TargetType, _symbols);
    }

    private void ReportInvalidCast(ShardType sourceType, string targetType, IDiagnosticSink diagnostics)
    {
        if (sourceType is ShardType.NamedType sNamed
            && _symbols.Interfaces.ContainsKey(sNamed.Name)
            && _symbols.Interfaces.ContainsKey(targetType))
        {
            diagnostics.Error($"Interface downcast from '{sNamed.Name}' to '{targetType}' is forbidden.");
            return;
        }

        diagnostics.Error($"Cannot cast '{sourceType.DisplayName}' to '{targetType}' with 'as'.");
    }

    private ShardType AnalyzeIsExpr(IsExpr isExpr, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var sourceType = AnalyzeExpr(isExpr.Target, scope, diagnostics);
        if (sourceType is ShardType.ErrorUnionType)
            diagnostics.Error($"Cannot use 'is' directly on error union '{sourceType.DisplayName}'; handle the error with 'or' first.");

        if (isExpr.TypeOrNull is NullLiteralExpr)
            return ShardType.Named("bool");

        if (TryValidateErrorIsTarget(isExpr.TypeOrNull, sourceType, diagnostics))
            return ShardType.Named("bool");

        if (isExpr.TypeOrNull is IdentifierExpr typeId && _symbols.Interfaces.ContainsKey(typeId.Name))
        {
            diagnostics.Error($"Operator 'is' is forbidden for interfaces ('{typeId.Name}'); it is only allowed for 'data' types, errors, and 'null'.");
            return ShardType.Named("bool");
        }

        if (IsInterfaceOrImplType(sourceType))
            diagnostics.Error($"Operator 'is' cannot be used on interface type '{sourceType.DisplayName}'.");

        return ShardType.Named("bool");
    }

    private bool TryValidateErrorIsTarget(Expr typeOrNull, ShardType sourceType, IDiagnosticSink diagnostics)
    {
        if (typeOrNull is MemberAccessExpr { Target: IdentifierExpr errId } ma && _symbols.Errors.TryGetValue(errId.Name, out var errDecl))
        {
            if (errDecl.Variants.All(v => v.Name != ma.MemberName))
                diagnostics.Error($"Error type '{errId.Name}' does not contain variant '{ma.MemberName}'.");
            else
                ValidateErrorSourceCompatibility(sourceType, errId.Name, $"{errId.Name}.{ma.MemberName}", diagnostics);
            return true;
        }

        if (typeOrNull is IdentifierExpr typeId && _symbols.Errors.ContainsKey(typeId.Name))
        {
            ValidateErrorSourceCompatibility(sourceType, typeId.Name, typeId.Name, diagnostics);
            return true;
        }

        return false;
    }

    private static void ValidateErrorSourceCompatibility(
        ShardType sourceType,
        string expectedErrorName,
        string targetDisplay,
        IDiagnosticSink diagnostics)
    {
        bool compatible = sourceType switch
        {
            ShardType.UnknownType => true,
            ShardType.ErrorFamilyType ef => ef.Name == expectedErrorName,
            ShardType.ErrorVariantType ev => ev.ErrorName == expectedErrorName,
            _ => false
        };

        if (!compatible)
            diagnostics.Error($"Cannot check '{sourceType.DisplayName} is {targetDisplay}'.");
    }

    private ShardType AnalyzeMemberAccess(MemberAccessExpr ma, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (TryResolveErrorQualifier(ma.Target, scope, out var errDecl, out var errId))
            return AnalyzeErrorVariantValueAccess(errId!, errDecl!, ma.MemberName, diagnostics);

        var targetType = AnalyzeExpr(ma.Target, scope, diagnostics);
        if (targetType is ShardType.ErrorVariantType variant)
            return ResolveErrorVariantField(variant, ma.MemberName, diagnostics);

        if (TryResolveTargetTypeName(targetType, "contain member", ma.MemberName, diagnostics) is not string typeName)
            return ShardType.Unknown;

        if (scope.LookupTypeParam(typeName) is { Constraint: { } constraintRef })
            typeName = constraintRef.Name;

        var memberType = ResolveMemberAccessType(typeName, ma.MemberName, targetType.IsMutableType, diagnostics);
        if (targetType is ShardType.NamedType { TypeArgs: { Count: > 0 } targetArgs }
            && _symbols.DataTypes.TryGetValue(typeName, out var dataDecl)
            && dataDecl.TypeParams is { Count: > 0 } dataTypeParams)
        {
            var typeMap = GenericTypeSubstitution.BuildTypeMap(dataTypeParams, targetArgs);
            return GenericTypeSubstitution.Substitute(memberType, typeMap);
        }
        return memberType;
    }

    private ShardType AnalyzeErrorVariantValueAccess(
        IdentifierExpr errId,
        ErrorDecl errDecl,
        string variantName,
        IDiagnosticSink diagnostics)
    {
        (_symbols as SymbolTable)?.RecordExprType(errId, ShardType.ErrorType(errDecl.Name));
        var variant = errDecl.Variants.FirstOrDefault(v => v.Name == variantName);
        if (variant is null)
        {
            diagnostics.Error($"Error type '{errDecl.Name}' does not contain variant '{variantName}'.");
            return ShardType.Unknown;
        }

        if (variant.Fields.Count > 0)
            diagnostics.Error($"Error variant '{errDecl.Name}.{variantName}' requires {variant.Fields.Count} argument(s).");

        return ShardType.ErrorVariant(errDecl.Name, variantName);
    }

    private ShardType ResolveErrorVariantField(
        ShardType.ErrorVariantType variant,
        string fieldName,
        IDiagnosticSink diagnostics)
    {
        var field = _symbols.FindErrorVariantField(variant.ErrorName, variant.VariantName, fieldName);
        if (field is null)
        {
            diagnostics.Error($"Error variant '{variant.DisplayName}' does not contain field '{fieldName}'.");
            return ShardType.Unknown;
        }

        return ShardType.FromTypeRef(field.Type, _symbols);
    }

    private ShardType ResolveMemberAccessType(string typeName, string memberName, bool isTargetMutable, IDiagnosticSink diagnostics)
    {
        if (_symbols.FindField(typeName, memberName) is { } field)
        {
            var fieldType = ShardType.FromTypeRef(field.Type, _symbols);
            return isTargetMutable ? fieldType : fieldType.AsReadOnly();
        }

        if (_symbols.FindMethod(typeName, memberName) is { } method)
            return ShardType.FromTypeRef(method.ReturnType, _symbols);

        if (_symbols.ResolveMemberType(typeName, memberName) is { } legacyMember)
            return ShardType.FromExternalName(legacyMember);

        diagnostics.Error($"Type '{typeName}' does not contain member '{memberName}'.");
        return ShardType.Unknown;
    }

    private bool TryResolveStaticLibraryTarget(
        Expr target,
        SemanticScope scope,
        out LibraryDecl? library,
        out InterfaceDecl? unselectedLibInterface,
        out string displayName)
    {
        unselectedLibInterface = null;
        library = _symbols.ResolveStaticLibrary(target, scope.LookupSelectedLibrary);
        if (library is not null)
        {
            displayName = SymbolTable.LibraryKey(library);
            (_symbols as SymbolTable)?.RecordExprType(target, ShardType.Named(displayName));
            return true;
        }

        if (target is IdentifierExpr libIfaceId
            && _symbols.Interfaces.TryGetValue(libIfaceId.Name, out var iface)
            && iface.IsLibrary)
        {
            unselectedLibInterface = iface;
            displayName = iface.Name;
            (_symbols as SymbolTable)?.RecordExprType(libIfaceId, ShardType.Named(iface.Name));
            return true;
        }

        displayName = target switch
        {
            ImplRefExpr impl => SymbolTable.ImplKey(impl.ImplName, impl.InterfaceType.Name),
            IdentifierExpr id => id.Name,
            _ => target.ToString() ?? "unknown"
        };
        return false;
    }

    private ShardType AnalyzeStaticAccess(StaticAccessExpr sa, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (TryResolveStaticLibraryTarget(sa.Target, scope, out var lib, out var libIface, out string displayName))
        {
            if (lib is not null)
            {
                var (field, varDecl) = _symbols.FindLibraryField(lib, sa.MemberName);
                if (field is not null)
                    return ShardType.FromTypeRef(field.Type, _symbols);
                if (varDecl is not null)
                {
                    if (varDecl.ExplicitType is not null)
                        return ShardType.FromTypeRef(varDecl.ExplicitType, _symbols);
                    if (varDecl.Initializer is not null)
                        return _symbols.GetExprType(varDecl.Initializer) ?? AnalyzeExpr(varDecl.Initializer, scope, diagnostics);
                    return ShardType.Unknown;
                }

                if (_symbols.FindLibraryMethod(lib, sa.MemberName) is not null)
                    diagnostics.Error($"Method '{displayName}::{sa.MemberName}' must be called with '()'.");
                else
                    diagnostics.Error($"Library '{displayName}' does not have member '{sa.MemberName}'.");
                return ShardType.Unknown;
            }

            if (libIface is not null)
            {
                diagnostics.Error($"Cannot access '{sa.MemberName}' directly on library interface '{libIface.Name}'; use '<Lib>:{libIface.Name}::{sa.MemberName}' or 'select <Lib>:{libIface.Name}'.");
                return ShardType.Unknown;
            }
        }

        if (sa.Target is ImplRefExpr)
        {
            diagnostics.Error($"Unknown library '{displayName}'.");
            return ShardType.Unknown;
        }

        AnalyzeExpr(sa.Target, scope, diagnostics);
        return ShardType.Unknown;
    }

    private ShardType AnalyzeTypedObjectInit(TypedObjectInitExpr init, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (init.TypeTarget is IdentifierExpr dataId && _symbols.DataTypes.TryGetValue(dataId.Name, out var dataDecl))
        {
            (_symbols as SymbolTable)?.RecordExprType(dataId, ShardType.Named(dataId.Name, isMutable: true));
            ValidateObjectInitFields(dataDecl, init.Fields, scope, diagnostics);
            return ShardType.Named(dataId.Name, isMutable: true);
        }

        if (init.TypeTarget is GenericRefExpr gen && _symbols.DataTypes.TryGetValue(gen.Name, out var genDataDecl))
        {
            var resolvedArgs = gen.TypeArgs.OfType<TypeRefArg>().Select(a => ShardType.FromTypeRef(a.Type, _symbols)).ToList();
            Dictionary<string, ShardType>? typeMap = null;
            if (genDataDecl.TypeParams is { Count: > 0 } dataTypeParams)
            {
                if (resolvedArgs.Count != dataTypeParams.Count)
                    diagnostics.Error($"Data type '{gen.Name}' expects {dataTypeParams.Count} type argument(s), got {resolvedArgs.Count}.");
                else
                    GenericTypeSubstitution.ValidateConstraints(dataTypeParams, resolvedArgs, _symbols, diagnostics, $"data type '{gen.Name}'");
                typeMap = GenericTypeSubstitution.BuildTypeMap(dataTypeParams, resolvedArgs);
            }
            ValidateObjectInitFields(genDataDecl, init.Fields, scope, diagnostics, typeMap);
            return ShardType.Named(gen.Name, isMutable: true, typeArgs: resolvedArgs);
        }

        foreach (var (_, val) in init.Fields)
            AnalyzeExpr(val, scope, diagnostics);

        return init.TypeTarget is GenericRefExpr genFallback ? ShardType.Named(genFallback.Name, isMutable: true) : ShardType.Unknown;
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
                AnalyzeExpr(valExpr, scope, diagnostics);
                diagnostics.Error($"Data type '{dataDecl.Name}' does not contain field '{fieldName}'.");
                continue;
            }

            var expected = ShardType.FromTypeRef(declField.Type, _symbols);
            if (typeMap is { Count: > 0 })
                expected = GenericTypeSubstitution.Substitute(expected, typeMap);
            var valType = AnalyzeExprWithExpected(valExpr, expected, scope, diagnostics);
            if (!TypeCompatibility.IsAssignable(valType, expected, _symbols))
                diagnostics.Error($"Field '{fieldName}' of '{dataDecl.Name}' expects '{expected.DisplayName}', got '{valType.DisplayName}'.");
        }

        foreach (var declField in dataDecl.Fields)
        {
            if (declField.Initializer is null && !declField.Type.IsNullable && !providedFields.Contains(declField.Name))
                diagnostics.Error($"Required field '{declField.Name}' of data type '{dataDecl.Name}' must be initialized.");
        }
    }

    private ShardType AnalyzeCall(CallExpr call, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (!call.Arguments.Any(a => a is LambdaExpr))
        {
            var eagerArgTypes = call.Arguments.Select(a => AnalyzeExpr(a, scope, diagnostics)).ToList();
            return DispatchCall(call, eagerArgTypes, scope, diagnostics);
        }

        return AnalyzeCallWithLambdas(call, scope, diagnostics);
    }

    private ShardType DispatchCall(CallExpr call, List<ShardType> argTypes, SemanticScope scope, IDiagnosticSink diagnostics) =>
        call.Callee switch
        {
            IdentifierExpr { Name: "panic" } fnId when IsBuiltinPanic(fnId.Name, scope) => AnalyzePanicCall(call.Arguments, argTypes, diagnostics),
            IdentifierExpr fnId => AnalyzeIdentifierCall(fnId, call, call.Arguments, argTypes, scope, diagnostics),
            GenericRefExpr genRef => AnalyzeGenericFunctionCall(genRef, call, call.Arguments, argTypes, scope, diagnostics),
            MemberAccessExpr ma => AnalyzeMemberCall(ma, call.Arguments, argTypes, scope, diagnostics),
            StaticAccessExpr sa => AnalyzeStaticCall(sa, call.Arguments, argTypes, scope, diagnostics),
            ImplRefExpr implRef => AnalyzeImplCall(implRef, call.Arguments, argTypes, scope, diagnostics),
            _ => AnalyzeFallbackCall(call.Callee, call.Arguments, argTypes, scope, diagnostics)
        };

    private ShardType AnalyzeCallWithLambdas(CallExpr call, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        ResolveCallSignatureForLambdas(call, scope, diagnostics, out var parameters, out var typeParams, out var preTypeMap);

        var argTypes = new ShardType[call.Arguments.Count];
        for (int i = 0; i < call.Arguments.Count; i++)
        {
            if (call.Arguments[i] is not LambdaExpr)
                argTypes[i] = AnalyzeExpr(call.Arguments[i], scope, diagnostics);
        }

        Dictionary<string, ShardType>? inferredMap = preTypeMap is not null ? new(preTypeMap) : null;
        if (typeParams is { Count: > 0 } && parameters is not null)
        {
            var nonLambdaParams = new List<Parameter>();
            var nonLambdaArgs = new List<ShardType>();
            for (int i = 0; i < Math.Min(parameters.Count, call.Arguments.Count); i++)
            {
                if (call.Arguments[i] is not LambdaExpr)
                {
                    nonLambdaParams.Add(parameters[i]);
                    nonLambdaArgs.Add(argTypes[i]);
                }
            }
            var partial = GenericTypeSubstitution.InferTypeArgs(typeParams, nonLambdaParams, nonLambdaArgs);
            inferredMap ??= new Dictionary<string, ShardType>();
            foreach (var (k, v) in partial)
                inferredMap.TryAdd(k, v);
        }

        var unresolvedSet = typeParams?.Select(t => t.Name).Where(n => inferredMap is null || !inferredMap.ContainsKey(n)).ToHashSet();
        for (int i = 0; i < call.Arguments.Count; i++)
        {
            if (call.Arguments[i] is not LambdaExpr)
                continue;

            ShardType? expectedParam = null;
            if (parameters is not null && i < parameters.Count)
            {
                expectedParam = ShardType.FromTypeRef(parameters[i].Type, _symbols);
                if (inferredMap is { Count: > 0 })
                    expectedParam = GenericTypeSubstitution.Substitute(expectedParam, inferredMap);
                if (unresolvedSet is { Count: > 0 })
                    expectedParam = ReplaceUnresolvedWithUnknown(expectedParam, unresolvedSet);
            }
            argTypes[i] = AnalyzeExprWithExpected(call.Arguments[i], expectedParam, scope, diagnostics);
        }

        return DispatchCall(call, [.. argTypes], scope, diagnostics);
    }

    private void ResolveCallSignatureForLambdas(
        CallExpr call,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        out IReadOnlyList<Parameter>? parameters,
        out IReadOnlyList<TypeParameter>? typeParams,
        out Dictionary<string, ShardType>? preTypeMap)
    {
        parameters = null;
        typeParams = null;
        preTypeMap = null;

        switch (call.Callee)
        {
            case IdentifierExpr fnId:
            {
                var fnDecl = scope.Methods.GetValueOrDefault(fnId.Name) ?? _symbols.Functions.GetValueOrDefault(fnId.Name);
                if (fnDecl is not null)
                {
                    parameters = fnDecl.Parameters;
                    typeParams = fnDecl.TypeParams;
                }
                else if (scope.LookupLocalShardType(fnId.Name) is ShardType.FunctionType fnType)
                {
                    parameters = fnType.ParamTypes.Select((t, idx) => new Parameter(TypeRefFromShardType(t), $"p{idx}")).ToList();
                }
                break;
            }
            case GenericRefExpr genRef:
            {
                var fnDecl = scope.Methods.GetValueOrDefault(genRef.Name) ?? _symbols.Functions.GetValueOrDefault(genRef.Name);
                if (fnDecl is not null)
                {
                    parameters = fnDecl.Parameters;
                    typeParams = fnDecl.TypeParams;
                    if (typeParams is { Count: > 0 })
                    {
                        var explicitArgs = genRef.TypeArgs.OfType<TypeRefArg>().Select(a => ShardType.FromTypeRef(a.Type, _symbols)).ToList();
                        preTypeMap = GenericTypeSubstitution.BuildTypeMap(typeParams, explicitArgs);
                    }
                }
                break;
            }
            case MemberAccessExpr ma when !TryResolveErrorQualifier(ma.Target, scope, out _, out _):
            {
                var targetType = AnalyzeExpr(ma.Target, scope, diagnostics);
                if (targetType.ToSymbolName() is string rawTypeName)
                {
                    var (typeName, effectiveTarget) = ResolveEffectiveTarget(targetType, rawTypeName, scope, _symbols);
                    var method = _symbols.FindMethod(typeName, ma.MemberName);
                    if (method is not null)
                    {
                        parameters = method.Parameters;
                        typeParams = method.TypeParams;
                        preTypeMap = GenericTypeSubstitution.BuildMemberTypeMap(effectiveTarget, _symbols, method.Name);
                    }
                    else if (_symbols.FindField(typeName, ma.MemberName) is { } field)
                    {
                        var fType = ShardType.FromTypeRef(field.Type, _symbols);
                        var memberMap = GenericTypeSubstitution.BuildMemberTypeMap(effectiveTarget, _symbols);
                        if (memberMap is not null)
                            fType = GenericTypeSubstitution.Substitute(fType, memberMap);
                        if (fType is ShardType.FunctionType fnFieldType)
                            parameters = fnFieldType.ParamTypes.Select((t, idx) => new Parameter(TypeRefFromShardType(t), $"p{idx}")).ToList();
                    }
                }
                break;
            }
            case StaticAccessExpr sa:
            {
                FunctionDecl? method = null;
                if (TryResolveStaticLibraryTarget(sa.Target, scope, out var lib, out var libIface, out _))
                {
                    if (lib is not null)
                        method = _symbols.FindLibraryMethod(lib, sa.MemberName);
                    else if (libIface is not null)
                        method = _symbols.FindMethod(libIface.Name, sa.MemberName);
                }
                if (method is not null)
                {
                    parameters = method.Parameters;
                    typeParams = method.TypeParams;
                    if (typeParams is { Count: > 0 } && sa.TypeArgs is { Count: > 0 })
                    {
                        var explicitArgs = sa.TypeArgs.OfType<TypeRefArg>().Select(a => ShardType.FromTypeRef(a.Type, _symbols)).ToList();
                        preTypeMap = GenericTypeSubstitution.BuildTypeMap(typeParams, explicitArgs);
                    }
                }
                break;
            }
            case ImplRefExpr implRef when TryGetImplementation(implRef.ImplName, implRef.InterfaceType.Name, out var implDecl) && implDecl is not null:
            {
                parameters = implDecl.ConstructorParams;
                typeParams = implDecl.TypeParams;
                var rawArgs = implRef.TypeArgs ?? implRef.InterfaceType.TypeArgs;
                if (typeParams is { Count: > 0 } && rawArgs.Count > 0)
                {
                    var explicitArgs = rawArgs.OfType<TypeRefArg>().Select(a => ShardType.FromTypeRef(a.Type, _symbols)).ToList();
                    preTypeMap = GenericTypeSubstitution.BuildTypeMap(typeParams, explicitArgs);
                }
                break;
            }
        }
    }

    private static ShardType ReplaceUnresolvedWithUnknown(ShardType type, HashSet<string> unresolvedNames) => type switch
    {
        ShardType.NamedType n when unresolvedNames.Contains(n.Name) => ShardType.Unknown,
        ShardType.NamedType { TypeArgs: { Count: > 0 } args } n
            => n with { TypeArgs = args.Select(a => ReplaceUnresolvedWithUnknown(a, unresolvedNames)).ToList() },
        ShardType.FunctionType f
            => f with
            {
                ParamTypes = f.ParamTypes.Select(p => ReplaceUnresolvedWithUnknown(p, unresolvedNames)).ToList(),
                ReturnType = ReplaceUnresolvedWithUnknown(f.ReturnType, unresolvedNames)
            },
        ShardType.ErrorUnionType u
            => u with { ValueType = ReplaceUnresolvedWithUnknown(u.ValueType, unresolvedNames) },
        _ => type
    };

    internal static TypeRef TypeRefFromShardType(ShardType type) => type switch
    {
        ShardType.VoidType => new TypeRef("void", []),
        ShardType.NamedType n => new TypeRef(
            n.Name,
            n.TypeArgs?.Select(a => (TypeArg)new TypeRefArg(TypeRefFromShardType(a))).ToList() ?? [],
            n.IsNullable,
            n.IsMutable),
        ShardType.ImplType i => new TypeRef(
            SymbolTable.ImplKey(i.ImplName, i.InterfaceName),
            i.TypeArgs?.Select(a => (TypeArg)new TypeRefArg(TypeRefFromShardType(a))).ToList() ?? [],
            i.IsNullable,
            i.IsMutable),
        ShardType.ErrorFamilyType e => new TypeRef(e.Name, []),
        ShardType.ErrorUnionType u => TypeRefFromShardType(u.ValueType) with { ErrorType = new TypeRef(u.ErrorTypeName, []) },
        ShardType.FunctionType f => TypeRef.Function(
            f.ParamTypes.Select(TypeRefFromShardType).ToList(),
            TypeRefFromShardType(f.ReturnType),
            f.IsNullable),
        _ => new TypeRef("unknown", [])
    };

    private bool IsBuiltinPanic(string name, SemanticScope scope) =>
        scope.LookupLocalShardType(name) is null
        && !scope.Methods.ContainsKey(name)
        && !_symbols.Functions.ContainsKey(name);

    private static ShardType AnalyzePanicCall(
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        IDiagnosticSink diagnostics)
    {
        if (arguments.Count != 1)
        {
            diagnostics.Error($"Built-in 'panic' expects 1 argument, got {arguments.Count}.");
            return ShardType.Never;
        }

        if (argTypes[0] is ShardType.VoidType or ShardType.ErrorUnionType)
            diagnostics.Error($"Cannot pass '{argTypes[0].DisplayName}' to 'panic'.");

        return ShardType.Never;
    }

    private ShardType AnalyzeIdentifierCall(
        IdentifierExpr fnId,
        CallExpr call,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var fnDecl = scope.Methods.GetValueOrDefault(fnId.Name) ?? _symbols.Functions.GetValueOrDefault(fnId.Name);
        if (fnDecl is not null)
        {
            if (scope.Methods.ContainsKey(fnId.Name) && scope.IsInsideImpl && !scope.IsInsideMutableMethod && fnDecl.IsMutable)
                diagnostics.Error($"Cannot call 'mut fun {fnDecl.Name}' from non-mut method.");

            Dictionary<string, ShardType>? typeMap = null;
            if (fnDecl.TypeParams is { Count: > 0 } fnTypeParams)
            {
                typeMap = GenericTypeSubstitution.InferTypeArgs(fnTypeParams, fnDecl.Parameters, argTypes);
                if (typeMap.Count < fnTypeParams.Count)
                    diagnostics.Error($"Could not infer type arguments for function '{fnDecl.Name}'.");
                else
                {
                    var inferredList = fnTypeParams.Select(p => typeMap[p.Name]).ToList();
                    GenericTypeSubstitution.ValidateConstraints(fnTypeParams, inferredList, _symbols, diagnostics, $"function '{fnDecl.Name}'");
                    (_symbols as SymbolTable)?.RecordCallTypeArgs(call, inferredList);
                }
            }

            CheckRequiredCapabilities(fnDecl.WithCapabilities, scope, $"Function '{fnDecl.Name}'", diagnostics, typeMap);
            ReturnValidator.ValidateArguments($"function '{fnDecl.Name}'", fnDecl.Parameters, arguments, argTypes, _symbols, diagnostics, typeMap);
            var retType = ShardType.FromTypeRef(fnDecl.ReturnType, _symbols);
            return typeMap is not null ? GenericTypeSubstitution.Substitute(retType, typeMap) : retType;
        }

        var idType = AnalyzeIdentifier(fnId, scope, diagnostics);
        if (idType is ShardType.FunctionType fnType)
        {
            if (fnType.IsNullable)
            {
                diagnostics.Error($"Cannot call nullable function '{fnId.Name}' directly; check for null or unwrap with '?:' first.");
                return ShardType.Unknown;
            }
            ValidateFunctionTypeCall($"function '{fnId.Name}'", fnType, arguments, argTypes, diagnostics);
            return fnType.ReturnType;
        }

        if (idType is not ShardType.UnknownType)
            diagnostics.Error($"Expression '{fnId.Name}' of type '{idType.DisplayName}' is not callable.");

        return ShardType.Unknown;
    }

    private void ValidateFunctionTypeCall(
        string targetDisplay,
        ShardType.FunctionType fnType,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        IDiagnosticSink diagnostics)
    {
        if (arguments.Count != fnType.ParamTypes.Count)
        {
            diagnostics.Error($"{targetDisplay} expects {fnType.ParamTypes.Count} argument(s), got {arguments.Count}.");
            return;
        }

        for (int i = 0; i < fnType.ParamTypes.Count; i++)
        {
            if (!TypeCompatibility.IsAssignable(argTypes[i], fnType.ParamTypes[i], _symbols))
                diagnostics.Error($"Argument {i + 1} of {targetDisplay} expects '{fnType.ParamTypes[i].DisplayName}', got '{argTypes[i].DisplayName}'.");
        }
    }

    private ShardType AnalyzeGenericFunctionCall(
        GenericRefExpr genRef,
        CallExpr call,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var fnDecl = scope.Methods.GetValueOrDefault(genRef.Name) ?? _symbols.Functions.GetValueOrDefault(genRef.Name);
        if (fnDecl is null)
        {
            diagnostics.Error($"Unknown generic function '{genRef.Name}'.");
            return ShardType.Unknown;
        }

        if (scope.Methods.ContainsKey(genRef.Name) && scope.IsInsideImpl && !scope.IsInsideMutableMethod && fnDecl.IsMutable)
            diagnostics.Error($"Cannot call 'mut fun {fnDecl.Name}' from non-mut method.");

        Dictionary<string, ShardType>? typeMap = null;
        if (fnDecl.TypeParams is { Count: > 0 } fnTypeParams)
        {
            var resolvedArgs = genRef.TypeArgs.OfType<TypeRefArg>().Select(a => ShardType.FromTypeRef(a.Type, _symbols)).ToList();
            if (resolvedArgs.Count != fnTypeParams.Count)
                diagnostics.Error($"Function '{fnDecl.Name}' expects {fnTypeParams.Count} type argument(s), got {resolvedArgs.Count}.");
            else
            {
                GenericTypeSubstitution.ValidateConstraints(fnTypeParams, resolvedArgs, _symbols, diagnostics, $"function '{fnDecl.Name}'");
                (_symbols as SymbolTable)?.RecordCallTypeArgs(call, resolvedArgs);
            }
            typeMap = GenericTypeSubstitution.BuildTypeMap(fnTypeParams, resolvedArgs);
        }
        else
        {
            diagnostics.Error($"Function '{fnDecl.Name}' is not generic and cannot accept type arguments.");
        }

        CheckRequiredCapabilities(fnDecl.WithCapabilities, scope, $"Function '{fnDecl.Name}'", diagnostics, typeMap);
        ReturnValidator.ValidateArguments($"function '{fnDecl.Name}'", fnDecl.Parameters, arguments, argTypes, _symbols, diagnostics, typeMap);
        var retType = ShardType.FromTypeRef(fnDecl.ReturnType, _symbols);
        return typeMap is not null ? GenericTypeSubstitution.Substitute(retType, typeMap) : retType;
    }

    private ShardType AnalyzeMemberCall(
        MemberAccessExpr ma,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        if (TryResolveErrorQualifier(ma.Target, scope, out var errDecl, out var errId))
            return AnalyzeErrorVariantCall(ma, errId!, errDecl!, arguments, argTypes, diagnostics);

        var targetType = AnalyzeExpr(ma.Target, scope, diagnostics);
        if (TryResolveTargetTypeName(targetType, "have method", ma.MemberName, diagnostics) is not string typeName)
            return ShardType.Unknown;

        var (effectiveTypeName, effectiveTarget) = ResolveEffectiveTarget(targetType, typeName, scope, _symbols);
        var method = _symbols.FindMethod(effectiveTypeName, ma.MemberName);
        var typeMap = GenericTypeSubstitution.BuildMemberTypeMap(effectiveTarget, _symbols, ma.MemberName);
        if (method is null)
        {
            if (_symbols.FindField(effectiveTypeName, ma.MemberName) is { } field)
            {
                var fieldType = ShardType.FromTypeRef(field.Type, _symbols);
                if (typeMap is not null)
                    fieldType = GenericTypeSubstitution.Substitute(fieldType, typeMap);
                if (fieldType is ShardType.FunctionType fnFieldType)
                {
                    if (fnFieldType.IsNullable)
                    {
                        diagnostics.Error($"Cannot call nullable function field '{ma.MemberName}' directly.");
                        return ShardType.Unknown;
                    }
                    ValidateFunctionTypeCall($"field '{ma.MemberName}'", fnFieldType, arguments, argTypes, diagnostics);
                    return fnFieldType.ReturnType;
                }
            }
            diagnostics.Error($"Type '{effectiveTypeName}' does not have method '{ma.MemberName}'.");
            return ShardType.Unknown;
        }

        if (method.IsMutable && !targetType.IsMutableType)
            diagnostics.Error($"Cannot call 'mut fun {ma.MemberName}' on read-only '{targetType.DisplayName}'.");

        CheckRequiredCapabilities(method.WithCapabilities, scope, $"Method '{ma.MemberName}'", diagnostics, typeMap);
        ReturnValidator.ValidateArguments($"method '{ma.MemberName}'", method.Parameters, arguments, argTypes, _symbols, diagnostics, typeMap);
        var retType = ShardType.FromTypeRef(method.ReturnType, _symbols);
        return typeMap is not null ? GenericTypeSubstitution.Substitute(retType, typeMap) : retType;
    }

    internal static (string TypeName, ShardType EffectiveTarget) ResolveEffectiveTarget(
        ShardType targetType,
        string typeName,
        SemanticScope scope,
        ISymbolTable symbols)
    {
        if (scope.LookupTypeParam(typeName) is { Constraint: { } constraintRef })
            return (constraintRef.Name, ShardType.FromTypeRef(constraintRef, symbols));
        return (typeName, targetType);
    }

    private ShardType AnalyzeErrorVariantCall(
        MemberAccessExpr ma,
        IdentifierExpr errId,
        ErrorDecl errDecl,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        IDiagnosticSink diagnostics)
    {
        (_symbols as SymbolTable)?.RecordExprType(errId, ShardType.ErrorType(errDecl.Name));
        var variant = errDecl.Variants.FirstOrDefault(v => v.Name == ma.MemberName);
        if (variant is null)
        {
            diagnostics.Error($"Error type '{errDecl.Name}' does not contain variant '{ma.MemberName}'.");
            return ShardType.Unknown;
        }

        if (variant.Fields.Count == 0)
            diagnostics.Error($"Error variant '{errDecl.Name}.{ma.MemberName}' takes no fields and cannot be called.");
        else
            ReturnValidator.ValidateArguments($"error variant '{errDecl.Name}.{ma.MemberName}'", variant.Fields, arguments, argTypes, _symbols, diagnostics);

        var result = ShardType.ErrorVariant(errDecl.Name, ma.MemberName);
        (_symbols as SymbolTable)?.RecordExprType(ma, result);
        return result;
    }

    private ShardType AnalyzeStaticCall(
        StaticAccessExpr sa,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        if (TryResolveStaticLibraryTarget(sa.Target, scope, out var lib, out var libIface, out string displayName))
        {
            FunctionDecl? method = null;
            if (lib is not null)
            {
                method = _symbols.FindLibraryMethod(lib, sa.MemberName);
            }
            else if (libIface is not null)
            {
                if (libIface.Name != "RawArrays")
                {
                    diagnostics.Error($"Cannot call method '{sa.MemberName}' directly on library interface '{libIface.Name}'; call a concrete '<Lib>:{libIface.Name}' or use 'select <Lib>:{libIface.Name}'.");
                    return ShardType.Unknown;
                }
                method = _symbols.FindMethod(libIface.Name, sa.MemberName);
            }

            if (method is not null)
                return ValidateAndResolveStaticMethod(sa, displayName, method, arguments, argTypes, scope, diagnostics);

            diagnostics.Error($"Library '{displayName}' does not have method '{sa.MemberName}'.");
            return ShardType.Unknown;
        }

        if (sa.Target is ImplRefExpr)
        {
            diagnostics.Error($"Unknown library '{displayName}'.");
            return ShardType.Unknown;
        }

        AnalyzeExpr(sa.Target, scope, diagnostics);
        return ShardType.Unknown;
    }

    private ShardType ValidateAndResolveStaticMethod(
        StaticAccessExpr sa,
        string libName,
        FunctionDecl method,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        Dictionary<string, ShardType>? typeMap = null;
        if (method.TypeParams is { Count: > 0 } typeParams)
        {
            if (sa.TypeArgs is { Count: > 0 } explicitArgs)
            {
                var resolvedArgs = explicitArgs.OfType<TypeRefArg>().Select(a => ShardType.FromTypeRef(a.Type, _symbols)).ToList();
                if (resolvedArgs.Count != typeParams.Count)
                    diagnostics.Error($"Method '{libName}::{sa.MemberName}' expects {typeParams.Count} type argument(s), got {resolvedArgs.Count}.");
                else
                    GenericTypeSubstitution.ValidateConstraints(typeParams, resolvedArgs, _symbols, diagnostics, $"method '{libName}::{sa.MemberName}'");
                typeMap = GenericTypeSubstitution.BuildTypeMap(typeParams, resolvedArgs);
                (_symbols as SymbolTable)?.RecordStaticCallTypeArgs(sa, resolvedArgs);
            }
            else
            {
                typeMap = GenericTypeSubstitution.InferTypeArgs(typeParams, method.Parameters, argTypes);
                if (typeMap.Count < typeParams.Count)
                    diagnostics.Error($"Could not infer type arguments for '{libName}::{sa.MemberName}'; specify them explicitly.");
                else
                {
                    var inferredList = typeParams.Select(p => typeMap[p.Name]).ToList();
                    GenericTypeSubstitution.ValidateConstraints(typeParams, inferredList, _symbols, diagnostics, $"method '{libName}::{sa.MemberName}'");
                    (_symbols as SymbolTable)?.RecordStaticCallTypeArgs(sa, inferredList);
                }
            }
        }

        CheckRequiredCapabilities(method.WithCapabilities, scope, $"Method '{libName}::{sa.MemberName}'", diagnostics, typeMap);
        ReturnValidator.ValidateArguments($"method '{libName}::{sa.MemberName}'", method.Parameters, arguments, argTypes, _symbols, diagnostics, typeMap);
        var retType = ShardType.FromTypeRef(method.ReturnType, _symbols);
        return typeMap is not null ? GenericTypeSubstitution.Substitute(retType, typeMap) : retType;
    }

    private ShardType AnalyzeImplCall(
        ImplRefExpr implRef,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var implType = AnalyzeImplRef(implRef, scope, diagnostics);
        if (TryGetImplementation(implRef.ImplName, implRef.InterfaceType.Name, out var implDecl) && implDecl is not null)
        {
            Dictionary<string, ShardType>? typeMap = null;
            if (implDecl.TypeParams is { Count: > 0 } typeParams && implType is ShardType.ImplType { TypeArgs: { Count: > 0 } resolvedArgs })
                typeMap = GenericTypeSubstitution.BuildTypeMap(typeParams, resolvedArgs);

            string key = SymbolTable.ImplKey(implRef.ImplName, implRef.InterfaceType.Name);
            ReturnValidator.ValidateArguments($"implementation '{key}'", implDecl.ConstructorParams, arguments, argTypes, _symbols, diagnostics, typeMap);
        }

        return implType;
    }

    private bool TryResolveErrorQualifier(
        Expr target,
        SemanticScope scope,
        out ErrorDecl? errDecl,
        out IdentifierExpr? errId)
    {
        errDecl = null;
        errId = target as IdentifierExpr;
        return errId is not null
            && scope.LookupLocalShardType(errId.Name) is null
            && _symbols.Errors.TryGetValue(errId.Name, out errDecl);
    }

    private static string? TryResolveTargetTypeName(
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

    private ShardType AnalyzeFallbackCall(
        Expr callee,
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<ShardType> argTypes,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var calleeType = AnalyzeExpr(callee, scope, diagnostics);
        if (calleeType is ShardType.FunctionType fnType)
        {
            if (fnType.IsNullable)
            {
                diagnostics.Error("Cannot call nullable function expression directly.");
                return ShardType.Unknown;
            }
            ValidateFunctionTypeCall("function expression", fnType, arguments, argTypes, diagnostics);
            return fnType.ReturnType;
        }

        if (calleeType is not ShardType.UnknownType)
            diagnostics.Error($"Expression of type '{calleeType.DisplayName}' is not callable.");

        return ShardType.Unknown;
    }

    private ShardType AnalyzeIndex(IndexExpr idx, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var targetType = AnalyzeExpr(idx.Target, scope, diagnostics);
        var indexType = AnalyzeExpr(idx.Index, scope, diagnostics);
        RejectErrorUnionOrNullable(targetType, "indexing", diagnostics);
        RejectErrorUnionOrNullable(indexType, "index", diagnostics);

        if (targetType.AsNonNullable() is ShardType.UnknownType)
            return ShardType.Unknown;

        if (targetType.AsNonNullable() is ShardType.NamedType { Name: "RawArray", TypeArgs: [var elemType] })
            return elemType;

        if (targetType.AsNonNullable().ToSymbolName() is not string rawTypeName)
        {
            diagnostics.Error($"Type '{targetType.DisplayName}' does not support indexing.");
            return ShardType.Unknown;
        }

        var (typeName, effectiveTarget) = ResolveEffectiveTarget(targetType, rawTypeName, scope, _symbols);
        var getMethod = _symbols.FindMethod(typeName, "get");
        if (getMethod is null)
        {
            diagnostics.Error($"Type '{targetType.DisplayName}' does not support indexing (missing 'get' method).");
            return ShardType.Unknown;
        }

        var typeMap = GenericTypeSubstitution.BuildMemberTypeMap(effectiveTarget, _symbols, "get");
        if (getMethod.Parameters.Count != 1)
        {
            diagnostics.Error($"Indexer 'get' on '{typeName}' must take exactly 1 parameter.");
            return ShardType.Unknown;
        }

        var expectedKey = ShardType.FromTypeRef(getMethod.Parameters[0].Type, _symbols);
        if (typeMap is not null)
            expectedKey = GenericTypeSubstitution.Substitute(expectedKey, typeMap);
        if (indexType is not ShardType.UnknownType && !TypeCompatibility.IsAssignable(indexType, expectedKey, _symbols))
            diagnostics.Error($"Index of '{typeName}' expects '{expectedKey.DisplayName}', got '{indexType.DisplayName}'.");

        if (getMethod.IsMutable && !targetType.IsMutableType)
            diagnostics.Error($"Cannot index read-only '{targetType.DisplayName}' (method 'get' is 'mut').");

        CheckRequiredCapabilities(getMethod.WithCapabilities, scope, $"Indexer '{typeName}[...]'", diagnostics, typeMap);
        var retType = ShardType.FromTypeRef(getMethod.ReturnType, _symbols);
        return typeMap is not null ? GenericTypeSubstitution.Substitute(retType, typeMap) : retType;
    }

    private ShardType AnalyzeLambda(LambdaExpr lambda, SemanticScope scope, IDiagnosticSink diagnostics) =>
        AnalyzeLambdaWithExpected(lambda, null, scope, diagnostics);

    private ShardType AnalyzeLambdaWithExpected(
        LambdaExpr lambda,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var expectedFn = expectedType?.AsNonNullable() as ShardType.FunctionType;
        if (expectedFn is not null && lambda.Parameters.Count != expectedFn.ParamTypes.Count)
        {
            diagnostics.Error($"Lambda expects {expectedFn.ParamTypes.Count} parameter(s), got {lambda.Parameters.Count}.");
        }

        var paramTypes = new List<ShardType>(lambda.Parameters.Count);
        var lambdaScope = scope.CreateChild();
        for (int i = 0; i < lambda.Parameters.Count; i++)
        {
            ShardType paramType = ShardType.Unknown;
            var explicitParamRef = lambda.ParameterTypes is not null && i < lambda.ParameterTypes.Count
                ? lambda.ParameterTypes[i]
                : null;
            if (explicitParamRef is not null)
            {
                TypeCompatibility.ValidateTypeRef(explicitParamRef, _symbols, diagnostics);
                paramType = ShardType.FromTypeRef(explicitParamRef, _symbols);
            }
            else if (expectedFn is not null && i < expectedFn.ParamTypes.Count)
            {
                paramType = expectedFn.ParamTypes[i];
            }
            else
            {
                diagnostics.Error($"Cannot infer type for lambda parameter '{lambda.Parameters[i]}'; specify parameter types or a target function type.");
            }

            paramTypes.Add(paramType);
            lambdaScope.SetLocal(lambda.Parameters[i], paramType);
        }

        var expectedReturn = expectedFn?.ReturnType;
        if (expectedReturn is ShardType.UnknownType)
            expectedReturn = null;
        lambdaScope.CurrentFunctionReturnType = expectedReturn;
        lambdaScope.ErrorVarType = null;

        ShardType? inferredReturn = null;
        for (int i = 0; i < lambda.Body.Count; i++)
        {
            var stmt = lambda.Body[i];
            bool isLast = i == lambda.Body.Count - 1;
            if (isLast && stmt is ExprStmt lastExprStmt && expectedReturn is not ShardType.VoidType)
            {
                inferredReturn = AnalyzeExprWithExpected(lastExprStmt.Expression, expectedReturn, lambdaScope, diagnostics);
                if (expectedReturn is not null && !TypeCompatibility.IsReturnCompatible(inferredReturn, expectedReturn, _symbols))
                    diagnostics.Error($"Cannot return value of type '{inferredReturn.DisplayName}' from lambda returning '{expectedReturn.DisplayName}'.");
            }
            else
            {
                Statements?.AnalyzeStatement(stmt, lambdaScope, diagnostics);
            }
        }

        if (expectedReturn is not null
            && expectedReturn is not ShardType.VoidType
            && expectedReturn is not ShardType.ErrorUnionType { ValueType: ShardType.VoidType }
            && inferredReturn is null
            && (lambda.Body.Count == 0 || !FlowNarrowing.AlwaysExits(lambda.Body[^1], _symbols)))
        {
            diagnostics.Error($"Lambda returning '{expectedReturn.DisplayName}' must return a value.");
        }

        var resolvedReturn = expectedReturn ?? inferredReturn ?? InferLambdaReturnFromReturns(lambda.Body) ?? ShardType.Void;
        return new ShardType.FunctionType(paramTypes, resolvedReturn);
    }

    private ShardType? InferLambdaReturnFromReturns(IReadOnlyList<Stmt> body)
    {
        foreach (var stmt in body)
        {
            if (stmt is ReturnStmt ret)
            {
                if (ret.Value is null) return ShardType.Void;
                if (_symbols.GetExprType(ret.Value) is { } retType && retType is not ShardType.UnknownType)
                    return retType;
            }
        }
        return null;
    }

    private ShardType AnalyzeUnary(UnaryExpr un, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var opType = AnalyzeExpr(un.Operand, scope, diagnostics);
        RejectErrorUnionOrNullable(opType, $"unary '{un.Operator}'", diagnostics);
        return un.Operator == "!" ? ShardType.Named("bool") : opType;
    }

    private ShardType AnalyzePostfixUnary(PostfixUnaryExpr post, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (post.Operator == "!")
        {
            var opType = AnalyzeExpr(post.Operand, scope, diagnostics);
            if (opType is ShardType.ErrorUnionType)
            {
                diagnostics.Error($"Cannot apply postfix '!' to error union '{opType.DisplayName}'; handle the error with 'or' or use '!!'.");
                return ShardType.Unknown;
            }
            if (opType is ShardType.NullType)
            {
                diagnostics.Error("Cannot unwrap 'null' literal with '!'.");
                return ShardType.Never;
            }
            if (opType is not ShardType.UnknownType && !opType.IsNullableType)
                diagnostics.Error($"Operator '!' requires a nullable value, got '{opType.DisplayName}'.");
            return opType.AsNonNullable();
        }

        if (post.Operator == "!!")
        {
            var opType = AnalyzeExpr(post.Operand, scope, diagnostics);
            if (opType is ShardType.ErrorUnionType errUnion)
                return errUnion.ValueType;
            if (opType is not ShardType.UnknownType)
                diagnostics.Error($"Operator '!!' requires an error union ('T or E'), got '{opType.DisplayName}'.");
            return ShardType.Unknown;
        }

        var incType = AnalyzeExpr(post.Operand, scope, diagnostics);
        if (post.Operand is IndexExpr idx)
            return ValidatePostfixIndexMutation(idx, post.Operator, incType, scope, diagnostics);

        RejectErrorUnionOrNullable(incType, $"operator '{post.Operator}'", diagnostics);
        if (post.Operand is IdentifierExpr id && scope.LookupDeclaredShardType(id.Name) is not null)
        {
            if (!scope.IsVarBinding(id.Name))
                diagnostics.Error($"Cannot reassign immutable 'val' binding '{id.Name}'.");
            else if (scope.IsInsideImpl && !scope.IsInsideMutableMethod && scope.IsMemberField(id.Name) && !scope.IsInnerBinding(id.Name))
                diagnostics.Error($"Cannot modify field '{id.Name}' inside non-mut method; mark the method 'mut fun' or the field 'inner'.");
        }
        else if (post.Operand is MemberAccessExpr ma && _symbols.GetExprType(ma.Target) is { } objType && objType is not ShardType.UnknownType)
        {
            if (objType.AsNonNullable().ToSymbolName() is string typeName && _symbols.FindField(typeName, ma.MemberName) is { IsVar: false })
                diagnostics.Error($"Cannot assign to immutable 'val' field '{ma.MemberName}' on '{typeName}'.");
            if (!objType.IsMutableType)
                diagnostics.Error($"Cannot modify field '{ma.MemberName}' on read-only '{objType.DisplayName}'.");
        }
        return incType;
    }

    private ShardType ValidatePostfixIndexMutation(
        IndexExpr idx,
        string op,
        ShardType readType,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var targetType = _symbols.GetExprType(idx.Target) ?? ShardType.Unknown;
        var indexType = _symbols.GetExprType(idx.Index) ?? ShardType.Unknown;
        if (targetType is ShardType.UnknownType)
            return readType;

        if (!targetType.IsMutableType)
            diagnostics.Error($"Cannot use '{op}' on index of read-only '{targetType.DisplayName}'.");

        if (targetType.AsNonNullable() is ShardType.NamedType { Name: "RawArray" })
        {
            RejectErrorUnionOrNullable(readType, $"operator '{op}'", diagnostics);
            ValidateNumericElement(readType, op, diagnostics);
            return readType;
        }

        if (targetType.AsNonNullable().ToSymbolName() is not string rawTypeName)
            return ShardType.Unknown;

        var (typeName, effectiveTarget) = ResolveEffectiveTarget(targetType, rawTypeName, scope, _symbols);
        var setMethod = _symbols.FindMethod(typeName, "set");
        if (setMethod is null || setMethod.Parameters.Count != 2)
        {
            diagnostics.Error($"Cannot use '{op}' on '{typeName}[...]': missing 2-parameter 'set' method.");
            return ShardType.Unknown;
        }

        var setMap = GenericTypeSubstitution.BuildMemberTypeMap(effectiveTarget, _symbols, "set");
        var keyType = ShardType.FromTypeRef(setMethod.Parameters[0].Type, _symbols);
        var elemType = ShardType.FromTypeRef(setMethod.Parameters[1].Type, _symbols);
        if (setMap is not null)
        {
            keyType = GenericTypeSubstitution.Substitute(keyType, setMap);
            elemType = GenericTypeSubstitution.Substitute(elemType, setMap);
        }

        if (indexType is not ShardType.UnknownType && !TypeCompatibility.IsAssignable(indexType, keyType, _symbols))
            diagnostics.Error($"Indexer 'set' on '{typeName}' expects key '{keyType.DisplayName}', got '{indexType.DisplayName}'.");

        CheckRequiredCapabilities(setMethod.WithCapabilities, scope, $"Indexer '{typeName}[...]'", diagnostics, setMap);
        ValidateNumericElement(elemType, op, diagnostics);
        return elemType;
    }

    private static void ValidateNumericElement(ShardType elemType, string op, IDiagnosticSink diagnostics)
    {
        if (elemType is ShardType.UnknownType)
            return;
        if (elemType.IsNullableType || elemType is not ShardType.NamedType { Name: "int" or "double" })
            diagnostics.Error($"Operator '{op}' requires a non-nullable numeric element ('int' or 'double'), got '{elemType.DisplayName}'.");
    }

    private ShardType AnalyzeBinary(BinaryExpr bin, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (bin.Operator == "&&") return AnalyzeLogical(bin, isAnd: true, scope, diagnostics);
        if (bin.Operator == "||") return AnalyzeLogical(bin, isAnd: false, scope, diagnostics);

        var leftType = AnalyzeExpr(bin.Left, scope, diagnostics);
        var rightType = AnalyzeExpr(bin.Right, scope, diagnostics);

        if (bin.Operator == "..")
        {
            diagnostics.Error("Range operator '..' can only be used inside 'for (i = start..end)' loops.");
            return ShardType.Unknown;
        }

        if (bin.Operator == "?:")
            return TypeCompatibility.ResolveElvisType(leftType, rightType, _symbols, diagnostics);

        if (EqualityOperators.Contains(bin.Operator))
            return AnalyzeEqualityBinary(bin, leftType, rightType, scope, diagnostics);

        return AnalyzeNonNullBinary(bin.Operator, leftType, rightType, diagnostics);
    }

    private ShardType AnalyzeEqualityBinary(
        BinaryExpr bin,
        ShardType leftType,
        ShardType rightType,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        string op = bin.Operator;
        RejectErrorUnion(leftType, op, diagnostics);
        RejectErrorUnion(rightType, op, diagnostics);

        if (op is "===" or "!==")
        {
            if (IsValuePrimitive(leftType) || IsValuePrimitive(rightType))
                diagnostics.Error($"Reference equality '{op}' cannot be used on primitive value types.");
            else
                ValidateEqualityOperandCompatibility(op, leftType, rightType, diagnostics);
            return ShardType.Named("bool");
        }

        if (bin.Left is NullLiteralExpr || bin.Right is NullLiteralExpr || leftType is ShardType.NullType || rightType is ShardType.NullType)
            return ShardType.Named("bool");

        ValidateEqualityOperandCompatibility(op, leftType, rightType, diagnostics);

        var operandType = leftType is not ShardType.UnknownType ? leftType : rightType;
        var baseOperand = LiftErrorVariantToFamily(operandType.AsNonNullable().AsReadOnly());
        if (baseOperand is ShardType.UnknownType || !_symbols.Interfaces.ContainsKey("Eq"))
            return ShardType.Named("bool");

        string eqKey = $"Eq<{baseOperand.ToCapabilityKey()}>";
        var provider = scope.Capabilities.FindProvider(eqKey);
        if (provider is null
            && !scope.Capabilities.WasRevoked(eqKey)
            && AmbientCapabilities.TryResolveSynthesizableGenericDataKey(eqKey, _symbols))
        {
            scope.Capabilities.SeedAmbient(_symbols, eqKey);
            provider = scope.Capabilities.FindProvider(eqKey);
        }

        if (provider is not null)
        {
            provider.WasRead = true;
            (_symbols as SymbolTable)?.RecordEqualityResolution(bin, new EqualityResolution(eqKey, baseOperand));
            if (AmbientCapabilities.EnumerateAmbientKeys(_symbols).Contains(provider.Key)
                || AmbientCapabilities.TryResolveSynthesizableGenericDataKey(provider.Key, _symbols))
            {
                (_symbols as SymbolTable)?.RecordUsedAmbientKey(provider.Key);
            }
        }
        else
        {
            string reason = scope.Capabilities.WasRevoked(eqKey) ? "was revoked" : "is not active";
            diagnostics.Error($"Operator '{op}' for type '{baseOperand.DisplayName}' requires capability '{eqKey}', which {reason} (use '===' for reference equality).");
        }

        return ShardType.Named("bool");
    }

    private void ValidateEqualityOperandCompatibility(
        string op,
        ShardType leftType,
        ShardType rightType,
        IDiagnosticSink diagnostics)
    {
        if (leftType is ShardType.UnknownType or ShardType.NullType
            || rightType is ShardType.UnknownType or ShardType.NullType)
        {
            return;
        }

        var lBase = LiftErrorVariantToFamily(leftType.AsNonNullable().AsReadOnly());
        var rBase = LiftErrorVariantToFamily(rightType.AsNonNullable().AsReadOnly());
        if (!TypeCompatibility.IsAssignable(lBase, rBase, _symbols)
            && !TypeCompatibility.IsAssignable(rBase, lBase, _symbols))
        {
            diagnostics.Error($"Cannot compare '{leftType.DisplayName}' and '{rightType.DisplayName}' with '{op}'.");
        }
    }

    private static ShardType LiftErrorVariantToFamily(ShardType type) =>
        type is ShardType.ErrorVariantType variant ? ShardType.ErrorType(variant.ErrorName) : type;

    private static bool IsValuePrimitive(ShardType type) =>
        type.AsNonNullable() is ShardType.NamedType { Name: "int" or "double" or "bool" or "char" };

    private static ShardType AnalyzeNonNullBinary(
        string op,
        ShardType leftType,
        ShardType rightType,
        IDiagnosticSink diagnostics)
    {
        RejectErrorUnionOrNullable(leftType, $"operator '{op}'", diagnostics);
        RejectErrorUnionOrNullable(rightType, $"operator '{op}'", diagnostics);

        if (OrderingOperators.Contains(op))
            return ShardType.Named("bool");

        if (IsNamedType(leftType, "double") || IsNamedType(rightType, "double"))
            return ShardType.Named("double");

        return leftType is not ShardType.UnknownType ? leftType : rightType;
    }

    private ShardType AnalyzeLogical(BinaryExpr bin, bool isAnd, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var leftType = AnalyzeExpr(bin.Left, scope, diagnostics);
        RejectErrorUnionOrNullable(leftType, $"operator '{bin.Operator}'", diagnostics);

        var narrowings = FlowNarrowing.Collect(bin.Left, scope, _symbols);
        var rightScope = scope.CreateChild();
        FlowNarrowing.Apply(rightScope, isAnd ? narrowings.WhenTrue : narrowings.WhenFalse);

        var rightType = AnalyzeExpr(bin.Right, rightScope, diagnostics);
        RejectErrorUnionOrNullable(rightType, $"operator '{bin.Operator}'", diagnostics);
        return ShardType.Named("bool");
    }

    private ShardType AnalyzeReturnExpr(ReturnExpr retExpr, SemanticScope scope, IDiagnosticSink diagnostics) =>
        ReturnValidator.AnalyzeReturnValue(retExpr.Value, scope.CurrentFunctionReturnType, this, _symbols, scope, diagnostics);

    private ShardType AnalyzeBlockExpr(
        BlockExpr blockExpr,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var blockScope = scope.CreateChild();
        foreach (var stmt in blockExpr.Statements)
            Statements?.AnalyzeStatement(stmt, blockScope, diagnostics);

        if (blockExpr.ResultExpr is not null)
            return AnalyzeExprWithExpected(blockExpr.ResultExpr, expectedType, blockScope, diagnostics);

        if (blockExpr.Statements.Count > 0 && FlowNarrowing.AlwaysExits(blockExpr.Statements[^1], _symbols))
            return ShardType.Never;

        return ShardType.Void;
    }

    private ShardType AnalyzeIfExpr(
        IfExpr ifExpr,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var condType = AnalyzeExpr(ifExpr.Condition, scope, diagnostics);
        if (condType is ShardType.ErrorUnionType)
            diagnostics.Error($"Condition in 'if' cannot be an error union '{condType.DisplayName}'; handle the error with 'or' first.");
        else if (condType.IsNullableType)
            diagnostics.Error($"Condition in 'if' cannot be nullable ('{condType.DisplayName}').");

        var narrowings = FlowNarrowing.Collect(ifExpr.Condition, scope, _symbols);
        var thenScope = scope.CreateChild();
        FlowNarrowing.Apply(thenScope, narrowings.WhenTrue);
        var thenType = AnalyzeExprWithExpected(ifExpr.ThenBranch, expectedType, thenScope, diagnostics);

        var elseScope = scope.CreateChild();
        FlowNarrowing.Apply(elseScope, narrowings.WhenFalse);
        var elseType = AnalyzeExprWithExpected(ifExpr.ElseBranch, expectedType, elseScope, diagnostics);

        return ResolveIfExprType(thenType, elseType, diagnostics);
    }

    private ShardType ResolveIfExprType(ShardType thenType, ShardType elseType, IDiagnosticSink diagnostics)
    {
        if (thenType is ShardType.UnknownType || elseType is ShardType.UnknownType)
            return ShardType.Unknown;
        if (thenType is ShardType.NeverType)
            return elseType;
        if (elseType is ShardType.NeverType)
            return thenType;
        if (thenType is ShardType.NullType && elseType is ShardType.NullType)
            return ShardType.Null;
        if (thenType is ShardType.NullType)
            return elseType.AsNullable();
        if (elseType is ShardType.NullType)
            return thenType.AsNullable();

        if (thenType is ShardType.ErrorVariantType ev1
            && elseType is ShardType.ErrorVariantType ev2
            && ev1.ErrorName == ev2.ErrorName)
        {
            return ShardType.ErrorType(ev1.ErrorName);
        }

        if (TypeCompatibility.IsAssignable(thenType, elseType, _symbols)
            && TypeCompatibility.IsAssignable(elseType, thenType, _symbols))
        {
            bool bothMut = thenType.IsMutableType && elseType.IsMutableType;
            bool eitherNullable = thenType.IsNullableType || elseType.IsNullableType;
            var unified = bothMut ? thenType : thenType.AsReadOnly();
            return eitherNullable ? unified.AsNullable() : unified;
        }

        if (TypeCompatibility.IsAssignable(thenType, elseType, _symbols))
            return elseType;
        if (TypeCompatibility.IsAssignable(elseType, thenType, _symbols))
            return thenType;

        if (thenType is ShardType.ImplType implA
            && elseType is ShardType.ImplType implB
            && implA.InterfaceName == implB.InterfaceName)
        {
            bool bothMut = implA.IsMutable && implB.IsMutable;
            bool eitherNull = implA.IsNullable || implB.IsNullable;
            return ShardType.Named(implA.InterfaceName, isNullable: eitherNull, isMutable: bothMut);
        }

        diagnostics.Error($"Incompatible branch types in 'if' expression: '{thenType.DisplayName}' and '{elseType.DisplayName}'.");
        return thenType;
    }

    private static void RejectErrorUnion(ShardType type, string op, IDiagnosticSink diagnostics)
    {
        if (type is ShardType.ErrorUnionType)
            diagnostics.Error($"Cannot use '{op}' directly on error union '{type.DisplayName}'; handle the error with 'or' first.");
    }

    private static void RejectErrorUnionOrNullable(ShardType type, string context, IDiagnosticSink diagnostics)
    {
        if (type is ShardType.ErrorUnionType)
            diagnostics.Error($"Cannot use {context} directly on error union '{type.DisplayName}'; handle the error with 'or' first.");
        else if (type.IsNullableType)
            diagnostics.Error($"Cannot use {context} directly on nullable type '{type.DisplayName}'.");
    }

    private bool TryGetImplementation(string implName, string interfaceName, out ImplementationDecl? impl)
    {
        if (_symbols is SymbolTable concrete)
            return concrete.TryGetImplementation(implName, interfaceName, out impl);

        return _symbols.Implementations.TryGetValue(SymbolTable.ImplKey(implName, interfaceName), out impl);
    }

    private bool CanCastUp(ShardType sourceType, string targetType) =>
        sourceType.ToSymbolName() is string sourceName && _symbols.CanCastUp(sourceName, targetType);

    private bool IsInterfaceOrImplType(ShardType type) =>
        type is ShardType.ImplType
        || (type is ShardType.NamedType named && _symbols.Interfaces.ContainsKey(named.Name));

    private static bool IsNamedType(ShardType type, string name) =>
        type is ShardType.NamedType named && named.Name == name;
}

internal static class ExpressionAnalyzerExtensions
{
    public static ShardType AnalyzeShardType(
        this IExpressionTypeAnalyzer expressions,
        Expr expr,
        SemanticScope scope,
        IDiagnosticSink diagnostics) =>
        expressions is ExpressionTypeAnalyzer concrete
            ? concrete.AnalyzeExpr(expr, scope, diagnostics)
            : ShardType.FromExternalName(expressions.Analyze(expr, scope, diagnostics));

    public static ShardType AnalyzeShardTypeWithExpected(
        this IExpressionTypeAnalyzer expressions,
        Expr expr,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics) =>
        expressions is ExpressionTypeAnalyzer concrete
            ? concrete.AnalyzeExprWithExpected(expr, expectedType, scope, diagnostics)
            : ShardType.FromExternalName(expressions.Analyze(expr, scope, diagnostics));
}
