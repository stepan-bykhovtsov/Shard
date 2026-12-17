namespace Shard.Compiler.Semantics;

public sealed class DiagnosticSink : IDiagnosticSink
{
    private readonly List<Diagnostic> _items = new();

    public string CurrentContext { get; set; } = "<global>";
    public IReadOnlyList<Diagnostic> Items => _items;

    internal IDiagnosticSink ForContext(string context) => new ScopedDiagnosticSink(_items, context);

    public void Error(string message) =>
        _items.Add(new Diagnostic(DiagnosticSeverity.Error, $"[{CurrentContext}] {message}"));

    public void Warning(string message) =>
        _items.Add(new Diagnostic(DiagnosticSeverity.Warning, $"[{CurrentContext}] {message}"));

    private sealed class ScopedDiagnosticSink(List<Diagnostic> items, string context) : IDiagnosticSink
    {
        public string CurrentContext
        {
            get => context;
            set { }
        }

        public void Error(string message) =>
            items.Add(new Diagnostic(DiagnosticSeverity.Error, $"[{context}] {message}"));

        public void Warning(string message) =>
            items.Add(new Diagnostic(DiagnosticSeverity.Warning, $"[{context}] {message}"));
    }
}
