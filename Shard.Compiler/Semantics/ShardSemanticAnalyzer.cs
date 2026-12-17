using Shard.Compiler.Ast;

namespace Shard.Compiler.Semantics;

public sealed class ShardSemanticAnalyzer : ISemanticAnalyzer
{
    private readonly ISymbolTable _symbols;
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
            case ErrorDecl err:
                AnalyzeErrorDecl(err, seenErrors, diagnostics.ForContext($"{fileName} -> error {err.Name}"));
                break;

            case FunctionDecl fn:
                _implementations.AnalyzeFunction(
                    fn,
                    new SemanticScope(new CapabilityContainer()),
                    diagnostics.ForContext($"{fileName} -> {fn.Name}"));
                break;

            case ImplementationDecl impl:
                _implementations.AnalyzeImplementation(
                    impl,
                    diagnostics.ForContext($"{fileName} -> {SymbolTable.ImplKey(impl.Name, impl.InterfaceType.Name)}"));
                break;

            case TestDecl test:
                var testScope = new SemanticScope(new CapabilityContainer()) { CurrentFunctionReturnType = ShardType.Void };
                _statements.AnalyzeBlock(
                    test.Body,
                    testScope,
                    diagnostics.ForContext($"{fileName} -> test \"{test.Name}\""));
                break;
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
