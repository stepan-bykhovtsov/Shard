using System.Diagnostics;
using Shard.Compiler;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;

namespace Shard.Cli;

public sealed record CliOptions(bool AstOnly, string TargetArg);

public static class ShardCliRunner
{
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr, string? workingDir = null)
    {
        var options = ParseOptions(args);
        string baseDir = ResolveBaseDir(workingDir);
        var sources = CollectSourceFiles(baseDir, options.TargetArg, stderr);
        if (sources is null)
            return 1;

        IShardCompiler compiler = new ShardCompiler();
        try
        {
            return options.AstOnly
                ? RunAstMode(sources, compiler, stdout)
                : RunCompileAndExecute(sources, compiler, stdout, stderr);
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
        bool astOnly = args.Contains("--ast");
        string targetArg = args.FirstOrDefault(a => !a.StartsWith("--")) ?? "main.shard";
        return new CliOptions(astOnly, targetArg);
    }

    private static IReadOnlyList<SourceFile>? CollectSourceFiles(string baseDir, string targetArg, TextWriter stderr)
    {
        string stlDir = Path.Combine(baseDir, "stl");
        string targetPath = Path.IsPathRooted(targetArg) ? targetArg : Path.Combine(baseDir, targetArg);

        var files = new List<string>();
        if (Directory.Exists(stlDir))
        {
            files.AddRange(Directory.GetFiles(stlDir, "*.shard", SearchOption.AllDirectories)
                .Where(p => !p.EndsWith(".test.shard", StringComparison.OrdinalIgnoreCase)));
        }

        if (!TryAddTargetFiles(files, targetPath))
        {
            stderr.WriteLine($"Файл или папка не найдены: {targetPath}");
            return null;
        }

        return files
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(f => new SourceFile(f, File.ReadAllText(f)))
            .ToList();
    }

    private static bool TryAddTargetFiles(List<string> files, string targetPath)
    {
        if (File.Exists(targetPath))
        {
            files.Add(targetPath);
            return true;
        }

        if (Directory.Exists(targetPath))
        {
            files.AddRange(Directory.GetFiles(targetPath, "*.shard", SearchOption.AllDirectories));
            return true;
        }

        return false;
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

        return ExecuteInTempProject(result.EmittedCode, stdout, stderr);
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

    private static int ExecuteInTempProject(string csCode, TextWriter stdout, TextWriter stderr)
    {
        string buildDir = Path.Combine(Path.GetTempPath(), "shard-cli-build", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(buildDir);
        try
        {
            string csprojPath = Path.Combine(buildDir, "ShardApp.csproj");
            File.WriteAllText(Path.Combine(buildDir, "Program.cs"), csCode);
            File.WriteAllText(csprojPath, $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net{Environment.Version.Major}.0</TargetFramework>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);

            return RunDotnetProject(csprojPath, stdout, stderr);
        }
        finally
        {
            if (Directory.Exists(buildDir))
                Directory.Delete(buildDir, recursive: true);
        }
    }

    private static int RunDotnetProject(string csprojPath, TextWriter stdout, TextWriter stderr)
    {
        bool redirect = !ReferenceEquals(stdout, Console.Out) || !ReferenceEquals(stderr, Console.Error);
        var psi = new ProcessStartInfo("dotnet", $"run --project \"{csprojPath}\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect
        };

        using var proc = Process.Start(psi);
        if (proc is null)
            return 1;

        if (redirect)
        {
            string outText = proc.StandardOutput.ReadToEnd();
            string errText = proc.StandardError.ReadToEnd();
            if (outText.Length > 0) stdout.Write(outText);
            if (errText.Length > 0) stderr.Write(errText);
        }

        proc.WaitForExit();
        return proc.ExitCode;
    }

    private static string ResolveBaseDir(string? workingDir)
    {
        string cwd = workingDir ?? Directory.GetCurrentDirectory();
        if (Directory.Exists(Path.Combine(cwd, "stl")))
            return cwd;

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "stl")))
                return dir.FullName;
            dir = dir.Parent;
        }

        return cwd;
    }
}
