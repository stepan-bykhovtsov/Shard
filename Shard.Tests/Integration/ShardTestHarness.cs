using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shard.Compiler.Ast;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;

namespace Shard.Tests.Integration;

internal sealed record CompilationResult(
    IReadOnlyList<CompilationUnit> Units,
    IReadOnlyList<Shard.Compiler.Semantics.Diagnostic> Diagnostics,
    string? EmittedCSharp);

internal static class ShardTestHarness
{
    private static readonly IShardCompiler Compiler = new ShardCompiler();
    private static readonly Lock ConsoleSync = new();

    public static string StlDirectory
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "Shard.Cli", "stl");
                if (Directory.Exists(candidate))
                    return candidate;
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("Could not locate Shard.Cli/stl directory.");
        }
    }

    public static IReadOnlyList<string> LoadStlSources() =>
        Directory.GetFiles(StlDirectory, "*.shard", SearchOption.AllDirectories)
            .Where(p => !p.EndsWith(".tests.shard", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Select(p => StripTopLevelImports(File.ReadAllText(p)))
            .ToList();

    public static IReadOnlyList<SourceFile> LoadStlSourceFiles()
    {
        string stlRoot = Directory.GetParent(StlDirectory)!.FullName;
        return Directory.GetFiles(StlDirectory, "*.shard", SearchOption.AllDirectories)
            .Where(p => !p.EndsWith(".tests.shard", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Select(p => new SourceFile(Path.GetRelativePath(stlRoot, p).Replace('\\', '/'), File.ReadAllText(p)))
            .ToList();
    }

    public static CompilationResult CompileProject(IReadOnlyList<SourceFile> files, bool includeStl = true)
    {
        var allFiles = new List<SourceFile>();
        if (includeStl)
            allFiles.AddRange(LoadStlSourceFiles());
        allFiles.AddRange(files);
        var output = Compiler.Compile(allFiles);
        return new CompilationResult(output.Units, output.Diagnostics, output.EmittedCode);
    }

    public static string CompileAndRunProject(IReadOnlyList<SourceFile> files, bool includeStl = true, string? standardInput = null)
    {
        var result = CompileProject(files, includeStl);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error);
        Assert.NotNull(result.EmittedCSharp);
        var assemblyBytes = CompileCSharpToAssembly(result.EmittedCSharp!);
        return ExecuteAssemblyMain(assemblyBytes, standardInput);
    }

    private static string StripTopLevelImports(string source)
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
            allSources.AddRange(LoadStlSources());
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
        Assert.NotNull(result.EmittedCSharp);

        var assemblyBytes = CompileCSharpToAssembly(result.EmittedCSharp!);
        return ExecuteAssemblyMainWithExitCode(assemblyBytes);
    }

    public static string CompileAndRunMain(string source, bool includeStl = true, string? standardInput = null)
    {
        var result = CompileSingle(source, includeStl);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error);
        Assert.NotNull(result.EmittedCSharp);

        var assemblyBytes = CompileCSharpToAssembly(result.EmittedCSharp!);
        return ExecuteAssemblyMain(assemblyBytes, standardInput);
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

    public static Exception? CompileAndRunMainExpectingException(string source, bool includeStl = true)
    {
        var result = CompileSingle(source, includeStl);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error);
        Assert.NotNull(result.EmittedCSharp);

        var assemblyBytes = CompileCSharpToAssembly(result.EmittedCSharp!);
        try
        {
            ExecuteAssemblyMain(assemblyBytes);
            return null;
        }
        catch (TargetInvocationException tie)
        {
            return tie.InnerException;
        }
    }
}
