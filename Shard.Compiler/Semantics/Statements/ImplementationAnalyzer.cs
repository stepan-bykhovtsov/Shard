using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Calls;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Expressions;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Statements;

public sealed class ImplementationAnalyzer(
    ISymbolTable symbols,
    IExpressionTypeAnalyzer expressions,
    IStatementAnalyzer statements) : IImplementationAnalyzer
{
    public void AnalyzeFunction(FunctionDecl function, SemanticScope parentScope, IDiagnosticSink diagnostics)
    {
        int prevLine = diagnostics.CurrentLine;
        int fnLine = AstSourceMap.GetLine(function);
        if (fnLine > 0)
            diagnostics.CurrentLine = fnLine;
        try
        {
            if (function.IsMutable && !parentScope.IsInsideImpl)
                diagnostics.Error($"Top-level function '{function.Name}' cannot be marked 'mut'; 'mut fun' is only allowed on interfaces and implementations.");

            var scope = parentScope.CreateChild();
            scope.IsInsideMutableMethod = function.IsMutable;
            scope.AddTypeParams(function.TypeParams);
            TypeCompatibility.ValidateTypeParameters(function.TypeParams, symbols, diagnostics, scope);
            ValidateSignatureTypes(function, scope, diagnostics);
            scope.CurrentFunctionReturnType = ShardType.FromTypeRef(function.ReturnType, symbols);

            AddParametersToScope(function.Parameters, scope);
            ActivateDeclaredCapabilities(function.WithCapabilities, scope, "with", diagnostics);
            AnalyzeFunctionBody(function, scope, diagnostics);
        }
        finally
        {
            diagnostics.CurrentLine = prevLine;
        }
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

        TypeCompatibility.ValidateTypeParameters(implementation.TypeParams, symbols, diagnostics, implScope);
        foreach (var p in implementation.ConstructorParams)
            TypeCompatibility.ValidateTypeRef(p.Type, symbols, diagnostics, implScope);

        AddParametersToScope(implementation.ConstructorParams, implScope);
        ActivateDeclaredCapabilities(implementation.UsesDependencies, implScope, "uses", diagnostics);

        string implDisplay = symbols.GetCanonicalKey(implementation);
        string implKey = string.IsNullOrEmpty(implDisplay) ? SymbolTable.ImplKey(implementation.Name, interfaceName) : implDisplay;
        SymbolTable.TryParseImplKey(implKey, out var parsedImplKey);
        IReadOnlyList<ShardType>? selfTypeArgs = implementation.TypeParams is { Count: > 0 } tps
            ? tps.Select(tp => (ShardType)ShardType.Named(tp.Name)).ToList()
            : null;
        implScope.ThisType = ShardType.Impl(
            string.IsNullOrEmpty(parsedImplKey.ImplName) ? implementation.Name : parsedImplKey.ImplName,
            string.IsNullOrEmpty(parsedImplKey.IfaceName) ? interfaceName : parsedImplKey.IfaceName,
            isMutable: false,
            typeArgs: selfTypeArgs);
        var ifaceTarget = ShardType.FromTypeRef(implementation.InterfaceType, symbols);
        AnalyzeMembers(
            implKey,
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

        int prevLine = diagnostics.CurrentLine;
        foreach (var member in members)
        {
            int memberLine = AstSourceMap.GetLine(member);
            if (memberLine > 0)
                diagnostics.CurrentLine = memberLine;
            AnalyzeMemberDeclaration(member, implDisplayName, interfaceName, memberScope, diagnostics, implementedMethods, seenOwnMethodsByName, delegatedInterfaces);
        }
        diagnostics.CurrentLine = prevLine;

        foreach (var mm in members.OfType<MemberMethodDecl>())
        {
            VerifyMethodSignatureMutability(implDisplayName, interfaceName, mm.Method, ifaceTarget, diagnostics);
            var methodScope = memberScope.CreateFunctionBoundaryChild();
            if (memberScope.ThisType is not null)
                methodScope.ThisType = mm.Method.IsMutable ? memberScope.ThisType.AsMutable() : memberScope.ThisType.AsReadOnly();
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
                RegisterMemberMethod(mm.Method, implDisplayName, memberScope, diagnostics, implementedMethods, seenOwnMethodsByName);
                break;
            case DelegateAllDecl da:
                AnalyzeDelegateAll(da, interfaceName, memberScope, diagnostics, delegatedInterfaces);
                break;
            case DelegateMemberDecl dm:
                AnalyzeDelegateMember(dm, implDisplayName, interfaceName, memberScope, diagnostics, delegatedInterfaces);
                break;
        }
    }

    private void RegisterMemberMethod(
        FunctionDecl method,
        string implDisplayName,
        SemanticScope memberScope,
        IDiagnosticSink diagnostics,
        List<FunctionDecl> implementedMethods,
        Dictionary<string, List<FunctionDecl>> seenOwnMethodsByName)
    {
        if (seenOwnMethodsByName.TryGetValue(method.Name, out var earlierMethods))
        {
            OverloadResolver.CheckOverloadDuplicateAndShadowing(
                earlierMethods,
                method,
                implDisplayName,
                symbols,
                memberScope,
                diagnostics: null,
                out bool isDup);
            if (isDup)
                diagnostics.Error($"Duplicate overload '{OverloadResolver.FormatCallableSignature(method)}' in '{implDisplayName}'.");
            earlierMethods.Add(method);
        }
        else
        {
            seenOwnMethodsByName[method.Name] = [method];
        }

        implementedMethods.Add(method);
        memberScope.AddMethod(method);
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
        var fieldType = MutabilityValidator.ResolveVarDeclType(varDecl, "field", expressions, symbols, memberScope, diagnostics);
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
            .FirstOrDefault(m => OverloadResolver.MatchesInterfaceContractForOptionalTarget(method, m, ifaceTarget, symbols));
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
            bool hasImpl = implementedMethods.Any(m =>
                OverloadResolver.MatchesInterfaceContractForOptionalTarget(m, reqMethod, ifaceTarget, symbols));
            if (hasImpl || IsMethodDelegated(reqMethod, ifaceTarget, delegatedInterfaces))
                continue;

            diagnostics.Error($"'{implDisplayName}' does not implement method '{reqMethod.Name}' of interface '{interfaceName}'.");
        }
    }

    private bool IsMethodDelegated(FunctionDecl reqMethod, ShardType? ifaceTarget, HashSet<string> delegatedInterfaces) =>
        delegatedInterfaces.Any(di =>
            symbols.Interfaces.TryGetValue(di, out var decl)
            && decl.Members.OfType<MemberMethodDecl>().Any(m =>
                ReferenceEquals(m.Method, reqMethod)
                || OverloadResolver.MatchesInterfaceContractForOptionalTarget(m.Method, reqMethod, ifaceTarget, symbols)));
}
