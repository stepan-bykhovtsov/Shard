using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shard.Cli;

/// <summary>
/// Compiles and executes generated C11 or C# code in a temporary build directory or prebuilt artifact directory.
/// </summary>
internal static class TempProjectRunner
{
    public const int PanicExitCode = 101;
    private const string ArtifactManifestFileName = "shard-artifact.json";
    private const string AssemblyName = "ShardApp";
    private const string C11BackendId = "c11";
    private const string CSharpBackendId = "dotnet-csharp";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    internal sealed record ArtifactManifest(
        string Backend,
        string? EntryExecutable = null,
        string? EntryAssembly = null,
        bool HasEntryPoint = false,
        string? Profile = null);

    private const string ConsoleEncodingInitializerSource = """
        using System;
        using System.Runtime.CompilerServices;
        using System.Text;

        internal static class __ShardCliConsoleEncodingInitializer
        {
            [ModuleInitializer]
            internal static void Initialize()
            {
                try
                {
                    var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                    Console.OutputEncoding = utf8NoBom;
                    Console.InputEncoding = utf8NoBom;
                }
                catch
                {
                    // Ignore if the host environment disallows changing console encoding.
                }
            }
        }
        """;

    public static int Execute(string csCode, TextWriter stdout, TextWriter stderr, bool release = false)
    {
        string buildDir = CreateTempBuildDir();
        try
        {
            string csprojPath = WriteLegacyProjectFiles(buildDir, csCode);
            string[] runArgs = release
                ? ["run", "-c", "Release", "--project", csprojPath]
                : ["run", "--project", csprojPath];
            return RunProcess("dotnet", runArgs, stdin: null, stdout, stderr);
        }
        finally
        {
            TryDeleteDirectory(buildDir);
        }
    }

    public static int ExecuteC(string cCode, TextWriter stdout, TextWriter stderr, bool release = false)
    {
        string buildDir = CreateTempBuildDir();
        try
        {
            string cPath = Path.Combine(buildDir, "program.c");
            File.WriteAllText(cPath, cCode, Utf8NoBom);

            string exeName = OperatingSystem.IsWindows() ? "app.exe" : "app";
            string exePath = Path.Combine(buildDir, exeName);
            if (!TryCompileC11(cPath, exePath, isLibrary: false, release, stderr))
                return StandardCliDispatcher.ExitError;

            return RunProcess(exePath, [], stdin: null, stdout, stderr);
        }
        finally
        {
            TryDeleteDirectory(buildDir);
        }
    }

    public static int BuildArtifactC(
        string cCode,
        bool hasEntryPoint,
        string outputDir,
        TextWriter stderr,
        bool release = false)
    {
        string buildDir = CreateTempBuildDir();
        try
        {
            Directory.CreateDirectory(outputDir);
            string cPath = Path.Combine(buildDir, "program.c");
            File.WriteAllText(cPath, cCode, Utf8NoBom);

            string entryExecutable;
            if (hasEntryPoint)
            {
                entryExecutable = OperatingSystem.IsWindows() ? "app.exe" : "app";
                string exePath = Path.Combine(outputDir, entryExecutable);
                if (!TryCompileC11(cPath, exePath, isLibrary: false, release, stderr))
                    return StandardCliDispatcher.ExitError;
            }
            else
            {
                entryExecutable = string.Empty;
                string objPath = Path.Combine(buildDir, "lib.o");
                if (!TryCompileC11(cPath, objPath, isLibrary: true, release, stderr))
                    return StandardCliDispatcher.ExitError;
            }

            var manifest = new ArtifactManifest(
                Backend: C11BackendId,
                EntryExecutable: entryExecutable,
                HasEntryPoint: hasEntryPoint,
                Profile: release ? "release" : null);
            WriteManifest(outputDir, manifest);
            return StandardCliDispatcher.ExitOk;
        }
        finally
        {
            TryDeleteDirectory(buildDir);
        }
    }

    public static int BuildArtifact(
        string csCode,
        bool hasEntryPoint,
        bool entryReturnsInt,
        string outputDir,
        TextWriter stderr,
        bool release = false)
    {
        string buildDir = CreateTempBuildDir();
        try
        {
            Directory.CreateDirectory(outputDir);
            string csprojPath = WriteArtifactProjectFiles(buildDir, csCode, hasEntryPoint, entryReturnsInt);

            var buildArgs = new List<string> { "build", csprojPath, "--nologo", "-v", "quiet", "-clp:NoSummary", "-o", outputDir };
            if (release)
                buildArgs.AddRange(["-c", "Release"]);

            using var buildOut = new StringWriter();
            using var buildErr = new StringWriter();
            int exitCode = RunProcess(
                "dotnet",
                buildArgs,
                stdin: null,
                buildOut,
                buildErr);

            if (exitCode != 0)
            {
                ReportBuildFailure(buildOut.ToString(), buildErr.ToString(), stderr);
                return StandardCliDispatcher.ExitError;
            }

            var manifest = new ArtifactManifest(
                Backend: CSharpBackendId,
                EntryAssembly: $"{AssemblyName}.dll",
                HasEntryPoint: hasEntryPoint,
                Profile: release ? "release" : null);
            WriteManifest(outputDir, manifest);
            return StandardCliDispatcher.ExitOk;
        }
        finally
        {
            TryDeleteDirectory(buildDir);
        }
    }

    public static int RunArtifact(
        string artifactDir,
        TextReader stdin,
        TextWriter stdout,
        TextWriter stderr,
        string? entryNotFoundLocation = null)
    {
        string manifestPath = Path.Combine(artifactDir, ArtifactManifestFileName);
        if (!File.Exists(manifestPath))
        {
            stderr.WriteLine(DiagnosticFormatter.FormatError(
                DiagnosticFormatter.IoErrorCode,
                artifactDir,
                $"Artifact manifest '{ArtifactManifestFileName}' not found."));
            return StandardCliDispatcher.ExitError;
        }

        ArtifactManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(File.ReadAllText(manifestPath, Utf8NoBom), TempArtifactManifestJsonContext.Default.ArtifactManifest);
        }
        catch (Exception ex)
        {
            stderr.WriteLine(DiagnosticFormatter.FormatError(
                DiagnosticFormatter.IoErrorCode,
                artifactDir,
                $"Invalid artifact manifest: {ex.Message}"));
            return StandardCliDispatcher.ExitError;
        }

        if (manifest is null)
        {
            stderr.WriteLine(DiagnosticFormatter.FormatError(
                DiagnosticFormatter.IoErrorCode,
                artifactDir,
                "Artifact manifest is empty."));
            return StandardCliDispatcher.ExitError;
        }

        if (!manifest.HasEntryPoint)
        {
            stderr.WriteLine(DiagnosticFormatter.FormatError(
                DiagnosticFormatter.NoEntryErrorCode,
                entryNotFoundLocation ?? artifactDir,
                "Entry point 'main' not found."));
            return StandardCliDispatcher.ExitError;
        }

        if (string.Equals(manifest.Backend, C11BackendId, StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(manifest.EntryExecutable))
            {
                stderr.WriteLine(DiagnosticFormatter.FormatError(
                    DiagnosticFormatter.IoErrorCode,
                    artifactDir,
                    "Artifact manifest is missing 'EntryExecutable'."));
                return StandardCliDispatcher.ExitError;
            }

            string exePath = Path.Combine(artifactDir, manifest.EntryExecutable);
            if (!File.Exists(exePath))
            {
                stderr.WriteLine(DiagnosticFormatter.FormatError(
                    DiagnosticFormatter.IoErrorCode,
                    artifactDir,
                    $"Entry executable '{manifest.EntryExecutable}' not found."));
                return StandardCliDispatcher.ExitError;
            }

            return RunProcess(exePath, [], stdin, stdout, stderr);
        }

        if (string.Equals(manifest.Backend, CSharpBackendId, StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(manifest.EntryAssembly))
            {
                stderr.WriteLine(DiagnosticFormatter.FormatError(
                    DiagnosticFormatter.IoErrorCode,
                    artifactDir,
                    "Artifact manifest is missing 'EntryAssembly'."));
                return StandardCliDispatcher.ExitError;
            }

            string entryPath = Path.Combine(artifactDir, manifest.EntryAssembly);
            if (!File.Exists(entryPath))
            {
                stderr.WriteLine(DiagnosticFormatter.FormatError(
                    DiagnosticFormatter.IoErrorCode,
                    artifactDir,
                    $"Entry assembly '{manifest.EntryAssembly}' not found."));
                return StandardCliDispatcher.ExitError;
            }

            return RunProcess("dotnet", [entryPath], stdin, stdout, stderr);
        }

        stderr.WriteLine(DiagnosticFormatter.FormatError(
            DiagnosticFormatter.IoErrorCode,
            artifactDir,
            $"Unsupported artifact backend '{manifest.Backend}'."));
        return StandardCliDispatcher.ExitError;
    }

    internal static void WriteArtifactManifestC(string outputDir, string? entryExecutable, bool hasEntryPoint, bool release)
    {
        var manifest = new ArtifactManifest(
            Backend: C11BackendId,
            EntryExecutable: entryExecutable ?? string.Empty,
            HasEntryPoint: hasEntryPoint,
            Profile: release ? "release" : null);
        WriteManifest(outputDir, manifest);
    }

    private static void WriteManifest(string outputDir, ArtifactManifest manifest)
    {
        string manifestPath = Path.Combine(outputDir, ArtifactManifestFileName);
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, TempArtifactManifestJsonContext.Default.ArtifactManifest), Utf8NoBom);
    }

    internal static IReadOnlyList<string> BuildC11CompilerArgs(
        IReadOnlyList<string> compilerPrefixArgs,
        string cPath,
        string outputPath,
        bool isLibrary,
        bool release)
    {
        var args = new List<string>(compilerPrefixArgs.Count + 12);
        args.AddRange(compilerPrefixArgs);
        args.Add("-std=c11");
        if (release)
        {
            args.Add("-O3");
            args.Add("-ffunction-sections");
            args.Add("-fdata-sections");
            args.Add("-Wl,--gc-sections");
            args.Add("-s");
            args.Add("-DNDEBUG");
        }
        else if (!isLibrary)
        {
            args.Add("-O1");
        }

        args.Add("-Wall");
        args.Add("-Wextra");
        args.Add("-Werror");
        if (isLibrary)
        {
            args.Add("-c");
            args.Add(cPath);
            args.Add("-o");
            args.Add(outputPath);
        }
        else
        {
            args.Add("-o");
            args.Add(outputPath);
            args.Add(cPath);
            args.Add("-lm");
            if (OperatingSystem.IsWindows())
            {
                args.Add("-lws2_32");
                args.Add("-lshell32");
            }
            else
            {
                args.Add("-lpthread");
            }
        }

        return args;
    }

    private static bool TryCompileC11(string cPath, string outputPath, bool isLibrary, bool release, TextWriter stderr)
    {
        if (!TryResolveCCompiler(out string compilerExe, out var compilerArgs, out string? resolveError))
        {
            stderr.WriteLine(DiagnosticFormatter.FormatError(
                DiagnosticFormatter.BuildErrorCode,
                null,
                resolveError!));
            return false;
        }

        var args = BuildC11CompilerArgs(compilerArgs, cPath, outputPath, isLibrary, release);

        using var buildOut = new StringWriter();
        using var buildErr = new StringWriter();
        int exitCode;
        try
        {
            exitCode = RunProcess(compilerExe, args, stdin: null, buildOut, buildErr);
        }
        catch (Exception ex)
        {
            stderr.WriteLine(DiagnosticFormatter.FormatError(
                DiagnosticFormatter.BuildErrorCode,
                null,
                $"Failed to invoke C compiler '{compilerExe}': {ex.Message}"));
            return false;
        }

        if (exitCode != 0)
        {
            ReportBuildFailure(buildOut.ToString(), buildErr.ToString(), stderr);
            return false;
        }

        return true;
    }

    private static bool TryResolveCCompiler(out string executable, out List<string> prefixArgs, out string? error)
    {
        executable = string.Empty;
        prefixArgs = [];
        error = null;

        string? envCc = Environment.GetEnvironmentVariable("SHARD_CC");
        if (!string.IsNullOrWhiteSpace(envCc))
        {
            var parts = SplitCommandLine(envCc);
            if (parts.Count == 0)
            {
                error = "Environment variable 'SHARD_CC' is empty.";
                return false;
            }

            executable = parts[0];
            if (parts.Count > 1)
                prefixArgs.AddRange(parts.Skip(1));
            return true;
        }

        foreach (string candidate in new[] { "gcc", "clang", "cc" })
        {
            string? found = FindExecutableInPath(candidate);
            if (found is not null)
            {
                executable = found;
                return true;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            const string msysGcc = @"C:\msys64\ucrt64\bin\gcc.exe";
            if (File.Exists(msysGcc))
            {
                executable = msysGcc;
                return true;
            }
        }

        error = "No C11 compiler found. Set SHARD_CC or install gcc, clang, or cc.";
        return false;
    }

    private static string? FindExecutableInPath(string name)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
            return null;

        string[] extensions = OperatingSystem.IsWindows()
            ? [".exe", ".cmd", ".bat", ""]
            : [""];

        foreach (string rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string dir = rawDir.Trim('"');
            if (string.IsNullOrEmpty(dir))
                continue;

            foreach (string ext in extensions)
            {
                string candidate = Path.Combine(dir, name + ext);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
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

    private static string CreateTempBuildDir()
    {
        string buildDir = Path.Combine(Path.GetTempPath(), "shard-cli-build", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(buildDir);
        return buildDir;
    }

    private static string WriteLegacyProjectFiles(string buildDir, string csCode)
    {
        string csprojPath = Path.Combine(buildDir, $"{AssemblyName}.csproj");
        File.WriteAllText(Path.Combine(buildDir, "Program.cs"), csCode);
        File.WriteAllText(Path.Combine(buildDir, "ConsoleEncodingInitializer.cs"), ConsoleEncodingInitializerSource);
        File.WriteAllText(csprojPath, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net{Environment.Version.Major}.0</TargetFramework>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        return csprojPath;
    }

    private static string WriteArtifactProjectFiles(string buildDir, string csCode, bool hasEntryPoint, bool entryReturnsInt)
    {
        string csprojPath = Path.Combine(buildDir, $"{AssemblyName}.csproj");
        File.WriteAllText(Path.Combine(buildDir, "Program.cs"), csCode);

        string outputType = hasEntryPoint ? "Exe" : "Library";
        string startupObject = hasEntryPoint ? "\n    <StartupObject>__ShardCliHost</StartupObject>" : "";

        if (hasEntryPoint)
            File.WriteAllText(Path.Combine(buildDir, "ShardCliHost.cs"), BuildHostSource(entryReturnsInt));

        File.WriteAllText(csprojPath, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>{outputType}</OutputType>
                <AssemblyName>{AssemblyName}</AssemblyName>
                <TargetFramework>net{Environment.Version.Major}.0</TargetFramework>
                <Nullable>enable</Nullable>{startupObject}
              </PropertyGroup>
            </Project>
            """);
        return csprojPath;
    }

    private static string BuildHostSource(bool entryReturnsInt)
    {
        string invokeMain = entryReturnsInt
            ? "return global::ShardApp.Program.Main(args);"
            : "global::ShardApp.Program.Main(args);\n            return 0;";

        return $$"""
            using System;
            using System.Text;

            internal static class __ShardCliHost
            {
                private static int Main(string[] args)
                {
                    TryConfigureUtf8Console();
                    try
                    {
                        {{invokeMain}}
                    }
                    catch (global::ShardApp.ShardPanicException ex)
                    {
                        global::System.Console.Error.WriteLine($"panic: {ex.Message}");
                        return {{PanicExitCode}};
                    }
                    catch (global::System.Exception ex)
                    {
                        global::System.Console.Error.WriteLine($"panic: {ex.GetType().Name}: {ex.Message}");
                        return {{PanicExitCode}};
                    }
                }

                private static void TryConfigureUtf8Console()
                {
                    try
                    {
                        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                        global::System.Console.OutputEncoding = utf8NoBom;
                        global::System.Console.InputEncoding = utf8NoBom;
                    }
                    catch
                    {
                        // Ignore if the host environment disallows changing console encoding.
                    }
                }
            }
            """;
    }

    private static void ReportBuildFailure(string buildOut, string buildErr, TextWriter stderr)
    {
        var lines = (buildErr + "\n" + buildOut)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0)
        {
            stderr.WriteLine(DiagnosticFormatter.FormatError(DiagnosticFormatter.BuildErrorCode, null, "Backend build failed."));
            return;
        }

        foreach (string line in lines)
            stderr.WriteLine(DiagnosticFormatter.FormatError(DiagnosticFormatter.BuildErrorCode, null, line));
    }

    private static int RunProcess(
        string fileName,
        IReadOnlyList<string> args,
        TextReader? stdin,
        TextWriter stdout,
        TextWriter stderr)
    {
        bool redirectIn = stdin is not null && !ReferenceEquals(stdin, Console.In);
        bool redirectOut = !ReferenceEquals(stdout, Console.Out);
        bool redirectErr = !ReferenceEquals(stderr, Console.Error);
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardInput = redirectIn,
            RedirectStandardOutput = redirectOut,
            RedirectStandardError = redirectErr,
            StandardInputEncoding = redirectIn ? utf8NoBom : null,
            StandardOutputEncoding = redirectOut ? utf8NoBom : null,
            StandardErrorEncoding = redirectErr ? utf8NoBom : null
        };
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi);
        if (proc is null)
            return StandardCliDispatcher.ExitError;

        Task<string>? outTask = redirectOut ? proc.StandardOutput.ReadToEndAsync() : null;
        Task<string>? errTask = redirectErr ? proc.StandardError.ReadToEndAsync() : null;

        if (redirectIn)
        {
            string inputText = stdin!.ReadToEnd();
            if (inputText.Length > 0)
                proc.StandardInput.Write(inputText);
            proc.StandardInput.Close();
        }

        proc.WaitForExit();

        if (outTask is not null)
        {
            string outText = outTask.GetAwaiter().GetResult();
            if (outText.Length > 0)
                stdout.Write(outText);
        }

        if (errTask is not null)
        {
            string errText = errTask.GetAwaiter().GetResult();
            if (errText.Length > 0)
                stderr.Write(errText);
        }

        return proc.ExitCode;
    }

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

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TempProjectRunner.ArtifactManifest))]
internal sealed partial class TempArtifactManifestJsonContext : JsonSerializerContext
{
}
