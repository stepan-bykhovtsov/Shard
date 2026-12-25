using Shard.Backend.C.Modular;
using Shard.Backend.C.Modular.Smeta;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;

namespace Shard.Tests.Integration;

public sealed class ModularCompilationTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "shard-modular-tests", Guid.NewGuid().ToString("N"));

    public ModularCompilationTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private static IReadOnlyList<SourceFile> LoadStdSources() => ShardTestHarness.LoadStdSourceFiles();

    private ModularBuildResult RunBuild(
        string name,
        IReadOnlyList<SourceFile> projectSources,
        SmetaBuildMode mode = SmetaBuildMode.Debug,
        bool withStd = true,
        string? cacheDir = null)
    {
        string effectiveCache = cacheDir ?? Path.Combine(_tempDir, name + "-cache");
        string outDir = Path.Combine(_tempDir, name + "-out");
        var options = new ModularBuildOptions(
            CacheDir: effectiveCache,
            OutputDir: outDir,
            BuildMode: mode,
            HasStdPackage: withStd);
        var std = withStd ? LoadStdSources() : [];
        return new ShardModularCompiler().Build(std, projectSources, options);
    }

    private static string RunExe(ModularBuildResult result)
    {
        Assert.True(result.Success, "Modular build failed:\n" + string.Join("\n", result.Diagnostics.Select(d => d.Message)));
        Assert.True(result.HasEntryPoint);
        Assert.NotNull(result.EntryExecutablePath);
        var (exitCode, stdout, stderr) = ShardTestHarness.ExecuteExecutableWithExitCode(result.EntryExecutablePath!);
        Assert.True(exitCode == 0, $"Executable failed (exit {exitCode}).\nStderr:\n{stderr}\nStdout:\n{stdout}");
        return stdout;
    }

    [Fact]
    public void Smeta_RoundTripsStrippedAst_AndValidatesHeaderCompatibility()
    {
        var compiler = new ShardCompiler();
        var units = compiler.Parse([
            new SourceFile("math/ops.shard", """
                data Vec2 {
                    int x
                    int y
                }

                fun add(int a, int b) -> int {
                    return a + b
                }

                fun id<T>(T value) -> T {
                    return value
                }
                """)
        ]);

        var stripped = units.Select(SmetaAstStripper.Strip).ToList();
        var nonGenFn = stripped[0].Declarations.OfType<Shard.Compiler.Ast.FunctionDecl>().Single(f => f.Name == "add");
        var genFn = stripped[0].Declarations.OfType<Shard.Compiler.Ast.FunctionDecl>().Single(f => f.Name == "id");
        Assert.Null(nonGenFn.Body);
        Assert.NotNull(genFn.Body);

        var srcHash = SmetaHashBuilder.ComputeSourceHash([new SourceFile("math/ops.shard", "v1")]);
        var typeGraph = new SmetaTypeGraph(
            [new SmetaTypeNode("sh_d_Vec2", "math#Vec2", "Vec2", LocallyGreen: true, IsHeap: true, [])],
            []);
        var apiHash = SmetaHashBuilder.ComputeApiHash(stripped, [], typeGraph);
        var header = new SmetaHeader(
            SmetaManifest.MagicBytes,
            SmetaManifest.CurrentFormatVersion,
            SmetaManifest.CurrentCompilerVersion,
            SmetaManifest.CurrentAbiVersion,
            "x86_64-pc-windows-gnu",
            SmetaBuildMode.Debug,
            "math",
            srcHash,
            apiHash,
            []);
        var manifest = new SmetaManifest(
            header,
            stripped,
            [],
            typeGraph,
            new SmetaLinkMetadata([], [], "__shard_init_math", [], [], false, false, false));

        string smetaPath = Path.Combine(_tempDir, "math.smeta");
        SmetaSerializer.WriteToFile(smetaPath, manifest);

        Assert.True(SmetaSerializer.TryReadFromFile(smetaPath, "x86_64-pc-windows-gnu", SmetaBuildMode.Debug, out var loaded, out var err), err);
        Assert.NotNull(loaded);
        Assert.Equal("math", loaded!.Header.ModuleId);
        Assert.True(SmetaHashBuilder.HashesEqual(apiHash, loaded.Header.ApiHash));
        Assert.Single(loaded.StrippedUnits);

        Assert.False(SmetaSerializer.TryReadFromFile(smetaPath, "aarch64-apple-darwin", SmetaBuildMode.Debug, out _, out var targetErr));
        Assert.Contains("Target mismatch", targetErr);

        Assert.False(SmetaSerializer.TryReadFromFile(smetaPath, "x86_64-pc-windows-gnu", SmetaBuildMode.Release, out _, out var modeErr));
        Assert.Contains("Build mode mismatch", modeErr);
    }

    [Fact]
    public void ModularBuild_MultiNamespace_BuildsSeparateObjectsAndCachesWithEarlyCutoff()
    {
        string cacheDir = Path.Combine(_tempDir, "early-cutoff-cache");
        SourceFile[] v1 =
        [
            new("math/calc.shard", """
                data Point {
                    int x
                    int y
                }

                fun compute(Point p) -> int {
                    return p.x + p.y
                }
                """),
            new("main.shard", """
                import std/system
                import math

                fun main(System sys) -> void {
                    use sys.console
                    val p = Point::{ x = 10, y = 32 }
                    Console.writeLine("{compute(p)}")
                }
                """)
        ];

        // Build 1: cold cache compiles std + math + __root__.
        var b1 = RunBuild("b1", v1, cacheDir: cacheDir);
        Assert.Equal("42\n", RunExe(b1));
        Assert.NotNull(b1.RuntimeArchivePath);
        Assert.True(File.Exists(b1.RuntimeArchivePath!));
        Assert.All(b1.ModuleStats, s => Assert.True(s.Recompiled));

        // Build 2: identical sources -> every module is a cache hit!
        var b2 = RunBuild("b2", v1, cacheDir: cacheDir);
        Assert.Equal("42\n", RunExe(b2));
        Assert.All(b2.ModuleStats, s => Assert.False(s.Recompiled));

        // Build 3: change ONLY body of non-generic function in math -> early cutoff!
        // `math` recompiles with EarlyCutoffHit=true; `std` and `__root__` MUST stay cached!
        SourceFile[] v2 =
        [
            new("math/calc.shard", """
                data Point {
                    int x
                    int y
                }

                fun compute(Point p) -> int {
                    return p.x * p.y
                }
                """),
            v1[1]
        ];
        var b3 = RunBuild("b3", v2, cacheDir: cacheDir);
        Assert.Equal("320\n", RunExe(b3));

        var stdStat = b3.ModuleStats.Single(s => s.ModuleId == ShardModularCompiler.StdModuleId);
        var mathStat = b3.ModuleStats.Single(s => s.ModuleId == "math");
        var rootStat = b3.ModuleStats.Single(s => s.ModuleId == ShardModularCompiler.RootModuleId);
        Assert.False(stdStat.Recompiled);
        Assert.True(mathStat.Recompiled);
        Assert.True(mathStat.EarlyCutoffHit);
        Assert.False(rootStat.Recompiled);

        // Build 4: change signature in math -> api_hash changes -> `__root__` MUST rebuild!
        SourceFile[] v3 =
        [
            new("math/calc.shard", """
                data Point {
                    int x
                    int y
                }

                fun compute(Point p, int bonus) -> int {
                    return p.x + p.y + bonus
                }
                """),
            new("main.shard", """
                import std/system
                import math

                fun main(System sys) -> void {
                    use sys.console
                    val p = Point::{ x = 10, y = 32 }
                    Console.writeLine("{compute(p, 8)}")
                }
                """)
        ];
        var b4 = RunBuild("b4", v3, cacheDir: cacheDir);
        Assert.Equal("50\n", RunExe(b4));
        Assert.False(b4.ModuleStats.Single(s => s.ModuleId == ShardModularCompiler.StdModuleId).Recompiled);
        Assert.True(b4.ModuleStats.Single(s => s.ModuleId == "math").Recompiled);
        Assert.False(b4.ModuleStats.Single(s => s.ModuleId == "math").EarlyCutoffHit);
        Assert.True(b4.ModuleStats.Single(s => s.ModuleId == ShardModularCompiler.RootModuleId).Recompiled);
    }

    [Fact]
    public void ModularBuild_LibraryWithoutMain_CompletesAtPhase1()
    {
        var result = RunBuild("lib-only", [
            new SourceFile("util/math.shard", """
                fun doubleIt(int x) -> int = x * 2
                """)
        ]);

        Assert.True(result.Success, string.Join("\n", result.Diagnostics.Select(d => d.Message)));
        Assert.False(result.HasEntryPoint);
        Assert.Null(result.EntryExecutablePath);
        var utilStat = result.ModuleStats.Single(s => s.ModuleId == "util");
        Assert.True(File.Exists(utilStat.ObjectOrArchivePath));
        Assert.True(File.Exists(utilStat.SmetaPath));
    }

    [Fact]
    public void ModularBuild_CrossModuleGenerics_And_GenericVTableSlots_Work()
    {
        var result = RunBuild("generics-vtable", [
            new SourceFile("core/box.shard", """
                data Box<T> {
                    T value
                }

                fun wrap<T>(T value) -> Box<T> {
                    return Box<T>::{ value = value }
                }

                interface Transformer {
                    fun apply<T>(T x) -> T
                }

                Identity:Transformer {
                    fun apply<T>(T x) -> T = x
                }
                """),
            new SourceFile("main.shard", """
                import std/system
                import core

                fun main(System sys) -> void {
                    use sys.console
                    val b = wrap<int>(99)
                    val Transformer t = Identity:Transformer()
                    val v = t.apply<int>(b.value)
                    Console.writeLine("{v}")
                }
                """)
        ]);

        Assert.Equal("99\n", RunExe(result));
        Assert.NotNull(result.LinkUnitSource);
        Assert.Contains("sh_vcall_", result.LinkUnitSource!);
    }

    [Fact]
    public void ModularBuild_CrossModuleCyclicGraph_MarksGlobalTypeInfoCyclic()
    {
        var result = RunBuild("cyclic-cross", [
            new SourceFile("nodes/node.shard", """
                interface Linkable {
                    fun tag() -> string
                }

                data Holder {
                    Linkable? child
                }
                """),
            new SourceFile("main.shard", """
                import std/system
                import nodes

                SelfLink:Linkable {
                    var Holder? back = null
                    fun tag() -> string = "ok"
                }

                fun main(System sys) -> void {
                    use sys.console
                    mut var s = SelfLink:Linkable()
                    val h = Holder::{ child = s }
                    s.back = h
                    val child = h.child
                    if (child is not null) {
                        Console.writeLine(child.tag())
                    }
                }
                """)
        ]);

        Assert.Equal("ok\n", RunExe(result));
        Assert.NotNull(result.LinkUnitSource);
        Assert.Contains("1u, sh_trace_", result.LinkUnitSource!);
    }
}
