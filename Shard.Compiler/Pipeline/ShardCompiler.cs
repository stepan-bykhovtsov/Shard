using Shard.Compiler.Ast;
using Shard.Compiler.CodeGen;
using Shard.Compiler.CodeGen.C;
using Shard.Compiler.Lexing;
using Shard.Compiler.Parsing;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Compiler.Pipeline;

public sealed class ShardCompiler : IShardCompiler
{
    private readonly ILexerFactory _lexerFactory = new ShardLexerFactory();
    private readonly IParserFactory _parserFactory = new ShardParserFactory();
    private readonly ICodeEmitter _csharpEmitter = new ShardCSharpEmitter();
    private readonly ShardCEmitter _cEmitter = new ShardCEmitter();

    public IReadOnlyList<CompilationUnit> Parse(IReadOnlyList<SourceFile> sources)
    {
        var units = new List<CompilationUnit>(sources.Count);
        foreach (var source in sources)
        {
            var tokens = _lexerFactory.Create(source.Content, source.FilePath).Tokenize();
            units.Add(_parserFactory.Create(tokens, source.Content).ParseCompilationUnit(source.FilePath));
        }
        return units;
    }

    public CompilationOutput Compile(IReadOnlyList<SourceFile> sources, bool skipCodeGen = false, CompileOptions? options = null)
    {
        var units = Parse(sources);
        var symbols = new SymbolTable();
        foreach (var unit in units)
            symbols.Register(unit);

        IReadOnlyList<Diagnostic> diagnostics = new ShardSemanticAnalyzer(symbols).Analyze(units);
        bool hasErrors = diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
        string? code = null;

        if (!skipCodeGen && !hasErrors)
        {
            var backend = options?.Backend ?? CompileBackend.C;
            if (backend == CompileBackend.CSharp)
            {
                code = _csharpEmitter.Emit(symbols, options);
            }
            else
            {
                var (cCode, emitDiagnostics) = _cEmitter.EmitWithDiagnostics(symbols, options);
                if (emitDiagnostics.Count > 0)
                {
                    var merged = new List<Diagnostic>(diagnostics.Count + emitDiagnostics.Count);
                    merged.AddRange(diagnostics);
                    merged.AddRange(emitDiagnostics);
                    diagnostics = merged;
                }

                code = diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error) ? null : cCode;
            }
        }

        return new CompilationOutput(units, symbols, diagnostics, code);
    }
}
