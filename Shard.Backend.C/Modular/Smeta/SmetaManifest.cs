using Shard.Compiler.Ast;

namespace Shard.Backend.C.Modular.Smeta;

/// <summary>
/// Build mode stored in a <c>.smeta</c> header, distinguishing direct panics from
/// <c>Test</c>-mode unwind handling and optimization level.
/// </summary>
public enum SmetaBuildMode : byte
{
    Debug = 0,
    Release = 1,
    Test = 2
}

public sealed record SmetaDependency(string ModuleId, byte[] ExpectedApiHash);

public sealed record SmetaHeader(
    string Magic,
    uint FormatVersion,
    string CompilerVersion,
    uint AbiVersion,
    string TargetTriple,
    SmetaBuildMode BuildMode,
    string ModuleId,
    byte[] SourceHash,
    byte[] ApiHash,
    IReadOnlyList<SmetaDependency> Dependencies);

public sealed record SmetaSymbolEntry(
    string CanonicalKey,
    string Kind,
    string MangledName,
    bool IsGeneric,
    bool UsesCompiler,
    bool MayPanic,
    bool IsInner = false);

public sealed record SmetaTypeNode(
    string MangledName,
    string CanonicalKey,
    string DisplayName,
    bool LocallyGreen,
    bool IsHeap,
    IReadOnlyList<string> StrongEdges);

public sealed record SmetaImplEdge(
    string ImplMangledName,
    string ImplCanonicalKey,
    string InterfaceCanonicalKey,
    bool IsAnonymous,
    bool IsScoped);

public sealed record SmetaTypeGraph(
    IReadOnlyList<SmetaTypeNode> Nodes,
    IReadOnlyList<SmetaImplEdge> ImplEdges);

public sealed record SmetaGenericRequest(
    string Kind,
    string CanonicalKey,
    IReadOnlyList<string> TypeArgKeys);

public sealed record SmetaVTableEntry(
    string ImplMangledName,
    string InterfaceCanonicalKey,
    string VTableSymbolName,
    IReadOnlyList<string> BaseVTableSymbols,
    IReadOnlyList<(string SlotName, string? TargetSymbol, string? TargetSignature)> FieldAndMethodSymbols);

public sealed record SmetaLinkMetadata(
    IReadOnlyList<string> OwnedInterfaces,
    IReadOnlyList<string> OwnedNonGenericImpls,
    string? LibraryInitSymbol,
    IReadOnlyList<SmetaGenericRequest> GenericRequests,
    IReadOnlyList<string> RequestedAmbients,
    bool RequiresRuntimeShims,
    bool HasMain,
    bool MainReturnsInt,
    IReadOnlyList<SmetaVTableEntry>? OwnedVTables = null,
    IReadOnlyList<string>? OwnedDropTypes = null,
    IReadOnlyList<string>? OwnedTraceTypes = null,
    IReadOnlyList<string>? OwnedLibraryFields = null,
    bool UsesConcurrency = false,
    bool UsesUnwind = false);

public sealed record SmetaWarning(
    string Message,
    string? RawMessage = null,
    string? File = null,
    int Line = 0,
    int Column = 0,
    string? Code = null);

/// <summary>
/// In-memory representation of a binary <c>.smeta</c> module manifest as defined in
/// <c>docs/architecture/modular-compilation.md</c>.
/// </summary>
public sealed record SmetaManifest(
    SmetaHeader Header,
    IReadOnlyList<CompilationUnit> StrippedUnits,
    IReadOnlyList<SmetaSymbolEntry> Symbols,
    SmetaTypeGraph TypeGraph,
    SmetaLinkMetadata LinkMetadata,
    IReadOnlyList<SmetaWarning>? Warnings = null)
{
    public const string MagicBytes = "SHMT";
    public const uint CurrentFormatVersion = 3u;
    public const uint CurrentAbiVersion = 1u;

    public static string CurrentCompilerVersion =>
        typeof(SmetaManifest).Assembly.GetName().Version?.ToString() ?? "0.2.0.0";
}
