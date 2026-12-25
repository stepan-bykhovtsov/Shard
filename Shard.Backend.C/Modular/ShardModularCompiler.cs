using System.Text;
using Shard.Backend.C.Ir;
using Shard.Backend.C.Modular.Smeta;
using Shard.Compiler.Ast;
using Shard.Compiler.Lexing;
using Shard.Compiler.Parsing;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C.Modular;

/// <summary>
/// Orchestrates two-phase modular compilation surfaces defined in <c>docs/architecture/modular-compilation.md</c>:
/// <list type="number">
/// <item><description>Runtime archive (<c>libshard_rt.a</c>) cached per <c>(build_mode, target_triple, abi)</c>.</description></item>
/// <item><description>Prebuilt <c>std</c> package archive (<c>std.a</c> + <c>std.smeta</c>).</description></item>
/// <item><description>Phase 1 per-namespace module build (<c>&lt;ns&gt;.o</c> + <c>&lt;ns&gt;.smeta</c>) with <c>api_hash</c> early cutoff.</description></item>
/// <item><description>Phase 2 whole-program link unit (<c>__shard_link.c</c> → <c>__shard_link.o</c> → executable).</description></item>
/// </list>
/// </summary>
public sealed class ShardModularCompiler
{
    public const string StdModuleId = "std";
    public const string RootModuleId = "__root__";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly ILexerFactory _lexerFactory = new ShardLexerFactory();
    private readonly IParserFactory _parserFactory = new ShardParserFactory();

    public ModularBuildResult Build(
        IReadOnlyList<SourceFile> stdSources,
        IReadOnlyList<SourceFile> projectSources,
        ModularBuildOptions options)
    {
        string targetTriple = options.TargetTriple ?? TargetTripleDetector.Detect();
        var compileMode = options.BuildMode == SmetaBuildMode.Test ? CompileMode.Test : CompileMode.Run;
        bool release = options.BuildMode == SmetaBuildMode.Release;
        var compileOptions = new CompileOptions(compileMode, CompileBackend.C, release);
        var stats = new List<ModuleBuildStats>();
        var allDiagnostics = new List<Diagnostic>();

        string sharedCacheDir = options.SharedCacheDir ?? options.CacheDir;
        Directory.CreateDirectory(sharedCacheDir);
        Directory.CreateDirectory(options.CacheDir);
        Directory.CreateDirectory(options.OutputDir);

        // 0. Ensure libshard_rt.a + shard_rt.h are built & cached (or use caller-supplied runtime cache).
        string rtIncludeDir;
        string rtArchivePath;
        if (!string.IsNullOrEmpty(options.PrebuiltRuntimeArchivePath) && !string.IsNullOrEmpty(options.PrebuiltRuntimeIncludeDir))
        {
            rtArchivePath = options.PrebuiltRuntimeArchivePath;
            rtIncludeDir = options.PrebuiltRuntimeIncludeDir;
        }
        else
        {
            string rtCacheDir = Path.Combine(sharedCacheDir, "rt");
            if (!CToolchainRunner.EnsureRuntimeBuilt(rtCacheDir, targetTriple, options.BuildMode, out rtIncludeDir, out rtArchivePath, out string? rtErr))
            {
                allDiagnostics.Add(MakeError($"[build] {rtErr}"));
                return new ModularBuildResult(false, false, null, allDiagnostics, stats);
            }
        }

        // 1. Build or reuse prebuilt std package (std.a + std.smeta).
        var manifestsById = new Dictionary<string, SmetaManifest>(StringComparer.Ordinal);
        var artifactPathsById = new Dictionary<string, string>(StringComparer.Ordinal);
        var externalGreen = new HashSet<string>(StringComparer.Ordinal);
        bool hasStd = options.HasStdPackage && stdSources.Count > 0;
        if (hasStd)
        {
            var stdResult = BuildOrLoadPackage(
                StdModuleId,
                stdSources,
                dependencyManifests: [],
                targetTriple,
                options.BuildMode,
                compileOptions,
                Path.Combine(sharedCacheDir, "std"),
                rtIncludeDir,
                externalGreen,
                archiveAsStaticLib: true,
                options.ToolchainHooks,
                allDiagnostics,
                out var stdManifest,
                out string? stdArtifactPath,
                out var stdStat);
            if (!stdResult || stdManifest is null || stdArtifactPath is null)
                return new ModularBuildResult(false, false, null, allDiagnostics, stats, rtArchivePath);

            stats.Add(stdStat!);
            manifestsById[StdModuleId] = stdManifest;
            artifactPathsById[StdModuleId] = stdArtifactPath;
            AddLocallyGreenNodes(externalGreen, stdManifest);
        }

        // 1b. Register prebuilt dependencies (.a + .smeta, zero .shard sources required).
        var prebuiltIds = new List<string>();
        if (options.PrebuiltDependencies is { Count: > 0 })
        {
            foreach (var prebuilt in options.PrebuiltDependencies)
            {
                manifestsById[prebuilt.ModuleId] = prebuilt.Manifest;
                artifactPathsById[prebuilt.ModuleId] = prebuilt.ArchivePath;
                prebuiltIds.Add(prebuilt.ModuleId);
                AddLocallyGreenNodes(externalGreen, prebuilt.Manifest);
            }
        }

        // 2. If packing a single library package (.a + .smeta), compile all its sources as one package unit.
        if (!string.IsNullOrEmpty(options.PackageArchiveOutputPath) && !string.IsNullOrEmpty(options.PackageSmetaOutputPath))
        {
            string pkgId = string.IsNullOrEmpty(options.PackageModuleId) ? RootModuleId : options.PackageModuleId;
            var pkgDeps = new List<SmetaManifest>();
            if (hasStd && manifestsById.TryGetValue(StdModuleId, out var stdM))
                pkgDeps.Add(stdM);
            foreach (string pid in prebuiltIds)
                pkgDeps.Add(manifestsById[pid]);

            bool ok = BuildOrLoadPackage(
                pkgId,
                projectSources,
                pkgDeps,
                targetTriple,
                options.BuildMode,
                compileOptions,
                Path.Combine(options.CacheDir, "pkg"),
                rtIncludeDir,
                externalGreen,
                archiveAsStaticLib: true,
                options.ToolchainHooks,
                allDiagnostics,
                out var pkgManifest,
                out string? pkgArchivePath,
                out var pkgStat,
                extraArchiveObjects: options.ExtraLinkObjects);
            if (!ok || pkgManifest is null || pkgArchivePath is null)
                return new ModularBuildResult(false, false, null, allDiagnostics, stats, rtArchivePath);

            stats.Add(pkgStat!);
            Directory.CreateDirectory(Path.GetDirectoryName(options.PackageArchiveOutputPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(options.PackageSmetaOutputPath)!);
            if (!string.Equals(Path.GetFullPath(pkgArchivePath), Path.GetFullPath(options.PackageArchiveOutputPath), StringComparison.OrdinalIgnoreCase))
                File.Copy(pkgArchivePath, options.PackageArchiveOutputPath, overwrite: true);
            SmetaSerializer.WriteToFile(options.PackageSmetaOutputPath, pkgManifest);
            return new ModularBuildResult(true, false, null, allDiagnostics, stats, rtArchivePath);
        }

        // 2. Group project sources by namespace (directory), condense any mutually-importing
        //    namespace SCCs within the same package into one compilation unit, and sort topologically.
        var moduleGroups = GroupByNamespace(projectSources);
        string modulesCacheDir = Path.Combine(options.CacheDir, "modules");
        Directory.CreateDirectory(modulesCacheDir);
        var modeSuffix = $"{options.BuildMode.ToString().ToLowerInvariant()}-{CToolchainRunner.SanitizeFileName(targetTriple)}-abi{SmetaManifest.CurrentAbiVersion}";
        var (moduleOrder, directDepsByMod) = BuildDependencyGraph(moduleGroups, modulesCacheDir, modeSuffix, targetTriple, options.BuildMode, hasStd);

        // 3. Phase 1: compile each project module (or reuse cached .o + .smeta with early cutoff).
        var invalidatedApi = new HashSet<string>(StringComparer.Ordinal);
        foreach (string modId in moduleOrder)
        {
            var modSources = moduleGroups[modId];
            var deps = new List<string>();
            foreach (string pid in prebuiltIds)
                deps.Add(pid);
            foreach (string d in directDepsByMod[modId])
            {
                if (manifestsById.ContainsKey(d) && !deps.Contains(d))
                    deps.Add(d);
            }
            var depManifests = deps.Select(d => manifestsById[d]).ToList();
            bool depApiChanged = deps.Any(invalidatedApi.Contains);

            var modResult = BuildOrLoadPackage(
                modId,
                modSources,
                depManifests,
                targetTriple,
                options.BuildMode,
                compileOptions,
                modulesCacheDir,
                rtIncludeDir,
                externalGreen,
                archiveAsStaticLib: false,
                options.ToolchainHooks,
                allDiagnostics,
                out var modManifest,
                out string? modArtifactPath,
                out var modStat,
                forceRebuild: depApiChanged,
                out bool apiChanged);

            if (!modResult || modManifest is null || modArtifactPath is null)
                return new ModularBuildResult(false, false, null, allDiagnostics, stats, rtArchivePath);

            if (apiChanged)
                invalidatedApi.Add(modId);

            stats.Add(modStat!);
            manifestsById[modId] = modManifest;
            artifactPathsById[modId] = modArtifactPath;
            AddLocallyGreenNodes(externalGreen, modManifest);
        }

        // Determine ordered manifest list: std first, then project modules in topological order.
        var orderedManifests = new List<SmetaManifest>();
        var linkInputs = new List<string>();
        if (hasStd)
        {
            orderedManifests.Add(manifestsById[StdModuleId]);
            linkInputs.Add(artifactPathsById[StdModuleId]);
        }
        foreach (string pid in prebuiltIds)
        {
            orderedManifests.Add(manifestsById[pid]);
            linkInputs.Add(artifactPathsById[pid]);
        }
        foreach (string modId in moduleOrder)
        {
            orderedManifests.Add(manifestsById[modId]);
            linkInputs.Add(artifactPathsById[modId]);
        }

        bool hasMain = orderedManifests.Any(m => m.LinkMetadata.HasMain);
        if (!hasMain && options.BuildMode != SmetaBuildMode.Test)
            return new ModularBuildResult(true, false, null, allDiagnostics, stats, rtArchivePath);

        if (options.EmitArtifactsOnly)
            return new ModularBuildResult(true, hasMain, null, allDiagnostics, stats, rtArchivePath);

        // 4. Phase 2: build whole-program link unit from .smeta manifests ONLY (no .shard files read!).
        var linkSymbols = new SymbolTable();
        var allUnits = new List<CompilationUnit>();
        var declOwners = new Dictionary<TopLevelDecl, string>(ReferenceEqualityComparer.Instance);
        var extraAmbients = new HashSet<string>(StringComparer.Ordinal);
        var extraGenericSeeds = new List<IrGenericSeed>();
        var seenSeedKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var manifest in orderedManifests)
        {
            foreach (var unit in manifest.StrippedUnits)
            {
                linkSymbols.Register(unit);
                allUnits.Add(unit);
                foreach (var d in unit.Declarations)
                    declOwners[d] = manifest.Header.ModuleId;
            }
            foreach (var amb in manifest.LinkMetadata.RequestedAmbients)
                extraAmbients.Add(amb);
            foreach (var implKey in manifest.LinkMetadata.OwnedNonGenericImpls)
            {
                string key = $"impl|{implKey}|";
                if (seenSeedKeys.Add(key))
                    extraGenericSeeds.Add(new IrGenericSeed("impl", implKey, []));
            }
            foreach (var req in manifest.LinkMetadata.GenericRequests)
            {
                string key = $"{req.Kind}|{req.CanonicalKey}|{string.Join(",", req.TypeArgKeys)}";
                if (seenSeedKeys.Add(key))
                    extraGenericSeeds.Add(new IrGenericSeed(req.Kind, req.CanonicalKey, req.TypeArgKeys));
            }
        }

        // Reconstruct semantic resolutions ONLY for units containing generic templates
        // (non-generic function/method bodies are already stripped in .smeta!).
        var genericUnits = allUnits.Where(UnitContainsGenericTemplate).ToList();
        var prepDiag = new DiagnosticSink();
        linkSymbols.PrepareUnitsForAnalysis([], prepDiag);
        foreach (var d in prepDiag.Items)
            allDiagnostics.Add(d);
        if (allDiagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            return new ModularBuildResult(false, hasMain, null, allDiagnostics, stats, rtArchivePath);

        if (genericUnits.Count > 0)
        {
            var genDiags = new ShardSemanticAnalyzer(linkSymbols).Analyze(genericUnits);
            foreach (var d in genDiags)
                if (d.Severity == DiagnosticSeverity.Error)
                    allDiagnostics.Add(d);
            if (allDiagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
                return new ModularBuildResult(false, hasMain, null, allDiagnostics, stats, rtArchivePath);
        }

        var linkIr = IrPassRunner.Build(linkSymbols, compileOptions, extraAmbientKeys: extraAmbients.ToList(), extraGenericSeeds: extraGenericSeeds);
        foreach (var d in linkIr.Diagnostics)
            allDiagnostics.Add(d);
        if (allDiagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            return new ModularBuildResult(false, hasMain, null, allDiagnostics, stats, rtArchivePath);

        string linkUnitSource = CLinkUnitEmitter.Emit(linkIr, linkSymbols, orderedManifests, declOwners);
        string linkDir = Path.Combine(options.CacheDir, "link");
        Directory.CreateDirectory(linkDir);
        string linkCPath = Path.Combine(linkDir, "__shard_link.c");
        string linkOPath = Path.Combine(linkDir, "__shard_link.o");
        File.WriteAllText(linkCPath, linkUnitSource, Utf8NoBom);

        bool linkCompileOk;
        string? linkCompileErr;
        if (options.ToolchainHooks is { } hooks)
            (linkCompileOk, linkCompileErr) = hooks.CompileObject(linkCPath, linkOPath, rtIncludeDir, options.BuildMode);
        else
            linkCompileOk = CToolchainRunner.CompileObject(linkCPath, linkOPath, rtIncludeDir, options.BuildMode, out linkCompileErr);
        if (!linkCompileOk)
        {
            allDiagnostics.Add(MakeError($"[build] Link unit compilation failed: {linkCompileErr}"));
            return new ModularBuildResult(false, hasMain, null, allDiagnostics, stats, rtArchivePath, linkUnitSource);
        }

        string exeName = !string.IsNullOrEmpty(options.ExecutableFileName)
            ? options.ExecutableFileName
            : (OperatingSystem.IsWindows() ? "app.exe" : "app");
        string exePath = Path.Combine(options.OutputDir, exeName);
        var allLinkObjects = new List<string> { linkOPath };
        allLinkObjects.AddRange(linkInputs);
        if (options.ExtraLinkObjects is { Count: > 0 })
            allLinkObjects.AddRange(options.ExtraLinkObjects);
        allLinkObjects.Add(rtArchivePath);

        bool linkOk;
        string? linkErr;
        if (options.ToolchainHooks is { } linkHooks)
            (linkOk, linkErr) = linkHooks.LinkExecutable(allLinkObjects, exePath, options.BuildMode);
        else
            linkOk = CToolchainRunner.LinkExecutable(allLinkObjects, exePath, options.BuildMode, out linkErr);
        if (!linkOk)
        {
            allDiagnostics.Add(MakeError($"[build] Linking failed: {linkErr}"));
            return new ModularBuildResult(false, hasMain, null, allDiagnostics, stats, rtArchivePath, linkUnitSource);
        }

        return new ModularBuildResult(true, hasMain, exePath, allDiagnostics, stats, rtArchivePath, linkUnitSource);
    }

    private bool BuildOrLoadPackage(
        string moduleId,
        IReadOnlyList<SourceFile> sources,
        IReadOnlyList<SmetaManifest> dependencyManifests,
        string targetTriple,
        SmetaBuildMode buildMode,
        CompileOptions compileOptions,
        string cacheDir,
        string rtIncludeDir,
        IReadOnlySet<string> externalLocallyGreenTypes,
        bool archiveAsStaticLib,
        ModularToolchainHooks? toolchainHooks,
        List<Diagnostic> allDiagnostics,
        out SmetaManifest? manifest,
        out string? artifactPath,
        out ModuleBuildStats? stat,
        IReadOnlyList<string>? extraArchiveObjects = null)
    {
        return BuildOrLoadPackage(
            moduleId,
            sources,
            dependencyManifests,
            targetTriple,
            buildMode,
            compileOptions,
            cacheDir,
            rtIncludeDir,
            externalLocallyGreenTypes,
            archiveAsStaticLib,
            toolchainHooks,
            allDiagnostics,
            out manifest,
            out artifactPath,
            out stat,
            forceRebuild: false,
            out _,
            extraArchiveObjects);
    }

    private bool BuildOrLoadPackage(
        string moduleId,
        IReadOnlyList<SourceFile> sources,
        IReadOnlyList<SmetaManifest> dependencyManifests,
        string targetTriple,
        SmetaBuildMode buildMode,
        CompileOptions compileOptions,
        string cacheDir,
        string rtIncludeDir,
        IReadOnlySet<string> externalLocallyGreenTypes,
        bool archiveAsStaticLib,
        ModularToolchainHooks? toolchainHooks,
        List<Diagnostic> allDiagnostics,
        out SmetaManifest? manifest,
        out string? artifactPath,
        out ModuleBuildStats? stat,
        bool forceRebuild,
        out bool apiChanged,
        IReadOnlyList<string>? extraArchiveObjects = null)
    {
        manifest = null;
        artifactPath = null;
        stat = null;
        apiChanged = false;

        Directory.CreateDirectory(cacheDir);
        string safeName = CToolchainRunner.SanitizeFileName(moduleId);
        string modeSuffix = $"{buildMode.ToString().ToLowerInvariant()}-{CToolchainRunner.SanitizeFileName(targetTriple)}-abi{SmetaManifest.CurrentAbiVersion}";
        string baseName = archiveAsStaticLib ? $"{safeName}-{modeSuffix}" : $"{safeName}-{modeSuffix}";
        string smetaPath = Path.Combine(cacheDir, baseName + ".smeta");
        string cPath = Path.Combine(cacheDir, baseName + ".c");
        string objPath = Path.Combine(cacheDir, baseName + ".o");
        string finalArtifactPath = archiveAsStaticLib ? Path.Combine(cacheDir, baseName + ".a") : objPath;
        byte[] sourceHash = SmetaHashBuilder.ComputeSourceHash(sources);

        SmetaManifest? previousManifest = null;
        if (SmetaSerializer.TryReadFromFile(smetaPath, targetTriple, buildMode, out var cached, out _) && cached is not null)
            previousManifest = cached;

        bool canReuse = !forceRebuild
            && previousManifest is not null
            && File.Exists(finalArtifactPath)
            && SmetaHashBuilder.HashesEqual(previousManifest.Header.SourceHash, sourceHash)
            && DependenciesMatch(previousManifest.Header.Dependencies, dependencyManifests);

        if (canReuse)
        {
            if (previousManifest!.Warnings is { Count: > 0 })
            {
                foreach (var w in previousManifest.Warnings)
                    allDiagnostics.Add(new Diagnostic(DiagnosticSeverity.Warning, w.Message, w.File, w.Line, w.Column, w.Code, w.RawMessage));
            }
            manifest = previousManifest;
            artifactPath = finalArtifactPath;
            stat = new ModuleBuildStats(moduleId, Recompiled: false, EarlyCutoffHit: false, finalArtifactPath, smetaPath);
            return true;
        }

        // Parse ONLY this module's source files.
        var moduleUnits = new List<CompilationUnit>(sources.Count);
        foreach (var src in sources.OrderBy(s => s.FilePath, StringComparer.OrdinalIgnoreCase))
        {
            var tokens = _lexerFactory.Create(src.Content, src.FilePath).Tokenize();
            moduleUnits.Add(_parserFactory.Create(tokens, src.Content).ParseCompilationUnit(src.FilePath));
        }

        // Register dependency .smeta stubs (NO dep .shard files opened!) + current module units.
        var symbols = new SymbolTable();
        var declOwners = new Dictionary<TopLevelDecl, string>(ReferenceEqualityComparer.Instance);
        var methodOwners = new Dictionary<FunctionDecl, string>(ReferenceEqualityComparer.Instance);

        var unitsToAnalyze = new List<CompilationUnit>();
        foreach (var dep in dependencyManifests)
        {
            foreach (var depUnit in dep.StrippedUnits)
            {
                symbols.Register(depUnit);
                RecordUnitOwners(depUnit, dep.Header.ModuleId, declOwners, methodOwners);
                if (UnitContainsGenericTemplate(depUnit))
                    unitsToAnalyze.Add(depUnit);
            }
        }
        foreach (var unit in moduleUnits)
        {
            symbols.Register(unit);
            RecordUnitOwners(unit, moduleId, declOwners, methodOwners);
            unitsToAnalyze.Add(unit);
        }

        // Run semantic analysis ONLY on this module's units + dependency generic templates!
        var semDiags = new ShardSemanticAnalyzer(symbols).Analyze(unitsToAnalyze);
        foreach (var d in semDiags)
            allDiagnostics.Add(d);
        if (semDiags.Any(d => d.Severity == DiagnosticSeverity.Error))
            return false;

        // Build module IR & emit standalone module.c.
        string modulePrefix = CModularEmissionConfig.ComputeModulePrefix(moduleId);
        var ir = IrPassRunner.Build(symbols, compileOptions, modulePrefix, seedAllConcrete: true);
        foreach (var d in ir.Diagnostics)
            allDiagnostics.Add(d);
        if (ir.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            return false;

        var emission = CModuleEmitter.Emit(moduleId, ir, symbols, declOwners, methodOwners, externalLocallyGreenTypes, moduleUnits);
        File.WriteAllText(cPath, emission.CSource, Utf8NoBom);

        bool ccOk;
        string? ccErr;
        if (toolchainHooks is not null)
            (ccOk, ccErr) = toolchainHooks.CompileObject(cPath, objPath, rtIncludeDir, buildMode);
        else
            ccOk = CToolchainRunner.CompileObject(cPath, objPath, rtIncludeDir, buildMode, out ccErr);
        if (!ccOk)
        {
            allDiagnostics.Add(MakeError($"[build] Module '{moduleId}' compilation failed: {ccErr}"));
            return false;
        }

        if (archiveAsStaticLib)
        {
            var objsToArchive = new List<string> { objPath };
            if (extraArchiveObjects is { Count: > 0 })
                objsToArchive.AddRange(extraArchiveObjects);
            bool arOk;
            string? arErr;
            if (toolchainHooks is not null)
                (arOk, arErr) = toolchainHooks.CreateArchive(finalArtifactPath, objsToArchive);
            else
                arOk = CToolchainRunner.CreateArchive(finalArtifactPath, objsToArchive, out arErr);
            if (!arOk)
            {
                allDiagnostics.Add(MakeError($"[build] Archiving '{moduleId}' failed: {arErr}"));
                return false;
            }
        }

        var strippedUnits = moduleUnits.Select(SmetaAstStripper.Strip).ToList();
        byte[] apiHash = SmetaHashBuilder.ComputeApiHash(strippedUnits, emission.Symbols, emission.TypeGraph);
        var depRefs = dependencyManifests
            .Select(d => new SmetaDependency(d.Header.ModuleId, d.Header.ApiHash))
            .OrderBy(d => d.ModuleId, StringComparer.Ordinal)
            .ToList();

        var header = new SmetaHeader(
            SmetaManifest.MagicBytes,
            SmetaManifest.CurrentFormatVersion,
            SmetaManifest.CurrentCompilerVersion,
            SmetaManifest.CurrentAbiVersion,
            targetTriple,
            buildMode,
            moduleId,
            sourceHash,
            apiHash,
            depRefs);

        var savedWarnings = semDiags
            .Where(d => d.Severity == DiagnosticSeverity.Warning)
            .Select(d => new SmetaWarning(d.Message, d.RawMessage, d.File, d.Line, d.Column, d.Code))
            .ToList();
        var builtManifest = new SmetaManifest(header, strippedUnits, emission.Symbols, emission.TypeGraph, emission.LinkMetadata, savedWarnings);
        SmetaSerializer.WriteToFile(smetaPath, builtManifest);

        bool earlyCutoff = previousManifest is not null && SmetaHashBuilder.HashesEqual(previousManifest.Header.ApiHash, apiHash);
        apiChanged = !earlyCutoff;

        manifest = builtManifest;
        artifactPath = finalArtifactPath;
        stat = new ModuleBuildStats(moduleId, Recompiled: true, EarlyCutoffHit: earlyCutoff, finalArtifactPath, smetaPath);
        return true;
    }

    private static bool DependenciesMatch(IReadOnlyList<SmetaDependency> expected, IReadOnlyList<SmetaManifest> actual)
    {
        if (expected.Count != actual.Count)
            return false;
        var actualMap = actual.ToDictionary(m => m.Header.ModuleId, m => m.Header.ApiHash, StringComparer.Ordinal);
        foreach (var dep in expected)
        {
            if (!actualMap.TryGetValue(dep.ModuleId, out var actualHash))
                return false;
            if (!SmetaHashBuilder.HashesEqual(dep.ExpectedApiHash, actualHash))
                return false;
        }
        return true;
    }

    private static Dictionary<string, List<SourceFile>> GroupByNamespace(IReadOnlyList<SourceFile> projectSources)
    {
        var groups = new Dictionary<string, List<SourceFile>>(StringComparer.Ordinal);
        foreach (var src in projectSources)
        {
            string ns = ModulePathHelper.GetNamespace(src.FilePath);
            string modId = string.IsNullOrEmpty(ns) ? RootModuleId : ns;
            if (!groups.TryGetValue(modId, out var list))
            {
                list = [];
                groups[modId] = list;
            }
            list.Add(src);
        }
        return groups;
    }

    private (List<string> Order, Dictionary<string, List<string>> DirectDeps) BuildDependencyGraph(
        Dictionary<string, List<SourceFile>> moduleGroups,
        string modulesCacheDir,
        string modeSuffix,
        string targetTriple,
        SmetaBuildMode buildMode,
        bool hasStd)
    {
        var knownIds = moduleGroups.Keys.ToHashSet(StringComparer.Ordinal);
        var directDeps = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var (modId, sources) in moduleGroups)
        {
            var deps = new HashSet<string>(StringComparer.Ordinal);
            if (hasStd)
                deps.Add(StdModuleId);

            // Fast path: read dependencies from cached .smeta if source_hash matches (no re-parsing!).
            string safeName = CToolchainRunner.SanitizeFileName(modId);
            string smetaPath = Path.Combine(modulesCacheDir, $"{safeName}-{modeSuffix}.smeta");
            byte[] srcHash = SmetaHashBuilder.ComputeSourceHash(sources);
            if (SmetaSerializer.TryReadFromFile(smetaPath, targetTriple, buildMode, out var cached, out _)
                && cached is not null
                && SmetaHashBuilder.HashesEqual(cached.Header.SourceHash, srcHash))
            {
                foreach (var dep in cached.Header.Dependencies)
                {
                    if (dep.ModuleId != modId && (dep.ModuleId == StdModuleId || knownIds.Contains(dep.ModuleId)))
                        deps.Add(dep.ModuleId);
                }
            }
            else
            {
                // Source changed or cache miss: scan import declarations directly from header tokens.
                foreach (var src in sources)
                {
                    try
                    {
                        var tokens = _lexerFactory.Create(src.Content, src.FilePath).Tokenize();
                        var unit = _parserFactory.Create(tokens, src.Content).ParseCompilationUnit(src.FilePath);
                        if (unit.Imports is null) continue;
                        foreach (var imp in unit.Imports)
                            AddResolvedImportDeps(imp.Path, imp.IsWildcard, modId, knownIds, deps);
                    }
                    catch
                    {
                        // Full parse errors are reported cleanly during Phase 1 build.
                    }
                }
            }

            directDeps[modId] = deps.OrderBy(d => d, StringComparer.Ordinal).ToList();
        }

        // Condense mutually-importing namespaces (e.g. ast <-> eval <-> parser inside one package)
        // into single SCC compilation units so the module graph is always a strict DAG.
        var sccs = ComputeModuleSccs(moduleGroups.Keys, directDeps);
        if (sccs.Any(s => s.Count > 1))
        {
            var memberToGroup = new Dictionary<string, string>(StringComparer.Ordinal);
            var condensedGroups = new Dictionary<string, List<SourceFile>>(StringComparer.Ordinal);
            var condensedDeps = new Dictionary<string, List<string>>(StringComparer.Ordinal);

            foreach (var scc in sccs)
            {
                var sorted = scc.OrderBy(x => x, StringComparer.Ordinal).ToList();
                string groupId = sorted.Count == 1 ? sorted[0] : string.Join("+", sorted);
                var combinedFiles = new List<SourceFile>();
                foreach (string member in sorted)
                {
                    memberToGroup[member] = groupId;
                    combinedFiles.AddRange(moduleGroups[member]);
                }
                condensedGroups[groupId] = combinedFiles;
            }

            foreach (var scc in sccs)
            {
                string groupId = memberToGroup[scc[0]];
                var merged = new HashSet<string>(StringComparer.Ordinal);
                foreach (string member in scc)
                {
                    foreach (string dep in directDeps[member])
                    {
                        if (dep == StdModuleId)
                        {
                            merged.Add(StdModuleId);
                        }
                        else if (memberToGroup.TryGetValue(dep, out string? targetGroup) && targetGroup != groupId)
                        {
                            merged.Add(targetGroup);
                        }
                    }
                }
                condensedDeps[groupId] = merged.OrderBy(x => x, StringComparer.Ordinal).ToList();
            }

            moduleGroups.Clear();
            foreach (var (k, v) in condensedGroups)
                moduleGroups[k] = v;
            directDeps = condensedDeps;
            knownIds = moduleGroups.Keys.ToHashSet(StringComparer.Ordinal);
        }

        // Kahn's topological sort over project modules (excluding std, which is always built first).
        var inDegree = new Dictionary<string, int>(StringComparer.Ordinal);
        var dependents = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (string id in moduleGroups.Keys)
        {
            inDegree[id] = 0;
            dependents[id] = [];
        }
        foreach (var (modId, deps) in directDeps)
        {
            foreach (var dep in deps)
            {
                if (!knownIds.Contains(dep)) continue;
                inDegree[modId]++;
                dependents[dep].Add(modId);
            }
        }

        var ready = moduleGroups.Keys.Where(id => inDegree[id] == 0).OrderBy(id => id, StringComparer.Ordinal).ToList();
        var order = new List<string>(moduleGroups.Count);
        while (ready.Count > 0)
        {
            string cur = ready[0];
            ready.RemoveAt(0);
            order.Add(cur);
            foreach (var next in dependents[cur])
            {
                inDegree[next]--;
                if (inDegree[next] == 0)
                {
                    ready.Add(next);
                    ready.Sort(StringComparer.Ordinal);
                }
            }
        }

        // Append any remaining modules in deterministic order if a cyclic import exists (semantic analysis reports it).
        foreach (string id in moduleGroups.Keys.OrderBy(id => id, StringComparer.Ordinal))
        {
            if (!order.Contains(id))
                order.Add(id);
        }

        return (order, directDeps);
    }

    private static List<List<string>> ComputeModuleSccs(
        IEnumerable<string> nodes,
        Dictionary<string, List<string>> directDeps)
    {
        var nodeSet = nodes.ToHashSet(StringComparer.Ordinal);
        int index = 0;
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        var low = new Dictionary<string, int>(StringComparer.Ordinal);
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var result = new List<List<string>>();

        void StrongConnect(string v)
        {
            indices[v] = low[v] = index++;
            stack.Push(v);
            onStack.Add(v);

            if (directDeps.TryGetValue(v, out var deps))
            {
                foreach (string w in deps)
                {
                    if (!nodeSet.Contains(w)) continue;
                    if (!indices.ContainsKey(w))
                    {
                        StrongConnect(w);
                        if (low[w] < low[v]) low[v] = low[w];
                    }
                    else if (onStack.Contains(w) && indices[w] < low[v])
                    {
                        low[v] = indices[w];
                    }
                }
            }

            if (low[v] == indices[v])
            {
                var scc = new List<string>();
                while (true)
                {
                    string w = stack.Pop();
                    onStack.Remove(w);
                    scc.Add(w);
                    if (w == v) break;
                }
                result.Add(scc);
            }
        }

        foreach (string n in nodeSet.OrderBy(x => x, StringComparer.Ordinal))
            if (!indices.ContainsKey(n))
                StrongConnect(n);

        return result;
    }

    private static void AddResolvedImportDeps(
        string importPath,
        bool isWildcard,
        string currentModId,
        HashSet<string> knownIds,
        HashSet<string> deps)
    {
        string normalized = ModulePathHelper.NormalizePath(importPath);
        if (normalized.StartsWith("std/", StringComparison.OrdinalIgnoreCase) || string.Equals(normalized, "std", StringComparison.OrdinalIgnoreCase))
            return;

        if (isWildcard)
        {
            foreach (string id in knownIds)
            {
                if (id == currentModId) continue;
                if (id == normalized || id.StartsWith(normalized + "/", StringComparison.OrdinalIgnoreCase))
                    deps.Add(id);
            }
            return;
        }

        if (knownIds.Contains(normalized) && normalized != currentModId)
            deps.Add(normalized);

        string parentNs = ModulePathHelper.GetNamespace(normalized + ".shard");
        if (!string.IsNullOrEmpty(parentNs) && knownIds.Contains(parentNs) && parentNs != currentModId)
            deps.Add(parentNs);
    }

    private static void RecordUnitOwners(
        CompilationUnit unit,
        string moduleId,
        Dictionary<TopLevelDecl, string> declOwners,
        Dictionary<FunctionDecl, string> methodOwners)
    {
        foreach (var decl in unit.Declarations)
        {
            declOwners[decl] = moduleId;
            if (decl is LibraryDecl lib)
            {
                foreach (var m in lib.Members.OfType<MemberMethodDecl>())
                    methodOwners[m.Method] = moduleId;
            }
            else if (decl is ImplementationDecl impl)
            {
                foreach (var m in impl.Members.OfType<MemberMethodDecl>())
                    methodOwners[m.Method] = moduleId;
            }
        }
    }

    private static bool UnitContainsGenericTemplate(CompilationUnit unit) =>
        unit.Declarations.Any(d => d switch
        {
            FunctionDecl fn => fn.TypeParams is { Count: > 0 },
            DataDecl data => data.TypeParams is { Count: > 0 },
            UnionDecl u => u.TypeParams is { Count: > 0 },
            InterfaceDecl iface => iface.TypeParams is { Count: > 0 }
                || iface.Members.OfType<MemberMethodDecl>().Any(m => m.Method.TypeParams is { Count: > 0 }),
            ImplementationDecl impl => impl.TypeParams is { Count: > 0 }
                || impl.Members.OfType<MemberMethodDecl>().Any(m => m.Method.TypeParams is { Count: > 0 }),
            LibraryDecl lib => lib.Members.OfType<MemberMethodDecl>().Any(m => m.Method.TypeParams is { Count: > 0 }),
            _ => false
        });

    private static void AddLocallyGreenNodes(HashSet<string> target, SmetaManifest manifest)
    {
        foreach (var n in manifest.TypeGraph.Nodes)
            if (n.LocallyGreen)
                target.Add(n.MangledName);
    }

    private static Diagnostic MakeError(string message) =>
        new(DiagnosticSeverity.Error, message, RawMessage: message);
}
