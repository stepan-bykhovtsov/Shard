using Shard.Compiler.Ast;
using Shard.Compiler.Lexing;
using Shard.Compiler.Parsing;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Compiler.Pipeline;

public sealed class ShardCompiler : IShardCompiler
{
    private readonly ILexerFactory _lexerFactory = new ShardLexerFactory();
    private readonly IParserFactory _parserFactory = new ShardParserFactory();
    private readonly Dictionary<CompileBackend, IBackendEmitter> _backends;

    public ShardCompiler(params IBackendEmitter[] backends)
    {
        _backends = new Dictionary<CompileBackend, IBackendEmitter>(backends.Length);
        foreach (var backend in backends)
            _backends[backend.Backend] = backend;
    }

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
            if (!_backends.TryGetValue(backend, out var emitter))
                throw new InvalidOperationException($"No code generator registered for backend '{backend}'.");

            var emitResult = emitter.Emit(symbols, options);
            if (emitResult.Diagnostics.Count > 0)
            {
                var merged = new List<Diagnostic>(diagnostics.Count + emitResult.Diagnostics.Count);
                merged.AddRange(diagnostics);
                merged.AddRange(emitResult.Diagnostics);
                diagnostics = merged;
            }

            code = diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error) ? null : emitResult.Code;
        }

        return new CompilationOutput(units, symbols, diagnostics, code);
    }
}
