using Shard.Build.Manifest;
using Shard.Build.Toolchain;
using Shard.Cli;

namespace Shard.Tests.Integration;

public sealed class BuildSystemTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "shard-build-system-tests", Guid.NewGuid().ToString("N"));

    public BuildSystemTests()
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

    private (int ExitCode, string StdOut, string StdErr) RunCli(string[] args, string? workingDir = null)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int code = ShardCliRunner.Run(args, TextReader.Null, stdout, stderr, workingDir ?? _tempDir);
        return (code, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public void ShardNew_And_BuildRunClean()
    {
        string projDir = Path.Combine(_tempDir, "myapp");

        var (newEc, _, newErr) = RunCli(["new", projDir, "--app"]);
        Assert.True(newEc == 0, newErr);
        Assert.True(File.Exists(Path.Combine(projDir, "shard.toml")));
        Assert.True(File.Exists(Path.Combine(projDir, ".gitignore")));
        Assert.Contains(".shard/", File.ReadAllText(Path.Combine(projDir, ".gitignore")));
        Assert.True(File.Exists(Path.Combine(projDir, "src", "main.shard")));

        var (chkEc, _, chkErr) = RunCli(["check", projDir]);
        Assert.True(chkEc == 0, chkErr);
        Assert.False(Directory.Exists(Path.Combine(projDir, ".shard")));

        var (bldEc, _, bldErr) = RunCli(["build", projDir]);
        Assert.True(bldEc == 0, bldErr);
        Assert.True(Directory.Exists(Path.Combine(projDir, ".shard", "cache")));
        Assert.True(Directory.Exists(Path.Combine(projDir, ".shard", "out", "debug")));

        var (runEc, runOut, runErr) = RunCli(["run", projDir, "--", "arg1", "arg2"]);
        Assert.True(runEc == 0, runErr);
        Assert.Equal("Hello, Shard!", runOut.TrimEnd('\r', '\n'));

        var (clnEc, _, clnErr) = RunCli(["clean", projDir]);
        Assert.True(clnEc == 0, clnErr);
        Assert.False(Directory.Exists(Path.Combine(projDir, ".shard")));
    }

    [Fact]
    public void Workspace_With_PathDependency()
    {
        string wsDir = Path.Combine(_tempDir, "ws");
        string libDir = Path.Combine(wsDir, "libs", "math_ext");
        string appDir = Path.Combine(wsDir, "services", "app");
        Directory.CreateDirectory(Path.Combine(libDir, "src"));
        Directory.CreateDirectory(Path.Combine(appDir, "src"));

        File.WriteAllText(Path.Combine(wsDir, "shard.toml"), """
            [workspace]
            members = [
                "libs/*",
                "services/*"
            ]
            """);

        File.WriteAllText(Path.Combine(libDir, "shard.toml"), """
            [package]
            name = "math_ext"
            version = "0.1.0"
            kind = "lib"
            """);
        File.WriteAllText(Path.Combine(libDir, "src", "lib.shard"), """
            fun triple(int x) -> int = x * 3
            """);
        File.WriteAllText(Path.Combine(libDir, "src", "lib.tests.shard"), """
            import std/testing
            use Expect

            test "triple works" {
                expect(triple(4)).toBe(12)
            }
            """);

        File.WriteAllText(Path.Combine(appDir, "shard.toml"), """
            [package]
            name = "app"
            version = "0.1.0"
            kind = "app"

            [dependencies]
            math_ext = { path = "../../libs/math_ext" }
            """);
        File.WriteAllText(Path.Combine(appDir, "src", "main.shard"), """
            import std/system
            import math_ext

            fun main(System sys) -> void {
                use sys.console
                Console.writeLine("{triple(7)}")
            }
            """);

        var (bldEc, _, bldErr) = RunCli(["build", wsDir]);
        Assert.True(bldEc == 0, bldErr);

        var (runEc, runOut, runErr) = RunCli(["run", wsDir, "-p", "app"]);
        Assert.True(runEc == 0, runErr);
        Assert.Equal("21", runOut.TrimEnd('\r', '\n'));

        var (tstEc, _, tstErr) = RunCli(["test", wsDir, "-p", "math_ext"]);
        Assert.True(tstEc == 0, tstErr);
    }

    [Fact]
    public void Pack_And_Consume_PrebuiltPackage()
    {
        string libDir = Path.Combine(_tempDir, "libs", "greeter");
        string pkgDir = Path.Combine(_tempDir, "prebuilt", "greeter");
        string appDir = Path.Combine(_tempDir, "consumer");
        Directory.CreateDirectory(Path.Combine(libDir, "src"));
        Directory.CreateDirectory(Path.Combine(appDir, "src"));

        File.WriteAllText(Path.Combine(libDir, "shard.toml"), """
            [package]
            name = "greeter"
            version = "0.1.0"
            kind = "lib"
            """);
        File.WriteAllText(Path.Combine(libDir, "src", "lib.shard"), """
            data Greeting {
                string text
            }

            fun makeGreeting(string who) -> Greeting {
                return Greeting::{ text = "hi {who}" }
            }

            fun identity<T>(T value) -> T {
                return value
            }
            """);

        var (packEc, _, packErr) = RunCli(["pack", libDir, "--release", "-o", pkgDir]);
        Assert.True(packEc == 0, packErr);
        Assert.True(File.Exists(Path.Combine(pkgDir, "shard-pkg.toml")));
        Assert.True(File.Exists(Path.Combine(pkgDir, "release", "greeter.a")));
        Assert.True(File.Exists(Path.Combine(pkgDir, "release", "greeter.smeta")));

        // Delete source directory to prove consumer relies ONLY on prebuilt .a + .smeta!
        Directory.Delete(libDir, recursive: true);
        Assert.False(Directory.Exists(libDir));

        File.WriteAllText(Path.Combine(appDir, "shard.toml"), $$"""
            [package]
            name = "consumer"
            version = "0.1.0"
            kind = "app"

            [dependencies]
            greeter = { prebuilt = "{{pkgDir.Replace("\\", "/")}}" }
            """);
        File.WriteAllText(Path.Combine(appDir, "src", "main.shard"), """
            import std/system
            import greeter

            fun main(System sys) -> void {
                use sys.console
                val g = makeGreeting("Shard")
                val echoed = identity<string>(g.text)
                Console.writeLine(echoed)
            }
            """);

        var (bldEc, _, bldErr) = RunCli(["build", appDir, "--release"]);
        Assert.True(bldEc == 0, bldErr);

        var (runEc, runOut, runErr) = RunCli(["run", appDir, "--release"]);
        Assert.True(runEc == 0, runErr);
        Assert.Equal("hi Shard", runOut.TrimEnd('\r', '\n'));
    }

    [Fact]
    public void Prebuilt_IncompatibleProfileOrAbi_ReturnsClearError()
    {
        string libDir = Path.Combine(_tempDir, "inc-lib");
        string pkgDir = Path.Combine(_tempDir, "inc-pkg");
        string appDir = Path.Combine(_tempDir, "inc-app");
        Directory.CreateDirectory(Path.Combine(libDir, "src"));
        Directory.CreateDirectory(Path.Combine(appDir, "src"));

        File.WriteAllText(Path.Combine(libDir, "shard.toml"), """
            [package]
            name = "mylib"
            version = "0.1.0"
            kind = "lib"
            """);
        File.WriteAllText(Path.Combine(libDir, "src", "lib.shard"), "fun one() -> int = 1");

        var (packEc, _, packErr) = RunCli(["pack", libDir, "--release", "-o", pkgDir]);
        Assert.True(packEc == 0, packErr);

        File.WriteAllText(Path.Combine(appDir, "shard.toml"), $$"""
            [package]
            name = "myapp"
            version = "0.1.0"
            kind = "app"

            [dependencies]
            mylib = { prebuilt = "{{pkgDir.Replace("\\", "/")}}" }
            """);
        File.WriteAllText(Path.Combine(appDir, "src", "main.shard"), """
            import std/system
            import mylib

            fun main(System sys) -> void {
                use sys.console
                Console.writeLine("{one()}")
            }
            """);

        // Debug app against release-only prebuilt package must report E_PREBUILT_INCOMPATIBLE.
        var (bldEc, _, bldErr) = RunCli(["build", appDir]);
        Assert.Equal(1, bldEc);
        Assert.Contains("error[E_PREBUILT_INCOMPATIBLE]:", bldErr);
    }

    [Fact]
    public void RuntimeCache_ReusedAcrossBuilds()
    {
        string projDir = Path.Combine(_tempDir, "rt-cache-app");
        var (newEc, _, newErr) = RunCli(["new", projDir, "--app"]);
        Assert.True(newEc == 0, newErr);

        var (b1Ec, _, b1Err) = RunCli(["build", projDir]);
        Assert.True(b1Ec == 0, b1Err);

        string cacheRoot = Path.Combine(projDir, ".shard", "cache");
        string rtArchive = Directory.GetFiles(cacheRoot, "rt-*.a", SearchOption.AllDirectories).Single();
        DateTime firstWrite = File.GetLastWriteTimeUtc(rtArchive);

        Thread.Sleep(50);
        var (b2Ec, _, b2Err) = RunCli(["build", projDir]);
        Assert.True(b2Ec == 0, b2Err);

        DateTime secondWrite = File.GetLastWriteTimeUtc(rtArchive);
        Assert.Equal(firstWrite, secondWrite);
    }

    [Fact]
    public void ReleaseProfile_GcSectionsAndStrip()
    {
        Assert.True(CToolchainDetector.TryDetect(null, out var tc, out var err), err);
        var compileFlags = CToolchainDetector.BuildCompileFlags(tc!, ProfileConfig.DefaultRelease, BuildProfileKind.Release, isNativeExternal: false);
        Assert.Contains("-O2", compileFlags);
        Assert.Contains("-DNDEBUG", compileFlags);
        Assert.Contains("-DSHARD_BUILD_RELEASE=1", compileFlags);
        Assert.Contains("-ffunction-sections", compileFlags);
        Assert.Contains("-fdata-sections", compileFlags);

        var linkFlags = CToolchainDetector.BuildLinkFlags(tc!, ProfileConfig.DefaultRelease, BuildProfileKind.Release, []);
        Assert.Contains("-Wl,--gc-sections", linkFlags);
        Assert.Contains("-s", linkFlags);

        string projDir = Path.Combine(_tempDir, "rel-app");
        var (newEc, _, newErr) = RunCli(["new", projDir, "--app"]);
        Assert.True(newEc == 0, newErr);
        var (bldEc, _, bldErr) = RunCli(["build", projDir, "--release"]);
        Assert.True(bldEc == 0, bldErr);
        Assert.True(Directory.Exists(Path.Combine(projDir, ".shard", "out", "release")));
    }

    [Fact]
    public void NamespaceCollision_And_CycleDetection()
    {
        // Collision with reserved `std`
        string stdColDir = Path.Combine(_tempDir, "col-std");
        Directory.CreateDirectory(Path.Combine(stdColDir, "src"));
        File.WriteAllText(Path.Combine(stdColDir, "shard.toml"), """
            [package]
            name = "colstd"
            version = "0.1.0"
            kind = "app"

            [dependencies]
            std = { path = "../other" }
            """);
        var (ec1, _, err1) = RunCli(["build", stdColDir]);
        Assert.Equal(1, ec1);
        Assert.Contains("error[E_BUILD_NS_COLLISION]:", err1);

        // Collision with top-level source directory
        string dirColDir = Path.Combine(_tempDir, "col-dir");
        Directory.CreateDirectory(Path.Combine(dirColDir, "src", "utils"));
        File.WriteAllText(Path.Combine(dirColDir, "shard.toml"), """
            [package]
            name = "coldir"
            version = "0.1.0"
            kind = "app"

            [dependencies]
            utils = { path = "../other" }
            """);
        var (ec2, _, err2) = RunCli(["build", dirColDir]);
        Assert.Equal(1, ec2);
        Assert.Contains("error[E_BUILD_NS_COLLISION]:", err2);

        // Cycle detection: A -> B -> A
        string cycDir = Path.Combine(_tempDir, "cycle");
        string pkgA = Path.Combine(cycDir, "a");
        string pkgB = Path.Combine(cycDir, "b");
        Directory.CreateDirectory(Path.Combine(pkgA, "src"));
        Directory.CreateDirectory(Path.Combine(pkgB, "src"));
        File.WriteAllText(Path.Combine(pkgA, "shard.toml"), """
            [package]
            name = "a"
            kind = "lib"

            [dependencies]
            b = { path = "../b" }
            """);
        File.WriteAllText(Path.Combine(pkgB, "shard.toml"), """
            [package]
            name = "b"
            kind = "lib"

            [dependencies]
            a = { path = "../a" }
            """);
        var (ec3, _, err3) = RunCli(["build", pkgA]);
        Assert.Equal(1, ec3);
        Assert.Contains("error[E_BUILD_CYCLE]:", err3);
    }

    [Fact]
    public void ZeroConfig_BackwardCompatibility()
    {
        string projDir = Path.Combine(_tempDir, "zero-cfg");
        string outDir = Path.Combine(_tempDir, "zero-out");
        Directory.CreateDirectory(projDir);
        File.WriteAllText(Path.Combine(projDir, "main.shard"), """
            import std/system

            fun main(System sys) -> void {
                use sys.console
                Console.writeLine("zero-ok")
            }
            """);

        var (bldEc, _, bldErr) = RunCli(["build", projDir, "-o", outDir]);
        Assert.True(bldEc == 0, bldErr);
        Assert.True(File.Exists(Path.Combine(outDir, "shard-artifact.json")));

        var (runEc, runOut, runErr) = RunCli(["run", "--artifact", outDir]);
        Assert.True(runEc == 0, runErr);
        Assert.Equal("zero-ok", runOut.TrimEnd('\r', '\n'));
    }

    [Fact]
    public void ShardHome_PrebuildStd_ReusedAcrossSeparateProjects()
    {
        string shardHome = Path.Combine(_tempDir, "shard-home");
        string? prevHome = Environment.GetEnvironmentVariable("SHARD_HOME");
        try
        {
            // Missing SHARD_HOME gives a clear usage error.
            Environment.SetEnvironmentVariable("SHARD_HOME", null);
            var (failEc, _, failErr) = RunCli(["prebuild-std"]);
            Assert.Equal(1, failEc);
            Assert.Contains("SHARD_HOME", failErr);

            // Warm std + libshard_rt.a into SHARD_HOME for debug profile.
            Environment.SetEnvironmentVariable("SHARD_HOME", shardHome);
            var (preEc, _, preErr) = RunCli(["prebuild-std"]);
            Assert.True(preEc == 0, preErr);

            string sharedCache = Path.Combine(shardHome, "cache");
            string rtArchive = Directory.GetFiles(sharedCache, "rt-*.a", SearchOption.AllDirectories).Single();
            string stdArchive = Directory.GetFiles(sharedCache, "std-*.a", SearchOption.AllDirectories).Single();
            string stdSmeta = Directory.GetFiles(sharedCache, "std-*.smeta", SearchOption.AllDirectories).Single();
            DateTime rtWrite = File.GetLastWriteTimeUtc(rtArchive);
            DateTime stdWrite = File.GetLastWriteTimeUtc(stdArchive);
            DateTime smetaWrite = File.GetLastWriteTimeUtc(stdSmeta);

            Thread.Sleep(50);

            // Two independent projects reuse the exact same rt/std archives from SHARD_HOME.
            string appA = Path.Combine(_tempDir, "home-app-a");
            string appB = Path.Combine(_tempDir, "home-app-b");
            Assert.Equal(0, RunCli(["new", appA, "--app"]).ExitCode);
            Assert.Equal(0, RunCli(["new", appB, "--app"]).ExitCode);

            var (bAEc, _, bAErr) = RunCli(["build", appA]);
            Assert.True(bAEc == 0, bAErr);
            var (bBEc, _, bBErr) = RunCli(["build", appB]);
            Assert.True(bBEc == 0, bBErr);

            Assert.Equal(rtWrite, File.GetLastWriteTimeUtc(rtArchive));
            Assert.Equal(stdWrite, File.GetLastWriteTimeUtc(stdArchive));
            Assert.Equal(smetaWrite, File.GetLastWriteTimeUtc(stdSmeta));

            // Neither project duplicates rt-*.a or std-*.a in its own .shard/ directory.
            Assert.Empty(Directory.GetFiles(Path.Combine(appA, ".shard"), "std-*.a", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(Path.Combine(appB, ".shard"), "std-*.a", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(Path.Combine(appA, ".shard"), "rt-*.a", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(Path.Combine(appB, ".shard"), "rt-*.a", SearchOption.AllDirectories));
        }
        finally
        {
            Environment.SetEnvironmentVariable("SHARD_HOME", prevHome);
        }
    }
}
