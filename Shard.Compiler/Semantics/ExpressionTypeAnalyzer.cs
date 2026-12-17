using Shard.Compiler.Ast;

namespace Shard.Compiler.Semantics;

public sealed class ExpressionTypeAnalyzer : IExpressionTypeAnalyzer
{
    private static readonly HashSet<string> EqualityOperators = ["==", "!="];
    private static readonly HashSet<string> OrderingOperators = ["<", "<=", ">", ">="];

    private static readonly Dictionary<Type, Func<ExpressionTypeAnalyzer, Expr, SemanticScope, IDiagnosticSink, ShardType>> ExprAnalyzers = new()
    {
        [typeof(IntLiteralExpr)] = static (_, _, _, _) => ShardType.Named("int"),
        [typeof(DoubleLiteralExpr)] = static (_, _, _, _) => ShardType.Named("double"),
        [typeof(BoolLiteralExpr)] = static (_, _, _, _) => ShardType.Named("bool"),
        [typeof(NullLiteralExpr)] = static (_, _, _, _) => ShardType.Null,
        [typeof(StringLiteralExpr)] = static (_, _, _, _) => ShardType.Named("string"),
        [typeof(InterpolatedStringExpr)] = static (self, e, s, d) => self.AnalyzeInterpolatedString((InterpolatedStringExpr)e, s, d),
        [typeof(IdentifierExpr)] = static (self, e, s, d) => self.AnalyzeIdentifier((IdentifierExpr)e, s, d),
        [typeof(ErrorVarExpr)] = static (self, _, s, d) => self.AnalyzeErrorVar(s, d),
        [typeof(ImplRefExpr)] = static (self, e, s, d) => self.AnalyzeImplRef((ImplRefExpr)e, s, d),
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
        [typeof(BlockExpr)] = static (self, e, s, d) => self.AnalyzeBlockExpr((BlockExpr)e, s, d),
    };

    private readonly ISymbolTable _symbols;
    private readonly OrElseAnalyzer _orElse;

    internal IStatementAnalyzer? Statements { get; set; }

    public ExpressionTypeAnalyzer(ISymbolTable symbols)
    {
        _symbols = symbols;
        _orElse = new OrElseAnalyzer(symbols, this);
    }

    public string? Analyze(Expr expr, SemanticScope scope, IDiagnosticSink diagnostics) =>
        AnalyzeExpr(expr, scope, diagnostics).ToSymbolName();

    internal ShardType AnalyzeExpr(Expr expr, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var result = ExprAnalyzers.TryGetValue(expr.GetType(), out var handler)
            ? handler(this, expr, scope, diagnostics)
            : ShardType.Unknown;
        (_symbols as SymbolTable)?.RecordExprType(expr, result);
        return result;
    }

    public void CheckRequiredCapabilities(
        IReadOnlyList<CapabilityRequirement> requirements,
        SemanticScope scope,
        string ownerDisplay,
        IDiagnosticSink diagnostics)
    {
        foreach (var req in requirements)
            CheckSingleCapability(req, scope, ownerDisplay, diagnostics);
    }

    private void CheckSingleCapability(
        CapabilityRequirement req,
        SemanticScope scope,
        string ownerDisplay,
        IDiagnosticSink diagnostics)
    {
        string requiredInterface = req.Type.Name;
        if (scope.Capabilities.FindProvider(requiredInterface) is { } provider)
        {
            provider.WasRead = true;
            if (req.Type.IsMutable && !provider.IsMutable)
                diagnostics.Error($"{ownerDisplay} requires mutable capability 'mut {requiredInterface}', but '{requiredInterface}' in scope is read-only.");
            return;
        }

        var atomicParts = _symbols.GetAtomicParts(requiredInterface).ToList();
        if (atomicParts.Count > 1 && atomicParts.All(p => scope.Capabilities.FindProvider(p) is not null))
        {
            diagnostics.Error($"{ownerDisplay} requires composite '{requiredInterface}', which cannot be implicitly assembled from separate capabilities ({string.Join(", ", atomicParts)}). Assemble it explicitly using delegation.");
            return;
        }

        string reason = scope.Capabilities.WasRevoked(requiredInterface) ? "was revoked" : "is not active";
        diagnostics.Error($"{ownerDisplay} requires capability '{requiredInterface}', which {reason}.");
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
        if (implDecl.TypeParams is { Count: > 0 } typeParams)
        {
            resolvedArgs = rawArgs.OfType<TypeRefArg>().Select(a => ShardType.FromTypeRef(a.Type, _symbols)).ToList();
            if (resolvedArgs.Count != typeParams.Count)
                diagnostics.Error($"Implementation '{displayKey}' expects {typeParams.Count} type argument(s), got {resolvedArgs.Count}.");
            else
                GenericTypeSubstitution.ValidateConstraints(typeParams, resolvedArgs, _symbols, diagnostics, $"implementation '{displayKey}'");
        }

        CheckRequiredCapabilities(implDecl.UsesDependencies, scope, $"Implementation '{displayKey}'", diagnostics);
        return ShardType.Impl(implRef.ImplName, implRef.InterfaceType.Name, isMutable: true, typeArgs: resolvedArgs);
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

    private ShardType AnalyzeStaticAccess(StaticAccessExpr sa, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (sa.Target is IdentifierExpr libId && _symbols.Libraries.ContainsKey(libId.Name))
        {
            (_symbols as SymbolTable)?.RecordExprType(libId, ShardType.Named(libId.Name));
            return ShardType.Named(libId.Name);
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
        foreach (var (fieldName, valExpr) in fields)
        {
            var valType = AnalyzeExpr(valExpr, scope, diagnostics);
            var declField = dataDecl.Fields.FirstOrDefault(f => f.Name == fieldName);
            if (declField is null)
            {
                diagnostics.Error($"Data type '{dataDecl.Name}' does not contain field '{fieldName}'.");
                continue;
            }

            var expected = ShardType.FromTypeRef(declField.Type, _symbols);
            if (typeMap is { Count: > 0 })
                expected = GenericTypeSubstitution.Substitute(expected, typeMap);
            if (!TypeCompatibility.IsAssignable(valType, expected, _symbols))
                diagnostics.Error($"Field '{fieldName}' of '{dataDecl.Name}' expects '{expected.DisplayName}', got '{valType.DisplayName}'.");
        }
    }

    private ShardType AnalyzeCall(CallExpr call, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var argTypes = call.Arguments.Select(a => AnalyzeExpr(a, scope, diagnostics)).ToList();

        return call.Callee switch
        {
            IdentifierExpr { Name: "panic" } fnId when IsBuiltinPanic(fnId.Name, scope) => AnalyzePanicCall(call.Arguments, argTypes, diagnostics),
            IdentifierExpr fnId => AnalyzeIdentifierCall(fnId, call.Arguments, argTypes, scope, diagnostics),
            MemberAccessExpr ma => AnalyzeMemberCall(ma, call.Arguments, argTypes, scope, diagnostics),
            StaticAccessExpr sa => AnalyzeStaticCall(sa, call.Arguments, argTypes, scope, diagnostics),
            ImplRefExpr implRef => AnalyzeImplCall(implRef, call.Arguments, argTypes, scope, diagnostics),
            _ => AnalyzeFallbackCall(call.Callee, scope, diagnostics)
        };
    }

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
                    GenericTypeSubstitution.ValidateConstraints(fnTypeParams, fnTypeParams.Select(p => typeMap[p.Name]).ToList(), _symbols, diagnostics, $"function '{fnDecl.Name}'");
            }

            CheckRequiredCapabilities(fnDecl.WithCapabilities, scope, $"Function '{fnDecl.Name}'", diagnostics);
            ReturnValidator.ValidateArguments($"function '{fnDecl.Name}'", fnDecl.Parameters, arguments, argTypes, _symbols, diagnostics, typeMap);
            var retType = ShardType.FromTypeRef(fnDecl.ReturnType, _symbols);
            return typeMap is not null ? GenericTypeSubstitution.Substitute(retType, typeMap) : retType;
        }

        var idType = AnalyzeIdentifier(fnId, scope, diagnostics);
        if (idType is not ShardType.UnknownType)
            diagnostics.Error($"Expression '{fnId.Name}' of type '{idType.DisplayName}' is not callable.");

        return ShardType.Unknown;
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

        if (scope.LookupTypeParam(typeName) is { Constraint: { } constraintRef })
            typeName = constraintRef.Name;

        var method = _symbols.FindMethod(typeName, ma.MemberName);
        if (method is null)
        {
            diagnostics.Error($"Type '{typeName}' does not have method '{ma.MemberName}'.");
            return ShardType.Unknown;
        }

        if (method.IsMutable && !targetType.IsMutableType)
            diagnostics.Error($"Cannot call 'mut fun {ma.MemberName}' on read-only '{targetType.DisplayName}'.");

        Dictionary<string, ShardType>? typeMap = null;
        if (targetType is ShardType.NamedType { TypeArgs: { Count: > 0 } targetTypeArgs }
            && _symbols.Interfaces.TryGetValue(typeName, out var iface)
            && iface.TypeParams is { Count: > 0 } ifaceTypeParams)
        {
            typeMap = GenericTypeSubstitution.BuildTypeMap(ifaceTypeParams, targetTypeArgs);
        }

        CheckRequiredCapabilities(method.WithCapabilities, scope, $"Method '{ma.MemberName}'", diagnostics);
        ReturnValidator.ValidateArguments($"method '{ma.MemberName}'", method.Parameters, arguments, argTypes, _symbols, diagnostics, typeMap);
        var retType = ShardType.FromTypeRef(method.ReturnType, _symbols);
        return typeMap is not null ? GenericTypeSubstitution.Substitute(retType, typeMap) : retType;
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
        if (sa.Target is IdentifierExpr libId)
        {
            FunctionDecl? method = null;
            if (_symbols.Libraries.TryGetValue(libId.Name, out var lib))
            {
                (_symbols as SymbolTable)?.RecordExprType(libId, ShardType.Named(libId.Name));
                method = lib.Members.OfType<MemberMethodDecl>().Select(m => m.Method).FirstOrDefault(m => m.Name == sa.MemberName);
                if (method is null && lib.InterfaceType is not null && lib.Members.OfType<DelegateAllDecl>().Any())
                    method = _symbols.FindMethod(lib.InterfaceType.Name, sa.MemberName);
            }
            else if (_symbols.Interfaces.TryGetValue(libId.Name, out var libIface) && libIface.IsLibrary)
            {
                (_symbols as SymbolTable)?.RecordExprType(libId, ShardType.Named(libId.Name));
                method = _symbols.FindMethod(libIface.Name, sa.MemberName);
            }

            if (method is not null)
                return ValidateAndResolveStaticMethod(sa, libId.Name, method, arguments, argTypes, scope, diagnostics);

            if (_symbols.Libraries.ContainsKey(libId.Name) || (_symbols.Interfaces.TryGetValue(libId.Name, out var li) && li.IsLibrary))
            {
                diagnostics.Error($"Library '{libId.Name}' does not have method '{sa.MemberName}'.");
                return ShardType.Unknown;
            }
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

        CheckRequiredCapabilities(method.WithCapabilities, scope, $"Method '{libName}::{sa.MemberName}'", diagnostics);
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

    private ShardType AnalyzeFallbackCall(Expr callee, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var calleeType = AnalyzeExpr(callee, scope, diagnostics);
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
        return ShardType.Unknown;
    }

    private ShardType AnalyzeLambda(LambdaExpr lambda, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var lambdaScope = scope.CreateChild();
        lambdaScope.CurrentFunctionReturnType = null;
        lambdaScope.ErrorVarType = null;
        foreach (var p in lambda.Parameters)
            lambdaScope.SetLocal(p, ShardType.Unknown);

        foreach (var stmt in lambda.Body)
            Statements?.AnalyzeStatement(stmt, lambdaScope, diagnostics);

        return ShardType.Unknown;
    }

    private ShardType AnalyzeUnary(UnaryExpr un, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var opType = AnalyzeExpr(un.Operand, scope, diagnostics);
        RejectErrorUnionOrNullable(opType, $"unary '{un.Operator}'", diagnostics);
        return un.Operator == "!" ? ShardType.Named("bool") : opType;
    }

    private ShardType AnalyzePostfixUnary(PostfixUnaryExpr post, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var opType = AnalyzeExpr(post.Operand, scope, diagnostics);
        RejectErrorUnionOrNullable(opType, $"operator '{post.Operator}'", diagnostics);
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
        return opType;
    }

    private ShardType AnalyzeBinary(BinaryExpr bin, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (bin.Operator == "&&") return AnalyzeLogical(bin, isAnd: true, scope, diagnostics);
        if (bin.Operator == "||") return AnalyzeLogical(bin, isAnd: false, scope, diagnostics);

        var leftType = AnalyzeExpr(bin.Left, scope, diagnostics);
        var rightType = AnalyzeExpr(bin.Right, scope, diagnostics);

        if (bin.Operator == "?:")
            return TypeCompatibility.ResolveElvisType(leftType, rightType, _symbols, diagnostics);

        if (EqualityOperators.Contains(bin.Operator))
            return AnalyzeEqualityBinary(bin.Operator, leftType, rightType, diagnostics);

        return AnalyzeNonNullBinary(bin.Operator, leftType, rightType, diagnostics);
    }

    private static ShardType AnalyzeEqualityBinary(
        string op,
        ShardType leftType,
        ShardType rightType,
        IDiagnosticSink diagnostics)
    {
        RejectErrorUnion(leftType, op, diagnostics);
        RejectErrorUnion(rightType, op, diagnostics);
        return ShardType.Named("bool");
    }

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

    private ShardType AnalyzeBlockExpr(BlockExpr blockExpr, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var blockScope = scope.CreateChild();
        foreach (var stmt in blockExpr.Statements)
            Statements?.AnalyzeStatement(stmt, blockScope, diagnostics);

        if (blockExpr.ResultExpr is not null)
            return AnalyzeExpr(blockExpr.ResultExpr, blockScope, diagnostics);

        if (blockExpr.Statements.Count > 0 && FlowNarrowing.AlwaysExits(blockExpr.Statements[^1], _symbols))
            return ShardType.Never;

        return ShardType.Void;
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
}
