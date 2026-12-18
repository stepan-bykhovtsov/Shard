using Shard.Compiler.Ast;

namespace Shard.Compiler.Semantics;

public sealed class ImplementationAnalyzer(
    ISymbolTable symbols,
    IExpressionTypeAnalyzer expressions,
    IStatementAnalyzer statements) : IImplementationAnalyzer
{
    public void AnalyzeFunction(FunctionDecl function, SemanticScope parentScope, IDiagnosticSink diagnostics)
    {
        if (function.IsMutable && !parentScope.IsInsideImpl)
            diagnostics.Error($"Top-level function '{function.Name}' cannot be marked 'mut'; 'mut fun' is only allowed on interfaces and implementations.");

        var scope = parentScope.CreateChild();
        scope.IsInsideMutableMethod = function.IsMutable;
        scope.AddTypeParams(function.TypeParams);
        if (function.TypeParams is { Count: > 0 } fnTypeParams)
        {
            foreach (var tp in fnTypeParams)
            {
                if (tp.Constraint is { } c)
                {
                    TypeCompatibility.ValidateTypeRef(c, symbols, diagnostics, scope);
                    if (!symbols.Interfaces.ContainsKey(symbols.ResolveTypeRefName(c)))
                        diagnostics.Error($"Constraint '{c.Name}' on type parameter '{tp.Name}' must be a known interface.");
                }
            }
        }
        ValidateSignatureTypes(function, scope, diagnostics);
        scope.CurrentFunctionReturnType = ShardType.FromTypeRef(function.ReturnType, symbols);

        AddParametersToScope(function.Parameters, scope);
        ActivateDeclaredCapabilities(function.WithCapabilities, scope, "with", diagnostics);
        AnalyzeFunctionBody(function, scope, diagnostics);
    }

    public void AnalyzeImplementation(ImplementationDecl implementation, IDiagnosticSink diagnostics) =>
        AnalyzeImplementation(implementation, unitScope: null, diagnostics);

    internal void AnalyzeImplementation(ImplementationDecl implementation, UnitImportScope? unitScope, IDiagnosticSink diagnostics)
    {
        var implCaps = new CapabilityContainer();
        AmbientCapabilities.SeedDefaults(implCaps, symbols);
        var implScope = new SemanticScope(implCaps) { IsInsideImpl = true, UnitScope = unitScope };
        implScope.AddTypeParams(implementation.TypeParams);

        TypeCompatibility.ValidateTypeRef(implementation.InterfaceType, symbols, diagnostics, implScope);
        string interfaceName = symbols.ResolveTypeRefName(implementation.InterfaceType);
        if (!symbols.Interfaces.TryGetValue(interfaceName, out var ifaceDecl))
        {
            diagnostics.Error($"Unknown interface '{implementation.InterfaceType.Name}'.");
            return;
        }

        int expectedIfaceArgs = ifaceDecl.TypeParams?.Count ?? 0;
        int actualIfaceArgs = implementation.InterfaceType.TypeArgs.OfType<TypeRefArg>().Count();
        if (expectedIfaceArgs != actualIfaceArgs)
        {
            diagnostics.Error($"Interface '{interfaceName}' expects {expectedIfaceArgs} type argument(s), got {actualIfaceArgs}.");
        }

        if (implementation.TypeParams is { Count: > 0 } implTypeParams)
        {
            foreach (var tp in implTypeParams)
            {
                if (tp.Constraint is { } c)
                {
                    TypeCompatibility.ValidateTypeRef(c, symbols, diagnostics, implScope);
                    if (!symbols.Interfaces.ContainsKey(symbols.ResolveTypeRefName(c)))
                        diagnostics.Error($"Constraint '{c.Name}' on type parameter '{tp.Name}' must be a known interface.");
                }
            }
        }
        foreach (var p in implementation.ConstructorParams)
            TypeCompatibility.ValidateTypeRef(p.Type, symbols, diagnostics, implScope);

        AddParametersToScope(implementation.ConstructorParams, implScope);
        ActivateDeclaredCapabilities(implementation.UsesDependencies, implScope, "uses", diagnostics);

        string implDisplay = symbols.GetCanonicalKey(implementation);
        var ifaceTarget = ShardType.FromTypeRef(implementation.InterfaceType, symbols);
        AnalyzeMembers(
            string.IsNullOrEmpty(implDisplay) ? SymbolTable.ImplKey(implementation.Name, interfaceName) : implDisplay,
            interfaceName,
            implementation.Members,
            implScope,
            diagnostics,
            implementation.UsesDependencies,
            ifaceTarget);
    }

    public void AnalyzeMembers(
        string implDisplayName,
        string interfaceName,
        IReadOnlyList<MemberDecl> members,
        SemanticScope memberScope,
        IDiagnosticSink diagnostics) =>
        AnalyzeMembers(implDisplayName, interfaceName, members, memberScope, diagnostics, usesDependencies: null, ifaceTarget: null);

    internal void AnalyzeMembers(
        string implDisplayName,
        string interfaceName,
        IReadOnlyList<MemberDecl> members,
        SemanticScope memberScope,
        IDiagnosticSink diagnostics,
        IReadOnlyList<CapabilityRequirement>? usesDependencies,
        ShardType? ifaceTarget = null)
    {
        memberScope.IsInsideImpl = true;
        SeedInterfaceFields(interfaceName, memberScope);

        var implementedMethods = new List<FunctionDecl>();
        var seenOwnMethodsByName = new Dictionary<string, List<FunctionDecl>>(StringComparer.Ordinal);
        var delegatedInterfaces = new HashSet<string>();

        foreach (var member in members)
            AnalyzeMemberDeclaration(member, implDisplayName, interfaceName, memberScope, diagnostics, implementedMethods, seenOwnMethodsByName, delegatedInterfaces);

        foreach (var mm in members.OfType<MemberMethodDecl>())
        {
            VerifyMethodSignatureMutability(implDisplayName, interfaceName, mm.Method, ifaceTarget, diagnostics);
            var methodScope = memberScope.CreateChild();
            if (usesDependencies is { Count: > 0 } && !mm.Method.IsMutable)
                ProjectNonInnerUsesToReadOnly(usesDependencies, methodScope, diagnostics);
            AnalyzeFunction(mm.Method, methodScope, diagnostics);
        }

        VerifyMethodCompleteness(implDisplayName, interfaceName, implementedMethods, delegatedInterfaces, ifaceTarget, diagnostics);
    }

    public void ActivateDeclaredCapabilities(
        IReadOnlyList<CapabilityRequirement> capabilities,
        SemanticScope scope,
        string clauseName,
        IDiagnosticSink diagnostics)
    {
        foreach (var cap in capabilities)
        {
            TypeCompatibility.ValidateTypeRef(cap.Type, symbols, diagnostics, scope);
            string capName = symbols.ResolveTypeRefName(cap.Type);
            if (!CapabilityValidation.TryValidateInterface(
                    symbols,
                    capName,
                    $"Cannot declare library '{cap.Type.Name}' in '{clauseName}' clause.",
                    $"Unknown capability interface '{cap.Type.Name}' in '{clauseName}' clause.",
                    diagnostics))
                continue;

            string capKey = ShardType.CapabilityKey(cap.Type, symbols);
            scope.Capabilities.TryUse(symbols, capKey, cap.Type.IsMutable, diagnostics.Error, diagnostics.Warning);
            if (cap.Alias is not null)
                scope.SetLocal(cap.Alias, ShardType.FromTypeRef(cap.Type, symbols));
        }
    }

    private void ProjectNonInnerUsesToReadOnly(
        IReadOnlyList<CapabilityRequirement> usesDependencies,
        SemanticScope methodScope,
        IDiagnosticSink diagnostics)
    {
        foreach (var cap in usesDependencies)
        {
            if (cap.IsInner || !cap.Type.IsMutable)
                continue;

            string capName = symbols.ResolveTypeRefName(cap.Type);
            if (!symbols.Interfaces.TryGetValue(capName, out var capIface) || capIface.IsLibrary)
                continue;

            string capKey = ShardType.CapabilityKey(cap.Type, symbols);
            methodScope.Capabilities.TryUse(symbols, capKey, isMutable: false, diagnostics.Error, diagnostics.Warning);
            if (cap.Alias is not null)
                methodScope.SetLocal(cap.Alias, ShardType.FromTypeRef(cap.Type, symbols).AsReadOnly());
        }
    }

    private void ValidateSignatureTypes(FunctionDecl function, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        TypeCompatibility.ValidateTypeRef(function.ReturnType, symbols, diagnostics, scope);
        foreach (var p in function.Parameters)
            TypeCompatibility.ValidateTypeRef(p.Type, symbols, diagnostics, scope);
    }

    private void AddParametersToScope(IReadOnlyList<Parameter> parameters, SemanticScope scope)
    {
        foreach (var p in parameters)
        {
            if (p.Name is not null)
                scope.SetLocal(p.Name, ShardType.FromTypeRef(p.Type, symbols));
        }
    }

    private void AnalyzeFunctionBody(FunctionDecl function, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        switch (function.Body)
        {
            case BlockBody bb:
                statements.AnalyzeBlock(bb.Block, scope, diagnostics);
                break;
            case ExpressionBody eb:
                AnalyzeExpressionBody(function, eb, scope, diagnostics);
                break;
            case DelegatedBody db:
                expressions.AnalyzeShardType(db.Target, scope, diagnostics);
                break;
        }
    }

    private void AnalyzeExpressionBody(
        FunctionDecl function,
        ExpressionBody eb,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        if (expressions is ExpressionTypeAnalyzer concrete
            && function.ReturnType is not null
            && scope.CurrentFunctionReturnType is not ShardType.VoidType)
        {
            ReturnValidator.AnalyzeReturnValue(
                eb.Expression,
                scope.CurrentFunctionReturnType,
                concrete,
                symbols,
                scope,
                diagnostics);
            return;
        }

        expressions.AnalyzeShardType(eb.Expression, scope, diagnostics);
    }

    private void SeedInterfaceFields(string interfaceName, SemanticScope memberScope)
    {
        foreach (var ifaceField in symbols.GetAllInterfaceFields(interfaceName))
            memberScope.SetLocal(
                ifaceField.Name,
                ShardType.FromTypeRef(ifaceField.Type, symbols),
                isVar: ifaceField.IsVar,
                isInner: ifaceField.IsInner,
                isMemberField: true);
    }

    private void AnalyzeMemberDeclaration(
        MemberDecl member,
        string implDisplayName,
        string interfaceName,
        SemanticScope memberScope,
        IDiagnosticSink diagnostics,
        List<FunctionDecl> implementedMethods,
        Dictionary<string, List<FunctionDecl>> seenOwnMethodsByName,
        HashSet<string> delegatedInterfaces)
    {
        switch (member)
        {
            case MemberFieldDecl mf:
                AnalyzeMemberField(mf, memberScope, diagnostics);
                break;
            case MemberVarDecl mv:
                AnalyzeMemberVar(mv.VarDecl, memberScope, diagnostics);
                break;
            case MemberAssignDecl ma:
                AnalyzeMemberAssign(ma, interfaceName, memberScope, diagnostics);
                break;
            case MemberMethodDecl mm:
                if (seenOwnMethodsByName.TryGetValue(mm.Method.Name, out var earlierMethods))
                {
                    OverloadResolver.CheckOverloadDuplicateAndShadowing(
                        earlierMethods,
                        mm.Method,
                        implDisplayName,
                        symbols,
                        memberScope,
                        diagnostics: null,
                        out bool isDup);
                    if (isDup)
                        diagnostics.Error($"Duplicate overload '{OverloadResolver.FormatCallableSignature(mm.Method)}' in '{implDisplayName}'.");
                    earlierMethods.Add(mm.Method);
                }
                else
                {
                    seenOwnMethodsByName[mm.Method.Name] = [mm.Method];
                }
                implementedMethods.Add(mm.Method);
                memberScope.AddMethod(mm.Method);
                break;
            case DelegateAllDecl da:
                AnalyzeDelegateAll(da, interfaceName, memberScope, diagnostics, delegatedInterfaces);
                break;
            case DelegateMemberDecl dm:
                AnalyzeDelegateMember(dm, implDisplayName, interfaceName, memberScope, diagnostics, delegatedInterfaces);
                break;
        }
    }

    private void AnalyzeMemberField(MemberFieldDecl mf, SemanticScope memberScope, IDiagnosticSink diagnostics)
    {
        TypeCompatibility.ValidateTypeRef(mf.Field.Type, symbols, diagnostics, memberScope);
        var fieldType = ShardType.FromTypeRef(mf.Field.Type, symbols);
        memberScope.SetLocal(mf.Field.Name, fieldType, isVar: mf.Field.IsVar, isInner: mf.Field.IsInner, isMemberField: true);

        if (mf.Field.Initializer is not null)
        {
            var initType = expressions.AnalyzeShardTypeWithExpected(mf.Field.Initializer, fieldType, memberScope, diagnostics);
            if (!TypeCompatibility.IsAssignable(initType, fieldType, symbols))
                diagnostics.Error($"Cannot initialize field '{mf.Field.Name}' of type '{fieldType.DisplayName}' with '{initType.DisplayName}'.");
        }
    }

    private void AnalyzeMemberVar(VarDeclStmt varDecl, SemanticScope memberScope, IDiagnosticSink diagnostics)
    {
        TypeCompatibility.ValidateTypeRef(varDecl.ExplicitType, symbols, diagnostics, memberScope);
        ShardType fieldType;
        if (varDecl.ExplicitType is null)
        {
            var initType = varDecl.Initializer is not null
                ? expressions.AnalyzeShardType(varDecl.Initializer, memberScope, diagnostics)
                : ShardType.Unknown;
            if (varDecl.IsMutable)
            {
                if (varDecl.Initializer is not null && initType is not ShardType.UnknownType && !initType.IsMutableType)
                    diagnostics.Error($"Cannot initialize 'mut' field '{varDecl.Name}' with read-only value of type '{initType.DisplayName}'.");
                fieldType = initType.AsMutable();
            }
            else
            {
                fieldType = initType.AsReadOnly();
            }
        }
        else
        {
            fieldType = ShardType.FromTypeRef(varDecl.ExplicitType, symbols);
            var initType = varDecl.Initializer is not null
                ? expressions.AnalyzeShardTypeWithExpected(varDecl.Initializer, fieldType, memberScope, diagnostics)
                : ShardType.Unknown;
            if (varDecl.Initializer is not null && !TypeCompatibility.IsAssignable(initType, fieldType, symbols))
                diagnostics.Error($"Cannot assign value of type '{initType.DisplayName}' to field '{varDecl.Name}' of type '{fieldType.DisplayName}'.");
        }

        memberScope.SetLocal(varDecl.Name, fieldType, isVar: varDecl.IsVar, isInner: varDecl.IsInner, isMemberField: true);
    }

    private void AnalyzeMemberAssign(MemberAssignDecl ma, string interfaceName, SemanticScope memberScope, IDiagnosticSink diagnostics)
    {
        var field = symbols.FindField(interfaceName, ma.Name);
        if (field is null)
            diagnostics.Error($"Interface '{interfaceName}' does not have field '{ma.Name}'.");

        if (field is not null)
        {
            var fieldType = ShardType.FromTypeRef(field.Type, symbols);
            var valueType = expressions.AnalyzeShardTypeWithExpected(ma.Value, fieldType, memberScope, diagnostics);
            if (!TypeCompatibility.IsAssignable(valueType, fieldType, symbols))
                diagnostics.Error($"Cannot assign value of type '{valueType.DisplayName}' to field '{ma.Name}' of type '{fieldType.DisplayName}'.");
        }
        else
        {
            expressions.AnalyzeShardType(ma.Value, memberScope, diagnostics);
        }
    }

    private void AnalyzeDelegateAll(
        DelegateAllDecl da,
        string interfaceName,
        SemanticScope memberScope,
        IDiagnosticSink diagnostics,
        HashSet<string> delegatedInterfaces)
    {
        expressions.AnalyzeShardType(da.Target, memberScope, diagnostics);
        foreach (var part in symbols.GetInterfaceClosure(interfaceName))
            delegatedInterfaces.Add(SymbolTable.StripGenericArgs(part));
    }

    private void AnalyzeDelegateMember(
        DelegateMemberDecl dm,
        string implDisplayName,
        string interfaceName,
        SemanticScope memberScope,
        IDiagnosticSink diagnostics,
        HashSet<string> delegatedInterfaces)
    {
        expressions.AnalyzeShardType(dm.Target, memberScope, diagnostics);

        TypeCompatibility.ValidateTypeRef(dm.InterfaceType, symbols, diagnostics, memberScope);
        string delegatedName = symbols.ResolveTypeRefName(dm.InterfaceType);
        if (!symbols.Interfaces.ContainsKey(delegatedName))
        {
            diagnostics.Error($"Unknown interface '{dm.InterfaceType.Name}' in delegation clause of '{implDisplayName}'.");
            return;
        }

        if (!symbols.GetInterfaceClosure(interfaceName).Select(SymbolTable.StripGenericArgs).Contains(delegatedName))
        {
            diagnostics.Error($"Interface '{delegatedName}' is not part of '{interfaceName}'.");
            return;
        }

        foreach (var part in symbols.GetInterfaceClosure(delegatedName))
            delegatedInterfaces.Add(SymbolTable.StripGenericArgs(part));
    }

    private void VerifyMethodSignatureMutability(
        string implDisplayName,
        string interfaceName,
        FunctionDecl method,
        ShardType? ifaceTarget,
        IDiagnosticSink diagnostics)
    {
        var reqMethod = symbols.GetAllInterfaceMethods(interfaceName)
            .FirstOrDefault(m => ifaceTarget is not null
                ? OverloadResolver.MatchesInterfaceContractForTarget(method, m, ifaceTarget, symbols)
                : OverloadResolver.MatchesInterfaceContract(method, m, null, symbols));
        if (reqMethod is not null && !reqMethod.IsMutable && method.IsMutable)
        {
            diagnostics.Error($"Method '{method.Name}' in '{implDisplayName}' cannot be 'mut fun' because interface '{interfaceName}' declares it as read-only 'fun'.");
        }
    }

    private void VerifyMethodCompleteness(
        string implDisplayName,
        string interfaceName,
        List<FunctionDecl> implementedMethods,
        HashSet<string> delegatedInterfaces,
        ShardType? ifaceTarget,
        IDiagnosticSink diagnostics)
    {
        foreach (var reqMethod in symbols.GetAllInterfaceMethods(interfaceName))
        {
            bool hasImpl = implementedMethods.Any(m => ifaceTarget is not null
                ? OverloadResolver.MatchesInterfaceContractForTarget(m, reqMethod, ifaceTarget, symbols)
                : OverloadResolver.MatchesInterfaceContract(m, reqMethod, null, symbols));
            if (hasImpl || IsMethodDelegated(reqMethod, ifaceTarget, delegatedInterfaces))
                continue;

            diagnostics.Error($"'{implDisplayName}' does not implement method '{reqMethod.Name}' of interface '{interfaceName}'.");
        }
    }

    private bool IsMethodDelegated(FunctionDecl reqMethod, ShardType? ifaceTarget, HashSet<string> delegatedInterfaces) =>
        delegatedInterfaces.Any(di =>
            symbols.Interfaces.TryGetValue(di, out var decl)
            && decl.Members.OfType<MemberMethodDecl>().Any(m => ifaceTarget is not null
                ? OverloadResolver.MatchesInterfaceContractForTarget(m.Method, reqMethod, ifaceTarget, symbols)
                : OverloadResolver.MatchesInterfaceContract(m.Method, reqMethod, null, symbols)));
}
