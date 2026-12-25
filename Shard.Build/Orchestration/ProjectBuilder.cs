using Shard.Backend.C;
using Shard.Backend.C.Ir;
using Shard.Backend.C.Modular;
using Shard.Backend.C.Modular.Smeta;
using Shard.Backend.CSharp;
using Shard.Build.Graph;
using Shard.Build.Manifest;
using Shard.Build.Toolchain;
using Shard.Compiler;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;

namespace Shard.Build.Orchestration;

public sealed record ProjectBuildRequest(
    string TargetPath,
    string? PackageFilter = null,
    BuildProfileKind Profile = BuildProfileKind.Debug,
    CompileBackend Backend = CompileBackend.C,
    string? OutputDir = null,
    string? TargetTriple = null,
    string? StdHintDir = null,
    string? TestFilter = null,
    bool PackAllProfiles = false,
    bool IsPack = false,
    bool IsCheck = false);

public sealed record PackageBuildOutput(
    string PackageName,
    PackageKind Kind,
    bool HasEntryPoint,
    string? ExecutablePath,
    string? ArchivePath,
    string? SmetaPath,
    string? ArtifactDir,
    bool RuntimeArchiveRebuilt = false,
    string? RuntimeArchivePath = null);

public sealed record PrebuildStdRequest(
    BuildProfileKind Profile = BuildProfileKind.Debug,
    bool AllProfiles = false,
    string? TargetTriple = null,
    string? StdHintDir = null,
    string? ShardHomeOverride = null);

public sealed record ProjectBuildResult(
    bool Success,
    IReadOnlyList<PackageBuildOutput> Outputs,
    IReadOnlyList<BuildDiagnostic> Diagnostics);

/// <summary>
/// Central orchestrator for <c>shard build</c>, <c>shard run</c>, <c>shard test</c>,
/// <c>shard check</c>, and <c>shard pack</c> across single projects, zero-config directories,
/// <c>[workspace]</c> monorepos, <c>path</c> dependencies, and <c>prebuilt</c> packages.
/// </summary>
public sealed class ProjectBuilder
{
    public ProjectBuildResult Execute(ProjectBuildRequest request)
    {
        var diagnostics = new List<BuildDiagnostic>();
        var outputs = new List<PackageBuildOutput>();

        ResolvedWorkspace ws;
        try
        {
            ws = WorkspaceResolver.Resolve(request.TargetPath, request.PackageFilter);
        }
        catch (BuildManifestException ex)
        {
            diagnostics.Add(ex.ToDiagnostic());
            return new ProjectBuildResult(false, outputs, diagnostics);
        }

        if (request.IsCheck)
            return RunCheck(ws, request.StdHintDir, diagnostics);

        if (request.IsPack)
            return RunPack(ws, request, diagnostics);

        var targets = ws.ExplicitTargets;
        if (targets.Count == 0)
        {
            diagnostics.Add(new BuildDiagnostic(ManifestLoader.ErrorBuild, ws.WorkspaceRoot, "No buildable packages found."));
            return new ProjectBuildResult(false, outputs, diagnostics);
        }

        foreach (var pkg in targets)
        {
            var pkgResult = request.Backend == CompileBackend.CSharp
                ? BuildPackageCSharp(ws, pkg, request, diagnostics)
                : BuildPackageC(ws, pkg, request, request.Profile, packOutputDir: null, diagnostics);

            if (pkgResult is null)
                return new ProjectBuildResult(false, outputs, diagnostics);
            outputs.Add(pkgResult);
        }

        return new ProjectBuildResult(true, outputs, diagnostics);
    }

    /// <summary>
    /// Precompiles <c>libshard_rt.a</c> (<c>rt-&lt;hash&gt;.a</c>) and <c>std</c> (<c>std-*.a</c> + <c>std-*.smeta</c>)
    /// into <c>$SHARD_HOME/cache/&lt;target&gt;-&lt;profile&gt;/</c> for reuse across projects and Docker layers.
    /// </summary>
    public ProjectBuildResult PrebuildStd(PrebuildStdRequest request)
    {
        var diagnostics = new List<BuildDiagnostic>();
        var outputs = new List<PackageBuildOutput>();

        string? shardHome = BuildCache.ResolveShardHome(request.ShardHomeOverride);
        if (shardHome is null)
        {
            diagnostics.Add(new BuildDiagnostic(
                "E_USAGE",
                null,
                $"{BuildCache.ShardHomeEnvVar} is not set. Set {BuildCache.ShardHomeEnvVar} (e.g. /opt/shard) before running 'shard prebuild-std'."));
            return new ProjectBuildResult(false, outputs, diagnostics);
        }

        if (!CToolchainDetector.TryDetect(request.TargetTriple, out var toolchain, out string? tcErr) || toolchain is null)
        {
            diagnostics.Add(new BuildDiagnostic(ManifestLoader.ErrorBuild, null, tcErr ?? "No C11 toolchain found."));
            return new ProjectBuildResult(false, outputs, diagnostics);
        }

        var stdSources = SourceCollector.CollectStdSources(request.StdHintDir);
        if (stdSources.Count == 0)
        {
            diagnostics.Add(new BuildDiagnostic("E_NO_SOURCES", request.StdHintDir, "No std .shard source files found."));
            return new ProjectBuildResult(false, outputs, diagnostics);
        }

        var profiles = request.AllProfiles
            ? new[] { BuildProfileKind.Debug, BuildProfileKind.Release, BuildProfileKind.Test }
            : [request.Profile];

        foreach (var profileKind in profiles)
        {
            var profile = profileKind switch
            {
                BuildProfileKind.Release => ProfileConfig.DefaultRelease,
                BuildProfileKind.Test => ProfileConfig.DefaultTest,
                _ => ProfileConfig.DefaultDebug
            };
            var smetaMode = profileKind switch
            {
                BuildProfileKind.Release => SmetaBuildMode.Release,
                BuildProfileKind.Test => SmetaBuildMode.Test,
                _ => SmetaBuildMode.Debug
            };

            var cache = new BuildCache(shardHome, toolchain.TargetTriple, profileKind, shardHome);
            if (!RuntimeArchiveBuilder.EnsureRuntimeArchive(cache, toolchain, profile, out string rtIncDir, out string rtArchivePath, out bool rtRebuilt, out string? rtErr))
            {
                diagnostics.Add(new BuildDiagnostic(ManifestLoader.ErrorBuild, null, rtErr ?? "Failed to build runtime archive."));
                return new ProjectBuildResult(false, outputs, diagnostics);
            }

            var hooks = CreateToolchainHooks(toolchain, profile, profileKind, nativeLibs: []);
            string tmpCacheDir = Path.Combine(cache.SharedProfileCacheDir, "prebuild-tmp");
            var modOptions = new ModularBuildOptions(
                CacheDir: tmpCacheDir,
                OutputDir: cache.SharedProfileCacheDir,
                BuildMode: smetaMode,
                HasStdPackage: true,
                TargetTriple: toolchain.TargetTriple,
                EmitArtifactsOnly: true,
                SharedCacheDir: cache.SharedProfileCacheDir,
                PrebuiltRuntimeArchivePath: rtArchivePath,
                PrebuiltRuntimeIncludeDir: rtIncDir,
                ToolchainHooks: hooks);

            ModularBuildResult modResult;
            try
            {
                modResult = new ShardModularCompiler().Build(stdSources, [], modOptions);
            }
            catch (ParseException ex)
            {
                diagnostics.Add(FromParseException(ex));
                return new ProjectBuildResult(false, outputs, diagnostics);
            }
            catch (Exception ex)
            {
                diagnostics.Add(new BuildDiagnostic("E_COMPILE", null, ex.Message));
                return new ProjectBuildResult(false, outputs, diagnostics);
            }
            finally
            {
                try { if (Directory.Exists(tmpCacheDir)) Directory.Delete(tmpCacheDir, recursive: true); } catch { }
            }

            foreach (var d in modResult.Diagnostics)
                diagnostics.Add(FromCompilerDiagnostic(d));
            if (!modResult.Success)
                return new ProjectBuildResult(false, outputs, diagnostics);

            var stdStat = modResult.ModuleStats.FirstOrDefault(s => s.ModuleId == ShardModularCompiler.StdModuleId);
            outputs.Add(new PackageBuildOutput(
                PackageName: ShardModularCompiler.StdModuleId,
                Kind: PackageKind.Lib,
                HasEntryPoint: false,
                ExecutablePath: null,
                ArchivePath: stdStat?.ObjectOrArchivePath,
                SmetaPath: stdStat?.SmetaPath,
                ArtifactDir: cache.SharedProfileCacheDir,
                RuntimeArchiveRebuilt: rtRebuilt,
                RuntimeArchivePath: rtArchivePath));
        }

        return new ProjectBuildResult(true, outputs, diagnostics);
    }

    private static ModularToolchainHooks CreateToolchainHooks(
        CToolchainInfo toolchain,
        ProfileConfig profile,
        BuildProfileKind profileKind,
        IReadOnlyList<string> nativeLibs) =>
        new(
            CompileObject: (cPath, oPath, incDir, _) =>
            {
                bool ok = Shard.Build.Toolchain.CToolchainRunner.CompileObject(toolchain, profile, profileKind, cPath, oPath, [incDir], isNativeExternal: false, extraCFlags: null, out string? err);
                return (ok, err);
            },
            CreateArchive: (aPath, objs) =>
            {
                bool ok = Shard.Build.Toolchain.CToolchainRunner.CreateArchive(toolchain, aPath, objs, out string? err);
                return (ok, err);
            },
            LinkExecutable: (objs, exePath, _) =>
            {
                bool ok = Shard.Build.Toolchain.CToolchainRunner.LinkExecutable(toolchain, profile, profileKind, objs, nativeLibs, exePath, out string? err);
                return (ok, err);
            });

    private ProjectBuildResult RunCheck(ResolvedWorkspace ws, string? stdHintDir, List<BuildDiagnostic> diagnostics)
    {
        var stdSources = SourceCollector.CollectStdSources(stdHintDir);
        foreach (var pkg in ws.ExplicitTargets)
        {
            var pathDeps = CollectTransitivePathDependencies(pkg);
            var projSources = SourceCollector.CollectWithPathDependencies(pkg, includeTests: false, excludedDir: null, pathDeps);
            if (projSources.Count == 0)
            {
                diagnostics.Add(new BuildDiagnostic("E_NO_SOURCES", pkg.RootDir, "No .shard source files found in directory."));
                return new ProjectBuildResult(false, [], diagnostics);
            }

            var allSources = new List<SourceFile>(stdSources.Count + projSources.Count);
            allSources.AddRange(stdSources);
            allSources.AddRange(projSources);

            try
            {
                var compiler = new ShardCompiler(new ShardCEmitter());
                var compiled = compiler.Compile(allSources, skipCodeGen: true, new CompileOptions(CompileMode.Run, CompileBackend.C));
                foreach (var d in compiled.Diagnostics)
                    diagnostics.Add(FromCompilerDiagnostic(d));
                if (compiled.HasErrors)
                    return new ProjectBuildResult(false, [], diagnostics);

                // Run backend IR validation (including IrEscapeAnalyzer & IrCyclicAnalyzer) without invoking C compiler.
                var ir = IrPassRunner.Build(compiled.Symbols, new CompileOptions(CompileMode.Run, CompileBackend.C));
                foreach (var d in ir.Diagnostics)
                    diagnostics.Add(FromCompilerDiagnostic(d));
                if (ir.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
                    return new ProjectBuildResult(false, [], diagnostics);
            }
            catch (ParseException ex)
            {
                diagnostics.Add(FromParseException(ex));
                return new ProjectBuildResult(false, [], diagnostics);
            }
        }
        return new ProjectBuildResult(true, [], diagnostics);
    }

    private ProjectBuildResult RunPack(ResolvedWorkspace ws, ProjectBuildRequest request, List<BuildDiagnostic> diagnostics)
    {
        if (ws.ExplicitTargets.Count != 1)
        {
            diagnostics.Add(new BuildDiagnostic("E_USAGE", ws.WorkspaceRoot, "'shard pack' requires a single library package (use -p <name> in a workspace)."));
            return new ProjectBuildResult(false, [], diagnostics);
        }

        var pkg = ws.ExplicitTargets[0];
        if (pkg.Package is null || pkg.Package.Kind != PackageKind.Lib)
        {
            diagnostics.Add(new BuildDiagnostic(ManifestLoader.ErrorBuild, pkg.ManifestPath, "'shard pack' is only allowed for packages with kind = \"lib\"."));
            return new ProjectBuildResult(false, [], diagnostics);
        }

        if (string.IsNullOrWhiteSpace(request.OutputDir))
        {
            diagnostics.Add(new BuildDiagnostic("E_USAGE", null, "'shard pack' requires -o|--out <dir>."));
            return new ProjectBuildResult(false, [], diagnostics);
        }

        string outDir = Path.GetFullPath(request.OutputDir);
        var profiles = request.PackAllProfiles
            ? new[] { BuildProfileKind.Debug, BuildProfileKind.Release, BuildProfileKind.Test }
            : [request.Profile];

        var outputs = new List<PackageBuildOutput>();
        string? targetTriple = null;
        var transitiveLibs = new List<string>();
        var depVersions = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var profile in profiles)
        {
            var built = BuildPackageC(ws, pkg, request, profile, outDir, diagnostics, out string? resolvedTriple, out var libsUsed);
            if (built is null)
                return new ProjectBuildResult(false, outputs, diagnostics);
            targetTriple = resolvedTriple;
            foreach (var lib in libsUsed)
                if (!transitiveLibs.Contains(lib, StringComparer.Ordinal))
                    transitiveLibs.Add(lib);
            outputs.Add(built);
        }

        foreach (var dep in pkg.Dependencies)
            depVersions[dep.Key] = "0.1.0";

        PrebuiltPackageLoader.WritePackageManifest(outDir, new ShardPackageManifest(
            outDir,
            Path.Combine(outDir, PrebuiltPackageLoader.PackageManifestFileName),
            pkg.Package.NormalizedNamespace,
            pkg.Package.Version,
            SmetaManifest.CurrentAbiVersion,
            targetTriple ?? CToolchainDetector.DetectDefaultTargetTriple(),
            transitiveLibs,
            depVersions));

        return new ProjectBuildResult(true, outputs, diagnostics);
    }

    private PackageBuildOutput? BuildPackageC(
        ResolvedWorkspace ws,
        ShardManifest pkg,
        ProjectBuildRequest request,
        BuildProfileKind profileKind,
        string? packOutputDir,
        List<BuildDiagnostic> diagnostics) =>
        BuildPackageC(ws, pkg, request, profileKind, packOutputDir, diagnostics, out _, out _);

    private PackageBuildOutput? BuildPackageC(
        ResolvedWorkspace ws,
        ShardManifest pkg,
        ProjectBuildRequest request,
        BuildProfileKind profileKind,
        string? packOutputDir,
        List<BuildDiagnostic> diagnostics,
        out string? resolvedTargetTriple,
        out List<string> nativeLibsOut)
    {
        resolvedTargetTriple = null;
        nativeLibsOut = [];

        if (!CToolchainDetector.TryDetect(request.TargetTriple, out var toolchain, out string? tcErr) || toolchain is null)
        {
            diagnostics.Add(new BuildDiagnostic(ManifestLoader.ErrorBuild, null, tcErr ?? "No C11 toolchain found."));
            return null;
        }
        resolvedTargetTriple = toolchain.TargetTriple;

        var profile = pkg.GetProfile(profileKind);
        var smetaMode = profileKind switch
        {
            BuildProfileKind.Release => SmetaBuildMode.Release,
            BuildProfileKind.Test => SmetaBuildMode.Test,
            _ => SmetaBuildMode.Debug
        };

        var cacheRootDir = ws.RootManifest.IsVirtual && request.OutputDir is not null
            ? Path.Combine(Path.GetFullPath(request.OutputDir), ".shard-cache")
            : ws.WorkspaceRoot;
        var cache = new BuildCache(cacheRootDir, toolchain.TargetTriple, profileKind);
        if (!RuntimeArchiveBuilder.EnsureRuntimeArchive(cache, toolchain, profile, out string rtIncDir, out string rtArchivePath, out bool rtRebuilt, out string? rtErr))
        {
            diagnostics.Add(new BuildDiagnostic(ManifestLoader.ErrorBuild, null, rtErr ?? "Failed to build runtime archive."));
            return null;
        }

        // Load prebuilt dependencies (recursively validated for ABI, target triple, and build mode).
        var prebuiltInputs = new List<PrebuiltDependencyInput>();
        var extraArchives = new List<string>();
        var nativeLibs = new List<string>(pkg.Native.Libs);
        try
        {
            LoadPrebuiltDependenciesRecursive(pkg, toolchain.TargetTriple, smetaMode, prebuiltInputs, extraArchives, nativeLibs);
        }
        catch (BuildManifestException ex)
        {
            diagnostics.Add(ex.ToDiagnostic());
            return null;
        }

        // Collect path dependencies and mount them under their dependency key namespace.
        var pathDeps = CollectTransitivePathDependencies(pkg);
        foreach (var depManifest in pathDeps.Values)
        {
            try
            {
                LoadPrebuiltDependenciesRecursive(depManifest, toolchain.TargetTriple, smetaMode, prebuiltInputs, extraArchives, nativeLibs);
            }
            catch (BuildManifestException ex)
            {
                diagnostics.Add(ex.ToDiagnostic());
                return null;
            }
            foreach (string lib in depManifest.Native.Libs)
                if (!nativeLibs.Contains(lib, StringComparer.Ordinal))
                    nativeLibs.Add(lib);
        }

        // Collect sources (includeTests when in Test mode).
        // Library archives mount their own sources under <pkgName>/ so consumers can `import <pkgName>`.
        bool includeTests = profileKind == BuildProfileKind.Test;
        bool isLibOutput = packOutputDir is not null || (pkg.Package!.Kind == PackageKind.Lib && profileKind != BuildProfileKind.Test);
        string pkgName = pkg.Package!.NormalizedNamespace;
        string? excludedOut = request.OutputDir is not null ? Path.GetFullPath(request.OutputDir) : null;
        var projectSources = SourceCollector.CollectWithPathDependencies(
            pkg,
            includeTests,
            excludedOut,
            pathDeps,
            rootMountPrefix: isLibOutput ? pkgName : null);
        if (projectSources.Count == 0)
        {
            diagnostics.Add(new BuildDiagnostic("E_NO_SOURCES", pkg.RootDir, "No .shard source files found in directory."));
            return null;
        }

        // Compile [native].sources for current package + path deps (without -Werror!).
        var nativeObjDir = Path.Combine(cache.ProfileCacheDir, "pkgs", pkg.Package!.NormalizedNamespace, "native");
        if (!RuntimeArchiveBuilder.CompileNativeSources(pkg, cache, toolchain, profile, nativeObjDir, out var pkgNativeObjs, out string? natErr))
        {
            diagnostics.Add(new BuildDiagnostic(ManifestLoader.ErrorBuild, pkg.RootDir, natErr ?? "Native C compilation failed."));
            return null;
        }
        var allNativeObjs = new List<string>(pkgNativeObjs);
        foreach (var (depKey, depManifest) in pathDeps)
        {
            string depNatDir = Path.Combine(cache.ProfileCacheDir, "pkgs", depKey, "native");
            if (!RuntimeArchiveBuilder.CompileNativeSources(depManifest, cache, toolchain, profile, depNatDir, out var depObjs, out string? depNatErr))
            {
                diagnostics.Add(new BuildDiagnostic(ManifestLoader.ErrorBuild, depManifest.RootDir, depNatErr ?? "Dependency native C compilation failed."));
                return null;
            }
            allNativeObjs.AddRange(depObjs);
        }

        nativeLibsOut = nativeLibs;

        // Build hooks wired to the detected C11 toolchain + active profile.
        var hooks = CreateToolchainHooks(toolchain, profile, profileKind, nativeLibs);

        var stdSources = SourceCollector.CollectStdSources(request.StdHintDir);

        string pkgCacheDir = cache.GetPackageCacheDir(pkgName, BuildCache.ComputeHashShort([pkg.RootDir, cache.ProfileName]));
        string artifactDir = packOutputDir is not null
            ? Path.Combine(packOutputDir, cache.ProfileName)
            : (request.OutputDir is not null ? Path.GetFullPath(request.OutputDir) : cache.OutputDir);

        string? pkgArchiveOut = isLibOutput ? Path.Combine(artifactDir, pkgName + ".a") : null;
        string? pkgSmetaOut = isLibOutput ? Path.Combine(artifactDir, pkgName + ".smeta") : null;
        string exeFileName = pkgName + (OperatingSystem.IsWindows() ? ".exe" : string.Empty);

        var modOptions = new ModularBuildOptions(
            CacheDir: pkgCacheDir,
            OutputDir: artifactDir,
            BuildMode: smetaMode,
            HasStdPackage: stdSources.Count > 0,
            TargetTriple: toolchain.TargetTriple,
            SharedCacheDir: cache.SharedProfileCacheDir,
            PrebuiltRuntimeArchivePath: rtArchivePath,
            PrebuiltRuntimeIncludeDir: rtIncDir,
            PrebuiltDependencies: prebuiltInputs,
            ExtraLinkObjects: allNativeObjs,
            ToolchainHooks: hooks,
            ExecutableFileName: exeFileName,
            PackageArchiveOutputPath: pkgArchiveOut,
            PackageSmetaOutputPath: pkgSmetaOut,
            PackageModuleId: pkgName);

        ModularBuildResult modResult;
        try
        {
            modResult = new ShardModularCompiler().Build(stdSources, projectSources, modOptions);
        }
        catch (ParseException ex)
        {
            diagnostics.Add(FromParseException(ex));
            return null;
        }
        catch (Exception ex)
        {
            diagnostics.Add(new BuildDiagnostic("E_COMPILE", null, ex.Message));
            return null;
        }

        foreach (var d in modResult.Diagnostics)
            diagnostics.Add(FromCompilerDiagnostic(d));
        if (!modResult.Success)
            return null;

        if (!isLibOutput && packOutputDir is null)
        {
            bool hasRunnableEntry = profileKind == BuildProfileKind.Test || modResult.HasEntryPoint;
            string? entryExe = modResult.EntryExecutablePath is not null ? Path.GetFileName(modResult.EntryExecutablePath) : string.Empty;
            ArtifactRunner.WriteManifest(artifactDir, new ArtifactManifestData(
                Backend: ArtifactRunner.C11BackendId,
                EntryExecutable: entryExe,
                HasEntryPoint: hasRunnableEntry,
                Profile: profileKind == BuildProfileKind.Release ? "release" : null));
        }

        return new PackageBuildOutput(
            PackageName: pkg.Package.Name,
            Kind: pkg.Package.Kind,
            HasEntryPoint: modResult.HasEntryPoint,
            ExecutablePath: modResult.EntryExecutablePath,
            ArchivePath: pkgArchiveOut,
            SmetaPath: pkgSmetaOut,
            ArtifactDir: artifactDir,
            RuntimeArchiveRebuilt: rtRebuilt,
            RuntimeArchivePath: rtArchivePath);
    }

    private PackageBuildOutput? BuildPackageCSharp(
        ResolvedWorkspace ws,
        ShardManifest pkg,
        ProjectBuildRequest request,
        List<BuildDiagnostic> diagnostics)
    {
        var pathDeps = CollectTransitivePathDependencies(pkg);
        var stdSources = SourceCollector.CollectStdSources(request.StdHintDir);
        bool includeTests = request.Profile == BuildProfileKind.Test;
        string? excludedOut = request.OutputDir is not null ? Path.GetFullPath(request.OutputDir) : null;
        var projectSources = SourceCollector.CollectWithPathDependencies(pkg, includeTests, excludedOut, pathDeps);
        if (projectSources.Count == 0)
        {
            diagnostics.Add(new BuildDiagnostic("E_NO_SOURCES", pkg.RootDir, "No .shard source files found in directory."));
            return null;
        }

        var allSources = new List<SourceFile>(stdSources.Count + projectSources.Count);
        allSources.AddRange(stdSources);
        allSources.AddRange(projectSources);

        CompilationOutput compiled;
        try
        {
#pragma warning disable CS0618
            var compiler = new ShardCompiler(new ShardCSharpEmitter());
#pragma warning restore CS0618
            compiled = compiler.Compile(
                allSources,
                options: new CompileOptions(
                    includeTests ? CompileMode.Test : CompileMode.Run,
                    CompileBackend.CSharp,
                    request.Profile == BuildProfileKind.Release));
        }
        catch (ParseException ex)
        {
            diagnostics.Add(FromParseException(ex));
            return null;
        }

        foreach (var d in compiled.Diagnostics)
            diagnostics.Add(FromCompilerDiagnostic(d));
        if (compiled.HasErrors || compiled.EmittedCode is null)
            return null;

        var mainFn = compiled.Symbols.Functions.GetValueOrDefault("main")
            ?? compiled.Symbols.Functions.FirstOrDefault(kv => kv.Key.EndsWith("#main", StringComparison.Ordinal)).Value;
        bool hasEntryPoint = includeTests || mainFn is not null;
        bool entryReturnsInt = !includeTests && mainFn?.ReturnType?.Name == "int";
        string artifactDir = request.OutputDir is not null
            ? Path.GetFullPath(request.OutputDir)
            : Path.Combine(ws.WorkspaceRoot, ".shard", "out", request.Profile.ToString().ToLowerInvariant());

        Directory.CreateDirectory(artifactDir);
        string tempDir = Path.Combine(Path.GetTempPath(), "shard-cs-build", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string csprojPath = Path.Combine(tempDir, "ShardApp.csproj");
            File.WriteAllText(Path.Combine(tempDir, "Program.cs"), compiled.EmittedCode);
            string outType = hasEntryPoint ? "Exe" : "Library";
            string startup = hasEntryPoint ? "\n    <StartupObject>__ShardCliHost</StartupObject>" : string.Empty;
            if (hasEntryPoint)
                File.WriteAllText(Path.Combine(tempDir, "ShardCliHost.cs"), BuildCSharpHost(entryReturnsInt));
            File.WriteAllText(csprojPath, $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>{outType}</OutputType>
                    <AssemblyName>ShardApp</AssemblyName>
                    <TargetFramework>net{Environment.Version.Major}.0</TargetFramework>
                    <Nullable>enable</Nullable>{startup}
                  </PropertyGroup>
                </Project>
                """);

            var buildArgs = new List<string> { "build", csprojPath, "--nologo", "-v", "quiet", "-clp:NoSummary", "-o", artifactDir };
            if (request.Profile == BuildProfileKind.Release)
                buildArgs.AddRange(["-c", "Release"]);

            using var bOut = new StringWriter();
            using var bErr = new StringWriter();
            int ec = ArtifactRunner.RunExecutable("dotnet", buildArgs, stdin: null, bOut, bErr);
            if (ec != 0)
            {
                diagnostics.Add(new BuildDiagnostic(ManifestLoader.ErrorBuild, null, (bErr.ToString() + " " + bOut.ToString()).Trim()));
                return null;
            }

            ArtifactRunner.WriteManifest(artifactDir, new ArtifactManifestData(
                Backend: ArtifactRunner.CSharpBackendId,
                EntryAssembly: "ShardApp.dll",
                HasEntryPoint: hasEntryPoint,
                Profile: request.Profile == BuildProfileKind.Release ? "release" : null));

            return new PackageBuildOutput(pkg.Package!.Name, pkg.Package.Kind, hasEntryPoint, null, null, null, artifactDir);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static string BuildCSharpHost(bool entryReturnsInt)
    {
        string call = entryReturnsInt
            ? "return global::ShardApp.Program.Main(args);"
            : "global::ShardApp.Program.Main(args);\n            return 0;";
        return $$"""
            using System;
            internal static class __ShardCliHost
            {
                private static int Main(string[] args)
                {
                    try { {{call}} }
                    catch (global::ShardApp.ShardPanicException ex)
                    {
                        global::System.Console.Error.WriteLine($"panic: {ex.Message}");
                        return 101;
                    }
                    catch (global::System.Exception ex)
                    {
                        global::System.Console.Error.WriteLine($"panic: {ex.GetType().Name}: {ex.Message}");
                        return 101;
                    }
                }
            }
            """;
    }

    private static void LoadPrebuiltDependenciesRecursive(
        ShardManifest pkg,
        string expectedTargetTriple,
        SmetaBuildMode expectedMode,
        List<PrebuiltDependencyInput> prebuiltInputs,
        List<string> extraArchives,
        List<string> nativeLibs)
    {
        foreach (var dep in pkg.Dependencies.Where(d => d.IsPrebuilt))
        {
            if (prebuiltInputs.Any(p => p.ModuleId == dep.Key))
                continue;
            string prebuiltDir = Path.GetFullPath(Path.Combine(pkg.RootDir, dep.Prebuilt!));
            var loaded = PrebuiltPackageLoader.Load(dep.Key, prebuiltDir, expectedTargetTriple, expectedMode);
            prebuiltInputs.Add(new PrebuiltDependencyInput(dep.Key, loaded.Manifest, loaded.ArchivePath));
            if (!extraArchives.Contains(loaded.ArchivePath, StringComparer.OrdinalIgnoreCase))
                extraArchives.Add(loaded.ArchivePath);
            foreach (string lib in loaded.Metadata.NativeLibs)
                if (!nativeLibs.Contains(lib, StringComparer.Ordinal))
                    nativeLibs.Add(lib);
        }
    }

    private static Dictionary<string, ShardManifest> CollectTransitivePathDependencies(ShardManifest pkg)
    {
        var result = new Dictionary<string, ShardManifest>(StringComparer.Ordinal);
        var queue = new Queue<ShardManifest>();
        queue.Enqueue(pkg);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!visited.Add(cur.RootDir))
                continue;
            foreach (var dep in cur.Dependencies.Where(d => d.IsPath))
            {
                string depDir = Path.GetFullPath(Path.Combine(cur.RootDir, dep.Path!));
                string tomlPath = Path.Combine(depDir, ManifestLoader.ManifestFileName);
                var depManifest = ManifestLoader.LoadFromFile(tomlPath);
                if (!result.ContainsKey(dep.Key))
                    result[dep.Key] = depManifest;
                queue.Enqueue(depManifest);
            }
        }
        return result;
    }

    private static BuildDiagnostic FromCompilerDiagnostic(Diagnostic d) =>
        new(
            d.Code ?? (d.Severity == DiagnosticSeverity.Warning ? "W_COMPILE" : "E_COMPILE"),
            d.File is not null ? (d.Line > 0 ? (d.Column > 0 ? $"{d.File}:{d.Line}:{d.Column}" : $"{d.File}:{d.Line}") : d.File) : null,
            (d.RawMessage ?? d.Message).Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim(),
            d.Severity == DiagnosticSeverity.Warning);

    private static BuildDiagnostic FromParseException(ParseException ex) =>
        new(
            "E_PARSE",
            ex.Token.Span.File is not null ? $"{ex.Token.Span.File}:{ex.Token.Span.Line}:{ex.Token.Span.Column}" : null,
            ex.RawMessage.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim());
}
