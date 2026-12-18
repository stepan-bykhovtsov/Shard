using System.Diagnostics;
using Shard.Compiler;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;

namespace Shard.Cli;

public enum CliMode
{
    Run,
    Ast,
    Test
}

public sealed record CliOptions(CliMode Mode, string TargetArg);

public static class ShardCliRunner
{
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr, string? workingDir = null)
    {
        var options = ParseOptions(args);
        string baseDir = ResolveBaseDir(workingDir);
        var sources = CollectSourceFiles(baseDir, options.TargetArg, includeTests: options.Mode == CliMode.Test, stderr);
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

    private static IReadOnlyList<SourceFile>? CollectSourceFiles(string baseDir, string targetArg, bool includeTests, TextWriter stderr)
    {
        string stlDir = Path.Combine(baseDir, "stl");
        string targetPath = Path.IsPathRooted(targetArg) ? targetArg : Path.Combine(baseDir, targetArg);

        var diskToLogical = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(stlDir))
        {
            foreach (var p in Directory.GetFiles(stlDir, "*.shard", SearchOption.AllDirectories)
                         .Where(p => !p.EndsWith(".test.shard", StringComparison.OrdinalIgnoreCase)))
            {
                diskToLogical[Path.GetFullPath(p)] = NormalizeLogicalPath(Path.GetRelativePath(baseDir, p));
            }
        }

        if (!TryAddTargetFiles(diskToLogical, baseDir, targetPath, includeTests))
        {
            stderr.WriteLine($"Файл или папка не найдены: {targetPath}");
            return null;
        }

        string projectRoot = DetermineProjectRoot(baseDir, targetPath);
        if (File.Exists(targetPath))
            DiscoverReferencedFiles(diskToLogical, projectRoot);

        return diskToLogical
            .OrderBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new SourceFile(kv.Value, File.ReadAllText(kv.Key)))
            .ToList();
    }

    private static string DetermineProjectRoot(string baseDir, string targetPath)
    {
        if (Directory.Exists(targetPath))
            return IsUnderDirectory(baseDir, targetPath) ? baseDir : targetPath;

        string targetDir = Path.GetDirectoryName(Path.GetFullPath(targetPath)) ?? baseDir;
        return IsUnderDirectory(baseDir, targetPath) ? baseDir : targetDir;
    }

    private static bool TryAddTargetFiles(Dictionary<string, string> diskToLogical, string baseDir, string targetPath, bool includeTests)
    {
        string fullTarget = Path.GetFullPath(targetPath);
        if (File.Exists(fullTarget))
        {
            string logical = IsUnderDirectory(baseDir, fullTarget)
                ? Path.GetRelativePath(baseDir, fullTarget)
                : Path.GetFileName(fullTarget);
            diskToLogical[fullTarget] = NormalizeLogicalPath(logical);
            return true;
        }

        if (Directory.Exists(fullTarget))
        {
            string root = IsUnderDirectory(baseDir, fullTarget) ? baseDir : fullTarget;
            var files = Directory.GetFiles(fullTarget, "*.shard", SearchOption.AllDirectories)
                .Where(p => !IsInBuildArtifactDirectory(root, p))
                .Where(p => includeTests || !p.EndsWith(".test.shard", StringComparison.OrdinalIgnoreCase));
            foreach (var p in files)
            {
                diskToLogical[Path.GetFullPath(p)] = NormalizeLogicalPath(Path.GetRelativePath(root, p));
            }
            return true;
        }

        return false;
    }

    private static bool IsInBuildArtifactDirectory(string root, string filePath)
    {
        string rel = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(filePath));
        var parts = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (parts[i].Equals("bin", StringComparison.OrdinalIgnoreCase)
                || parts[i].Equals("obj", StringComparison.OrdinalIgnoreCase)
                || parts[i].Equals(".git", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static void DiscoverReferencedFiles(Dictionary<string, string> diskToLogical, string projectRoot)
    {
        var compiler = new ShardCompiler();
        var processed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (true)
        {
            var pending = diskToLogical
                .Where(kv => processed.Add(kv.Key))
                .ToList();
            if (pending.Count == 0)
                break;

            foreach (var (diskPath, logicalPath) in pending)
            {
                IReadOnlyList<Shard.Compiler.Ast.CompilationUnit> units;
                try
                {
                    units = compiler.Parse([new SourceFile(logicalPath, File.ReadAllText(diskPath))]);
                }
                catch
                {
                    continue;
                }

                foreach (var unit in units)
                {
                    if (unit.Imports is null)
                        continue;

                    foreach (var imp in unit.Imports)
                        AddImportDiskFiles(diskToLogical, projectRoot, imp);
                }
            }
        }
    }

    private static void AddImportDiskFiles(
        Dictionary<string, string> diskToLogical,
        string projectRoot,
        Shard.Compiler.Ast.ImportDecl imp)
    {
        string rel = imp.Path.Replace('/', Path.DirectorySeparatorChar);
        if (imp.IsWildcard)
        {
            string dir = Path.Combine(projectRoot, rel);
            if (Directory.Exists(dir))
            {
                foreach (var p in Directory.GetFiles(dir, "*.shard", SearchOption.AllDirectories)
                             .Where(p => !p.EndsWith(".test.shard", StringComparison.OrdinalIgnoreCase)))
                {
                    string full = Path.GetFullPath(p);
                    diskToLogical.TryAdd(full, NormalizeLogicalPath(Path.GetRelativePath(projectRoot, full)));
                }
            }
            return;
        }

        if (imp.SelectedFiles is { Count: > 0 } selected)
        {
            foreach (var item in selected)
            {
                string file = Path.Combine(projectRoot, rel, item.FileName + ".shard");
                if (File.Exists(file))
                {
                    string full = Path.GetFullPath(file);
                    diskToLogical.TryAdd(full, NormalizeLogicalPath(Path.GetRelativePath(projectRoot, full)));
                }
            }
            return;
        }

        string singleFile = Path.Combine(projectRoot, rel + ".shard");
        if (File.Exists(singleFile))
        {
            string full = Path.GetFullPath(singleFile);
            diskToLogical.TryAdd(full, NormalizeLogicalPath(Path.GetRelativePath(projectRoot, full)));
        }

        string nsDir = Path.Combine(projectRoot, rel);
        if (Directory.Exists(nsDir))
        {
            foreach (var p in Directory.GetFiles(nsDir, "*.shard", SearchOption.TopDirectoryOnly)
                         .Where(p => !p.EndsWith(".test.shard", StringComparison.OrdinalIgnoreCase)))
            {
                string full = Path.GetFullPath(p);
                diskToLogical.TryAdd(full, NormalizeLogicalPath(Path.GetRelativePath(projectRoot, full)));
            }
        }
    }

    private static bool IsUnderDirectory(string rootDir, string candidatePath)
    {
        string rel = Path.GetRelativePath(Path.GetFullPath(rootDir), Path.GetFullPath(candidatePath));
        return !Path.IsPathRooted(rel) && rel != ".." && !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string NormalizeLogicalPath(string path) => path.Replace('\\', '/');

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
            RedirectStandardError = redirect,
            StandardOutputEncoding = redirect ? System.Text.Encoding.UTF8 : null,
            StandardErrorEncoding = redirect ? System.Text.Encoding.UTF8 : null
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
            string cliDir = Path.Combine(dir.FullName, "Shard.Cli");
            if (Directory.Exists(Path.Combine(cliDir, "stl")))
                return cliDir;
            dir = dir.Parent;
        }

        return cwd;
    }
}
