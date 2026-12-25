using System.Text;
using Shard.Backend.C.Runtime;
using Shard.Build.Graph;
using Shard.Build.Manifest;

namespace Shard.Build.Toolchain;

/// <summary>
/// Lazily builds and caches <c>libshard_rt.a</c> (<c>rt-&lt;hash&gt;.a</c>) inside
/// <c>.shard/cache/&lt;target&gt;-&lt;profile&gt;/</c> and compiles optional <c>[native].sources</c>
/// without <c>-Werror</c>.
/// </summary>
public static class RuntimeArchiveBuilder
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static bool EnsureRuntimeArchive(
        BuildCache cache,
        CToolchainInfo toolchain,
        ProfileConfig profile,
        out string includeDir,
        out string archivePath,
        out bool rebuilt,
        out string? error)
    {
        rebuilt = false;
        error = null;
        includeDir = cache.GetRuntimeIncludeDir();
        Directory.CreateDirectory(includeDir);

        string headerPath = Path.Combine(includeDir, "shard_rt.h");
        if (!File.Exists(headerPath) || File.ReadAllText(headerPath, Utf8NoBom) != ShardCRuntimeResources.HeaderSource)
            File.WriteAllText(headerPath, ShardCRuntimeResources.HeaderSource, Utf8NoBom);
        var extraHeaders = ShardCRuntimeResources.GetExtraHeaders();
        foreach (var (relPath, extraSource) in extraHeaders)
        {
            string extraPath = Path.Combine(includeDir, relPath.Replace('/', Path.DirectorySeparatorChar));
            string? extraDir = Path.GetDirectoryName(extraPath);
            if (!string.IsNullOrEmpty(extraDir))
                Directory.CreateDirectory(extraDir);
            if (!File.Exists(extraPath) || File.ReadAllText(extraPath, Utf8NoBom) != extraSource)
                File.WriteAllText(extraPath, extraSource, Utf8NoBom);
        }

        var implSources = ShardCRuntimeResources.GetImplementationSources();
        var compileFlags = CToolchainDetector.BuildCompileFlags(toolchain, profile, cache.ProfileKind, isNativeExternal: false);
        string combinedHeaderSource = extraHeaders.Count == 0
            ? ShardCRuntimeResources.HeaderSource
            : ShardCRuntimeResources.HeaderSource + string.Concat(extraHeaders.Select(h => $"\n/* {h.RelativePath} */\n{h.Source}"));
        string rtHash = BuildCache.ComputeRuntimeHash(
            combinedHeaderSource,
            implSources,
            toolchain.CompilerId,
            compileFlags,
            toolchain.TargetTriple);

        archivePath = cache.GetRuntimeArchivePath(rtHash);
        if (File.Exists(archivePath))
            return true;

        rebuilt = true;
        string objDir = Path.Combine(cache.SharedProfileCacheDir, $"rt-obj-{rtHash}");
        Directory.CreateDirectory(objDir);

        var objs = new List<string>(implSources.Count);
        foreach (var (fileName, source) in implSources)
        {
            string cPath = Path.Combine(objDir, fileName);
            string oPath = Path.Combine(objDir, Path.ChangeExtension(fileName, ".o"));
            File.WriteAllText(cPath, source, Utf8NoBom);
            bool isThirdParty = ShardCRuntimeResources.IsThirdPartyImplementation(fileName);
            if (!CToolchainRunner.CompileObject(toolchain, profile, cache.ProfileKind, cPath, oPath, [includeDir], isNativeExternal: isThirdParty, extraCFlags: null, out error))
                return false;
            objs.Add(oPath);
        }

        return CToolchainRunner.CreateArchive(toolchain, archivePath, objs, out error);
    }

    public static bool CompileNativeSources(
        ShardManifest manifest,
        BuildCache cache,
        CToolchainInfo toolchain,
        ProfileConfig profile,
        string outputObjDir,
        out List<string> objectPaths,
        out string? error)
    {
        objectPaths = [];
        error = null;
        if (manifest.Native.Sources.Count == 0)
            return true;

        Directory.CreateDirectory(outputObjDir);
        var includeDirs = manifest.Native.IncludeDirs
            .Select(d => Path.GetFullPath(Path.Combine(manifest.RootDir, d)))
            .ToList();
        includeDirs.Add(cache.GetRuntimeIncludeDir());

        int index = 0;
        foreach (string relSrc in manifest.Native.Sources)
        {
            string srcPath = Path.GetFullPath(Path.Combine(manifest.RootDir, relSrc));
            if (!File.Exists(srcPath))
            {
                error = $"Native C source not found: '{srcPath}'.";
                return false;
            }

            string oName = $"{index++}_{Path.GetFileNameWithoutExtension(srcPath)}.o";
            string oPath = Path.Combine(outputObjDir, oName);
            if (!CToolchainRunner.CompileObject(
                    toolchain,
                    profile,
                    cache.ProfileKind,
                    srcPath,
                    oPath,
                    includeDirs,
                    isNativeExternal: true,
                    manifest.Native.CFlags,
                    out error))
            {
                return false;
            }
            objectPaths.Add(oPath);
        }

        return true;
    }
}
