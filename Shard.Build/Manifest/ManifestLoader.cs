using System.Text.RegularExpressions;

namespace Shard.Build.Manifest;

public sealed record BuildDiagnostic(string Code, string? Location, string Message, bool IsWarning = false)
{
    public string Format() =>
        $"{(IsWarning ? "warning" : "error")}[{Code}]: {(string.IsNullOrEmpty(Location) ? "<global>" : Location.Replace('\\', '/'))}: {Message}";
}

public sealed class BuildManifestException(string code, string? location, string message) : Exception(message)
{
    public string Code { get; } = code;
    public string? Location { get; } = location;
    public BuildDiagnostic ToDiagnostic() => new(Code, Location, Message);
}

/// <summary>
/// Discovers <c>shard.toml</c> upward from a path, parses and validates manifests,
/// and provides zero-config virtual manifests when no <c>shard.toml</c> is present.
/// </summary>
public static partial class ManifestLoader
{
    public const string ManifestFileName = "shard.toml";
    public const string ErrorIo = "E_IO";
    public const string ErrorBuild = "E_BUILD";
    public const string ErrorNsCollision = "E_BUILD_NS_COLLISION";
    public const string ErrorCycle = "E_BUILD_CYCLE";
    public const string ErrorPrebuiltIncompatible = "E_PREBUILT_INCOMPATIBLE";

    [GeneratedRegex("^[a-z][a-z0-9_-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageNameRegex();

    public static string? FindManifestUpward(string startDir)
    {
        var dir = new DirectoryInfo(Path.GetFullPath(startDir));
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, ManifestFileName);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        return null;
    }

    public static ShardManifest LoadOrCreateVirtual(string targetPath, bool allowUpwardSearch = true)
    {
        string full = Path.GetFullPath(targetPath);
        if (File.Exists(full) && string.Equals(Path.GetFileName(full), ManifestFileName, StringComparison.OrdinalIgnoreCase))
            return LoadFromFile(full);

        if (!Directory.Exists(full))
            throw new BuildManifestException(ErrorIo, full, $"Directory not found: {full}");

        string direct = Path.Combine(full, ManifestFileName);
        if (File.Exists(direct))
            return LoadFromFile(direct);

        if (allowUpwardSearch)
        {
            string? upward = FindManifestUpward(full);
            if (upward is not null)
            {
                // Only attach upward manifest if targetDir is inside its workspace or project src.
                var manifest = LoadFromFile(upward);
                if (IsSameOrChild(manifest.RootDir, full))
                    return manifest;
            }
        }

        return CreateVirtual(full);
    }

    public static ShardManifest CreateVirtual(string projectDir)
    {
        string full = Path.GetFullPath(projectDir);
        string rawName = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string safeName = SanitizeVirtualName(rawName);
        var pkg = new PackageSection(safeName, "0.0.0", PackageKind.Auto, ".");
        return new ShardManifest(
            RootDir: full,
            ManifestPath: null,
            IsVirtual: true,
            Package: pkg,
            Workspace: null,
            Dependencies: [],
            Native: NativeConfig.Empty,
            DebugProfile: ProfileConfig.DefaultDebug,
            ReleaseProfile: ProfileConfig.DefaultRelease);
    }

    public static ShardManifest LoadFromFile(string manifestPath)
    {
        string fullPath = Path.GetFullPath(manifestPath);
        if (!File.Exists(fullPath))
            throw new BuildManifestException(ErrorIo, fullPath, $"Manifest not found: {fullPath}");

        string rootDir = Path.GetDirectoryName(fullPath)!;
        TomlTable table;
        try
        {
            table = TomlParser.Parse(File.ReadAllText(fullPath), fullPath);
        }
        catch (FormatException ex)
        {
            throw new BuildManifestException(ErrorBuild, fullPath, ex.Message);
        }

        PackageSection? package = ParsePackage(table.GetSection("package"), rootDir, fullPath);
        WorkspaceSection? workspace = ParseWorkspace(table.GetSection("workspace"), fullPath);
        if (package is null && workspace is null)
            throw new BuildManifestException(ErrorBuild, fullPath, "shard.toml must define [package], [workspace], or both.");

        var deps = ParseDependencies(table.GetSection("dependencies"), fullPath);
        ValidateDependencyKeys(deps, package, rootDir, fullPath);

        var native = ParseNative(table.GetSection("native"), fullPath);
        var debugProfile = ParseProfile(table.GetSection("profile.debug"), ProfileConfig.DefaultDebug, fullPath);
        var releaseProfile = ParseProfile(table.GetSection("profile.release"), ProfileConfig.DefaultRelease, fullPath);

        return new ShardManifest(rootDir, fullPath, IsVirtual: false, package, workspace, deps, native, debugProfile, releaseProfile);
    }

    private static PackageSection? ParsePackage(TomlTable? sec, string rootDir, string manifestPath)
    {
        if (sec is null)
            return null;

        if (!sec.TryGetString("name", out string name) || string.IsNullOrWhiteSpace(name))
            throw new BuildManifestException(ErrorBuild, manifestPath, "[package] requires a non-empty 'name'.");
        if (!PackageNameRegex().IsMatch(name))
            throw new BuildManifestException(ErrorBuild, manifestPath, $"Invalid package name '{name}'. Expected [a-z][a-z0-9_-]*.");

        string version = sec.TryGetString("version", out string v) ? v : "0.1.0";
        PackageKind kind = PackageKind.App;
        if (sec.TryGetString("kind", out string kindStr))
        {
            kind = kindStr.ToLowerInvariant() switch
            {
                "app" => PackageKind.App,
                "lib" => PackageKind.Lib,
                "auto" => PackageKind.Auto,
                _ => throw new BuildManifestException(ErrorBuild, manifestPath, $"Invalid package kind '{kindStr}'. Expected 'app' or 'lib'.")
            };
        }

        string srcDir;
        if (sec.TryGetString("src", out string customSrc) && !string.IsNullOrWhiteSpace(customSrc))
            srcDir = customSrc;
        else
            srcDir = Directory.Exists(Path.Combine(rootDir, "src")) ? "src" : ".";

        string? entry = sec.TryGetString("entry", out string e) ? e : null;
        return new PackageSection(name, version, kind, srcDir, entry);
    }

    private static WorkspaceSection? ParseWorkspace(TomlTable? sec, string manifestPath)
    {
        if (sec is null)
            return null;
        if (!sec.TryGetStringList("members", out var members))
            throw new BuildManifestException(ErrorBuild, manifestPath, "[workspace] requires a 'members' string array.");
        return new WorkspaceSection(members);
    }

    private static List<DependencySpec> ParseDependencies(TomlTable? sec, string manifestPath)
    {
        var deps = new List<DependencySpec>();
        if (sec is null)
            return deps;

        foreach (var (key, raw) in sec.Entries)
        {
            if (raw is not TomlTable inline)
                throw new BuildManifestException(ErrorBuild, manifestPath, $"Dependency '{key}' must be an inline table with 'path' or 'prebuilt'.");

            bool hasPath = inline.TryGetString("path", out string pathVal);
            bool hasPrebuilt = inline.TryGetString("prebuilt", out string prebuiltVal);
            if (hasPath == hasPrebuilt)
                throw new BuildManifestException(ErrorBuild, manifestPath, $"Dependency '{key}' must specify exactly one of 'path' or 'prebuilt'.");

            deps.Add(new DependencySpec(key, hasPath ? pathVal : null, hasPrebuilt ? prebuiltVal : null));
        }
        return deps;
    }

    private static void ValidateDependencyKeys(List<DependencySpec> deps, PackageSection? package, string rootDir, string manifestPath)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var localSubdirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (package is not null)
        {
            string srcFull = Path.GetFullPath(Path.Combine(rootDir, package.SrcDir));
            if (Directory.Exists(srcFull))
            {
                foreach (string sub in Directory.GetDirectories(srcFull))
                {
                    string name = Path.GetFileName(sub);
                    if (name is not (".shard" or "bin" or "obj" or ".git"))
                        localSubdirs.Add(name);
                }
            }
        }

        foreach (var dep in deps)
        {
            if (string.Equals(dep.Key, "std", StringComparison.OrdinalIgnoreCase))
                throw new BuildManifestException(ErrorNsCollision, manifestPath, "Dependency name cannot be 'std' (reserved for standard library).");
            if (!seen.Add(dep.Key))
                throw new BuildManifestException(ErrorNsCollision, manifestPath, $"Duplicate dependency key '{dep.Key}'.");
            if (localSubdirs.Contains(dep.Key))
                throw new BuildManifestException(ErrorNsCollision, manifestPath, $"Dependency '{dep.Key}' collides with top-level source directory '{dep.Key}/'.");
        }
    }

    private static NativeConfig ParseNative(TomlTable? sec, string manifestPath)
    {
        if (sec is null)
            return NativeConfig.Empty;
        try
        {
            var sources = sec.TryGetStringList("sources", out var s) ? s : [];
            var includes = sec.TryGetStringList("include_dirs", out var i) ? i : [];
            var cflags = sec.TryGetStringList("cflags", out var c) ? c : [];
            var libs = sec.TryGetStringList("libs", out var l) ? l : [];
            return new NativeConfig(sources, includes, cflags, libs);
        }
        catch (FormatException ex)
        {
            throw new BuildManifestException(ErrorBuild, manifestPath, ex.Message);
        }
    }

    private static ProfileConfig ParseProfile(TomlTable? sec, ProfileConfig defaults, string manifestPath)
    {
        if (sec is null)
            return defaults;

        string opt = sec.TryGetString("opt", out string o) ? o : defaults.Opt;
        if (opt is not ("O0" or "O1" or "O2" or "O3" or "Os"))
            throw new BuildManifestException(ErrorBuild, manifestPath, $"Invalid optimization level '{opt}'. Expected O0, O1, O2, O3, or Os.");

        bool gcSections = sec.TryGetBool("gc_sections", out bool gc) ? gc : defaults.GcSections;
        bool strip = sec.TryGetBool("strip", out bool st) ? st : defaults.Strip;
        string lto = sec.TryGetString("lto", out string l) ? l : defaults.Lto;
        if (lto is not ("none" or "thin"))
            throw new BuildManifestException(ErrorBuild, manifestPath, $"Invalid lto mode '{lto}'. Expected 'none' or 'thin'.");

        return new ProfileConfig(opt, gcSections, strip, lto);
    }

    private static bool IsSameOrChild(string root, string candidate)
    {
        string rel = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(candidate));
        return rel == "." || (!Path.IsPathRooted(rel) && rel != ".." && !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    private static string SanitizeVirtualName(string raw)
    {
        var chars = raw.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray();
        string result = new(chars);
        if (string.IsNullOrEmpty(result) || !char.IsAsciiLetter(result[0]))
            return "app";
        return result;
    }
}
