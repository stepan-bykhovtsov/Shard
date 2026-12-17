using Shard.Compiler.Ast;

namespace Shard.Compiler.Semantics;

public sealed class ImplementationAnalyzer(
    ISymbolTable symbols,
    IExpressionTypeAnalyzer expressions,
    IStatementAnalyzer statements) : IImplementationAnalyzer
{
    public void AnalyzeFunction(FunctionDecl function, SemanticScope parentScope, IDiagnosticSink diagnostics)
    {
        var scope = parentScope.CreateChild();
        ValidateSignatureTypes(function, diagnostics);
        scope.CurrentFunctionReturnType = ShardType.FromTypeRef(function.ReturnType, symbols);

        AddParametersToScope(function.Parameters, scope);
        ActivateDeclaredCapabilities(function.WithCapabilities, scope, "with", diagnostics);
        AnalyzeFunctionBody(function, scope, diagnostics);
    }

    public void AnalyzeImplementation(ImplementationDecl implementation, IDiagnosticSink diagnostics)
    {
        string interfaceName = implementation.InterfaceType.Name;
        if (!symbols.Interfaces.ContainsKey(interfaceName))
        {
            diagnostics.Error($"Unknown interface '{interfaceName}'.");
            return;
        }

        var implScope = new SemanticScope(new CapabilityContainer());
        foreach (var p in implementation.ConstructorParams)
            TypeCompatibility.ValidateTypeRef(p.Type, symbols, diagnostics);

        AddParametersToScope(implementation.ConstructorParams, implScope);
        ActivateDeclaredCapabilities(implementation.UsesDependencies, implScope, "uses", diagnostics);

        AnalyzeMembers(
            SymbolTable.ImplKey(implementation.Name, interfaceName),
            interfaceName,
            implementation.Members,
            implScope,
            diagnostics);
    }

    public void AnalyzeMembers(
        string implDisplayName,
        string interfaceName,
        IReadOnlyList<MemberDecl> members,
        SemanticScope memberScope,
        IDiagnosticSink diagnostics)
    {
        SeedInterfaceFields(interfaceName, memberScope);

        var implementedMethods = new HashSet<string>();
        var delegatedInterfaces = new HashSet<string>();

        foreach (var member in members)
            AnalyzeMemberDeclaration(member, implDisplayName, interfaceName, memberScope, diagnostics, implementedMethods, delegatedInterfaces);

        foreach (var mm in members.OfType<MemberMethodDecl>())
            AnalyzeFunction(mm.Method, memberScope.CreateChild(), diagnostics);

        VerifyMethodCompleteness(implDisplayName, interfaceName, implementedMethods, delegatedInterfaces, diagnostics);
    }

    public void ActivateDeclaredCapabilities(
        IReadOnlyList<CapabilityRequirement> capabilities,
        SemanticScope scope,
        string clauseName,
        IDiagnosticSink diagnostics)
    {
        foreach (var cap in capabilities)
        {
            string capName = cap.Type.Name;
            if (!CapabilityValidation.TryValidateInterface(
                    symbols,
                    capName,
                    $"Cannot declare library '{capName}' in '{clauseName}' clause.",
                    $"Unknown capability interface '{capName}' in '{clauseName}' clause.",
                    diagnostics))
                continue;

            scope.Capabilities.TryUse(symbols, capName, diagnostics.Error, diagnostics.Warning);
            if (cap.Alias is not null)
                scope.SetLocal(cap.Alias, ShardType.Named(capName));
        }
    }

    private void ValidateSignatureTypes(FunctionDecl function, IDiagnosticSink diagnostics)
    {
        TypeCompatibility.ValidateTypeRef(function.ReturnType, symbols, diagnostics);
        foreach (var p in function.Parameters)
            TypeCompatibility.ValidateTypeRef(p.Type, symbols, diagnostics);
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
            memberScope.SetLocal(ifaceField.Name, ShardType.FromTypeRef(ifaceField.Type, symbols));
    }

    private void AnalyzeMemberDeclaration(
        MemberDecl member,
        string implDisplayName,
        string interfaceName,
        SemanticScope memberScope,
        IDiagnosticSink diagnostics,
        HashSet<string> implementedMethods,
        HashSet<string> delegatedInterfaces)
    {
        switch (member)
        {
            case MemberFieldDecl mf:
                AnalyzeMemberField(mf, memberScope, diagnostics);
                break;
            case MemberVarDecl mv:
                statements.AnalyzeStatement(mv.VarDecl, memberScope, diagnostics);
                break;
            case MemberAssignDecl ma:
                AnalyzeMemberAssign(ma, interfaceName, memberScope, diagnostics);
                break;
            case MemberMethodDecl mm:
                implementedMethods.Add(mm.Method.Name);
                memberScope.Methods[mm.Method.Name] = mm.Method;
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
        TypeCompatibility.ValidateTypeRef(mf.Field.Type, symbols, diagnostics);
        var fieldType = ShardType.FromTypeRef(mf.Field.Type, symbols);
        memberScope.SetLocal(mf.Field.Name, fieldType);

        if (mf.Field.Initializer is not null)
        {
            var initType = expressions.AnalyzeShardType(mf.Field.Initializer, memberScope, diagnostics);
            if (!TypeCompatibility.IsAssignable(initType, fieldType, symbols))
                diagnostics.Error($"Cannot initialize field '{mf.Field.Name}' of type '{fieldType.DisplayName}' with '{initType.DisplayName}'.");
        }
    }

    private void AnalyzeMemberAssign(MemberAssignDecl ma, string interfaceName, SemanticScope memberScope, IDiagnosticSink diagnostics)
    {
        var field = symbols.FindField(interfaceName, ma.Name);
        if (field is null)
            diagnostics.Error($"Interface '{interfaceName}' does not have field '{ma.Name}'.");

        var valueType = expressions.AnalyzeShardType(ma.Value, memberScope, diagnostics);
        if (field is not null)
        {
            var fieldType = ShardType.FromTypeRef(field.Type, symbols);
            if (!TypeCompatibility.IsAssignable(valueType, fieldType, symbols))
                diagnostics.Error($"Cannot assign value of type '{valueType.DisplayName}' to field '{ma.Name}' of type '{fieldType.DisplayName}'.");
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
            delegatedInterfaces.Add(part);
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

        string delegatedName = dm.InterfaceType.Name;
        if (!symbols.Interfaces.ContainsKey(delegatedName))
        {
            diagnostics.Error($"Unknown interface '{delegatedName}' in delegation clause of '{implDisplayName}'.");
            return;
        }

        if (!symbols.GetInterfaceClosure(interfaceName).Contains(delegatedName))
        {
            diagnostics.Error($"Interface '{delegatedName}' is not part of '{interfaceName}'.");
            return;
        }

        foreach (var part in symbols.GetInterfaceClosure(delegatedName))
            delegatedInterfaces.Add(part);
    }

    private void VerifyMethodCompleteness(
        string implDisplayName,
        string interfaceName,
        HashSet<string> implementedMethods,
        HashSet<string> delegatedInterfaces,
        IDiagnosticSink diagnostics)
    {
        foreach (var reqMethod in symbols.GetAllInterfaceMethods(interfaceName))
        {
            if (implementedMethods.Contains(reqMethod.Name) || IsMethodDelegated(reqMethod.Name, delegatedInterfaces))
                continue;

            diagnostics.Error($"'{implDisplayName}' does not implement method '{reqMethod.Name}' of interface '{interfaceName}'.");
        }
    }

    private bool IsMethodDelegated(string methodName, HashSet<string> delegatedInterfaces) =>
        delegatedInterfaces.Any(di =>
            symbols.Interfaces.TryGetValue(di, out var decl)
            && decl.Members.OfType<MemberMethodDecl>().Any(m => m.Method.Name == methodName));
}
