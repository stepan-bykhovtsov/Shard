using System.Diagnostics;
using System.Text;
using Shard.Build.Manifest;

namespace Shard.Build.Toolchain;

/// <summary>
/// Invokes the detected C11 toolchain to compile object files, archive static libraries,
/// and link final executables using the active build profile flags.
/// </summary>
public static class CToolchainRunner
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static bool CompileObject(
        CToolchainInfo toolchain,
        ProfileConfig profile,
        BuildProfileKind profileKind,
        string cPath,
        string objectPath,
        IReadOnlyList<string> includeDirs,
        bool isNativeExternal,
        IReadOnlyList<string>? extraCFlags,
        out string? error)
    {
        string? outDir = Path.GetDirectoryName(objectPath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        var args = new List<string>(toolchain.CompilerPrefixArgs);
        args.AddRange(CToolchainDetector.BuildCompileFlags(toolchain, profile, profileKind, isNativeExternal));
        if (extraCFlags is not null)
            args.AddRange(extraCFlags);

        if (toolchain.Family == CCompilerFamily.Msvc)
        {
            foreach (string inc in includeDirs)
                args.Add($"/I{inc}");
            args.Add("/c");
            args.Add(cPath);
            args.Add($"/Fo{objectPath}");
        }
        else
        {
            foreach (string inc in includeDirs)
                args.Add($"-I{inc}");
            args.Add("-c");
            args.Add(cPath);
            args.Add("-o");
            args.Add(objectPath);
        }

        return RunProcess(toolchain.CompilerExe, args, "C compiler", out error);
    }

    public static bool CreateArchive(
        CToolchainInfo toolchain,
        string archivePath,
        IReadOnlyList<string> objectPaths,
        out string? error)
    {
        string? outDir = Path.GetDirectoryName(archivePath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);
        if (File.Exists(archivePath))
            File.Delete(archivePath);

        var args = new List<string>(toolchain.ArchiverPrefixArgs);
        if (toolchain.Family == CCompilerFamily.Msvc)
        {
            args.Add("/nologo");
            args.Add($"/OUT:{archivePath}");
            args.AddRange(objectPaths);
        }
        else
        {
            args.Add("rcs");
            args.Add(archivePath);
            args.AddRange(objectPaths);
        }

        return RunProcess(toolchain.ArchiverExe, args, "archiver", out error);
    }

    public static bool LinkExecutable(
        CToolchainInfo toolchain,
        ProfileConfig profile,
        BuildProfileKind profileKind,
        IReadOnlyList<string> objectAndArchivePaths,
        IReadOnlyList<string> nativeLibs,
        string outputExePath,
        out string? error)
    {
        string? outDir = Path.GetDirectoryName(outputExePath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        var args = new List<string>(toolchain.CompilerPrefixArgs);
        if (toolchain.Family == CCompilerFamily.Msvc)
        {
            args.Add($"/Fe{outputExePath}");
            args.AddRange(objectAndArchivePaths);
            args.AddRange(CToolchainDetector.BuildLinkFlags(toolchain, profile, profileKind, nativeLibs));
        }
        else
        {
            args.AddRange(CToolchainDetector.BuildLinkFlags(toolchain, profile, profileKind, nativeLibs));
            args.Add("-o");
            args.Add(outputExePath);
            args.AddRange(objectAndArchivePaths);
            args.AddRange(CToolchainDetector.BuildLinkLibraryArgs(toolchain, nativeLibs));
        }

        return RunProcess(toolchain.CompilerExe, args, "linker", out error);
    }

    private static bool RunProcess(string exe, IReadOnlyList<string> args, string label, out string? error)
    {
        error = null;
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom
        };
        foreach (string a in args)
            psi.ArgumentList.Add(a);

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null)
            {
                error = $"Failed to start {label} '{exe}'.";
                return false;
            }
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            proc.WaitForExit();
            string stdout = outTask.GetAwaiter().GetResult();
            string stderr = errTask.GetAwaiter().GetResult();
            if (proc.ExitCode != 0)
            {
                error = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
                if (string.IsNullOrWhiteSpace(error))
                    error = $"{label} '{exe}' exited with code {proc.ExitCode}.";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = $"Failed to invoke {label} '{exe}': {ex.Message}";
            return false;
        }
    }
}
