using Shard.Backend.C.Modular.Smeta;

namespace Shard.Build.Manifest;

public sealed record LoadedPrebuiltPackage(
    string DepKey,
    ShardPackageManifest Metadata,
    string ArchivePath,
    string SmetaPath,
    SmetaManifest Manifest);

/// <summary>
/// Loads and validates prebuilt packages (<c>shard-pkg.toml</c> + <c>.a</c> + <c>.smeta</c>)
/// supporting both profile-subfolder layouts (<c>debug/</c>, <c>release/</c>, <c>test/</c>)
/// and flat layouts alongside <c>shard-pkg.toml</c>.
/// </summary>
public static class PrebuiltPackageLoader
{
    public const string PackageManifestFileName = "shard-pkg.toml";

    public static LoadedPrebuiltPackage Load(
        string depKey,
        string packageDir,
        string expectedTargetTriple,
        SmetaBuildMode expectedBuildMode)
    {
        string fullDir = Path.GetFullPath(packageDir);
        string pkgTomlPath = Path.Combine(fullDir, PackageManifestFileName);
        if (!File.Exists(pkgTomlPath))
            throw new BuildManifestException(ManifestLoader.ErrorIo, fullDir, $"Prebuilt package manifest '{PackageManifestFileName}' not found in '{fullDir}'.");

        var pkgMeta = ParsePackageManifest(pkgTomlPath, fullDir);
        if (pkgMeta.ShardAbiVersion != SmetaManifest.CurrentAbiVersion)
        {
            throw new BuildManifestException(
                ManifestLoader.ErrorPrebuiltIncompatible,
                pkgTomlPath,
                $"Prebuilt package '{pkgMeta.Name}' has shard_abi_version={pkgMeta.ShardAbiVersion}, expected {SmetaManifest.CurrentAbiVersion}.");
        }
        if (!string.Equals(pkgMeta.TargetTriple, expectedTargetTriple, StringComparison.Ordinal))
        {
            throw new BuildManifestException(
                ManifestLoader.ErrorPrebuiltIncompatible,
                pkgTomlPath,
                $"Prebuilt package '{pkgMeta.Name}' target_triple='{pkgMeta.TargetTriple}', expected '{expectedTargetTriple}'.");
        }

        string profileName = expectedBuildMode.ToString().ToLowerInvariant();
        string profileDir = Path.Combine(fullDir, profileName);
        string archiveName = pkgMeta.Name + ".a";
        string smetaName = pkgMeta.Name + ".smeta";

        string archivePath;
        string smetaPath;
        if (File.Exists(Path.Combine(profileDir, archiveName)) && File.Exists(Path.Combine(profileDir, smetaName)))
        {
            archivePath = Path.Combine(profileDir, archiveName);
            smetaPath = Path.Combine(profileDir, smetaName);
        }
        else if (File.Exists(Path.Combine(fullDir, archiveName)) && File.Exists(Path.Combine(fullDir, smetaName)))
        {
            archivePath = Path.Combine(fullDir, archiveName);
            smetaPath = Path.Combine(fullDir, smetaName);
        }
        else
        {
            throw new BuildManifestException(
                ManifestLoader.ErrorPrebuiltIncompatible,
                fullDir,
                $"Prebuilt package '{pkgMeta.Name}' does not contain artifacts for profile '{profileName}' (expected '{profileName}/{archiveName}' + '{profileName}/{smetaName}').");
        }

        if (!SmetaSerializer.TryReadFromFile(smetaPath, expectedTargetTriple, expectedBuildMode, out var smeta, out string? mismatch) || smeta is null)
        {
            throw new BuildManifestException(
                ManifestLoader.ErrorPrebuiltIncompatible,
                smetaPath,
                $"Prebuilt package '{pkgMeta.Name}' is incompatible for target '{expectedTargetTriple}' / profile '{profileName}': {mismatch}");
        }

        return new LoadedPrebuiltPackage(depKey, pkgMeta, archivePath, smetaPath, smeta);
    }

    public static void WritePackageManifest(string outputDir, ShardPackageManifest meta)
    {
        Directory.CreateDirectory(outputDir);
        string path = Path.Combine(outputDir, PackageManifestFileName);
        using var sw = new StreamWriter(path, append: false, System.Text.Encoding.UTF8);
        sw.WriteLine("[package]");
        sw.WriteLine($"name = \"{EscapeToml(meta.Name)}\"");
        sw.WriteLine($"version = \"{EscapeToml(meta.Version)}\"");
        sw.WriteLine($"shard_abi_version = {meta.ShardAbiVersion}");
        sw.WriteLine($"target_triple = \"{EscapeToml(meta.TargetTriple)}\"");

        if (meta.NativeLibs.Count > 0)
        {
            sw.WriteLine();
            sw.WriteLine("[native]");
            string libs = string.Join(", ", meta.NativeLibs.Select(l => $"\"{EscapeToml(l)}\""));
            sw.WriteLine($"libs = [{libs}]");
        }

        if (meta.Dependencies.Count > 0)
        {
            sw.WriteLine();
            sw.WriteLine("[dependencies]");
            foreach (var (depName, depVer) in meta.Dependencies.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                sw.WriteLine($"{depName} = \"{EscapeToml(depVer)}\"");
        }
    }

    private static ShardPackageManifest ParsePackageManifest(string path, string pkgDir)
    {
        TomlTable table;
        try
        {
            table = TomlParser.Parse(File.ReadAllText(path), path);
        }
        catch (FormatException ex)
        {
            throw new BuildManifestException(ManifestLoader.ErrorBuild, path, ex.Message);
        }

        var pkg = table.GetSection("package")
            ?? throw new BuildManifestException(ManifestLoader.ErrorBuild, path, "shard-pkg.toml missing [package] section.");
        if (!pkg.TryGetString("name", out string name) || string.IsNullOrWhiteSpace(name))
            throw new BuildManifestException(ManifestLoader.ErrorBuild, path, "shard-pkg.toml [package] missing 'name'.");
        string version = pkg.TryGetString("version", out string v) ? v : "0.1.0";
        long abi = pkg.TryGetLong("shard_abi_version", out long a) ? a : 0;
        if (!pkg.TryGetString("target_triple", out string triple) || string.IsNullOrWhiteSpace(triple))
            throw new BuildManifestException(ManifestLoader.ErrorBuild, path, "shard-pkg.toml [package] missing 'target_triple'.");

        var nativeLibs = new List<string>();
        if (table.GetSection("native") is { } nativeSec && nativeSec.TryGetStringList("libs", out var libs))
            nativeLibs.AddRange(libs);

        var deps = new Dictionary<string, string>(StringComparer.Ordinal);
        if (table.GetSection("dependencies") is { } depSec)
        {
            foreach (var (k, raw) in depSec.Entries)
                if (raw is string s)
                    deps[k] = s;
        }

        return new ShardPackageManifest(pkgDir, path, name, version, (uint)Math.Max(0, abi), triple, nativeLibs, deps);
    }

    private static string EscapeToml(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
