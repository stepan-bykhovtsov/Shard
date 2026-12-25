using Shard.Compiler;
using Shard.Compiler.Ast;
using Shard.Compiler.Pipeline;

namespace Shard.Cli;

/// <summary>
/// Discovers STD, target, and imported Shard source files for CLI execution.
/// </summary>
internal static class ShardSourceCollector
{
    public static string ResolveBaseDir(string? workingDir)
    {
        string cwd = workingDir ?? Directory.GetCurrentDirectory();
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

    public static IReadOnlyList<SourceFile>? Collect(
        string baseDir,
        string targetArg,
        bool includeTests,
        TextWriter stderr)
    {
        string stdDir = Path.Combine(baseDir, "std");
        string targetPath = Path.IsPathRooted(targetArg) ? targetArg : Path.Combine(baseDir, targetArg);

        var diskToLogical = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        AddDirectoryShardFiles(diskToLogical, baseDir, stdDir, SearchOption.AllDirectories, includeTests: false);

        if (!TryAddTargetFiles(diskToLogical, baseDir, targetPath, includeTests))
        {
            stderr.WriteLine($"Файл или папка не найдены: {targetPath}");
            return null;
        }

        if (File.Exists(targetPath))
        {
            string projectRoot = DetermineProjectRoot(baseDir, targetPath);
            DiscoverReferencedFiles(diskToLogical, projectRoot);
        }

        return diskToLogical
            .OrderBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new SourceFile(kv.Value, File.ReadAllText(kv.Key)))
            .ToList();
    }

    public static (IReadOnlyList<SourceFile> StdSources, IReadOnlyList<SourceFile> ProjectSources)? CollectProjectSplit(
        string baseDir,
        string projectDir,
        bool includeTests,
        string? excludedDir,
        out string? errorCode,
        out string? errorMessage)
    {
        errorCode = null;
        errorMessage = null;

        string fullProjectDir = Path.GetFullPath(projectDir);
        if (!Directory.Exists(fullProjectDir))
        {
            errorCode = DiagnosticFormatter.IoErrorCode;
            errorMessage = $"Directory not found: {fullProjectDir}";
            return null;
        }

        string stdDir = Path.Combine(baseDir, "std");
        var stdMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        AddDirectoryShardFiles(stdMap, baseDir, stdDir, SearchOption.AllDirectories, includeTests: false);

        var projMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? fullExcluded = excludedDir is null ? null : Path.GetFullPath(excludedDir);
        int addedProjectFiles = AddDirectoryShardFiles(
            projMap,
            fullProjectDir,
            fullProjectDir,
            SearchOption.AllDirectories,
            includeTests,
            skipBuildDirs: true,
            overwriteExisting: true,
            excludedDir: fullExcluded);

        if (addedProjectFiles == 0)
        {
            errorCode = DiagnosticFormatter.NoSourcesErrorCode;
            errorMessage = "No .shard source files found in directory.";
            return null;
        }

        var stdSources = stdMap
            .OrderBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new SourceFile(kv.Value, File.ReadAllText(kv.Key)))
            .ToList();
        var projectSources = projMap
            .OrderBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new SourceFile(kv.Value, File.ReadAllText(kv.Key)))
            .ToList();
        return (stdSources, projectSources);
    }

    public static IReadOnlyList<SourceFile>? CollectProject(
        string baseDir,
        string projectDir,
        bool includeTests,
        string? excludedDir,
        out string? errorCode,
        out string? errorMessage)
    {
        errorCode = null;
        errorMessage = null;

        string fullProjectDir = Path.GetFullPath(projectDir);
        if (!Directory.Exists(fullProjectDir))
        {
            errorCode = DiagnosticFormatter.IoErrorCode;
            errorMessage = $"Directory not found: {fullProjectDir}";
            return null;
        }

        string stdDir = Path.Combine(baseDir, "std");
        var diskToLogical = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        AddDirectoryShardFiles(diskToLogical, baseDir, stdDir, SearchOption.AllDirectories, includeTests: false);

        string? fullExcluded = excludedDir is null ? null : Path.GetFullPath(excludedDir);
        int addedProjectFiles = AddDirectoryShardFiles(
            diskToLogical,
            fullProjectDir,
            fullProjectDir,
            SearchOption.AllDirectories,
            includeTests,
            skipBuildDirs: true,
            overwriteExisting: true,
            excludedDir: fullExcluded);

        if (addedProjectFiles == 0)
        {
            errorCode = DiagnosticFormatter.NoSourcesErrorCode;
            errorMessage = "No .shard source files found in directory.";
            return null;
        }

        return diskToLogical
            .OrderBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new SourceFile(kv.Value, File.ReadAllText(kv.Key)))
            .ToList();
    }

    private static string DetermineProjectRoot(string baseDir, string targetPath)
    {
        if (IsUnderDirectory(baseDir, targetPath))
            return baseDir;

        if (Directory.Exists(targetPath))
            return targetPath;

        return Path.GetDirectoryName(Path.GetFullPath(targetPath)) ?? baseDir;
    }

    private static bool TryAddTargetFiles(
        Dictionary<string, string> diskToLogical,
        string baseDir,
        string targetPath,
        bool includeTests)
    {
        string fullTarget = Path.GetFullPath(targetPath);
        if (File.Exists(fullTarget))
        {
            string logical = IsUnderDirectory(baseDir, fullTarget)
                ? Path.GetRelativePath(baseDir, fullTarget)
                : Path.GetFileName(fullTarget);
            diskToLogical[fullTarget] = NormalizeLogicalPath(logical);
            return true;
        }

        if (!Directory.Exists(fullTarget))
            return false;

        string root = IsUnderDirectory(baseDir, fullTarget) ? baseDir : fullTarget;
        AddDirectoryShardFiles(
            diskToLogical,
            root,
            fullTarget,
            SearchOption.AllDirectories,
            includeTests,
            skipBuildDirs: true,
            overwriteExisting: true);
        return true;
    }

    private static void DiscoverReferencedFiles(Dictionary<string, string> diskToLogical, string projectRoot)
    {
        var compiler = new ShardCompiler();
        var processed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (true)
        {
            var pending = diskToLogical
                .Where(kv => processed.Add(kv.Key))
                .ToList();
            if (pending.Count == 0)
                break;

            foreach (var (diskPath, logicalPath) in pending)
            {
                IReadOnlyList<CompilationUnit> units;
                try
                {
                    units = compiler.Parse([new SourceFile(logicalPath, File.ReadAllText(diskPath))]);
                }
                catch
                {
                    continue;
                }

                AddUnitImports(diskToLogical, projectRoot, units);
            }
        }
    }

    private static void AddUnitImports(
        Dictionary<string, string> diskToLogical,
        string projectRoot,
        IReadOnlyList<CompilationUnit> units)
    {
        foreach (var unit in units)
        {
            if (unit.Imports is null)
                continue;

            foreach (var imp in unit.Imports)
                AddImportDiskFiles(diskToLogical, projectRoot, imp);
        }
    }

    private static void AddImportDiskFiles(
        Dictionary<string, string> diskToLogical,
        string projectRoot,
        ImportDecl imp)
    {
        string rel = imp.Path.Replace('/', Path.DirectorySeparatorChar);
        if (imp.IsWildcard)
        {
            AddDirectoryShardFiles(diskToLogical, projectRoot, Path.Combine(projectRoot, rel), SearchOption.AllDirectories, includeTests: false);
            return;
        }

        if (imp.SelectedFiles is { Count: > 0 } selected)
        {
            foreach (var item in selected)
                TryAddShardFile(diskToLogical, projectRoot, Path.Combine(projectRoot, rel, item.FileName + ".shard"));
            return;
        }

        TryAddShardFile(diskToLogical, projectRoot, Path.Combine(projectRoot, rel + ".shard"));
        AddDirectoryShardFiles(diskToLogical, projectRoot, Path.Combine(projectRoot, rel), SearchOption.TopDirectoryOnly, includeTests: false);
    }

    private static void TryAddShardFile(
        Dictionary<string, string> diskToLogical,
        string rootDir,
        string filePath)
    {
        if (!File.Exists(filePath))
            return;

        string full = Path.GetFullPath(filePath);
        diskToLogical.TryAdd(full, NormalizeLogicalPath(Path.GetRelativePath(rootDir, full)));
    }

    private static int AddDirectoryShardFiles(
        Dictionary<string, string> diskToLogical,
        string rootDir,
        string dirPath,
        SearchOption searchOption,
        bool includeTests,
        bool skipBuildDirs = false,
        bool overwriteExisting = false,
        string? excludedDir = null)
    {
        if (!Directory.Exists(dirPath))
            return 0;

        var files = Directory.GetFiles(dirPath, "*.shard", searchOption)
            .Where(p => includeTests || !p.EndsWith(".tests.shard", StringComparison.OrdinalIgnoreCase))
            .Where(p => !skipBuildDirs || !IsInBuildArtifactDirectory(rootDir, p))
            .Where(p => excludedDir is null || !IsUnderDirectory(excludedDir, p));

        int added = 0;
        foreach (var file in files)
        {
            string full = Path.GetFullPath(file);
            string logical = NormalizeLogicalPath(Path.GetRelativePath(rootDir, full));
            if (overwriteExisting)
                diskToLogical[full] = logical;
            else
                diskToLogical.TryAdd(full, logical);
            added++;
        }

        return added;
    }

    private static bool IsInBuildArtifactDirectory(string root, string filePath)
    {
        string rel = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(filePath));
        var parts = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (parts[i].Equals("bin", StringComparison.OrdinalIgnoreCase)
                || parts[i].Equals("obj", StringComparison.OrdinalIgnoreCase)
                || parts[i].Equals(".git", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsUnderDirectory(string rootDir, string candidatePath)
    {
        string rel = Path.GetRelativePath(Path.GetFullPath(rootDir), Path.GetFullPath(candidatePath));
        return !Path.IsPathRooted(rel) && rel != ".." && !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string NormalizeLogicalPath(string path) => path.Replace('\\', '/');
}
