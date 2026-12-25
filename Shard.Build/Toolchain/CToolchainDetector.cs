using System.Runtime.InteropServices;
using System.Text;
using Shard.Build.Manifest;

namespace Shard.Build.Toolchain;

public enum CCompilerFamily
{
    Gcc,
    Clang,
    AppleClang,
    ZigCc,
    Msvc
}

public sealed record CToolchainInfo(
    string CompilerExe,
    IReadOnlyList<string> CompilerPrefixArgs,
    string ArchiverExe,
    IReadOnlyList<string> ArchiverPrefixArgs,
    CCompilerFamily Family,
    string TargetTriple,
    string CompilerId);

/// <summary>
/// Detects available C11 compiler (<c>SHARD_CC</c>, <c>gcc</c>, <c>clang</c>, <c>zig cc</c>, <c>cc</c>, <c>cl.exe</c>),
/// matching archiver (<c>SHARD_AR</c>, <c>ar</c>, <c>llvm-ar</c>, <c>zig ar</c>, <c>lib.exe</c>),
/// and target triple.
/// </summary>
public static class CToolchainDetector
{
    public static bool TryDetect(string? requestedTarget, out CToolchainInfo? info, out string? error)
    {
        info = null;
        if (!TryResolveCompiler(out string cc, out var ccPrefix, out var family, out error))
            return false;

        string targetTriple = string.IsNullOrWhiteSpace(requestedTarget)
            ? DetectDefaultTargetTriple(family)
            : requestedTarget.Trim();

        if (!TryResolveArchiver(cc, family, out string ar, out var arPrefix, out error))
            return false;

        string compilerId = $"{Path.GetFileName(cc)}|{string.Join(' ', ccPrefix)}|{family}";
        info = new CToolchainInfo(cc, ccPrefix, ar, arPrefix, family, targetTriple, compilerId);
        return true;
    }

    public static string DetectDefaultTargetTriple(CCompilerFamily? family = null)
    {
        string arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x86_64",
            Architecture.X86 => "i686",
            Architecture.Arm64 => "aarch64",
            Architecture.Arm => "arm",
            _ => RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()
        };

        if (OperatingSystem.IsWindows())
            return family == CCompilerFamily.Msvc ? $"{arch}-pc-windows-msvc" : $"{arch}-pc-windows-gnu";
        if (OperatingSystem.IsMacOS())
            return $"{arch}-apple-darwin";
        if (OperatingSystem.IsLinux())
            return $"{arch}-unknown-linux-gnu";
        return $"{arch}-unknown-unknown";
    }

    public static IReadOnlyList<string> BuildCompileFlags(
        CToolchainInfo toolchain,
        ProfileConfig profile,
        BuildProfileKind profileKind,
        bool isNativeExternal)
    {
        var args = new List<string>();
        if (toolchain.Family == CCompilerFamily.Msvc)
        {
            args.Add("/nologo");
            args.Add("/std:c11");
            args.Add(profileKind == BuildProfileKind.Release ? "/O2" : "/Od");
            if (profile.GcSections)
                args.Add("/Gy");
            if (profileKind == BuildProfileKind.Release)
            {
                args.Add("/DNDEBUG");
                args.Add("/DSHARD_BUILD_RELEASE=1");
            }
            if (!isNativeExternal)
            {
                args.Add("/W3");
                args.Add("/WX");
            }
            return args;
        }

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

        args.Add($"-{profile.Opt}");
        if (profileKind == BuildProfileKind.Release)
        {
            args.Add("-DNDEBUG");
            args.Add("-DSHARD_BUILD_RELEASE=1");
        }

        if (profile.GcSections)
        {
            args.Add("-ffunction-sections");
            args.Add("-fdata-sections");
        }
        if (profile.Lto == "thin")
            args.Add("-flto=thin");

        if (!isNativeExternal)
        {
            args.Add("-Wall");
            args.Add("-Wextra");
            args.Add("-Werror");
        }
        return args;
    }

    public static IReadOnlyList<string> BuildLinkFlags(
        CToolchainInfo toolchain,
        ProfileConfig profile,
        BuildProfileKind profileKind,
        IReadOnlyList<string> nativeLibs)
    {
        var args = new List<string>();
        if (toolchain.Family == CCompilerFamily.Msvc)
        {
            args.Add("/nologo");
            args.Add("/link");
            if (profile.GcSections)
            {
                args.Add("/OPT:REF");
                args.Add("/OPT:ICF");
            }
            foreach (string lib in nativeLibs.Distinct(StringComparer.OrdinalIgnoreCase))
                args.Add(lib.EndsWith(".lib", StringComparison.OrdinalIgnoreCase) ? lib : $"{lib}.lib");
            if (toolchain.TargetTriple.Contains("windows", StringComparison.OrdinalIgnoreCase))
            {
                if (!nativeLibs.Contains("ws2_32", StringComparer.OrdinalIgnoreCase) && !nativeLibs.Contains("ws2_32.lib", StringComparer.OrdinalIgnoreCase))
                    args.Add("ws2_32.lib");
                if (!nativeLibs.Contains("shell32", StringComparer.OrdinalIgnoreCase) && !nativeLibs.Contains("shell32.lib", StringComparer.OrdinalIgnoreCase))
                    args.Add("shell32.lib");
            }
            return args;
        }

        args.Add("-std=c11");
        args.Add($"-{profile.Opt}");
        if (profile.Lto == "thin")
            args.Add("-flto=thin");

        if (toolchain.Family == CCompilerFamily.AppleClang)
        {
            if (profile.GcSections)
                args.Add("-Wl,-dead_strip");
        }
        else
        {
            if (profile.GcSections)
                args.Add("-Wl,--gc-sections");
            if (profile.Strip)
                args.Add("-s");
        }

        _ = profileKind;
        return args;
    }

    public static IReadOnlyList<string> BuildLinkLibraryArgs(CToolchainInfo toolchain, IReadOnlyList<string> nativeLibs)
    {
        if (toolchain.Family == CCompilerFamily.Msvc)
            return [];

        var libs = new HashSet<string>(StringComparer.Ordinal);
        var args = new List<string>();
        void AddLib(string name)
        {
            string clean = name.StartsWith("-l", StringComparison.Ordinal) ? name[2..] : name;
            if (!string.IsNullOrWhiteSpace(clean) && libs.Add(clean))
                args.Add($"-l{clean}");
        }

        foreach (string lib in nativeLibs)
            AddLib(lib);
        AddLib("m");
        if (toolchain.TargetTriple.Contains("windows", StringComparison.OrdinalIgnoreCase))
        {
            AddLib("ws2_32");
            AddLib("shell32");
        }
        else
        {
            AddLib("pthread");
        }
        return args;
    }

    private static bool TryResolveCompiler(out string exe, out List<string> prefixArgs, out CCompilerFamily family, out string? error)
    {
        exe = string.Empty;
        prefixArgs = [];
        family = CCompilerFamily.Gcc;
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
            exe = parts[0];
            if (parts.Count > 1)
                prefixArgs.AddRange(parts.Skip(1));
            family = InferFamily(exe, prefixArgs);
            return true;
        }

        foreach (string candidate in new[] { "gcc", "clang", "cc" })
        {
            string? found = FindInPath(candidate);
            if (found is not null)
            {
                exe = found;
                family = InferFamily(found, prefixArgs);
                return true;
            }
        }

        string? zig = FindInPath("zig");
        if (zig is not null)
        {
            exe = zig;
            prefixArgs.Add("cc");
            family = CCompilerFamily.ZigCc;
            return true;
        }

        if (OperatingSystem.IsWindows())
        {
            const string msysGcc = @"C:\msys64\ucrt64\bin\gcc.exe";
            if (File.Exists(msysGcc))
            {
                exe = msysGcc;
                family = CCompilerFamily.Gcc;
                return true;
            }
            string? cl = FindInPath("cl");
            if (cl is not null)
            {
                exe = cl;
                family = CCompilerFamily.Msvc;
                return true;
            }
        }

        error = "No C11 compiler found. Set SHARD_CC or install gcc, clang, zig, or MSVC cl.exe.";
        return false;
    }

    private static bool TryResolveArchiver(string ccExe, CCompilerFamily family, out string arExe, out List<string> arPrefix, out string? error)
    {
        arExe = string.Empty;
        arPrefix = [];
        error = null;

        string? envAr = Environment.GetEnvironmentVariable("SHARD_AR");
        if (!string.IsNullOrWhiteSpace(envAr))
        {
            var parts = SplitCommandLine(envAr);
            if (parts.Count > 0)
            {
                arExe = parts[0];
                if (parts.Count > 1)
                    arPrefix.AddRange(parts.Skip(1));
                return true;
            }
        }

        if (family == CCompilerFamily.ZigCc)
        {
            arExe = ccExe;
            arPrefix.Add("ar");
            return true;
        }

        if (family == CCompilerFamily.Msvc)
        {
            string? libExe = FindSiblingOrPath(ccExe, "lib") ?? FindInPath("lib");
            if (libExe is not null)
            {
                arExe = libExe;
                return true;
            }
            error = "MSVC 'lib.exe' not found for static archiving.";
            return false;
        }

        foreach (string candidate in new[] { "ar", "llvm-ar" })
        {
            string? found = FindSiblingOrPath(ccExe, candidate) ?? FindInPath(candidate);
            if (found is not null)
            {
                arExe = found;
                return true;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            const string msysAr = @"C:\msys64\ucrt64\bin\ar.exe";
            if (File.Exists(msysAr))
            {
                arExe = msysAr;
                return true;
            }
        }

        error = "No static archiver ('ar', 'llvm-ar', 'zig ar', or 'lib.exe') found. Set SHARD_AR.";
        return false;
    }

    private static CCompilerFamily InferFamily(string exe, IReadOnlyList<string> prefix)
    {
        string name = Path.GetFileNameWithoutExtension(exe).ToLowerInvariant();
        if (name == "cl")
            return CCompilerFamily.Msvc;
        if (name == "zig" && prefix.Count > 0 && prefix[0] == "cc")
            return CCompilerFamily.ZigCc;
        if (name.Contains("clang", StringComparison.Ordinal))
            return OperatingSystem.IsMacOS() ? CCompilerFamily.AppleClang : CCompilerFamily.Clang;
        return CCompilerFamily.Gcc;
    }

    private static string? FindSiblingOrPath(string ccExe, string name)
    {
        string? dir = Path.GetDirectoryName(ccExe);
        if (!string.IsNullOrEmpty(dir))
        {
            string[] exts = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat", ""] : [""];
            foreach (string ext in exts)
            {
                string candidate = Path.Combine(dir, name + ext);
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        return null;
    }

    private static string? FindInPath(string name)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
            return null;

        string[] exts = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat", ""] : [""];
        foreach (string rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string dir = rawDir.Trim('"');
            if (string.IsNullOrEmpty(dir)) continue;
            foreach (string ext in exts)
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
