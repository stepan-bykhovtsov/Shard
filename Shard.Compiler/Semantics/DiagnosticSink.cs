namespace Shard.Compiler.Semantics;

public sealed class DiagnosticSink : IDiagnosticSink
{
    private readonly List<Diagnostic> _items = new();

    public string CurrentContext { get; set; } = "<global>";
    public int CurrentLine { get; set; }
    public IReadOnlyList<Diagnostic> Items => _items;

    internal IDiagnosticSink ForContext(string context)
    {
        int sep = context.IndexOf(" -> ", StringComparison.Ordinal);
        return sep >= 0
            ? new ScopedDiagnosticSink(_items, context[..sep], context[(sep + 4)..])
            : new ScopedDiagnosticSink(_items, context, null);
    }

    public void Error(string message) =>
        _items.Add(new Diagnostic(DiagnosticSeverity.Error, $"[{FormatHeader(CurrentContext, CurrentLine, null)}] {message}"));

    public void Warning(string message) =>
        _items.Add(new Diagnostic(DiagnosticSeverity.Warning, $"[{FormatHeader(CurrentContext, CurrentLine, null)}] {message}"));

    private static string FormatHeader(string fileOrContext, int line, string? memberContext)
    {
        string location = line > 0 ? $"{fileOrContext}:{line}" : fileOrContext;
        return string.IsNullOrEmpty(memberContext) ? location : $"{location} -> {memberContext}";
    }

    private sealed class ScopedDiagnosticSink(List<Diagnostic> items, string fileOrContext, string? memberContext) : IDiagnosticSink
    {
        private int _line;

        public string CurrentContext
        {
            get => FormatHeader(fileOrContext, _line, memberContext);
            set { }
        }

        public int CurrentLine
        {
            get => _line;
            set => _line = value;
        }

        public void Error(string message) =>
            items.Add(new Diagnostic(DiagnosticSeverity.Error, $"[{FormatHeader(fileOrContext, _line, memberContext)}] {message}"));

        public void Warning(string message) =>
            items.Add(new Diagnostic(DiagnosticSeverity.Warning, $"[{FormatHeader(fileOrContext, _line, memberContext)}] {message}"));
    }
}
