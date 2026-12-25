namespace Shard.Build.Manifest;

public enum PackageKind
{
    Auto,
    App,
    Lib
}

public enum BuildProfileKind
{
    Debug,
    Release,
    Test
}

public sealed record ProfileConfig(
    string Opt = "O1",
    bool GcSections = false,
    bool Strip = false,
    string Lto = "none")
{
    public static ProfileConfig DefaultDebug => new("O1", GcSections: false, Strip: false, Lto: "none");
    public static ProfileConfig DefaultRelease => new("O2", GcSections: true, Strip: true, Lto: "none");
    public static ProfileConfig DefaultTest => new("O1", GcSections: false, Strip: false, Lto: "none");
}

public sealed record DependencySpec(
    string Key,
    string? Path = null,
    string? Prebuilt = null)
{
    public bool IsPath => Path is not null;
    public bool IsPrebuilt => Prebuilt is not null;
}

public sealed record NativeConfig(
    IReadOnlyList<string> Sources,
    IReadOnlyList<string> IncludeDirs,
    IReadOnlyList<string> CFlags,
    IReadOnlyList<string> Libs)
{
    public static NativeConfig Empty { get; } = new([], [], [], []);
}

public sealed record PackageSection(
    string Name,
    string Version,
    PackageKind Kind,
    string SrcDir,
    string? Entry = null)
{
    public string NormalizedNamespace => Name.Replace('-', '_');
}

public sealed record WorkspaceSection(IReadOnlyList<string> Members);

public sealed record ShardManifest(
    string RootDir,
    string? ManifestPath,
    bool IsVirtual,
    PackageSection? Package,
    WorkspaceSection? Workspace,
    IReadOnlyList<DependencySpec> Dependencies,
    NativeConfig Native,
    ProfileConfig DebugProfile,
    ProfileConfig ReleaseProfile)
{
    public bool HasPackage => Package is not null;
    public bool HasWorkspace => Workspace is not null;

    public ProfileConfig GetProfile(BuildProfileKind kind) => kind switch
    {
        BuildProfileKind.Release => ReleaseProfile,
        BuildProfileKind.Test => new ProfileConfig(DebugProfile.Opt, GcSections: false, Strip: false, Lto: "none"),
        _ => DebugProfile
    };

    public string GetResolvedSrcDir()
    {
        if (Package is null)
            return RootDir;
        return Path.GetFullPath(Path.Combine(RootDir, Package.SrcDir));
    }
}

public sealed record ShardPackageManifest(
    string PackageDir,
    string ManifestPath,
    string Name,
    string Version,
    uint ShardAbiVersion,
    string TargetTriple,
    IReadOnlyList<string> NativeLibs,
    IReadOnlyDictionary<string, string> Dependencies);
