namespace Shard.Compiler.Semantics;

public sealed class DiagnosticSink : IDiagnosticSink
{
    private readonly List<Diagnostic> _items = new();

    public string CurrentContext { get; set; } = "<global>";
    public int CurrentLine { get; set; }
    public IReadOnlyList<Diagnostic> Items => _items;

    internal IDiagnosticSink ForContext(string context, string? filePath = null)
    {
        int sep = context.IndexOf(" -> ", StringComparison.Ordinal);
        string fileOrContext = sep >= 0 ? context[..sep] : context;
        string? memberContext = sep >= 0 ? context[(sep + 4)..] : null;
        string? normalizedFile = string.IsNullOrEmpty(filePath) ? fileOrContext : filePath.Replace('\\', '/');
        return new ScopedDiagnosticSink(_items, fileOrContext, memberContext, normalizedFile);
    }

    public void Error(string message) =>
        Add(DiagnosticSeverity.Error, CurrentContext, CurrentLine, null, CurrentContext, message);

    public void Warning(string message) =>
        Add(DiagnosticSeverity.Warning, CurrentContext, CurrentLine, null, CurrentContext, message);

    private void Add(DiagnosticSeverity severity, string fileOrContext, int line, string? memberContext, string? filePath, string message) =>
        _items.Add(new Diagnostic(
            severity,
            $"[{FormatHeader(fileOrContext, line, memberContext)}] {message}",
            File: filePath,
            Line: line,
            RawMessage: message));

    private static string FormatHeader(string fileOrContext, int line, string? memberContext)
    {
        string location = line > 0 ? $"{fileOrContext}:{line}" : fileOrContext;
        return string.IsNullOrEmpty(memberContext) ? location : $"{location} -> {memberContext}";
    }

    private sealed class ScopedDiagnosticSink(List<Diagnostic> items, string fileOrContext, string? memberContext, string? filePath) : IDiagnosticSink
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
            items.Add(new Diagnostic(
                DiagnosticSeverity.Error,
                $"[{FormatHeader(fileOrContext, _line, memberContext)}] {message}",
                File: filePath,
                Line: _line,
                RawMessage: message));

        public void Warning(string message) =>
            items.Add(new Diagnostic(
                DiagnosticSeverity.Warning,
                $"[{FormatHeader(fileOrContext, _line, memberContext)}] {message}",
                File: filePath,
                Line: _line,
                RawMessage: message));
    }
}
