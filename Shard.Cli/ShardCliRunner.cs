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

public sealed record CliOptions(CliMode Mode, string TargetArg);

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

        var options = ParseOptions(args);
        string baseDir = ShardSourceCollector.ResolveBaseDir(workingDir);
        var sources = ShardSourceCollector.Collect(baseDir, options.TargetArg, includeTests: options.Mode == CliMode.Test, stderr);
        if (sources is null)
            return 1;

        IShardCompiler compiler = new ShardCompiler();
        try
        {
            return options.Mode switch
            {
                CliMode.Ast => RunAstMode(sources, compiler, stdout),
                CliMode.Test => RunTestMode(sources, compiler, stdout, stderr),
                _ => RunCompileAndExecute(sources, compiler, stdout, stderr)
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

    private static CliOptions ParseOptions(string[] args)
    {
        CliMode mode = args.Contains("--test")
            ? CliMode.Test
            : args.Contains("--ast")
                ? CliMode.Ast
                : CliMode.Run;
        string defaultTarget = mode == CliMode.Test ? "." : "main.shard";
        string targetArg = args.FirstOrDefault(a => !a.StartsWith("--")) ?? defaultTarget;
        return new CliOptions(mode, targetArg);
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
        TextWriter stdout,
        TextWriter stderr)
    {
        var result = compiler.Compile(sources);
        ReportDiagnostics(result.Diagnostics, stdout, stderr);
        if (result.HasErrors || result.EmittedCode is null)
            return 1;

        stdout.WriteLine("--- Сгенерированный C# ---");
        stdout.WriteLine(result.EmittedCode);
        stdout.WriteLine("--- Запуск программы ---");

        return TempProjectRunner.Execute(result.EmittedCode, stdout, stderr);
    }

    private static int RunTestMode(
        IReadOnlyList<SourceFile> sources,
        IShardCompiler compiler,
        TextWriter stdout,
        TextWriter stderr)
    {
        var result = compiler.Compile(sources, options: new CompileOptions(CompileMode.Test));
        ReportDiagnostics(result.Diagnostics, stdout, stderr);
        if (result.HasErrors || result.EmittedCode is null)
            return 1;

        return TempProjectRunner.Execute(result.EmittedCode, stdout, stderr);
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
