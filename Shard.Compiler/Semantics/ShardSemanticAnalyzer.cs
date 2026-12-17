using Shard.Compiler.Ast;

namespace Shard.Compiler.Semantics;

public sealed class ShardSemanticAnalyzer : ISemanticAnalyzer
{
    private readonly ISymbolTable _symbols;
    private readonly ExpressionTypeAnalyzer _expressions;
    private readonly IStatementAnalyzer _statements;
    private readonly IImplementationAnalyzer _implementations;

    public ShardSemanticAnalyzer(ISymbolTable symbols)
    {
        _symbols = symbols;
        var expressions = new ExpressionTypeAnalyzer(symbols);
        IImplementationAnalyzer? implementations = null;
        var statements = new StatementAnalyzer(
            symbols,
            expressions,
            new Lazy<IImplementationAnalyzer>(() =>
                implementations ?? throw new InvalidOperationException("ImplementationAnalyzer is not initialized.")));
        expressions.Statements = statements;
        implementations = new ImplementationAnalyzer(symbols, expressions, statements);
        expressions.Implementations = implementations;
        _expressions = expressions;
        _statements = statements;
        _implementations = implementations;
    }

    public IReadOnlyList<Diagnostic> Analyze(IReadOnlyList<CompilationUnit> units)
    {
        (_symbols as SymbolTable)?.ClearSemanticResolutions();
        var diagnostics = new DiagnosticSink();
        var seenErrors = new HashSet<string>();

        foreach (var unit in units)
        {
            string fileName = Path.GetFileName(unit.FilePath);
            foreach (var decl in unit.Declarations)
                AnalyzeDeclaration(decl, fileName, seenErrors, diagnostics);
        }

        return diagnostics.Items;
    }

    private void AnalyzeDeclaration(
        TopLevelDecl decl,
        string fileName,
        HashSet<string> seenErrors,
        DiagnosticSink diagnostics)
    {
        switch (decl)
        {
            case InterfaceDecl iface:
                AnalyzeInterfaceDecl(iface, diagnostics.ForContext($"{fileName} -> interface {iface.Name}"));
                break;

            case LibraryDecl lib:
                AnalyzeLibraryDecl(lib, diagnostics.ForContext($"{fileName} -> library {lib.Name}"));
                break;

            case DataDecl data:
                AnalyzeDataDecl(data, diagnostics.ForContext($"{fileName} -> data {data.Name}"));
                break;

            case ErrorDecl err:
                AnalyzeErrorDecl(err, seenErrors, diagnostics.ForContext($"{fileName} -> error {err.Name}"));
                break;

            case FunctionDecl fn:
                var fnCaps = new CapabilityContainer();
                AmbientCapabilities.SeedDefaults(fnCaps, _symbols);
                _implementations.AnalyzeFunction(
                    fn,
                    new SemanticScope(fnCaps),
                    diagnostics.ForContext($"{fileName} -> {fn.Name}"));
                break;

            case ImplementationDecl impl:
                _implementations.AnalyzeImplementation(
                    impl,
                    diagnostics.ForContext($"{fileName} -> {SymbolTable.ImplKey(impl.Name, impl.InterfaceType.Name)}"));
                break;
        }
    }

    private void AnalyzeLibraryDecl(LibraryDecl lib, IDiagnosticSink diagnostics)
    {
        if (lib.InterfaceType is { } ifaceType)
        {
            if (!_symbols.Interfaces.TryGetValue(ifaceType.Name, out var ifaceDecl))
                diagnostics.Error($"Unknown library interface '{ifaceType.Name}'.");
            else if (!ifaceDecl.IsLibrary)
                diagnostics.Error($"Library '{lib.Name}' cannot implement non-library interface '{ifaceType.Name}'.");
        }

        var libScope = new SemanticScope(new CapabilityContainer());
        var implementedMethods = new HashSet<string>();
        bool delegatesAll = false;

        foreach (var member in lib.Members)
        {
            switch (member)
            {
                case MemberFieldDecl mf:
                    if (mf.Field.IsInner)
                        diagnostics.Error($"Modifier 'inner' is not allowed on field '{mf.Field.Name}' in library '{lib.Name}'.");
                    TypeCompatibility.ValidateTypeRef(mf.Field.Type, _symbols, diagnostics);
                    var libFieldType = ShardType.FromTypeRef(mf.Field.Type, _symbols);
                    if (mf.Field.Initializer is not null)
                    {
                        var initType = _expressions.AnalyzeExprWithExpected(mf.Field.Initializer, libFieldType, libScope, diagnostics);
                        if (!TypeCompatibility.IsAssignable(initType, libFieldType, _symbols))
                            diagnostics.Error($"Cannot initialize field '{mf.Field.Name}' in library '{lib.Name}' with value of type '{initType.DisplayName}'.");
                    }
                    libScope.SetLocal(mf.Field.Name, libFieldType, isVar: mf.Field.IsVar);
                    break;

                case MemberVarDecl mv:
                    if (mv.VarDecl.IsInner)
                        diagnostics.Error($"Modifier 'inner' is not allowed on field '{mv.VarDecl.Name}' in library '{lib.Name}'.");
                    _statements.AnalyzeStatement(mv.VarDecl, libScope, diagnostics);
                    break;

                case MemberMethodDecl mm:
                    implementedMethods.Add(mm.Method.Name);
                    libScope.Methods[mm.Method.Name] = mm.Method;
                    break;

                case DelegateAllDecl da:
                    if (lib.InterfaceType is null)
                        diagnostics.Error($"Library '{lib.Name}' cannot use 'by' delegation without implementing a 'library interface'.");
                    else if (da.Target is not IdentifierExpr targetId || !_symbols.Libraries.ContainsKey(targetId.Name))
                        diagnostics.Error($"Library delegation 'by' in '{lib.Name}' requires a valid library name.");
                    else
                        delegatesAll = true;
                    break;
            }
        }

        foreach (var mm in lib.Members.OfType<MemberMethodDecl>())
        {
            if (mm.Method.Body is ExpressionBody { Expression: StringLiteralExpr { Value: "DONE BY COMPILER" } })
                continue;

            _implementations.AnalyzeFunction(mm.Method, libScope, diagnostics);
        }

        if (lib.InterfaceType is { } reqIface && _symbols.Interfaces.ContainsKey(reqIface.Name) && !delegatesAll)
        {
            foreach (var reqMethod in _symbols.GetAllInterfaceMethods(reqIface.Name))
            {
                if (!implementedMethods.Contains(reqMethod.Name))
                    diagnostics.Error($"Library '{lib.Name}' does not implement method '{reqMethod.Name}' of library interface '{reqIface.Name}'.");
            }
        }
    }

    private void AnalyzeInterfaceDecl(InterfaceDecl iface, IDiagnosticSink diagnostics)
    {
        ValidateTypeParameters(iface.TypeParams, diagnostics);
        foreach (var member in iface.Members)
        {
            switch (member)
            {
                case MemberFieldDecl mf:
                    if (mf.Field.IsInner)
                        diagnostics.Error($"Modifier 'inner' is not allowed on field '{mf.Field.Name}' in interface '{iface.Name}'.");
                    if (mf.Field.Initializer is not null)
                        diagnostics.Error($"Interface field '{mf.Field.Name}' in '{iface.Name}' cannot have an initializer.");
                    TypeCompatibility.ValidateTypeRef(mf.Field.Type, _symbols, diagnostics);
                    break;
                case MemberVarDecl mv:
                    if (mv.VarDecl.IsInner)
                        diagnostics.Error($"Modifier 'inner' is not allowed on field '{mv.VarDecl.Name}' in interface '{iface.Name}'.");
                    diagnostics.Error($"Field '{mv.VarDecl.Name}' in interface '{iface.Name}' must have an explicit type.");
                    break;
            }
        }
    }

    private void AnalyzeDataDecl(DataDecl data, IDiagnosticSink diagnostics)
    {
        ValidateTypeParameters(data.TypeParams, diagnostics);
        var dataScope = new SemanticScope(new CapabilityContainer());
        dataScope.AddTypeParams(data.TypeParams);

        foreach (var field in data.Fields)
        {
            if (field.IsInner)
                diagnostics.Error($"Modifier 'inner' is not allowed on field '{field.Name}' in data type '{data.Name}'.");
            TypeCompatibility.ValidateTypeRef(field.Type, _symbols, diagnostics);
            if (field.Initializer is not null)
            {
                var fieldType = ShardType.FromTypeRef(field.Type, _symbols);
                var initType = _expressions.AnalyzeExprWithExpected(field.Initializer, fieldType, dataScope, diagnostics);
                if (!TypeCompatibility.IsAssignable(initType, fieldType, _symbols))
                    diagnostics.Error($"Cannot initialize field '{field.Name}' of data type '{data.Name}' with value of type '{initType.DisplayName}'.");
            }
        }
    }

    private void ValidateTypeParameters(IReadOnlyList<TypeParameter>? typeParams, IDiagnosticSink diagnostics)
    {
        if (typeParams is null)
            return;

        foreach (var tp in typeParams)
        {
            if (tp.Constraint is { } constraint && !_symbols.Interfaces.ContainsKey(constraint.Name))
                diagnostics.Error($"Constraint '{constraint.Name}' on type parameter '{tp.Name}' must be a known interface.");
        }
    }

    private void AnalyzeErrorDecl(ErrorDecl err, HashSet<string> seenErrors, IDiagnosticSink diagnostics)
    {
        if (!seenErrors.Add(err.Name))
            diagnostics.Error($"Duplicate error declaration '{err.Name}'.");

        var seenVariants = new HashSet<string>();
        foreach (var variant in err.Variants)
        {
            if (!seenVariants.Add(variant.Name))
                diagnostics.Error($"Duplicate variant '{variant.Name}' in error '{err.Name}'.");

            ValidateVariantFields(err.Name, variant, diagnostics);
        }
    }

    private void ValidateVariantFields(string errorName, ErrorVariantDecl variant, IDiagnosticSink diagnostics)
    {
        foreach (var field in variant.Fields)
        {
            if (field.Type.ErrorType is not null || field.Type.Name == "void" || !_symbols.IsKnownType(field.Type.Name))
            {
                diagnostics.Error(
                    $"Unknown or invalid type '{field.Type.Name}' for field '{field.Name ?? "<unnamed>"}' in error variant '{errorName}.{variant.Name}'.");
            }
        }
    }
}
