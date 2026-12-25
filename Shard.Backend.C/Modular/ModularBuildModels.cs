using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Shard.Backend.C.Ir;
using Shard.Backend.C.Modular.Smeta;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;

namespace Shard.Backend.C.Modular;

public sealed record PrebuiltDependencyInput(
    string ModuleId,
    SmetaManifest Manifest,
    string ArchivePath);

public sealed record ModularToolchainHooks(
    Func<string, string, string, SmetaBuildMode, (bool Ok, string? Error)> CompileObject,
    Func<string, IReadOnlyList<string>, (bool Ok, string? Error)> CreateArchive,
    Func<IReadOnlyList<string>, string, SmetaBuildMode, (bool Ok, string? Error)> LinkExecutable);

public sealed record ModularBuildOptions(
    string CacheDir,
    string OutputDir,
    SmetaBuildMode BuildMode = SmetaBuildMode.Debug,
    bool HasStdPackage = true,
    string? TargetTriple = null,
    bool EmitArtifactsOnly = false,
    string? SharedCacheDir = null,
    string? PrebuiltRuntimeArchivePath = null,
    string? PrebuiltRuntimeIncludeDir = null,
    IReadOnlyList<PrebuiltDependencyInput>? PrebuiltDependencies = null,
    IReadOnlyList<string>? ExtraLinkObjects = null,
    ModularToolchainHooks? ToolchainHooks = null,
    string? ExecutableFileName = null,
    string? PackageArchiveOutputPath = null,
    string? PackageSmetaOutputPath = null,
    string? PackageModuleId = null);

public sealed record ModuleBuildStats(
    string ModuleId,
    bool Recompiled,
    bool EarlyCutoffHit,
    string ObjectOrArchivePath,
    string SmetaPath);

public sealed record ModularBuildResult(
    bool Success,
    bool HasEntryPoint,
    string? EntryExecutablePath,
    IReadOnlyList<Diagnostic> Diagnostics,
    IReadOnlyList<ModuleBuildStats> ModuleStats,
    string? RuntimeArchivePath = null,
    string? LinkUnitSource = null);

public static class TargetTripleDetector
{
    public static string Detect()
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
            return $"{arch}-pc-windows-gnu";
        if (OperatingSystem.IsMacOS())
            return $"{arch}-apple-darwin";
        if (OperatingSystem.IsLinux())
            return $"{arch}-unknown-linux-gnu";
        return $"{arch}-unknown-unknown";
    }
}

internal sealed record GenericVcallTrampoline(
    string Name,
    string InterfaceMangledName,
    string SlotMangledName,
    IrType ReturnType,
    IReadOnlyList<IrParam> Parameters,
    IReadOnlyList<IrCapParam> CapParams,
    bool UsesCompiler);

/// <summary>
/// Per-emission configuration enabling modular Phase 1 (<c>module.c</c>) and Phase 2 (<c>__shard_link.c</c>)
/// modes on the shared C11 emitters without duplicating code generation logic.
/// </summary>
internal sealed class CModularEmissionConfig
{
    public bool IsModule { get; init; }
    public bool IsLinkUnit { get; init; }
    public string ModuleId { get; init; } = string.Empty;
    public string ModulePrefix { get; init; } = string.Empty;
    public HashSet<string> LocallyGreenTypes { get; } = new(StringComparer.Ordinal);
    public HashSet<string> ExternalDropTypes { get; } = new(StringComparer.Ordinal);
    public HashSet<string> ExternalTraceTypes { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, GenericVcallTrampoline> GenericVcalls { get; } = new(StringComparer.Ordinal);
    public HashSet<string> EmittedDropTypes { get; } = new(StringComparer.Ordinal);
    public HashSet<string> EmittedTraceTypes { get; } = new(StringComparer.Ordinal);
    public List<SmetaVTableEntry> RecordedVTables { get; } = [];
    public List<string> RecordedLibFields { get; } = [];
    public HashSet<string> RequestedAmbients { get; } = new(StringComparer.Ordinal);

    public bool IsLocallyGreen(IrType type)
    {
        if (!IsModule)
            return false;
        return type switch
        {
            IrDataType d => LocallyGreenTypes.Contains(d.MangledName),
            IrImplType im => LocallyGreenTypes.Contains(im.MangledName),
            IrRawArrayType a => LocallyGreenTypes.Contains(a.MangledName),
            IrUnionType { IsHeap: true } u => LocallyGreenTypes.Contains(u.MangledName),
            IrFunctionType { IsScoped: false } f => LocallyGreenTypes.Contains(f.MangledName),
            _ => false
        };
    }

    public bool IsLocallyGreen(string mangledName) =>
        IsModule && LocallyGreenTypes.Contains(mangledName);

    public static string ComputeModulePrefix(string moduleId)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(moduleId));
        return $"m_{Convert.ToHexString(hash.AsSpan(0, 4)).ToLowerInvariant()}_";
    }

    public static string ComputeModuleInitSymbol(string moduleId) =>
        $"__shard_init_{IrMangler.MangleSegment(moduleId)}";
}
