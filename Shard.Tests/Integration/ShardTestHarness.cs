using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shard.Backend.C;
using Shard.Backend.CSharp;
using Shard.Compiler.Ast;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;

namespace Shard.Tests.Integration;

internal sealed record CompilationResult(
    IReadOnlyList<CompilationUnit> Units,
    IReadOnlyList<Shard.Compiler.Semantics.Diagnostic> Diagnostics,
    string? EmittedCode);

internal sealed class ShardPanicException(string message) : Exception(message);

internal static class ShardTestHarness
{
    public const int PanicExitCode = 101;
    private static readonly IShardCompiler Compiler = CreateCompiler();

    private static IShardCompiler CreateCompiler()
    {
#pragma warning disable CS0618
        return new ShardCompiler(new ShardCEmitter(), new ShardCSharpEmitter());
#pragma warning restore CS0618
    }
    private static readonly Lock ConsoleSync = new();
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string StlDirectory
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "Shard.Cli", "std");
                if (Directory.Exists(candidate))
                    return candidate;
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("Could not locate Shard.Cli/std directory.");
        }
    }

    public static IReadOnlyList<string> LoadStdSources() =>
        Directory.GetFiles(StlDirectory, "*.shard", SearchOption.AllDirectories)
            .Where(p => !p.EndsWith(".tests.shard", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Select(p => StripTopLevelImports(File.ReadAllText(p)))
            .ToList();

    public static IReadOnlyList<SourceFile> LoadStdSourceFiles()
    {
        string stdRoot = Directory.GetParent(StlDirectory)!.FullName;
        return Directory.GetFiles(StlDirectory, "*.shard", SearchOption.AllDirectories)
            .Where(p => !p.EndsWith(".tests.shard", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Select(p => new SourceFile(Path.GetRelativePath(stdRoot, p).Replace('\\', '/'), File.ReadAllText(p)))
            .ToList();
    }

    public static CompilationResult CompileProject(IReadOnlyList<SourceFile> files, bool includeStl = true, CompileOptions? options = null)
    {
        var allFiles = new List<SourceFile>();
        if (includeStl)
            allFiles.AddRange(LoadStdSourceFiles());
        allFiles.AddRange(files);
        var output = Compiler.Compile(allFiles, options: options);
        return new CompilationResult(output.Units, output.Diagnostics, output.EmittedCode);
    }

    public static string CompileAndRunProject(IReadOnlyList<SourceFile> files, bool includeStl = true, string? standardInput = null)
    {
        var result = CompileProject(files, includeStl);
        return AssertAndRunC11(result, standardInput);
    }

    public static string CompileAndRun(IEnumerable<string> sources, bool includeStl = true, string? standardInput = null)
    {
        var result = Compile(sources, includeStl);
        return AssertAndRunC11(result, standardInput);
    }

    internal static string StripTopLevelImports(string source)
    {
        var lines = source.Replace("\r\n", "\n").Split('\n');
        var kept = lines.SkipWhile(line =>
        {
            string trimmed = line.TrimStart();
            return trimmed.Length == 0 || trimmed.StartsWith("import ", StringComparison.Ordinal);
        });
        return string.Join("\n", kept);
    }

    public static CompilationResult Compile(IEnumerable<string> sources, bool includeStl = true, CompileOptions? options = null)
    {
        var allSources = new List<string>();
        if (includeStl)
            allSources.AddRange(LoadStdSources());
        allSources.AddRange(sources);

        var sourceFiles = allSources
            .Select((src, idx) => new SourceFile($"source_{idx}.shard", src))
            .ToList();

        var output = Compiler.Compile(sourceFiles, options: options);
        return new CompilationResult(output.Units, output.Diagnostics, output.EmittedCode);
    }

    public static CompilationResult CompileSingle(string source, bool includeStl = true, CompileOptions? options = null) =>
        Compile([source], includeStl, options);

    public static (int ExitCode, string Output) CompileAndRunTests(string source, bool includeStl = true)
    {
        var result = CompileSingle(source, includeStl, new CompileOptions(CompileMode.Test));
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error);
        Assert.NotNull(result.EmittedCode);

        var (exitCode, output, _) = CompileAndExecuteC11(result.EmittedCode!);
        return (exitCode, output);
    }

    public static string CompileAndRunMain(string source, bool includeStl = true, string? standardInput = null)
    {
        var result = CompileSingle(source, includeStl);
        return AssertAndRunC11(result, standardInput);
    }

    public static string? CompileAndRunMainExpectingPanic(string source, bool includeStl = true) =>
        AssertAndRunExpectingPanic(CompileSingle(source, includeStl));

    public static string? CompileAndRunProjectExpectingPanic(IReadOnlyList<SourceFile> files, bool includeStl = true) =>
        AssertAndRunExpectingPanic(CompileProject(files, includeStl));

    private static string? AssertAndRunExpectingPanic(CompilationResult result)
    {
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error);
        Assert.NotNull(result.EmittedCode);

        var (exitCode, _, error) = CompileAndExecuteC11(result.EmittedCode!);
        if (exitCode == 0)
            return null;

        if (exitCode == PanicExitCode)
        {
            string firstLine = error.Split('\n')[0].TrimEnd('\r');
            const string prefix = "panic: ";
            if (firstLine.StartsWith(prefix, StringComparison.Ordinal))
                return firstLine[prefix.Length..];

            throw new InvalidOperationException($"Program exited with panic code {PanicExitCode} without '{prefix}' prefix. Stderr: {error}");
        }

        throw new InvalidOperationException($"Expected panic exit code {PanicExitCode}, but got {exitCode}. Stderr: {error}");
    }

    public static Exception? CompileAndRunMainExpectingException(string source, bool includeStl = true)
    {
        string? panicMessage = CompileAndRunMainExpectingPanic(source, includeStl);
        return panicMessage is null ? null : new ShardPanicException(panicMessage);
    }

    public static string CompileC11ToExecutable(string cSource, string outputDir, IReadOnlyList<string>? extraCompilerArgs = null)
    {
        Directory.CreateDirectory(outputDir);
        string cPath = Path.Combine(outputDir, "program.c");
        File.WriteAllText(cPath, cSource, Utf8NoBom);

        string exeName = OperatingSystem.IsWindows() ? "app.exe" : "app";
        string exePath = Path.Combine(outputDir, exeName);

        var (compilerExe, prefixArgs) = ResolveCCompiler();
        var args = new List<string>(prefixArgs.Count + (extraCompilerArgs?.Count ?? 0) + 9);
        args.AddRange(prefixArgs);
        if (extraCompilerArgs is not null)
            args.AddRange(extraCompilerArgs);
        args.AddRange(["-std=c11", "-O1", "-Wall", "-Wextra", "-Werror", "-o", exePath, cPath, "-lm"]);
        if (OperatingSystem.IsWindows())
        {
            args.Add("-lws2_32");
            args.Add("-lshell32");
        }
        else
        {
            args.Add("-lpthread");
        }

        var (exitCode, stdout, stderr) = RunNativeProcess(compilerExe, args, standardInput: null);
        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                $"Generated C11 failed to compile (exit {exitCode}):{Environment.NewLine}{stderr}{stdout}{Environment.NewLine}{cSource}");
        }

        return exePath;
    }

    public static (int ExitCode, string Output, string Error) ExecuteExecutableWithExitCode(string executablePath, string? standardInput = null) =>
        RunNativeProcess(executablePath, [], standardInput);

    private static string AssertAndRunC11(CompilationResult result, string? standardInput)
    {
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error);
        Assert.NotNull(result.EmittedCode);

        var (exitCode, output, error) = CompileAndExecuteC11(result.EmittedCode!, standardInput);
        if (exitCode != 0)
            throw new InvalidOperationException($"Generated C11 program exited with code {exitCode}. Stderr:{Environment.NewLine}{error}");

        return output;
    }

    private static (int ExitCode, string Output, string Error) CompileAndExecuteC11(string cSource, string? standardInput = null)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "shard-test-c", Guid.NewGuid().ToString("N"));
        try
        {
            string exePath = CompileC11ToExecutable(cSource, tempDir);
            return ExecuteExecutableWithExitCode(exePath, standardInput);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private static (int ExitCode, string Output, string Error) RunNativeProcess(
        string fileName,
        IReadOnlyList<string> args,
        string? standardInput)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom
        };
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start process '{fileName}'.");

        Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> errTask = proc.StandardError.ReadToEndAsync();

        if (!string.IsNullOrEmpty(standardInput))
            proc.StandardInput.Write(standardInput);
        proc.StandardInput.Close();

        proc.WaitForExit();
        string stdout = outTask.GetAwaiter().GetResult().Replace("\r\n", "\n");
        string stderr = errTask.GetAwaiter().GetResult().Replace("\r\n", "\n");
        return (proc.ExitCode, stdout, stderr);
    }

    private static (string Executable, List<string> PrefixArgs) ResolveCCompiler()
    {
        string? envCc = Environment.GetEnvironmentVariable("SHARD_CC");
        if (!string.IsNullOrWhiteSpace(envCc))
        {
            var parts = SplitCommandLine(envCc);
            if (parts.Count == 0)
                throw new InvalidOperationException("Environment variable 'SHARD_CC' is empty.");
            return (parts[0], parts.Skip(1).ToList());
        }

        string[] extensions = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat", ""] : [""];
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string candidate in new[] { "gcc", "clang", "cc" })
            {
                foreach (string rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    string dir = rawDir.Trim('"');
                    if (string.IsNullOrEmpty(dir))
                        continue;

                    foreach (string ext in extensions)
                    {
                        string fullPath = Path.Combine(dir, candidate + ext);
                        if (File.Exists(fullPath))
                            return (fullPath, []);
                    }
                }
            }
        }

        if (OperatingSystem.IsWindows())
        {
            const string msysGcc = @"C:\msys64\ucrt64\bin\gcc.exe";
            if (File.Exists(msysGcc))
                return (msysGcc, []);
        }

        throw new InvalidOperationException("No C11 compiler found. Set SHARD_CC or install gcc, clang, or cc.");
    }

    private static List<string> SplitCommandLine(string commandLine)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        char quote = '\0';

        foreach (char ch in commandLine)
        {
            if (quote != '\0')
            {
                if (ch == quote)
                    quote = '\0';
                else
                    current.Append(ch);
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    parts.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }

        if (current.Length > 0)
            parts.Add(current.ToString());

        return parts;
    }

    public static string ExecuteAssemblyMain(byte[] assemblyBytes, string? standardInput = null) =>
        ExecuteAssemblyMainWithExitCode(assemblyBytes, standardInput).Output;

    public static (int ExitCode, string Output) ExecuteAssemblyMainWithExitCode(byte[] assemblyBytes, string? standardInput = null)
    {
        var alc = new AssemblyLoadContext("ShardTestExec", isCollectible: true);
        try
        {
            using var ms = new MemoryStream(assemblyBytes);
            var asm = alc.LoadFromStream(ms);
            var programType = asm.GetType("ShardApp.Program")
                ?? throw new InvalidOperationException("ShardApp.Program not found in emitted assembly.");
            var mainMethod = programType.GetMethod("Main", BindingFlags.Public | BindingFlags.Static)
                ?? throw new InvalidOperationException("ShardApp.Program.Main not found.");

            lock (ConsoleSync)
            {
                var originalOut = Console.Out;
                var originalIn = Console.In;
                using var sw = new StringWriter();
                using var sr = standardInput is not null ? new StringReader(standardInput) : null;
                Console.SetOut(sw);
                if (sr is not null)
                    Console.SetIn(sr);
                int exitCode = 0;
                try
                {
                    var ret = mainMethod.Invoke(null, [Array.Empty<string>()]);
                    if (ret is int code)
                        exitCode = code;
                }
                finally
                {
                    Console.SetOut(originalOut);
                    if (sr is not null)
                        Console.SetIn(originalIn);
                }

                return (exitCode, sw.ToString().Replace("\r\n", "\n"));
            }
        }
        finally
        {
            alc.Unload();
        }
    }

    public static byte[] CompileCSharpToAssembly(string csharpSource)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(csharpSource);
        var refs = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path))
            .Cast<MetadataReference>()
            .ToList();

        var compilation = CSharpCompilation.Create(
            $"ShardTestAssembly_{Guid.NewGuid():N}",
            [syntaxTree],
            refs,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication));

        using var ms = new MemoryStream();
        var emitResult = compilation.Emit(ms);
        if (!emitResult.Success)
        {
            var errors = string.Join(Environment.NewLine,
                emitResult.Diagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
            throw new InvalidOperationException($"Generated C# failed to compile:{Environment.NewLine}{errors}{Environment.NewLine}{csharpSource}");
        }

        var warnings = emitResult.Diagnostics
            .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Warning)
            .ToList();
        if (warnings.Count > 0)
        {
            var warningText = string.Join(Environment.NewLine, warnings);
            throw new InvalidOperationException($"Generated C# produced warnings:{Environment.NewLine}{warningText}{Environment.NewLine}{csharpSource}");
        }

        return ms.ToArray();
    }
}
