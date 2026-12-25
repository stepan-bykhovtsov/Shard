using Shard.Backend.C.Modular;
using Shard.Backend.C.Modular.Smeta;
using Shard.Compiler;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;

namespace Shard.Cli;

/// <summary>
/// Implements the standardized, backend-independent CLI commands: <c>shard build</c> and <c>shard run</c>.
/// </summary>
internal static class StandardCliDispatcher
{
    public const int ExitOk = 0;
    public const int ExitError = 1;
    public const int ExitUsage = 2;

    public static bool CanHandle(string[] args) =>
        args.Length > 0 && args[0] is "build" or "run" or "--help" or "-h";

    public static int Dispatch(string[] args, TextReader stdin, TextWriter stdout, TextWriter stderr, string? workingDir)
    {
        string cwd = workingDir ?? Directory.GetCurrentDirectory();
        string baseDir = ShardSourceCollector.ResolveBaseDir(workingDir);

        return args[0] switch
        {
            "build" => HandleBuild(args[1..], baseDir, cwd, stderr),
            "run" => HandleRun(args[1..], baseDir, cwd, stdin, stdout, stderr),
            "--help" or "-h" => PrintUsage(stdout),
            _ => ExitUsage
        };
    }

    private static int PrintUsage(TextWriter stdout)
    {
        stdout.WriteLine("Usage:");
        stdout.WriteLine("  shard build <project-dir> [-o|--out <output-dir>] [--backend c|csharp] [--release]");
        stdout.WriteLine("  shard run <project-dir> [--backend c|csharp] [--release]");
        stdout.WriteLine("  shard run --artifact <output-dir>");
        stdout.WriteLine();
        stdout.WriteLine("Legacy modes:");
        stdout.WriteLine("  shard [file-or-dir] [--backend c|csharp] [--release]");
        stdout.WriteLine("  shard --ast [file-or-dir]");
        stdout.WriteLine("  shard --test [file-or-dir] [--backend c|csharp] [--release]");
        return ExitOk;
    }

    private static int HandleBuild(string[] args, string baseDir, string cwd, TextWriter stderr)
    {
        if (!TryParseBuildArgs(args, out string? projectArg, out string? outputArg, out CompileBackend backend, out bool release, out string? usageError))
        {
            stderr.WriteLine(DiagnosticFormatter.FormatError(DiagnosticFormatter.UsageErrorCode, null, usageError!));
            return ExitUsage;
        }

        string projectDir = ResolvePath(cwd, projectArg!);
        string outputDir = outputArg is not null
            ? ResolvePath(cwd, outputArg)
            : Path.Combine(projectDir, "build");

        return BuildProject(baseDir, projectDir, outputDir, backend, release, stderr);
    }

    private static int HandleRun(
        string[] args,
        string baseDir,
        string cwd,
        TextReader stdin,
        TextWriter stdout,
        TextWriter stderr)
    {
        if (!TryParseRunArgs(args, out string? projectArg, out string? artifactArg, out CompileBackend backend, out bool release, out string? usageError))
        {
            stderr.WriteLine(DiagnosticFormatter.FormatError(DiagnosticFormatter.UsageErrorCode, null, usageError!));
            return ExitUsage;
        }

        if (artifactArg is not null)
        {
            string artifactDir = ResolvePath(cwd, artifactArg);
            return TempProjectRunner.RunArtifact(artifactDir, stdin, stdout, stderr);
        }

        string projectDir = ResolvePath(cwd, projectArg!);
        string tempArtifactDir = Path.Combine(Path.GetTempPath(), "shard-cli-artifact", Guid.NewGuid().ToString("N"));
        try
        {
            int buildExit = BuildProject(baseDir, projectDir, tempArtifactDir, backend, release, stderr);
            if (buildExit != ExitOk)
                return buildExit;

            return TempProjectRunner.RunArtifact(tempArtifactDir, stdin, stdout, stderr, entryNotFoundLocation: projectDir);
        }
        finally
        {
            TryDeleteDirectory(tempArtifactDir);
        }
    }

    private static int BuildProject(string baseDir, string projectDir, string outputDir, CompileBackend backend, bool release, TextWriter stderr)
    {
        if (backend == CompileBackend.C)
            return BuildProjectModularC(baseDir, projectDir, outputDir, release, stderr);

        var sources = ShardSourceCollector.CollectProject(
            baseDir,
            projectDir,
            includeTests: false,
            excludedDir: outputDir,
            out string? errorCode,
            out string? errorMessage);
        if (sources is null)
        {
            stderr.WriteLine(DiagnosticFormatter.FormatError(errorCode ?? DiagnosticFormatter.IoErrorCode, projectDir, errorMessage ?? "Unable to collect sources."));
            return ExitError;
        }

        IShardCompiler compiler = ShardCliRunner.CreateCompiler();
        CompilationOutput result;
        try
        {
            result = compiler.Compile(sources, options: new CompileOptions(CompileMode.Run, backend, release));
        }
        catch (ParseException ex)
        {
            stderr.WriteLine(DiagnosticFormatter.Format(ex));
            return ExitError;
        }
        catch (Exception ex)
        {
            stderr.WriteLine(DiagnosticFormatter.FormatError(DiagnosticFormatter.CompileErrorCode, null, ex.Message));
            return ExitError;
        }

        foreach (var diag in result.Diagnostics)
            stderr.WriteLine(DiagnosticFormatter.Format(diag));

        if (result.HasErrors || result.EmittedCode is null)
            return ExitError;

        var mainFn = result.Symbols.Functions.GetValueOrDefault("main")
            ?? result.Symbols.Functions.FirstOrDefault(kv => kv.Key.EndsWith("#main", StringComparison.Ordinal)).Value;
        bool hasEntryPoint = mainFn is not null;
        bool entryReturnsInt = mainFn?.ReturnType?.Name == "int";

        return TempProjectRunner.BuildArtifact(result.EmittedCode, hasEntryPoint, entryReturnsInt, outputDir, stderr, release);
    }

    private static int BuildProjectModularC(string baseDir, string projectDir, string outputDir, bool release, TextWriter stderr)
    {
        var split = ShardSourceCollector.CollectProjectSplit(
            baseDir,
            projectDir,
            includeTests: false,
            excludedDir: outputDir,
            out string? errorCode,
            out string? errorMessage);
        if (split is null)
        {
            stderr.WriteLine(DiagnosticFormatter.FormatError(errorCode ?? DiagnosticFormatter.IoErrorCode, projectDir, errorMessage ?? "Unable to collect sources."));
            return ExitError;
        }

        var (stdSources, projectSources) = split.Value;
        string sharedCacheDir = Path.Combine(Path.GetTempPath(), "shard-modular-cache");
        string projectCacheDir = Path.Combine(outputDir, ".shard-cache");
        var options = new ModularBuildOptions(
            CacheDir: projectCacheDir,
            OutputDir: outputDir,
            BuildMode: release ? SmetaBuildMode.Release : SmetaBuildMode.Debug,
            HasStdPackage: stdSources.Count > 0,
            SharedCacheDir: sharedCacheDir);

        ModularBuildResult result;
        try
        {
            result = new ShardModularCompiler().Build(stdSources, projectSources, options);
        }
        catch (ParseException ex)
        {
            stderr.WriteLine(DiagnosticFormatter.Format(ex));
            return ExitError;
        }
        catch (Exception ex)
        {
            stderr.WriteLine(DiagnosticFormatter.FormatError(DiagnosticFormatter.CompileErrorCode, null, ex.Message));
            return ExitError;
        }

        foreach (var diag in result.Diagnostics)
            stderr.WriteLine(DiagnosticFormatter.Format(diag));

        if (!result.Success)
            return ExitError;

        string? entryExe = result.EntryExecutablePath is not null
            ? Path.GetFileName(result.EntryExecutablePath)
            : string.Empty;
        TempProjectRunner.WriteArtifactManifestC(outputDir, entryExe, result.HasEntryPoint, release);
        return ExitOk;
    }

    internal static bool IsBackendOption(string arg) =>
        arg == "--backend" || arg.StartsWith("--backend=", StringComparison.Ordinal);

    internal static bool TryParseBackendOption(
        string[] args,
        ref int index,
        out CompileBackend backend,
        out string? error)
    {
        backend = CompileBackend.C;
        error = null;
        string arg = args[index];
        string value;

        if (arg == "--backend")
        {
            if (index + 1 >= args.Length)
            {
                error = "Option '--backend' requires a value ('c' or 'csharp').";
                return false;
            }

            value = args[++index];
        }
        else
        {
            value = arg["--backend=".Length..];
        }

        if (string.Equals(value, "c", StringComparison.OrdinalIgnoreCase))
        {
            backend = CompileBackend.C;
            return true;
        }

        if (string.Equals(value, "csharp", StringComparison.OrdinalIgnoreCase))
        {
            backend = CompileBackend.CSharp;
            return true;
        }

        error = $"Invalid backend '{value}'. Expected 'c' or 'csharp'.";
        return false;
    }

    private static bool TryParseBuildArgs(
        string[] args,
        out string? projectArg,
        out string? outputArg,
        out CompileBackend backend,
        out bool release,
        out string? error)
    {
        projectArg = null;
        outputArg = null;
        backend = CompileBackend.C;
        release = false;
        error = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "-o" or "--out")
            {
                if (i + 1 >= args.Length)
                {
                    error = $"Option '{arg}' requires a value.";
                    return false;
                }

                outputArg = args[++i];
                continue;
            }

            if (IsBackendOption(arg))
            {
                if (!TryParseBackendOption(args, ref i, out backend, out error))
                    return false;
                continue;
            }

            if (arg == "--release")
            {
                release = true;
                continue;
            }

            if (arg.StartsWith('-'))
            {
                error = $"Unknown option '{arg}' for 'build'.";
                return false;
            }

            if (projectArg is not null)
            {
                error = $"Unexpected extra argument '{arg}' for 'build'.";
                return false;
            }

            projectArg = arg;
        }

        if (projectArg is null)
        {
            error = "Missing required <project-dir> argument for 'build'.";
            return false;
        }

        return true;
    }

    private static bool TryParseRunArgs(
        string[] args,
        out string? projectArg,
        out string? artifactArg,
        out CompileBackend backend,
        out bool release,
        out string? error)
    {
        projectArg = null;
        artifactArg = null;
        backend = CompileBackend.C;
        bool hasBackend = false;
        release = false;
        error = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "-a" or "--artifact")
            {
                if (i + 1 >= args.Length)
                {
                    error = $"Option '{arg}' requires a value.";
                    return false;
                }

                artifactArg = args[++i];
                continue;
            }

            if (IsBackendOption(arg))
            {
                if (!TryParseBackendOption(args, ref i, out backend, out error))
                    return false;
                hasBackend = true;
                continue;
            }

            if (arg == "--release")
            {
                release = true;
                continue;
            }

            if (arg.StartsWith('-'))
            {
                error = $"Unknown option '{arg}' for 'run'.";
                return false;
            }

            if (projectArg is not null)
            {
                error = $"Unexpected extra argument '{arg}' for 'run'.";
                return false;
            }

            projectArg = arg;
        }

        if (projectArg is not null && artifactArg is not null)
        {
            error = "Cannot specify both <project-dir> and --artifact for 'run'.";
            return false;
        }

        if (hasBackend && artifactArg is not null)
        {
            error = "Cannot specify both --backend and --artifact for 'run'.";
            return false;
        }

        if (release && artifactArg is not null)
        {
            error = "Cannot specify both --release and --artifact for 'run'.";
            return false;
        }

        if (projectArg is null && artifactArg is null)
        {
            error = "Missing required <project-dir> or --artifact <output-dir> argument for 'run'.";
            return false;
        }

        return true;
    }

    private static string ResolvePath(string cwd, string path) =>
        Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(cwd, path));

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
