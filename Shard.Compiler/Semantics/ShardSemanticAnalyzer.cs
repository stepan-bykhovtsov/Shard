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
        (_symbols as SymbolTable)?.PrepareUnitsForAnalysis(units, diagnostics);
        var seenErrors = new HashSet<string>();

        foreach (var unit in units)
        {
            string fileName = Path.GetFileName(unit.FilePath);
            var unitScope = (_symbols as SymbolTable)?.GetUnitScope(unit);
            foreach (var decl in unit.Declarations)
                AnalyzeDeclaration(decl, fileName, unitScope, seenErrors, diagnostics);
        }

        return diagnostics.Items;
    }

    private void AnalyzeDeclaration(
        TopLevelDecl decl,
        string fileName,
        UnitImportScope? unitScope,
        HashSet<string> seenErrors,
        DiagnosticSink diagnostics)
    {
        switch (decl)
        {
            case InterfaceDecl iface:
                AnalyzeInterfaceDecl(iface, unitScope, diagnostics.ForContext($"{fileName} -> interface {iface.Name}"));
                break;

            case LibraryDecl lib:
                AnalyzeLibraryDecl(lib, unitScope, diagnostics.ForContext($"{fileName} -> library {SymbolTable.LibraryKey(lib)}"));
                break;

            case DataDecl data:
                AnalyzeDataDecl(data, unitScope, diagnostics.ForContext($"{fileName} -> data {data.Name}"));
                break;

            case ErrorDecl err:
                AnalyzeErrorDecl(err, unitScope, seenErrors, diagnostics.ForContext($"{fileName} -> error {err.Name}"));
                break;

            case FunctionDecl fn:
                var fnCaps = new CapabilityContainer();
                AmbientCapabilities.SeedDefaults(fnCaps, _symbols);
                var fnScope = new SemanticScope(fnCaps) { UnitScope = unitScope };
                _implementations.AnalyzeFunction(
                    fn,
                    fnScope,
                    diagnostics.ForContext($"{fileName} -> {fn.Name}"));
                break;

            case TestDecl testDecl:
                var testCaps = new CapabilityContainer();
                AmbientCapabilities.SeedDefaults(testCaps, _symbols);
                var testScope = new SemanticScope(testCaps) { UnitScope = unitScope };
                _statements.AnalyzeTestNode(
                    testDecl.Test,
                    testScope,
                    diagnostics.ForContext($"{fileName} -> test"));
                break;

            case ImplementationDecl impl:
                if (_implementations is ImplementationAnalyzer concreteImpl)
                {
                    concreteImpl.AnalyzeImplementation(
                        impl,
                        unitScope,
                        diagnostics.ForContext($"{fileName} -> {SymbolTable.ImplKey(impl.Name, impl.InterfaceType.Name)}"));
                }
                else
                {
                    _implementations.AnalyzeImplementation(
                        impl,
                        diagnostics.ForContext($"{fileName} -> {SymbolTable.ImplKey(impl.Name, impl.InterfaceType.Name)}"));
                }
                break;
        }
    }

    private void AnalyzeLibraryDecl(LibraryDecl lib, UnitImportScope? unitScope, IDiagnosticSink diagnostics)
    {
        string libDisplayName = SymbolTable.LibraryKey(lib);
        string? resolvedLibIfaceName = null;
        if (lib.InterfaceType is { } ifaceType)
        {
            resolvedLibIfaceName = _symbols.ResolveTypeRefName(ifaceType);
            if (!_symbols.Interfaces.TryGetValue(resolvedLibIfaceName, out var ifaceDecl))
                diagnostics.Error($"Unknown library interface '{ifaceType.Name}'.");
            else if (!ifaceDecl.IsLibrary)
                diagnostics.Error($"Library '{libDisplayName}' cannot implement non-library interface '{ifaceType.Name}'.");
        }

        var libCaps = new CapabilityContainer();
        AmbientCapabilities.SeedDefaults(libCaps, _symbols);
        var libScope = new SemanticScope(libCaps) { UnitScope = unitScope };
        var ownMethods = new List<FunctionDecl>();
        var seenMethodsByName = new Dictionary<string, List<FunctionDecl>>(StringComparer.Ordinal);
        bool delegatesAll = false;

        foreach (var member in lib.Members)
        {
            switch (member)
            {
                case MemberFieldDecl mf:
                    if (mf.Field.IsInner)
                        diagnostics.Error($"Modifier 'inner' is not allowed on field '{mf.Field.Name}' in library '{libDisplayName}'.");
                    if (mf.Field.IsVar)
                        diagnostics.Error($"Mutable 'var' field '{mf.Field.Name}' is not allowed in library '{libDisplayName}'.");
                    if (mf.Field.Type.IsMutable)
                        diagnostics.Error($"Mutable modifier 'mut' is not allowed on field '{mf.Field.Name}' in library '{libDisplayName}'.");
                    TypeCompatibility.ValidateTypeRef(mf.Field.Type, _symbols, diagnostics, libScope);
                    var libFieldType = ShardType.FromTypeRef(mf.Field.Type, _symbols);
                    if (mf.Field.Initializer is not null)
                    {
                        var initType = _expressions.AnalyzeExprWithExpected(mf.Field.Initializer, libFieldType, libScope, diagnostics);
                        if (!TypeCompatibility.IsAssignable(initType, libFieldType, _symbols))
                            diagnostics.Error($"Cannot initialize field '{mf.Field.Name}' in library '{libDisplayName}' with value of type '{initType.DisplayName}'.");
                    }
                    libScope.SetLocal(mf.Field.Name, libFieldType, isVar: false);
                    break;

                case MemberVarDecl mv:
                    if (mv.VarDecl.IsInner)
                        diagnostics.Error($"Modifier 'inner' is not allowed on field '{mv.VarDecl.Name}' in library '{libDisplayName}'.");
                    if (mv.VarDecl.IsVar)
                        diagnostics.Error($"Mutable 'var' member '{mv.VarDecl.Name}' is not allowed in library '{libDisplayName}'.");
                    if (mv.VarDecl.IsMutable || (mv.VarDecl.ExplicitType?.IsMutable ?? false))
                        diagnostics.Error($"Mutable modifier 'mut' is not allowed on member '{mv.VarDecl.Name}' in library '{libDisplayName}'.");
                    var safeDecl = mv.VarDecl with { IsVar = false, IsMutable = false };
                    _statements.AnalyzeStatement(safeDecl, libScope, diagnostics);
                    if (libScope.LookupDeclaredShardType(mv.VarDecl.Name) is { IsMutableType: true } inferredLibType)
                        diagnostics.Error($"Mutable member type '{inferredLibType.DisplayName}' for '{mv.VarDecl.Name}' is not allowed in library '{libDisplayName}'.");
                    break;

                case MemberMethodDecl mm:
                    if (mm.Method.IsMutable)
                        diagnostics.Error($"Mutable method 'mut fun {mm.Method.Name}' is not allowed in library '{libDisplayName}'.");
                    if (seenMethodsByName.TryGetValue(mm.Method.Name, out var earlierLibMethods))
                    {
                        OverloadResolver.CheckOverloadDuplicateAndShadowing(
                            earlierLibMethods,
                            mm.Method,
                            $"library '{libDisplayName}'",
                            _symbols,
                            libScope,
                            lib.InterfaceType is null ? diagnostics : null,
                            out bool isDup);
                        if (isDup && lib.InterfaceType is not null)
                            diagnostics.Error($"Duplicate overload '{OverloadResolver.FormatCallableSignature(mm.Method)}' in library '{libDisplayName}'.");
                        earlierLibMethods.Add(mm.Method);
                    }
                    else
                    {
                        seenMethodsByName[mm.Method.Name] = [mm.Method];
                    }
                    ownMethods.Add(mm.Method);
                    libScope.AddMethod(mm.Method);
                    break;

                case DelegateAllDecl da:
                    if (lib.InterfaceType is null)
                    {
                        diagnostics.Error($"Library '{libDisplayName}' cannot use 'by' delegation without implementing a 'library interface'.");
                    }
                    else
                    {
                        LibraryDecl? targetLib = null;
                        if (da.Target is ImplRefExpr targetRef)
                        {
                            string? targetKey = unitScope?.ResolveImplKey(
                                targetRef.Namespace,
                                targetRef.ImplName,
                                targetRef.InterfaceType,
                                isLibrary: true,
                                libScope,
                                diagnostics);
                            if (targetKey is not null)
                            {
                                (_symbols as SymbolTable)?.RecordResolvedExprSymbol(targetRef, targetKey);
                                _symbols.Libraries.TryGetValue(targetKey, out targetLib);
                            }
                            else
                            {
                                targetLib = _symbols.FindLibrary(targetRef.ImplName, _symbols.ResolveTypeRefName(targetRef.InterfaceType));
                            }
                        }

                        if (targetLib is null)
                        {
                            diagnostics.Error($"Library delegation 'by' in '{libDisplayName}' requires a valid '<Name>:<LibraryInterface>' library.");
                        }
                        else if (resolvedLibIfaceName is not null && _symbols.ResolveTypeRefName(targetLib.InterfaceType!) != resolvedLibIfaceName)
                        {
                            diagnostics.Error($"Library delegation 'by' in '{libDisplayName}' expects a library implementing '{lib.InterfaceType.Name}', got '{targetLib.Name}:{targetLib.InterfaceType!.Name}'.");
                        }
                        else if (ReferenceEquals(targetLib, lib))
                        {
                            diagnostics.Error($"Library '{libDisplayName}' cannot delegate to itself.");
                        }
                        else
                        {
                            delegatesAll = true;
                        }
                    }
                    break;
            }
        }

        foreach (var mm in lib.Members.OfType<MemberMethodDecl>())
        {
            if (mm.Method.Body is ExpressionBody { Expression: StringLiteralExpr { Value: "DONE BY COMPILER" } })
                continue;

            _implementations.AnalyzeFunction(mm.Method, libScope, diagnostics);
        }

        if (lib.InterfaceType is { } reqIface && resolvedLibIfaceName is not null && _symbols.Interfaces.ContainsKey(resolvedLibIfaceName) && !delegatesAll)
        {
            foreach (var reqMethod in _symbols.GetAllInterfaceMethods(resolvedLibIfaceName))
            {
                if (!ownMethods.Any(m => OverloadResolver.MatchesInterfaceContract(m, reqMethod, null, _symbols)))
                    diagnostics.Error($"Library '{libDisplayName}' does not implement method '{OverloadResolver.FormatCallableSignature(reqMethod)}' of library interface '{reqIface.Name}'.");
            }
        }
    }

    private void AnalyzeInterfaceDecl(InterfaceDecl iface, UnitImportScope? unitScope, IDiagnosticSink diagnostics)
    {
        var ifaceScope = new SemanticScope(new CapabilityContainer()) { UnitScope = unitScope };
        ifaceScope.AddTypeParams(iface.TypeParams);
        ValidateTypeParameters(iface.TypeParams, ifaceScope, diagnostics);
        foreach (var baseRef in iface.BaseInterfaces)
            TypeCompatibility.ValidateTypeRef(baseRef, _symbols, diagnostics, ifaceScope);

        var seenIfaceMethods = new Dictionary<string, List<FunctionDecl>>(StringComparer.Ordinal);
        foreach (var member in iface.Members)
        {
            switch (member)
            {
                case MemberFieldDecl mf:
                    if (mf.Field.IsInner)
                        diagnostics.Error($"Modifier 'inner' is not allowed on field '{mf.Field.Name}' in interface '{iface.Name}'.");
                    if (iface.IsLibrary && (mf.Field.IsVar || mf.Field.Type.IsMutable))
                        diagnostics.Error($"Mutable members ('var'/'mut') are not allowed in library interface '{iface.Name}'.");
                    if (mf.Field.Initializer is not null)
                        diagnostics.Error($"Interface field '{mf.Field.Name}' in '{iface.Name}' cannot have an initializer.");
                    TypeCompatibility.ValidateTypeRef(mf.Field.Type, _symbols, diagnostics, ifaceScope);
                    break;
                case MemberVarDecl mv:
                    if (mv.VarDecl.IsInner)
                        diagnostics.Error($"Modifier 'inner' is not allowed on field '{mv.VarDecl.Name}' in interface '{iface.Name}'.");
                    if (iface.IsLibrary && (mv.VarDecl.IsVar || mv.VarDecl.IsMutable || (mv.VarDecl.ExplicitType?.IsMutable ?? false)))
                        diagnostics.Error($"Mutable members ('var'/'mut') are not allowed in library interface '{iface.Name}'.");
                    diagnostics.Error($"Field '{mv.VarDecl.Name}' in interface '{iface.Name}' must have an explicit type.");
                    break;
                case MemberMethodDecl mm:
                    if (iface.IsLibrary && mm.Method.IsMutable)
                        diagnostics.Error($"Mutable method 'mut fun {mm.Method.Name}' is not allowed in library interface '{iface.Name}'.");
                    var methodScope = ifaceScope.CreateChild();
                    methodScope.AddTypeParams(mm.Method.TypeParams);
                    ValidateTypeParameters(mm.Method.TypeParams, methodScope, diagnostics);
                    TypeCompatibility.ValidateTypeRef(mm.Method.ReturnType, _symbols, diagnostics, methodScope);
                    foreach (var p in mm.Method.Parameters)
                        TypeCompatibility.ValidateTypeRef(p.Type, _symbols, diagnostics, methodScope);
                    foreach (var c in mm.Method.WithCapabilities)
                        TypeCompatibility.ValidateTypeRef(c.Type, _symbols, diagnostics, methodScope);
                    if (seenIfaceMethods.TryGetValue(mm.Method.Name, out var earlierIface))
                    {
                        OverloadResolver.CheckOverloadDuplicateAndShadowing(
                            earlierIface,
                            mm.Method,
                            $"interface '{iface.Name}'",
                            _symbols,
                            ifaceScope,
                            diagnostics,
                            out _);
                        earlierIface.Add(mm.Method);
                    }
                    else
                    {
                        seenIfaceMethods[mm.Method.Name] = [mm.Method];
                    }
                    break;
            }
        }
    }

    private void AnalyzeDataDecl(DataDecl data, UnitImportScope? unitScope, IDiagnosticSink diagnostics)
    {
        var dataScope = new SemanticScope(new CapabilityContainer()) { UnitScope = unitScope };
        dataScope.AddTypeParams(data.TypeParams);
        ValidateTypeParameters(data.TypeParams, dataScope, diagnostics);

        foreach (var field in data.Fields)
        {
            if (field.IsInner)
                diagnostics.Error($"Modifier 'inner' is not allowed on field '{field.Name}' in data type '{data.Name}'.");
            TypeCompatibility.ValidateTypeRef(field.Type, _symbols, diagnostics, dataScope);
            if (field.Initializer is not null)
            {
                var fieldType = ShardType.FromTypeRef(field.Type, _symbols);
                var initType = _expressions.AnalyzeExprWithExpected(field.Initializer, fieldType, dataScope, diagnostics);
                if (!TypeCompatibility.IsAssignable(initType, fieldType, _symbols))
                    diagnostics.Error($"Cannot initialize field '{field.Name}' of data type '{data.Name}' with value of type '{initType.DisplayName}'.");
            }
        }
    }

    private void ValidateTypeParameters(IReadOnlyList<TypeParameter>? typeParams, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (typeParams is null)
            return;

        foreach (var tp in typeParams)
        {
            if (tp.Constraint is { } constraint)
            {
                TypeCompatibility.ValidateTypeRef(constraint, _symbols, diagnostics, scope);
                if (!_symbols.Interfaces.ContainsKey(_symbols.ResolveTypeRefName(constraint)))
                    diagnostics.Error($"Constraint '{constraint.Name}' on type parameter '{tp.Name}' must be a known interface.");
            }
        }
    }

    private void AnalyzeErrorDecl(ErrorDecl err, UnitImportScope? unitScope, HashSet<string> seenErrors, IDiagnosticSink diagnostics)
    {
        string canonicalErr = _symbols.GetCanonicalKey(err);
        if (!seenErrors.Add(canonicalErr))
            diagnostics.Error($"Duplicate error declaration '{err.Name}'.");

        var errScope = new SemanticScope(new CapabilityContainer()) { UnitScope = unitScope };
        var seenVariants = new HashSet<string>();
        foreach (var variant in err.Variants)
        {
            if (!seenVariants.Add(variant.Name))
                diagnostics.Error($"Duplicate variant '{variant.Name}' in error '{err.Name}'.");

            ValidateVariantFields(err.Name, variant, errScope, diagnostics);
        }
    }

    private void ValidateVariantFields(string errorName, ErrorVariantDecl variant, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        foreach (var field in variant.Fields)
        {
            TypeCompatibility.ValidateTypeRef(field.Type, _symbols, diagnostics, scope);
            string resolvedTypeName = _symbols.ResolveTypeRefName(field.Type);
            if (field.Type.ErrorType is not null || resolvedTypeName == "void" || !_symbols.IsKnownType(resolvedTypeName))
            {
                diagnostics.Error(
                    $"Unknown or invalid type '{field.Type.Name}' for field '{field.Name ?? "<unnamed>"}' in error variant '{errorName}.{variant.Name}'.");
            }
        }
    }
}
