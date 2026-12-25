using Shard.Build.Manifest;
using Shard.Build.Orchestration;
using Shard.Compiler.Pipeline;

namespace Shard.Cli;

/// <summary>
/// Thin CLI dispatcher routing standardized project commands (<c>new</c>, <c>build</c>, <c>run</c>,
/// <c>test</c>, <c>check</c>, <c>pack</c>, <c>clean</c>) to <c>Shard.Build</c>.
/// </summary>
internal static class StandardCliDispatcher
{
    public const int ExitOk = 0;
    public const int ExitError = 1;
    public const int ExitUsage = 2;

    public static bool CanHandle(string[] args) =>
        args.Length > 0 && args[0] is "new" or "build" or "run" or "test" or "check" or "pack" or "prebuild-std" or "clean" or "--help" or "-h";

    public static int Dispatch(string[] args, TextReader stdin, TextWriter stdout, TextWriter stderr, string? workingDir)
    {
        string cwd = workingDir ?? Directory.GetCurrentDirectory();
        string stdHintDir = ShardSourceCollector.ResolveBaseDir(workingDir);

        return args[0] switch
        {
            "new" => HandleNew(args[1..], cwd, stderr),
            "build" => HandleBuild(args[1..], stdHintDir, cwd, stderr),
            "run" => HandleRun(args[1..], stdHintDir, cwd, stdin, stdout, stderr),
            "test" => HandleTest(args[1..], stdHintDir, cwd, stdin, stdout, stderr),
            "check" => HandleCheck(args[1..], stdHintDir, cwd, stderr),
            "pack" => HandlePack(args[1..], stdHintDir, cwd, stderr),
            "prebuild-std" => HandlePrebuildStd(args[1..], stdHintDir, stderr),
            "clean" => HandleClean(args[1..], cwd, stderr),
            "--help" or "-h" => PrintUsage(stdout),
            _ => ExitUsage
        };
    }

    private static int PrintUsage(TextWriter stdout)
    {
        stdout.WriteLine("Usage:");
        stdout.WriteLine("  shard new <name> [--app|--lib|--workspace]");
        stdout.WriteLine("  shard build [path] [-p|--package <name>] [-o|--out <dir>] [--backend c|csharp] [--release] [--target <triple>]");
        stdout.WriteLine("  shard run [path] [-p|--package <name>] [--backend c|csharp] [--release] [--target <triple>] [-- <app-args...>]");
        stdout.WriteLine("  shard run --artifact <output-dir> [-- <app-args...>]");
        stdout.WriteLine("  shard test [path] [-p|--package <name>] [--filter <substr>] [--backend c|csharp]");
        stdout.WriteLine("  shard check [path] [-p|--package <name>]");
        stdout.WriteLine("  shard pack [path] [-p|--package <name>] [--release|--all-profiles] -o|--out <dir>");
        stdout.WriteLine("  shard prebuild-std [--release|--all-profiles] [--target <triple>]");
        stdout.WriteLine("  shard clean [path]");
        stdout.WriteLine();
        stdout.WriteLine("Legacy modes:");
        stdout.WriteLine("  shard [file-or-dir] [--backend c|csharp] [--release]");
        stdout.WriteLine("  shard --ast [file-or-dir]");
        stdout.WriteLine("  shard --test [file-or-dir] [--backend c|csharp] [--release]");
        return ExitOk;
    }

    private static int HandleNew(string[] args, string cwd, TextWriter stderr)
    {
        string? name = null;
        ScaffoldKind kind = ScaffoldKind.App;

        foreach (string arg in args)
        {
            switch (arg)
            {
                case "--app": kind = ScaffoldKind.App; break;
                case "--lib": kind = ScaffoldKind.Lib; break;
                case "--workspace": kind = ScaffoldKind.Workspace; break;
                default:
                    if (arg.StartsWith('-'))
                        return WriteUsage(stderr, $"Unknown option '{arg}' for 'new'.");
                    if (name is not null)
                        return WriteUsage(stderr, $"Unexpected extra argument '{arg}' for 'new'.");
                    name = arg;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(name))
            return WriteUsage(stderr, "Missing required <name> argument for 'new'.");

        var (ok, diags) = ProjectScaffolder.CreateNew(ResolvePath(cwd, name), kind);
        WriteDiagnostics(diags, stderr);
        return ok ? ExitOk : ExitError;
    }

    private static int HandleBuild(string[] args, string stdHintDir, string cwd, TextWriter stderr)
    {
        if (!TryParseCommon(args, "build", allowOutput: true, allowTarget: true, allowRelease: true, allowBackend: true, allowFilter: false, allowAllProfiles: false, allowArtifact: false,
                out var parsed, out string? error))
            return WriteUsage(stderr, error!);

        string targetPath = ResolvePath(cwd, parsed.TargetPath ?? ".");
        string? outputDir = parsed.OutputDir is not null ? ResolvePath(cwd, parsed.OutputDir) : null;

        // Preserve zero-config contract: without shard.toml and without -o, output defaults to <project-dir>/build.
        if (outputDir is null && Directory.Exists(targetPath) && ManifestLoader.FindManifestUpward(targetPath) is null)
            outputDir = Path.Combine(targetPath, "build");

        var result = new ProjectBuilder().Execute(new ProjectBuildRequest(
            TargetPath: targetPath,
            PackageFilter: parsed.PackageFilter,
            Profile: parsed.Release ? BuildProfileKind.Release : BuildProfileKind.Debug,
            Backend: parsed.Backend,
            OutputDir: outputDir,
            TargetTriple: parsed.TargetTriple,
            StdHintDir: stdHintDir));

        WriteDiagnostics(result.Diagnostics, stderr);
        return result.Success ? ExitOk : ExitError;
    }

    private static int HandleRun(string[] args, string stdHintDir, string cwd, TextReader stdin, TextWriter stdout, TextWriter stderr)
    {
        var (cmdArgs, appArgs) = SplitAppArgs(args);
        if (!TryParseCommon(cmdArgs, "run", allowOutput: false, allowTarget: true, allowRelease: true, allowBackend: true, allowFilter: false, allowAllProfiles: false, allowArtifact: true,
                out var parsed, out string? error))
            return WriteUsage(stderr, error!);

        if (parsed.ArtifactDir is not null)
        {
            if (parsed.TargetPath is not null)
                return WriteUsage(stderr, "Cannot specify both <project-dir> and --artifact for 'run'.");
            if (parsed.HasBackend)
                return WriteUsage(stderr, "Cannot specify both --backend and --artifact for 'run'.");
            if (parsed.Release)
                return WriteUsage(stderr, "Cannot specify both --release and --artifact for 'run'.");

            return ArtifactRunner.RunArtifact(ResolvePath(cwd, parsed.ArtifactDir), appArgs, stdin, stdout, stderr);
        }

        string targetPath = ResolvePath(cwd, parsed.TargetPath ?? ".");
        bool isZeroConfig = Directory.Exists(targetPath) && ManifestLoader.FindManifestUpward(targetPath) is null;
        string? tempArtifactDir = isZeroConfig
            ? Path.Combine(Path.GetTempPath(), "shard-cli-artifact", Guid.NewGuid().ToString("N"))
            : null;

        try
        {
            var result = new ProjectBuilder().Execute(new ProjectBuildRequest(
                TargetPath: targetPath,
                PackageFilter: parsed.PackageFilter,
                Profile: parsed.Release ? BuildProfileKind.Release : BuildProfileKind.Debug,
                Backend: parsed.Backend,
                OutputDir: tempArtifactDir,
                TargetTriple: parsed.TargetTriple,
                StdHintDir: stdHintDir));

            WriteDiagnostics(result.Diagnostics, stderr);
            if (!result.Success)
                return ExitError;

            var runnable = result.Outputs.FirstOrDefault(o => o.HasEntryPoint) ?? result.Outputs.FirstOrDefault();
            if (runnable is null || !runnable.HasEntryPoint)
            {
                stderr.WriteLine(DiagnosticFormatter.FormatError(DiagnosticFormatter.NoEntryErrorCode, targetPath, "Entry point 'main' not found."));
                return ExitError;
            }

            if (runnable.ArtifactDir is not null && File.Exists(Path.Combine(runnable.ArtifactDir, ArtifactRunner.ArtifactManifestFileName)))
                return ArtifactRunner.RunArtifact(runnable.ArtifactDir, appArgs, stdin, stdout, stderr, targetPath);

            if (runnable.ExecutablePath is not null)
                return ArtifactRunner.RunExecutable(runnable.ExecutablePath, appArgs, stdin, stdout, stderr);

            stderr.WriteLine(DiagnosticFormatter.FormatError(DiagnosticFormatter.NoEntryErrorCode, targetPath, "Entry point 'main' not found."));
            return ExitError;
        }
        finally
        {
            if (tempArtifactDir is not null)
                TryDeleteDirectory(tempArtifactDir);
        }
    }

    private static int HandleTest(string[] args, string stdHintDir, string cwd, TextReader stdin, TextWriter stdout, TextWriter stderr)
    {
        if (!TryParseCommon(args, "test", allowOutput: false, allowTarget: true, allowRelease: false, allowBackend: true, allowFilter: true, allowAllProfiles: false, allowArtifact: false,
                out var parsed, out string? error))
            return WriteUsage(stderr, error!);

        string targetPath = ResolvePath(cwd, parsed.TargetPath ?? ".");
        var result = new ProjectBuilder().Execute(new ProjectBuildRequest(
            TargetPath: targetPath,
            PackageFilter: parsed.PackageFilter,
            Profile: BuildProfileKind.Test,
            Backend: parsed.Backend,
            TestFilter: parsed.TestFilter,
            StdHintDir: stdHintDir));

        WriteDiagnostics(result.Diagnostics, stderr);
        if (!result.Success)
            return ExitError;

        foreach (var output in result.Outputs)
        {
            if (output.ArtifactDir is null)
                continue;
            int ec = ArtifactRunner.RunArtifact(output.ArtifactDir, [], stdin, stdout, stderr, targetPath);
            if (ec != 0)
                return ExitError;
        }

        return ExitOk;
    }

    private static int HandleCheck(string[] args, string stdHintDir, string cwd, TextWriter stderr)
    {
        if (!TryParseCommon(args, "check", allowOutput: false, allowTarget: false, allowRelease: false, allowBackend: false, allowFilter: false, allowAllProfiles: false, allowArtifact: false,
                out var parsed, out string? error))
            return WriteUsage(stderr, error!);

        string targetPath = ResolvePath(cwd, parsed.TargetPath ?? ".");
        var result = new ProjectBuilder().Execute(new ProjectBuildRequest(
            TargetPath: targetPath,
            PackageFilter: parsed.PackageFilter,
            IsCheck: true,
            StdHintDir: stdHintDir));

        WriteDiagnostics(result.Diagnostics, stderr);
        return result.Success ? ExitOk : ExitError;
    }

    private static int HandlePack(string[] args, string stdHintDir, string cwd, TextWriter stderr)
    {
        if (!TryParseCommon(args, "pack", allowOutput: true, allowTarget: true, allowRelease: true, allowBackend: false, allowFilter: false, allowAllProfiles: true, allowArtifact: false,
                out var parsed, out string? error))
            return WriteUsage(stderr, error!);

        if (parsed.OutputDir is null)
            return WriteUsage(stderr, "Missing required -o|--out <dir> option for 'pack'.");

        string targetPath = ResolvePath(cwd, parsed.TargetPath ?? ".");
        var result = new ProjectBuilder().Execute(new ProjectBuildRequest(
            TargetPath: targetPath,
            PackageFilter: parsed.PackageFilter,
            Profile: parsed.Release ? BuildProfileKind.Release : BuildProfileKind.Debug,
            OutputDir: ResolvePath(cwd, parsed.OutputDir),
            TargetTriple: parsed.TargetTriple,
            PackAllProfiles: parsed.AllProfiles,
            IsPack: true,
            StdHintDir: stdHintDir));

        WriteDiagnostics(result.Diagnostics, stderr);
        return result.Success ? ExitOk : ExitError;
    }

    private static int HandlePrebuildStd(string[] args, string stdHintDir, TextWriter stderr)
    {
        bool release = false;
        bool allProfiles = false;
        string? targetTriple = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "--release":
                    release = true;
                    break;
                case "--all-profiles":
                    allProfiles = true;
                    break;
                case "--target":
                    if (!TryReadOptionValue(args, ref i, arg, out targetTriple, out string? valErr))
                        return WriteUsage(stderr, valErr!);
                    break;
                default:
                    return WriteUsage(stderr, $"Unknown option '{arg}' for 'prebuild-std'.");
            }
        }

        var result = new ProjectBuilder().PrebuildStd(new PrebuildStdRequest(
            Profile: release ? BuildProfileKind.Release : BuildProfileKind.Debug,
            AllProfiles: allProfiles,
            TargetTriple: targetTriple,
            StdHintDir: stdHintDir));

        WriteDiagnostics(result.Diagnostics, stderr);
        return result.Success ? ExitOk : ExitError;
    }

    private static int HandleClean(string[] args, string cwd, TextWriter stderr)
    {
        string? target = null;
        foreach (string arg in args)
        {
            if (arg.StartsWith('-'))
                return WriteUsage(stderr, $"Unknown option '{arg}' for 'clean'.");
            if (target is not null)
                return WriteUsage(stderr, $"Unexpected extra argument '{arg}' for 'clean'.");
            target = arg;
        }

        var (ok, diags) = ProjectScaffolder.Clean(ResolvePath(cwd, target ?? "."));
        WriteDiagnostics(diags, stderr);
        return ok ? ExitOk : ExitError;
    }

    private sealed record ParsedCmdArgs(
        string? TargetPath,
        string? PackageFilter,
        string? OutputDir,
        string? ArtifactDir,
        string? TargetTriple,
        string? TestFilter,
        CompileBackend Backend,
        bool HasBackend,
        bool Release,
        bool AllProfiles);

    private static (string[] CmdArgs, string[] AppArgs) SplitAppArgs(string[] args)
    {
        int sep = Array.IndexOf(args, "--");
        if (sep < 0)
            return (args, []);
        return (args[..sep], args[(sep + 1)..]);
    }

    private static bool TryParseCommon(
        string[] args,
        string cmdName,
        bool allowOutput,
        bool allowTarget,
        bool allowRelease,
        bool allowBackend,
        bool allowFilter,
        bool allowAllProfiles,
        bool allowArtifact,
        out ParsedCmdArgs parsed,
        out string? error)
    {
        string? targetPath = null;
        string? pkgFilter = null;
        string? outDir = null;
        string? artifactDir = null;
        string? targetTriple = null;
        string? testFilter = null;
        CompileBackend backend = CompileBackend.C;
        bool hasBackend = false;
        bool release = false;
        bool allProfiles = false;
        error = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "-p" or "--package")
            {
                if (!TryReadOptionValue(args, ref i, arg, out pkgFilter, out error)) { parsed = null!; return false; }
                continue;
            }
            if (allowOutput && arg is "-o" or "--out")
            {
                if (!TryReadOptionValue(args, ref i, arg, out outDir, out error)) { parsed = null!; return false; }
                continue;
            }
            if (allowArtifact && arg is "-a" or "--artifact")
            {
                if (!TryReadOptionValue(args, ref i, arg, out artifactDir, out error)) { parsed = null!; return false; }
                continue;
            }
            if (allowTarget && arg == "--target")
            {
                if (!TryReadOptionValue(args, ref i, arg, out targetTriple, out error)) { parsed = null!; return false; }
                continue;
            }
            if (allowFilter && arg == "--filter")
            {
                if (!TryReadOptionValue(args, ref i, arg, out testFilter, out error)) { parsed = null!; return false; }
                continue;
            }
            if (allowBackend && IsBackendOption(arg))
            {
                if (!TryParseBackendOption(args, ref i, out backend, out error)) { parsed = null!; return false; }
                hasBackend = true;
                continue;
            }
            if (allowRelease && arg == "--release")
            {
                release = true;
                continue;
            }
            if (allowAllProfiles && arg == "--all-profiles")
            {
                allProfiles = true;
                continue;
            }
            if (arg.StartsWith('-'))
            {
                error = $"Unknown option '{arg}' for '{cmdName}'.";
                parsed = null!;
                return false;
            }
            if (targetPath is not null)
            {
                error = $"Unexpected extra argument '{arg}' for '{cmdName}'.";
                parsed = null!;
                return false;
            }
            targetPath = arg;
        }

        parsed = new ParsedCmdArgs(targetPath, pkgFilter, outDir, artifactDir, targetTriple, testFilter, backend, hasBackend, release, allProfiles);
        return true;
    }

    private static bool TryReadOptionValue(string[] args, ref int index, string optName, out string? value, out string? error)
    {
        if (index + 1 >= args.Length)
        {
            value = null;
            error = $"Option '{optName}' requires a value.";
            return false;
        }
        value = args[++index];
        error = null;
        return true;
    }

    internal static bool IsBackendOption(string arg) =>
        arg == "--backend" || arg.StartsWith("--backend=", StringComparison.Ordinal);

    internal static bool TryParseBackendOption(string[] args, ref int index, out CompileBackend backend, out string? error)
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

    private static int WriteUsage(TextWriter stderr, string message)
    {
        stderr.WriteLine(DiagnosticFormatter.FormatError(DiagnosticFormatter.UsageErrorCode, null, message));
        return ExitUsage;
    }

    private static void WriteDiagnostics(IReadOnlyList<BuildDiagnostic> diags, TextWriter stderr)
    {
        foreach (var d in diags)
            stderr.WriteLine(d.Format());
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
