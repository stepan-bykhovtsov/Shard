using System.Security.Cryptography;
using System.Text;
using Shard.Build.Manifest;

namespace Shard.Build.Graph;

/// <summary>
/// Manages the unified <c>.shard/</c> cache and output directory layout:
/// <code>
/// .shard/cache/&lt;target&gt;-&lt;profile&gt;/rt-&lt;hash&gt;.a
/// .shard/cache/&lt;target&gt;-&lt;profile&gt;/std-&lt;hash&gt;.a + .smeta
/// .shard/cache/&lt;target&gt;-&lt;profile&gt;/pkgs/&lt;pkg&gt;-&lt;hash&gt;/
/// .shard/out/&lt;profile&gt;/&lt;name&gt;[.exe]
/// </code>
/// </summary>
public sealed class BuildCache
{
    public const string ShardHomeEnvVar = "SHARD_HOME";

    public string WorkspaceRoot { get; }
    public string ShardDir => Path.Combine(WorkspaceRoot, ".shard");
    public string TargetTriple { get; }
    public BuildProfileKind ProfileKind { get; }
    public string ProfileName => ProfileKind.ToString().ToLowerInvariant();
    public string ProfileCacheDir => Path.Combine(ShardDir, "cache", $"{Sanitize(TargetTriple)}-{ProfileName}");
    public string? SharedHomeRoot { get; }
    public bool HasSharedHome => SharedHomeRoot is not null;
    public string SharedProfileCacheDir => SharedHomeRoot is not null
        ? Path.Combine(SharedHomeRoot, "cache", $"{Sanitize(TargetTriple)}-{ProfileName}")
        : ProfileCacheDir;
    public string OutputDir => Path.Combine(ShardDir, "out", ProfileName);

    public BuildCache(string workspaceRoot, string targetTriple, BuildProfileKind profileKind, string? shardHomeOverride = null)
    {
        WorkspaceRoot = Path.GetFullPath(workspaceRoot);
        TargetTriple = targetTriple;
        ProfileKind = profileKind;
        SharedHomeRoot = ResolveShardHome(shardHomeOverride);
    }

    public static string? ResolveShardHome(string? shardHomeOverride = null)
    {
        string? raw = !string.IsNullOrWhiteSpace(shardHomeOverride)
            ? shardHomeOverride
            : Environment.GetEnvironmentVariable(ShardHomeEnvVar);
        return string.IsNullOrWhiteSpace(raw) ? null : Path.GetFullPath(raw.Trim());
    }

    public string GetRuntimeArchivePath(string rtHashShort) =>
        Path.Combine(SharedProfileCacheDir, $"rt-{rtHashShort}.a");

    public string GetRuntimeIncludeDir() =>
        Path.Combine(SharedProfileCacheDir, "include");

    public string GetStdCacheDir() =>
        Path.Combine(SharedProfileCacheDir, "std");

    public string GetPackageCacheDir(string pkgName, string keyHashShort) =>
        Path.Combine(ProfileCacheDir, "pkgs", $"{Sanitize(pkgName)}-{keyHashShort}");

    public string GetExecutableOutputPath(string pkgName)
    {
        string ext = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        return Path.Combine(OutputDir, pkgName + ext);
    }

    public static string ComputeRuntimeHash(
        string headerSource,
        IReadOnlyList<(string FileName, string Source)> implSources,
        string compilerId,
        IReadOnlyList<string> profileCFlags,
        string targetTriple)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Feed(hasher, compilerId);
        Feed(hasher, targetTriple);
        foreach (string flag in profileCFlags)
            Feed(hasher, flag);
        Feed(hasher, headerSource);
        foreach (var (name, src) in implSources.OrderBy(x => x.FileName, StringComparer.Ordinal))
        {
            Feed(hasher, name);
            Feed(hasher, src);
        }
        return Convert.ToHexString(hasher.GetHashAndReset().AsSpan(0, 8)).ToLowerInvariant();
    }

    public static string ComputeHashShort(IEnumerable<string> parts)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string part in parts)
            Feed(hasher, part);
        return Convert.ToHexString(hasher.GetHashAndReset().AsSpan(0, 8)).ToLowerInvariant();
    }

    private static void Feed(IncrementalHash hasher, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        hasher.AppendData(BitConverter.GetBytes(bytes.Length));
        hasher.AppendData(bytes);
    }

    private static string Sanitize(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        return sb.ToString();
    }
}
