using Shard.Build.Manifest;

namespace Shard.Build.Graph;

public sealed record ResolvedWorkspace(
    string WorkspaceRoot,
    ShardManifest RootManifest,
    IReadOnlyDictionary<string, ShardManifest> PackagesByName,
    IReadOnlyList<ShardManifest> TopologicalOrder,
    IReadOnlyList<ShardManifest> ExplicitTargets);

/// <summary>
/// Resolves <c>[workspace]</c> member globs, transitive <c>path</c> dependencies,
/// computes topological build order, and detects dependency cycles (<c>E_BUILD_CYCLE</c>).
/// </summary>
public static class WorkspaceResolver
{
    public static ResolvedWorkspace Resolve(string targetPath, string? packageFilter = null)
    {
        var rootManifest = ManifestLoader.LoadOrCreateVirtual(targetPath);
        var packagesByPath = new Dictionary<string, ShardManifest>(StringComparer.OrdinalIgnoreCase);
        var packagesByName = new Dictionary<string, ShardManifest>(StringComparer.Ordinal);
        var directTargets = new List<ShardManifest>();

        if (rootManifest.HasWorkspace)
        {
            var members = ExpandMembers(rootManifest);
            foreach (var member in members)
                RegisterPackage(member, packagesByPath, packagesByName);
            if (rootManifest.HasPackage)
                RegisterPackage(rootManifest, packagesByPath, packagesByName);

            if (!string.IsNullOrWhiteSpace(packageFilter))
            {
                if (!packagesByName.TryGetValue(packageFilter, out var selected))
                    throw new BuildManifestException(ManifestLoader.ErrorBuild, rootManifest.ManifestPath, $"Package '{packageFilter}' not found in workspace.");
                directTargets.Add(selected);
            }
            else
            {
                directTargets.AddRange(packagesByName.Values.OrderBy(p => p.Package!.Name, StringComparer.Ordinal));
            }
        }
        else if (rootManifest.HasPackage)
        {
            RegisterPackage(rootManifest, packagesByPath, packagesByName);
            if (!string.IsNullOrWhiteSpace(packageFilter) && !string.Equals(rootManifest.Package!.Name, packageFilter, StringComparison.Ordinal))
                throw new BuildManifestException(ManifestLoader.ErrorBuild, rootManifest.ManifestPath, $"Package '{packageFilter}' does not match '{rootManifest.Package!.Name}'.");
            directTargets.Add(rootManifest);
        }

        // Recursively load all transitive `path` dependencies.
        var queue = new Queue<ShardManifest>(directTargets);
        var visitedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!visitedPaths.Add(cur.RootDir))
                continue;

            foreach (var dep in cur.Dependencies.Where(d => d.IsPath))
            {
                string depDir = Path.GetFullPath(Path.Combine(cur.RootDir, dep.Path!));
                if (!packagesByPath.TryGetValue(depDir, out var depManifest))
                {
                    if (!File.Exists(Path.Combine(depDir, ManifestLoader.ManifestFileName)))
                        throw new BuildManifestException(ManifestLoader.ErrorIo, depDir, $"Path dependency '{dep.Key}' does not contain shard.toml at '{depDir}'.");
                    depManifest = ManifestLoader.LoadFromFile(Path.Combine(depDir, ManifestLoader.ManifestFileName));
                    if (!depManifest.HasPackage)
                        throw new BuildManifestException(ManifestLoader.ErrorBuild, depManifest.ManifestPath, $"Path dependency '{dep.Key}' must define [package].");
                    RegisterPackage(depManifest, packagesByPath, packagesByName);
                }
                queue.Enqueue(depManifest);
            }
        }

        // Topological sort with explicit cycle detection (E_BUILD_CYCLE).
        var ordered = SortTopologically(packagesByPath);
        return new ResolvedWorkspace(rootManifest.RootDir, rootManifest, packagesByName, ordered, directTargets);
    }

    private static List<ShardManifest> ExpandMembers(ShardManifest workspaceManifest)
    {
        var result = new List<ShardManifest>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string pattern in workspaceManifest.Workspace!.Members)
        {
            string normalized = pattern.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            if (normalized.EndsWith(Path.DirectorySeparatorChar + "*", StringComparison.Ordinal) || normalized.EndsWith("/*", StringComparison.Ordinal))
            {
                string parentRel = normalized[..^2];
                string parentDir = Path.GetFullPath(Path.Combine(workspaceManifest.RootDir, parentRel));
                if (!Directory.Exists(parentDir))
                    continue;
                foreach (string subDir in Directory.GetDirectories(parentDir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                    TryAddMember(subDir, seenDirs, result);
            }
            else if (normalized.Contains('*'))
            {
                string? dirPart = Path.GetDirectoryName(normalized);
                string filePart = Path.GetFileName(normalized);
                string searchRoot = Path.GetFullPath(Path.Combine(workspaceManifest.RootDir, dirPart ?? "."));
                if (!Directory.Exists(searchRoot))
                    continue;
                foreach (string subDir in Directory.GetDirectories(searchRoot, filePart).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                    TryAddMember(subDir, seenDirs, result);
            }
            else
            {
                string memberDir = Path.GetFullPath(Path.Combine(workspaceManifest.RootDir, normalized));
                TryAddMember(memberDir, seenDirs, result);
            }
        }

        return result;
    }

    private static void TryAddMember(string dir, HashSet<string> seenDirs, List<ShardManifest> result)
    {
        string tomlPath = Path.Combine(dir, ManifestLoader.ManifestFileName);
        if (!File.Exists(tomlPath) || !seenDirs.Add(Path.GetFullPath(dir)))
            return;
        var member = ManifestLoader.LoadFromFile(tomlPath);
        if (!member.HasPackage)
            throw new BuildManifestException(ManifestLoader.ErrorBuild, tomlPath, "Workspace member must define [package].");
        result.Add(member);
    }

    private static void RegisterPackage(
        ShardManifest manifest,
        Dictionary<string, ShardManifest> byPath,
        Dictionary<string, ShardManifest> byName)
    {
        string fullDir = Path.GetFullPath(manifest.RootDir);
        byPath[fullDir] = manifest;
        if (manifest.Package is { } pkg)
        {
            if (byName.TryGetValue(pkg.Name, out var existing) && !string.Equals(existing.RootDir, fullDir, StringComparison.OrdinalIgnoreCase))
                throw new BuildManifestException(ManifestLoader.ErrorBuild, manifest.ManifestPath, $"Duplicate package name '{pkg.Name}' in workspace.");
            byName[pkg.Name] = manifest;
        }
    }

    private static List<ShardManifest> SortTopologically(Dictionary<string, ShardManifest> byPath)
    {
        // 0 = unvisited, 1 = visiting, 2 = visited
        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var stack = new List<string>();
        var ordered = new List<ShardManifest>(byPath.Count);

        void Visit(string path)
        {
            int curState = state.GetValueOrDefault(path);
            if (curState == 2)
                return;
            if (curState == 1)
            {
                int idx = stack.FindIndex(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
                var cycleNames = stack.Skip(Math.Max(0, idx)).Append(path).Select(p => byPath[p].Package?.Name ?? Path.GetFileName(p));
                throw new BuildManifestException(
                    ManifestLoader.ErrorCycle,
                    byPath[path].ManifestPath,
                    $"Circular package dependency detected: {string.Join(" -> ", cycleNames)}.");
            }

            state[path] = 1;
            stack.Add(path);
            var manifest = byPath[path];
            foreach (var dep in manifest.Dependencies.Where(d => d.IsPath))
            {
                string depDir = Path.GetFullPath(Path.Combine(manifest.RootDir, dep.Path!));
                if (byPath.ContainsKey(depDir))
                    Visit(depDir);
            }
            stack.RemoveAt(stack.Count - 1);
            state[path] = 2;
            ordered.Add(manifest);
        }

        foreach (string key in byPath.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            Visit(key);

        return ordered;
    }
}
