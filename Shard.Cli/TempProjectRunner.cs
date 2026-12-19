using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Shard.Cli;

/// <summary>
/// Compiles and executes generated C# in a temporary project directory or prebuilt artifact directory.
/// </summary>
internal static class TempProjectRunner
{
    public const int PanicExitCode = 101;
    private const string ArtifactManifestFileName = "shard-artifact.json";
    private const string AssemblyName = "ShardApp";

    private sealed record ArtifactManifest(string Backend, string EntryAssembly, bool HasEntryPoint);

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

    public static int Execute(string csCode, TextWriter stdout, TextWriter stderr)
    {
        string buildDir = CreateTempBuildDir();
        try
        {
            string csprojPath = WriteLegacyProjectFiles(buildDir, csCode);
            return RunProcess("dotnet", ["run", "--project", csprojPath], stdin: null, stdout, stderr);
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
        TextWriter stderr)
    {
        string buildDir = CreateTempBuildDir();
        try
        {
            Directory.CreateDirectory(outputDir);
            string csprojPath = WriteArtifactProjectFiles(buildDir, csCode, hasEntryPoint, entryReturnsInt);

            using var buildOut = new StringWriter();
            using var buildErr = new StringWriter();
            int exitCode = RunProcess(
                "dotnet",
                ["build", csprojPath, "--nologo", "-v", "quiet", "-clp:NoSummary", "-o", outputDir],
                stdin: null,
                buildOut,
                buildErr);

            if (exitCode != 0)
            {
                ReportBuildFailure(buildOut.ToString(), buildErr.ToString(), stderr);
                return StandardCliDispatcher.ExitError;
            }

            var manifest = new ArtifactManifest("dotnet-csharp", $"{AssemblyName}.dll", hasEntryPoint);
            string manifestPath = Path.Combine(outputDir, ArtifactManifestFileName);
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest));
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
            manifest = JsonSerializer.Deserialize<ArtifactManifest>(File.ReadAllText(manifestPath));
        }
        catch (Exception ex)
        {
            stderr.WriteLine(DiagnosticFormatter.FormatError(
                DiagnosticFormatter.IoErrorCode,
                artifactDir,
                $"Invalid artifact manifest: {ex.Message}"));
            return StandardCliDispatcher.ExitError;
        }

        if (manifest is null || string.IsNullOrWhiteSpace(manifest.EntryAssembly))
        {
            stderr.WriteLine(DiagnosticFormatter.FormatError(
                DiagnosticFormatter.IoErrorCode,
                artifactDir,
                "Artifact manifest is missing 'entryAssembly'."));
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
