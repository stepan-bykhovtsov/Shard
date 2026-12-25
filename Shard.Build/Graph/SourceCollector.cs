using Shard.Build.Manifest;
using Shard.Compiler.Pipeline;

namespace Shard.Build.Graph;

/// <summary>
/// Collects <c>.shard</c> source files respecting <c>package.src</c>, <c>.shard/</c>, <c>bin/</c>,
/// <c>obj/</c>, <c>.git/</c>, <c>*.tests.shard</c>, and dependency namespace mounting.
/// </summary>
public static class SourceCollector
{
    public static string ResolveStdRootDir(string? hintDir = null)
    {
        if (!string.IsNullOrEmpty(hintDir) && Directory.Exists(Path.Combine(hintDir, "std")))
            return hintDir;

        string cwd = Directory.GetCurrentDirectory();
        if (Directory.Exists(Path.Combine(cwd, "std")))
            return cwd;

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "std")))
                return dir.FullName;

            string cliDir = Path.Combine(dir.FullName, "Shard.Cli");
            if (Directory.Exists(Path.Combine(cliDir, "std")))
                return cliDir;

            dir = dir.Parent;
        }

        return cwd;
    }

    public static IReadOnlyList<SourceFile> CollectStdSources(string? hintDir = null)
    {
        string baseDir = ResolveStdRootDir(hintDir);
        string stdDir = Path.Combine(baseDir, "std");
        if (!Directory.Exists(stdDir))
            return [];

        return Directory.GetFiles(stdDir, "*.shard", SearchOption.AllDirectories)
            .Where(p => !p.EndsWith(".tests.shard", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Select(p => new SourceFile(Normalize(Path.GetRelativePath(baseDir, p)), File.ReadAllText(p)))
            .ToList();
    }

    public static IReadOnlyList<SourceFile> CollectPackageSources(
        ShardManifest manifest,
        bool includeTests,
        string? excludedDir = null,
        string? mountPrefix = null)
    {
        string srcDir = manifest.GetResolvedSrcDir();
        if (!Directory.Exists(srcDir))
            return [];

        string? fullExcluded = excludedDir is null ? null : Path.GetFullPath(excludedDir);
        var files = Directory.GetFiles(srcDir, "*.shard", SearchOption.AllDirectories)
            .Where(p => includeTests || !p.EndsWith(".tests.shard", StringComparison.OrdinalIgnoreCase))
            .Where(p => !IsIgnoredDirectory(srcDir, p))
            .Where(p => fullExcluded is null || !IsUnderDirectory(fullExcluded, p))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);

        var result = new List<SourceFile>();
        foreach (string diskPath in files)
        {
            string rel = Normalize(Path.GetRelativePath(srcDir, diskPath));
            string logical = string.IsNullOrEmpty(mountPrefix) ? rel : $"{mountPrefix}/{rel}";
            result.Add(new SourceFile(logical, File.ReadAllText(diskPath)));
        }
        return result;
    }

    public static IReadOnlyList<SourceFile> CollectWithPathDependencies(
        ShardManifest rootManifest,
        bool includeTests,
        string? excludedDir,
        IReadOnlyDictionary<string, ShardManifest> pathDepsByKey,
        string? rootMountPrefix = null)
    {
        var all = new List<SourceFile>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Mount transitive path dependencies under their dependency key namespace.
        foreach (var (depKey, depManifest) in pathDepsByKey.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (visited.Add(depManifest.RootDir))
                all.AddRange(CollectPackageSources(depManifest, includeTests: false, excludedDir: null, mountPrefix: depKey));
        }

        all.AddRange(CollectPackageSources(rootManifest, includeTests, excludedDir, mountPrefix: rootMountPrefix));
        return all;
    }

    private static bool IsIgnoredDirectory(string rootDir, string filePath)
    {
        string rel = Path.GetRelativePath(Path.GetFullPath(rootDir), Path.GetFullPath(filePath));
        string[] parts = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length - 1; i++)
        {
            string p = parts[i];
            if (p.Equals(".shard", StringComparison.OrdinalIgnoreCase)
                || p.Equals("bin", StringComparison.OrdinalIgnoreCase)
                || p.Equals("obj", StringComparison.OrdinalIgnoreCase)
                || p.Equals(".git", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsUnderDirectory(string rootDir, string candidatePath)
    {
        string rel = Path.GetRelativePath(Path.GetFullPath(rootDir), Path.GetFullPath(candidatePath));
        return rel == "." || (!Path.IsPathRooted(rel) && rel != ".." && !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    public static string Normalize(string path) => path.Replace('\\', '/');
}
