using System.Diagnostics;
using System.Text;
using Shard.Backend.C.Modular.Smeta;
using Shard.Backend.C.Runtime;

namespace Shard.Backend.C.Modular;

/// <summary>
/// Invokes the host C11 compiler (<c>gcc</c>/<c>clang</c>/<c>cc</c> or <c>SHARD_CC</c>) and archiver (<c>ar</c>)
/// to compile object files, static archives (<c>libshard_rt.a</c>, <c>std.a</c>), and final executables.
/// </summary>
public static class CToolchainRunner
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static bool EnsureRuntimeBuilt(
        string rtCacheDir,
        string targetTriple,
        SmetaBuildMode buildMode,
        out string headerDir,
        out string archivePath,
        out string? error)
    {
        headerDir = Path.Combine(rtCacheDir, "include");
        string suffix = $"{buildMode.ToString().ToLowerInvariant()}-{SanitizeFileName(targetTriple)}-abi{SmetaManifest.CurrentAbiVersion}";
        archivePath = Path.Combine(rtCacheDir, $"libshard_rt-{suffix}.a");
        string stampPath = archivePath + ".stamp";
        string expectedStamp = $"{SmetaManifest.CurrentCompilerVersion}|{SmetaManifest.CurrentAbiVersion}|{targetTriple}|{buildMode}";
        error = null;

        Directory.CreateDirectory(headerDir);
        string headerPath = Path.Combine(headerDir, "shard_rt.h");
        if (!File.Exists(headerPath) || File.ReadAllText(headerPath, Utf8NoBom) != ShardCRuntimeResources.HeaderSource)
            File.WriteAllText(headerPath, ShardCRuntimeResources.HeaderSource, Utf8NoBom);
        foreach (var (relPath, headerSource) in ShardCRuntimeResources.GetExtraHeaders())
        {
            string extraPath = Path.Combine(headerDir, relPath.Replace('/', Path.DirectorySeparatorChar));
            string? extraDir = Path.GetDirectoryName(extraPath);
            if (!string.IsNullOrEmpty(extraDir))
                Directory.CreateDirectory(extraDir);
            if (!File.Exists(extraPath) || File.ReadAllText(extraPath, Utf8NoBom) != headerSource)
                File.WriteAllText(extraPath, headerSource, Utf8NoBom);
        }

        if (File.Exists(archivePath) && File.Exists(stampPath) && File.ReadAllText(stampPath, Utf8NoBom) == expectedStamp)
            return true;

        string objDir = Path.Combine(rtCacheDir, $"obj-{suffix}");
        Directory.CreateDirectory(objDir);

        var objPaths = new List<string>();
        foreach (var (fileName, source) in ShardCRuntimeResources.GetImplementationSources())
        {
            string cPath = Path.Combine(objDir, fileName);
            string oPath = Path.Combine(objDir, Path.ChangeExtension(fileName, ".o"));
            File.WriteAllText(cPath, source, Utf8NoBom);
            bool allowWarnings = ShardCRuntimeResources.IsThirdPartyImplementation(fileName);
            if (!CompileObject(cPath, oPath, headerDir, buildMode, out error, allowWarnings))
                return false;
            objPaths.Add(oPath);
        }

        if (!CreateArchive(archivePath, objPaths, out error))
            return false;

        File.WriteAllText(stampPath, expectedStamp, Utf8NoBom);
        return true;
    }

    public static bool CompileObject(
        string cPath,
        string objectPath,
        string includeDir,
        SmetaBuildMode buildMode,
        out string? error,
        bool allowWarnings = false)
    {
        if (!TryResolveCCompiler(out string cc, out var prefixArgs, out error))
            return false;

        string? outDir = Path.GetDirectoryName(objectPath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        var args = new List<string>(prefixArgs);
        AddCommonCFlags(args, buildMode, allowWarnings);
        args.Add($"-I{includeDir}");
        args.Add("-c");
        args.Add(cPath);
        args.Add("-o");
        args.Add(objectPath);

        return RunTool(cc, args, "C compiler", out error);
    }

    public static bool CreateArchive(string archivePath, IReadOnlyList<string> objectPaths, out string? error)
    {
        if (!TryResolveArchiver(out string ar, out error))
            return false;

        string? outDir = Path.GetDirectoryName(archivePath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        if (File.Exists(archivePath))
            File.Delete(archivePath);

        var args = new List<string> { "rcs", archivePath };
        args.AddRange(objectPaths);
        return RunTool(ar, args, "archiver (ar)", out error);
    }

    public static bool LinkExecutable(
        IReadOnlyList<string> objectAndArchivePaths,
        string outputExePath,
        SmetaBuildMode buildMode,
        out string? error)
    {
        if (!TryResolveCCompiler(out string cc, out var prefixArgs, out error))
            return false;

        string? outDir = Path.GetDirectoryName(outputExePath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        var args = new List<string>(prefixArgs);
        args.Add("-std=c11");
        if (buildMode == SmetaBuildMode.Release)
        {
            args.Add("-O3");
            args.Add("-Wl,--gc-sections");
            args.Add("-s");
        }
        args.Add("-o");
        args.Add(outputExePath);
        args.AddRange(objectAndArchivePaths);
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

        return RunTool(cc, args, "linker", out error);
    }

    public static void AddCommonCFlags(List<string> args, SmetaBuildMode buildMode, bool allowWarnings = false)
    {
        args.Add("-std=c11");
        if (OperatingSystem.IsWindows())
        {
            args.Add("-D_WIN32_WINNT=0x0601");
            args.Add("-DWIN32_LEAN_AND_MEAN");
        }
        else
        {
            args.Add("-D_GNU_SOURCE");
        }

        if (buildMode == SmetaBuildMode.Release)
        {
            args.Add("-O3");
            args.Add("-ffunction-sections");
            args.Add("-fdata-sections");
            args.Add("-DNDEBUG");
            args.Add("-DSHARD_BUILD_RELEASE=1");
        }
        else
        {
            args.Add("-O0");
        }

        if (!allowWarnings)
        {
            args.Add("-Wall");
            args.Add("-Wextra");
            args.Add("-Werror");
        }
    }

    public static bool TryResolveCCompiler(out string executable, out List<string> prefixArgs, out string? error)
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
            string? found = FindInPath(candidate);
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

    public static bool TryResolveArchiver(out string executable, out string? error)
    {
        executable = string.Empty;
        error = null;

        string? envAr = Environment.GetEnvironmentVariable("SHARD_AR");
        if (!string.IsNullOrWhiteSpace(envAr))
        {
            executable = envAr.Trim();
            return true;
        }

        string? found = FindInPath("ar") ?? FindInPath("llvm-ar");
        if (found is not null)
        {
            executable = found;
            return true;
        }

        if (OperatingSystem.IsWindows())
        {
            const string msysAr = @"C:\msys64\ucrt64\bin\ar.exe";
            if (File.Exists(msysAr))
            {
                executable = msysAr;
                return true;
            }
        }

        error = "No static archiver ('ar' or 'llvm-ar') found. Set SHARD_AR or install binutils/LLVM.";
        return false;
    }

    internal static string SanitizeFileName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        return sb.ToString();
    }

    private static bool RunTool(string exe, IReadOnlyList<string> args, string label, out string? error)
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

    private static string? FindInPath(string name)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
            return null;

        string[] extensions = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat", ""] : [""];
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
                if (ch == quote) quote = '\0';
                else current.Append(ch);
            }
            else if (ch is '"' or '\'') quote = ch;
            else if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0) { parts.Add(current.ToString()); current.Clear(); }
            }
            else current.Append(ch);
        }
        if (current.Length > 0) parts.Add(current.ToString());
        return parts;
    }
}
