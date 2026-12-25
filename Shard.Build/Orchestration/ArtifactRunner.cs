using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Shard.Build.Manifest;

namespace Shard.Build.Orchestration;

public sealed record ArtifactManifestData(
    string Backend,
    string? EntryExecutable = null,
    string? EntryAssembly = null,
    bool HasEntryPoint = false,
    string? Profile = null);

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ArtifactManifestData))]
internal sealed partial class ArtifactManifestJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Writes and executes <c>shard-artifact.json</c> artifacts and direct executables
/// with full <c>stdin</c>/<c>stdout</c>/<c>stderr</c> and <c>-- &lt;app-args...&gt;</c> forwarding.
/// </summary>
public static class ArtifactRunner
{
    public const string ArtifactManifestFileName = "shard-artifact.json";
    public const string C11BackendId = "c11";
    public const string CSharpBackendId = "dotnet-csharp";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static void WriteManifest(string outputDir, ArtifactManifestData manifest)
    {
        Directory.CreateDirectory(outputDir);
        string path = Path.Combine(outputDir, ArtifactManifestFileName);
        File.WriteAllText(path, JsonSerializer.Serialize(manifest, ArtifactManifestJsonContext.Default.ArtifactManifestData), Utf8NoBom);
    }

    public static int RunArtifact(
        string artifactDir,
        IReadOnlyList<string> appArgs,
        TextReader stdin,
        TextWriter stdout,
        TextWriter stderr,
        string? entryNotFoundLocation = null)
    {
        string manifestPath = Path.Combine(artifactDir, ArtifactManifestFileName);
        if (!File.Exists(manifestPath))
        {
            stderr.WriteLine(new BuildDiagnostic(ManifestLoader.ErrorIo, artifactDir, $"Artifact manifest '{ArtifactManifestFileName}' not found.").Format());
            return 1;
        }

        ArtifactManifestData? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(File.ReadAllText(manifestPath, Utf8NoBom), ArtifactManifestJsonContext.Default.ArtifactManifestData);
        }
        catch (Exception ex)
        {
            stderr.WriteLine(new BuildDiagnostic(ManifestLoader.ErrorIo, artifactDir, $"Invalid artifact manifest: {ex.Message}").Format());
            return 1;
        }

        if (manifest is null)
        {
            stderr.WriteLine(new BuildDiagnostic(ManifestLoader.ErrorIo, artifactDir, "Artifact manifest is empty.").Format());
            return 1;
        }

        if (!manifest.HasEntryPoint)
        {
            stderr.WriteLine(new BuildDiagnostic("E_NO_ENTRY", entryNotFoundLocation ?? artifactDir, "Entry point 'main' not found.").Format());
            return 1;
        }

        if (string.Equals(manifest.Backend, C11BackendId, StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(manifest.EntryExecutable))
            {
                stderr.WriteLine(new BuildDiagnostic(ManifestLoader.ErrorIo, artifactDir, "Artifact manifest is missing 'EntryExecutable'.").Format());
                return 1;
            }
            string exePath = Path.Combine(artifactDir, manifest.EntryExecutable);
            if (!File.Exists(exePath))
            {
                stderr.WriteLine(new BuildDiagnostic(ManifestLoader.ErrorIo, artifactDir, $"Entry executable '{manifest.EntryExecutable}' not found.").Format());
                return 1;
            }
            return RunExecutable(exePath, appArgs, stdin, stdout, stderr);
        }

        if (string.Equals(manifest.Backend, CSharpBackendId, StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(manifest.EntryAssembly))
            {
                stderr.WriteLine(new BuildDiagnostic(ManifestLoader.ErrorIo, artifactDir, "Artifact manifest is missing 'EntryAssembly'.").Format());
                return 1;
            }
            string dllPath = Path.Combine(artifactDir, manifest.EntryAssembly);
            if (!File.Exists(dllPath))
            {
                stderr.WriteLine(new BuildDiagnostic(ManifestLoader.ErrorIo, artifactDir, $"Entry assembly '{manifest.EntryAssembly}' not found.").Format());
                return 1;
            }
            var args = new List<string>(appArgs.Count + 1) { dllPath };
            args.AddRange(appArgs);
            return RunExecutable("dotnet", args, stdin, stdout, stderr);
        }

        stderr.WriteLine(new BuildDiagnostic(ManifestLoader.ErrorIo, artifactDir, $"Unsupported artifact backend '{manifest.Backend}'.").Format());
        return 1;
    }

    public static int RunExecutable(
        string fileName,
        IReadOnlyList<string> args,
        TextReader? stdin,
        TextWriter stdout,
        TextWriter stderr)
    {
        bool redirectIn = stdin is not null && !ReferenceEquals(stdin, Console.In);
        bool redirectOut = !ReferenceEquals(stdout, Console.Out);
        bool redirectErr = !ReferenceEquals(stderr, Console.Error);

        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardInput = redirectIn,
            RedirectStandardOutput = redirectOut,
            RedirectStandardError = redirectErr,
            StandardInputEncoding = redirectIn ? Utf8NoBom : null,
            StandardOutputEncoding = redirectOut ? Utf8NoBom : null,
            StandardErrorEncoding = redirectErr ? Utf8NoBom : null
        };
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi);
        if (proc is null)
            return 1;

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
}
