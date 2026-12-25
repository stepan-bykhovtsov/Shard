using Shard.Backend.C;
using Shard.Backend.CSharp;
using Shard.Cli.AstPrinting;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;
using Shard.Compiler;

namespace Shard.Cli;

public enum CliMode
{
    Run,
    Ast,
    Test
}

public sealed record CliOptions(CliMode Mode, string TargetArg, CompileBackend Backend = CompileBackend.C, bool Release = false);

/// <summary>
/// Entry point and mode dispatcher for the Shard CLI runner.
/// </summary>
public static class ShardCliRunner
{
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr, string? workingDir = null) =>
        Run(args, Console.In, stdout, stderr, workingDir);

    public static int Run(string[] args, TextReader stdin, TextWriter stdout, TextWriter stderr, string? workingDir = null)
    {
        if (StandardCliDispatcher.CanHandle(args))
            return StandardCliDispatcher.Dispatch(args, stdin, stdout, stderr, workingDir);

        if (!TryParseOptions(args, out var options, out string? usageError))
        {
            stderr.WriteLine(DiagnosticFormatter.FormatError(DiagnosticFormatter.UsageErrorCode, null, usageError!));
            return StandardCliDispatcher.ExitUsage;
        }

        string baseDir = ShardSourceCollector.ResolveBaseDir(workingDir);
        var sources = ShardSourceCollector.Collect(baseDir, options!.TargetArg, includeTests: options.Mode == CliMode.Test, stderr);
        if (sources is null)
            return 1;

        IShardCompiler compiler = CreateCompiler();
        try
        {
            return options.Mode switch
            {
                CliMode.Ast => RunAstMode(sources, compiler, stdout),
                CliMode.Test => RunTestMode(sources, compiler, options.Backend, options.Release, stdout, stderr),
                _ => RunCompileAndExecute(sources, compiler, options.Backend, options.Release, stdout, stderr)
            };
        }
        catch (ParseException ex)
        {
            stderr.WriteLine($"Ошибка парсинга: {ex.Message}");
            return 1;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Ошибка компиляции: {ex.Message}");
            return 1;
        }
    }

    internal static IShardCompiler CreateCompiler()
    {
#pragma warning disable CS0618
        return new ShardCompiler(new ShardCEmitter(), new ShardCSharpEmitter());
#pragma warning restore CS0618
    }

    private static bool TryParseOptions(string[] args, out CliOptions? options, out string? error)
    {
        CliMode mode = CliMode.Run;
        CompileBackend backend = CompileBackend.C;
        bool release = false;
        string? targetArg = null;
        error = null;
        options = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--test")
            {
                mode = CliMode.Test;
                continue;
            }

            if (arg == "--ast")
            {
                if (mode != CliMode.Test)
                    mode = CliMode.Ast;
                continue;
            }

            if (arg == "--release")
            {
                release = true;
                continue;
            }

            if (StandardCliDispatcher.IsBackendOption(arg))
            {
                if (!StandardCliDispatcher.TryParseBackendOption(args, ref i, out backend, out error))
                    return false;
                continue;
            }

            if (targetArg is null && !arg.StartsWith("--", StringComparison.Ordinal))
                targetArg = arg;
        }

        string defaultTarget = mode == CliMode.Test ? "." : "main.shard";
        options = new CliOptions(mode, targetArg ?? defaultTarget, backend, release);
        return true;
    }

    private static int RunAstMode(IReadOnlyList<SourceFile> sources, IShardCompiler compiler, TextWriter stdout)
    {
        var printer = new AstPrinter();
        foreach (var unit in compiler.Parse(sources))
            stdout.WriteLine(printer.Print(unit));
        return 0;
    }

    private static int RunCompileAndExecute(
        IReadOnlyList<SourceFile> sources,
        IShardCompiler compiler,
        CompileBackend backend,
        bool release,
        TextWriter stdout,
        TextWriter stderr)
    {
        var result = compiler.Compile(sources, options: new CompileOptions(CompileMode.Run, backend, release));
        ReportDiagnostics(result.Diagnostics, stdout, stderr);
        if (result.HasErrors || result.EmittedCode is null)
            return 1;

        stdout.WriteLine(backend == CompileBackend.CSharp ? "--- Сгенерированный C# ---" : "--- Сгенерированный C ---");
        stdout.WriteLine(result.EmittedCode);
        stdout.WriteLine("--- Запуск программы ---");

        return backend == CompileBackend.CSharp
            ? TempProjectRunner.Execute(result.EmittedCode, stdout, stderr, release)
            : TempProjectRunner.ExecuteC(result.EmittedCode, stdout, stderr, release);
    }

    private static int RunTestMode(
        IReadOnlyList<SourceFile> sources,
        IShardCompiler compiler,
        CompileBackend backend,
        bool release,
        TextWriter stdout,
        TextWriter stderr)
    {
        var result = compiler.Compile(sources, options: new CompileOptions(CompileMode.Test, backend, release));
        ReportDiagnostics(result.Diagnostics, stdout, stderr);
        if (result.HasErrors || result.EmittedCode is null)
            return 1;

        return backend == CompileBackend.CSharp
            ? TempProjectRunner.Execute(result.EmittedCode, stdout, stderr, release)
            : TempProjectRunner.ExecuteC(result.EmittedCode, stdout, stderr, release);
    }

    private static void ReportDiagnostics(
        IReadOnlyList<Diagnostic> diagnostics,
        TextWriter stdout,
        TextWriter stderr)
    {
        foreach (var diag in diagnostics)
        {
            if (diag.Severity == DiagnosticSeverity.Warning)
                stdout.WriteLine($"Предупреждение: {diag.Message}");
            else if (diag.Severity == DiagnosticSeverity.Error)
                stderr.WriteLine($"Ошибка компиляции: {diag.Message}");
        }
    }
}
