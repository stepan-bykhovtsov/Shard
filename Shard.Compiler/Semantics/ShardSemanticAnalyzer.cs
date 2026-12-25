using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Calls;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Expressions;
using Shard.Compiler.Semantics.Statements;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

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
                AnalyzeDeclaration(decl, fileName, unit.FilePath, unitScope, seenErrors, diagnostics);
        }

        return diagnostics.Items;
    }

    private void AnalyzeDeclaration(
        TopLevelDecl decl,
        string fileName,
        string filePath,
        UnitImportScope? unitScope,
        HashSet<string> seenErrors,
        DiagnosticSink diagnostics)
    {
        switch (decl)
        {
            case InterfaceDecl iface:
                AnalyzeInterfaceDecl(iface, unitScope, CreateDeclDiagnostics(diagnostics, $"{fileName} -> interface {iface.Name}", filePath, iface));
                break;

            case LibraryDecl lib:
                AnalyzeLibraryDecl(lib, unitScope, CreateDeclDiagnostics(diagnostics, $"{fileName} -> library {SymbolTable.LibraryKey(lib)}", filePath, lib));
                break;

            case DataDecl data:
                AnalyzeDataDecl(data, unitScope, CreateDeclDiagnostics(diagnostics, $"{fileName} -> data {data.Name}", filePath, data));
                break;

            case EnumDecl enumDecl:
                AnalyzeEnumDecl(enumDecl, unitScope, CreateDeclDiagnostics(diagnostics, $"{fileName} -> enum {enumDecl.Name}", filePath, enumDecl));
                break;

            case UnionDecl unionDecl:
                AnalyzeUnionDecl(unionDecl, unitScope, CreateDeclDiagnostics(diagnostics, $"{fileName} -> union {unionDecl.Name}", filePath, unionDecl));
                break;

            case TypeAliasDecl aliasDecl:
                AnalyzeTypeAliasDecl(aliasDecl, unitScope, CreateDeclDiagnostics(diagnostics, $"{fileName} -> typealias {aliasDecl.Name}", filePath, aliasDecl));
                break;

            case ErrorDecl err:
                AnalyzeErrorDecl(err, unitScope, seenErrors, CreateDeclDiagnostics(diagnostics, $"{fileName} -> error {err.Name}", filePath, err));
                break;

            case FunctionDecl fn:
                _implementations.AnalyzeFunction(fn, CreateDefaultScope(unitScope), CreateDeclDiagnostics(diagnostics, $"{fileName} -> {fn.Name}", filePath, fn));
                break;

            case TestDecl testDecl:
                var testDiag = diagnostics.ForContext($"{fileName} -> test", filePath);
                testDiag.CurrentLine = testDecl.Test.Span.Line;
                _statements.AnalyzeTestNode(testDecl.Test, CreateDefaultScope(unitScope), testDiag);
                break;

            case ImplementationDecl impl:
                AnalyzeImplementationDecl(impl, fileName, filePath, unitScope, diagnostics);
                break;
        }
    }

    private static IDiagnosticSink CreateDeclDiagnostics(DiagnosticSink diagnostics, string context, string filePath, AstNode node)
    {
        var sink = diagnostics.ForContext(context, filePath);
        sink.CurrentLine = AstSourceMap.GetLine(node);
        return sink;
    }

    private SemanticScope CreateDefaultScope(UnitImportScope? unitScope)
    {
        var caps = new CapabilityContainer();
        AmbientCapabilities.SeedDefaults(caps, _symbols);
        return new SemanticScope(caps) { UnitScope = unitScope };
    }

    private void AnalyzeImplementationDecl(
        ImplementationDecl impl,
        string fileName,
        string filePath,
        UnitImportScope? unitScope,
        DiagnosticSink diagnostics)
    {
        var ctxDiag = CreateDeclDiagnostics(diagnostics, $"{fileName} -> {SymbolTable.ImplKey(impl.Name, impl.InterfaceType.Name)}", filePath, impl);
        if (_implementations is ImplementationAnalyzer concreteImpl)
            concreteImpl.AnalyzeImplementation(impl, unitScope, ctxDiag);
        else
            _implementations.AnalyzeImplementation(impl, ctxDiag);
    }

    private void AnalyzeLibraryDecl(LibraryDecl lib, UnitImportScope? unitScope, IDiagnosticSink diagnostics)
    {
        string libDisplayName = SymbolTable.LibraryKey(lib);
        string? resolvedLibIfaceName = ValidateLibraryInterface(lib, libDisplayName, diagnostics);

        var libScope = CreateDefaultScope(unitScope);
        var ownMethods = new List<FunctionDecl>();
        var seenMethodsByName = new Dictionary<string, List<FunctionDecl>>(StringComparer.Ordinal);
        bool delegatesAll = false;

        foreach (var member in lib.Members)
        {
            diagnostics.CurrentLine = AstSourceMap.GetLine(member);
            switch (member)
            {
                case MemberFieldDecl mf:
                    AnalyzeLibraryField(mf, libDisplayName, libScope, diagnostics);
                    break;
                case MemberVarDecl mv:
                    AnalyzeLibraryVar(mv, libDisplayName, libScope, diagnostics);
                    break;
                case MemberMethodDecl mm:
                    AnalyzeLibraryMethod(mm, lib, libDisplayName, libScope, ownMethods, seenMethodsByName, diagnostics);
                    break;
                case DelegateAllDecl da:
                    if (AnalyzeLibraryDelegation(da, lib, libDisplayName, resolvedLibIfaceName, unitScope, libScope, diagnostics))
                        delegatesAll = true;
                    break;
            }
        }
        diagnostics.CurrentLine = AstSourceMap.GetLine(lib);

        foreach (var mm in lib.Members.OfType<MemberMethodDecl>())
        {
            if (mm.Method.Body is ExpressionBody { Expression: StringLiteralExpr { Value: "DONE BY COMPILER" } })
                continue;

            _implementations.AnalyzeFunction(mm.Method, libScope, diagnostics);
        }

        VerifyLibraryMethodCompleteness(lib, libDisplayName, resolvedLibIfaceName, delegatesAll, ownMethods, diagnostics);
    }

    private string? ValidateLibraryInterface(LibraryDecl lib, string libDisplayName, IDiagnosticSink diagnostics)
    {
        if (lib.InterfaceType is not { } ifaceType)
            return null;

        string resolved = _symbols.ResolveTypeRefName(ifaceType);
        if (!_symbols.Interfaces.TryGetValue(resolved, out var ifaceDecl))
            diagnostics.Error($"Unknown library interface '{ifaceType.Name}'.");
        else if (!ifaceDecl.IsLibrary)
            diagnostics.Error($"Library '{libDisplayName}' cannot implement non-library interface '{ifaceType.Name}'.");
        return resolved;
    }

    private void AnalyzeLibraryField(MemberFieldDecl mf, string libDisplayName, SemanticScope libScope, IDiagnosticSink diagnostics)
    {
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
    }

    private void AnalyzeLibraryVar(MemberVarDecl mv, string libDisplayName, SemanticScope libScope, IDiagnosticSink diagnostics)
    {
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
    }

    private void AnalyzeLibraryMethod(
        MemberMethodDecl mm,
        LibraryDecl lib,
        string libDisplayName,
        SemanticScope libScope,
        List<FunctionDecl> ownMethods,
        Dictionary<string, List<FunctionDecl>> seenMethodsByName,
        IDiagnosticSink diagnostics)
    {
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
    }

    private bool AnalyzeLibraryDelegation(
        DelegateAllDecl da,
        LibraryDecl lib,
        string libDisplayName,
        string? resolvedLibIfaceName,
        UnitImportScope? unitScope,
        SemanticScope libScope,
        IDiagnosticSink diagnostics)
    {
        if (lib.InterfaceType is null)
        {
            diagnostics.Error($"Library '{libDisplayName}' cannot use 'by' delegation without implementing a 'library interface'.");
            return false;
        }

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
            return false;
        }

        if (resolvedLibIfaceName is not null && _symbols.ResolveTypeRefName(targetLib.InterfaceType!) != resolvedLibIfaceName)
        {
            diagnostics.Error($"Library delegation 'by' in '{libDisplayName}' expects a library implementing '{lib.InterfaceType.Name}', got '{targetLib.Name}:{targetLib.InterfaceType!.Name}'.");
            return false;
        }

        if (ReferenceEquals(targetLib, lib))
        {
            diagnostics.Error($"Library '{libDisplayName}' cannot delegate to itself.");
            return false;
        }

        return true;
    }

    private void VerifyLibraryMethodCompleteness(
        LibraryDecl lib,
        string libDisplayName,
        string? resolvedLibIfaceName,
        bool delegatesAll,
        List<FunctionDecl> ownMethods,
        IDiagnosticSink diagnostics)
    {
        if (lib.InterfaceType is not { } reqIface
            || resolvedLibIfaceName is null
            || !_symbols.Interfaces.ContainsKey(resolvedLibIfaceName)
            || delegatesAll)
        {
            return;
        }

        foreach (var reqMethod in _symbols.GetAllInterfaceMethods(resolvedLibIfaceName))
        {
            if (!ownMethods.Any(m => OverloadResolver.MatchesInterfaceContract(m, reqMethod, null, _symbols)))
                diagnostics.Error($"Library '{libDisplayName}' does not implement method '{OverloadResolver.FormatCallableSignature(reqMethod)}' of library interface '{reqIface.Name}'.");
        }
    }

    private void AnalyzeInterfaceDecl(InterfaceDecl iface, UnitImportScope? unitScope, IDiagnosticSink diagnostics)
    {
        var ifaceScope = new SemanticScope(new CapabilityContainer()) { UnitScope = unitScope };
        ifaceScope.AddTypeParams(iface.TypeParams);
        TypeCompatibility.ValidateTypeParameters(iface.TypeParams, _symbols, diagnostics, ifaceScope);
        foreach (var baseRef in iface.BaseInterfaces)
            TypeCompatibility.ValidateTypeRef(baseRef, _symbols, diagnostics, ifaceScope);

        var seenIfaceMethods = new Dictionary<string, List<FunctionDecl>>(StringComparer.Ordinal);
        foreach (var member in iface.Members)
        {
            diagnostics.CurrentLine = AstSourceMap.GetLine(member);
            switch (member)
            {
                case MemberFieldDecl mf:
                    AnalyzeInterfaceField(mf, iface, ifaceScope, diagnostics);
                    break;
                case MemberVarDecl mv:
                    if (mv.VarDecl.IsInner)
                        diagnostics.Error($"Modifier 'inner' is not allowed on field '{mv.VarDecl.Name}' in interface '{iface.Name}'.");
                    if (iface.IsLibrary && (mv.VarDecl.IsVar || mv.VarDecl.IsMutable || (mv.VarDecl.ExplicitType?.IsMutable ?? false)))
                        diagnostics.Error($"Mutable members ('var'/'mut') are not allowed in library interface '{iface.Name}'.");
                    diagnostics.Error($"Field '{mv.VarDecl.Name}' in interface '{iface.Name}' must have an explicit type.");
                    break;
                case MemberMethodDecl mm:
                    AnalyzeInterfaceMethod(mm, iface, ifaceScope, seenIfaceMethods, diagnostics);
                    break;
            }
        }
        diagnostics.CurrentLine = AstSourceMap.GetLine(iface);
    }

    private void AnalyzeInterfaceField(MemberFieldDecl mf, InterfaceDecl iface, SemanticScope ifaceScope, IDiagnosticSink diagnostics)
    {
        if (mf.Field.IsInner)
            diagnostics.Error($"Modifier 'inner' is not allowed on field '{mf.Field.Name}' in interface '{iface.Name}'.");
        if (iface.IsLibrary && (mf.Field.IsVar || mf.Field.Type.IsMutable))
            diagnostics.Error($"Mutable members ('var'/'mut') are not allowed in library interface '{iface.Name}'.");
        if (mf.Field.Initializer is not null)
            diagnostics.Error($"Interface field '{mf.Field.Name}' in '{iface.Name}' cannot have an initializer.");
        TypeCompatibility.ValidateTypeRef(mf.Field.Type, _symbols, diagnostics, ifaceScope);
    }

    private void AnalyzeInterfaceMethod(
        MemberMethodDecl mm,
        InterfaceDecl iface,
        SemanticScope ifaceScope,
        Dictionary<string, List<FunctionDecl>> seenIfaceMethods,
        IDiagnosticSink diagnostics)
    {
        if (iface.IsLibrary && mm.Method.IsMutable)
            diagnostics.Error($"Mutable method 'mut fun {mm.Method.Name}' is not allowed in library interface '{iface.Name}'.");

        var methodScope = ifaceScope.CreateChild();
        methodScope.AddTypeParams(mm.Method.TypeParams);
        TypeCompatibility.ValidateTypeParameters(mm.Method.TypeParams, _symbols, diagnostics, methodScope);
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
    }

    private void AnalyzeDataDecl(DataDecl data, UnitImportScope? unitScope, IDiagnosticSink diagnostics)
    {
        var dataScope = new SemanticScope(new CapabilityContainer()) { UnitScope = unitScope };
        dataScope.AddTypeParams(data.TypeParams);
        TypeCompatibility.ValidateTypeParameters(data.TypeParams, _symbols, diagnostics, dataScope);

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

    private void AnalyzeEnumDecl(EnumDecl enumDecl, UnitImportScope? unitScope, IDiagnosticSink diagnostics)
    {
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var seenValues = new HashSet<string>(StringComparer.Ordinal);
        string? valueTypeName = null;
        if (enumDecl.ValueType is not null)
        {
            var enumScope = new SemanticScope(new CapabilityContainer()) { UnitScope = unitScope };
            TypeCompatibility.ValidateTypeRef(enumDecl.ValueType, _symbols, diagnostics, enumScope);
            if (!EnumBuiltins.IsAllowedValueType(enumDecl.ValueType))
                diagnostics.Error($"Enum '{enumDecl.Name}' value type '{enumDecl.ValueType.Name}' must be an integer type, 'char', or 'string'.");
            valueTypeName = NumericTypes.Canonicalize(enumDecl.ValueType.Name);
        }

        foreach (var variant in enumDecl.Variants)
        {
            diagnostics.CurrentLine = AstSourceMap.GetLine(variant);
            if (!seenNames.Add(variant.Name))
                diagnostics.Error($"Duplicate variant '{variant.Name}' in enum '{enumDecl.Name}'.");

            if (enumDecl.ValueType is null)
            {
                if (variant.Value is not null)
                    diagnostics.Error($"Plain enum variant '{enumDecl.Name}::{variant.Name}' cannot have an explicit value.");
                continue;
            }

            if (variant.Value is null)
            {
                diagnostics.Error($"Typed enum variant '{enumDecl.Name}::{variant.Name}' must specify an explicit value.");
                continue;
            }

            var enumScope = new SemanticScope(new CapabilityContainer()) { UnitScope = unitScope };
            var expectedVal = ShardType.Named(valueTypeName!);
            var valType = _expressions.AnalyzeExprWithExpected(variant.Value, expectedVal, enumScope, diagnostics);
            if (!TypeCompatibility.IsAssignable(valType, expectedVal, _symbols))
                diagnostics.Error($"Enum variant '{enumDecl.Name}::{variant.Name}' value has type '{valType.DisplayName}', expected '{expectedVal.DisplayName}'.");

            string? constKey = variant.Value switch
            {
                IntLiteralExpr il => $"i:{il.RawText ?? il.Value.ToString()}",
                UnaryExpr { Operator: "-", Operand: IntLiteralExpr nl } => $"i:-{nl.RawText ?? nl.Value.ToString()}",
                CharLiteralExpr ch => $"c:{(int)ch.Value}",
                StringLiteralExpr s => $"s:{s.Value}",
                _ => null
            };
            if (constKey is null)
                diagnostics.Error($"Enum variant '{enumDecl.Name}::{variant.Name}' value must be a compile-time literal.");
            else if (!seenValues.Add(constKey))
                diagnostics.Error($"Duplicate value in enum '{enumDecl.Name}' for variant '{variant.Name}'.");
        }
        diagnostics.CurrentLine = AstSourceMap.GetLine(enumDecl);
    }

    private void AnalyzeUnionDecl(UnionDecl unionDecl, UnitImportScope? unitScope, IDiagnosticSink diagnostics)
    {
        var unionScope = new SemanticScope(new CapabilityContainer()) { UnitScope = unitScope };
        unionScope.AddTypeParams(unionDecl.TypeParams);
        TypeCompatibility.ValidateTypeParameters(unionDecl.TypeParams, _symbols, diagnostics, unionScope);

        var seenVariants = new HashSet<string>(StringComparer.Ordinal);
        foreach (var variant in unionDecl.Variants)
        {
            diagnostics.CurrentLine = AstSourceMap.GetLine(variant);
            if (!seenVariants.Add(variant.Name))
                diagnostics.Error($"Duplicate variant '{variant.Name}' in union '{unionDecl.Name}'.");

            var seenFields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in variant.Fields)
            {
                string fname = field.Name ?? "value";
                if (!seenFields.Add(fname))
                    diagnostics.Error($"Duplicate field '{fname}' in union variant '{unionDecl.Name}::{variant.Name}'.");
                TypeCompatibility.ValidateTypeRef(field.Type, _symbols, diagnostics, unionScope);
                string resolvedTypeName = _symbols.ResolveTypeRefName(field.Type);
                if (field.Type.ErrorType is not null || resolvedTypeName == "void" || (unionScope.LookupTypeParam(resolvedTypeName) is null && !_symbols.IsKnownType(resolvedTypeName)))
                    diagnostics.Error($"Unknown or invalid type '{field.Type.Name}' for field '{field.Name}' in union variant '{unionDecl.Name}::{variant.Name}'.");
            }
        }
        diagnostics.CurrentLine = AstSourceMap.GetLine(unionDecl);
    }

    private void AnalyzeTypeAliasDecl(TypeAliasDecl aliasDecl, UnitImportScope? unitScope, IDiagnosticSink diagnostics)
    {
        var scope = new SemanticScope(new CapabilityContainer()) { UnitScope = unitScope };
        scope.AddTypeParams(aliasDecl.TypeParams);
        TypeCompatibility.ValidateTypeParameters(aliasDecl.TypeParams, _symbols, diagnostics, scope);
        TypeCompatibility.ValidateTypeRef(aliasDecl.TargetType, _symbols, diagnostics, scope);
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
            diagnostics.CurrentLine = AstSourceMap.GetLine(variant);
            if (!seenVariants.Add(variant.Name))
                diagnostics.Error($"Duplicate variant '{variant.Name}' in error '{err.Name}'.");

            ValidateVariantFields(err.Name, variant, errScope, diagnostics);
        }
        diagnostics.CurrentLine = AstSourceMap.GetLine(err);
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
