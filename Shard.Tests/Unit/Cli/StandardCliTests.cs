using Shard.Cli;

namespace Shard.Tests.Unit.Cli;

public sealed class StandardCliTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "shard-standard-cli-tests", Guid.NewGuid().ToString("N"));

    public StandardCliTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void BuildAndRunArtifact_ForwardsStdinAndReturnsCleanStdout()
    {
        string projDir = Path.Combine(_tempDir, "proj");
        string outDir = Path.Combine(_tempDir, "out");
        Directory.CreateDirectory(projDir);
        File.WriteAllText(Path.Combine(projDir, "main.shard"), """
            import stl/system

            fun main(System sys) -> void {
                use sys.console
                val name = Console.readLine()
                Console.writeLine("hi:{name}")
            }
            """);

        using var buildOut = new StringWriter();
        using var buildErr = new StringWriter();
        int buildExit = ShardCliRunner.Run(["build", projDir, "-o", outDir], buildOut, buildErr, _tempDir);

        Assert.Equal(0, buildExit);
        Assert.Equal(string.Empty, buildOut.ToString());
        Assert.Equal(string.Empty, buildErr.ToString());

        using var stdin = new StringReader("Shard\n");
        using var runOut = new StringWriter();
        using var runErr = new StringWriter();
        int runExit = ShardCliRunner.Run(["run", "--artifact", outDir], stdin, runOut, runErr, _tempDir);

        Assert.Equal(0, runExit);
        Assert.Equal("hi:Shard", runOut.ToString().TrimEnd('\r', '\n'));
        Assert.Equal(string.Empty, runErr.ToString());
    }

    [Fact]
    public void RunDirect_OnPanic_EmitsStandardizedPanicAndExitCode101()
    {
        string projDir = Path.Combine(_tempDir, "panic-proj");
        Directory.CreateDirectory(projDir);
        File.WriteAllText(Path.Combine(projDir, "main.shard"), """
            fun main() -> void {
                panic("kaboom")
            }
            """);

        using var runOut = new StringWriter();
        using var runErr = new StringWriter();
        int exitCode = ShardCliRunner.Run(["run", projDir], TextReader.Null, runOut, runErr, _tempDir);

        Assert.Equal(101, exitCode);
        Assert.Equal(string.Empty, runOut.ToString());
        Assert.Equal("panic: kaboom", runErr.ToString().TrimEnd('\r', '\n'));
    }

    [Fact]
    public void Build_LibraryWithoutMain_Succeeds_AndRunReturnsNoEntryError()
    {
        string projDir = Path.Combine(_tempDir, "lib-proj");
        string outDir = Path.Combine(_tempDir, "lib-out");
        Directory.CreateDirectory(projDir);
        File.WriteAllText(Path.Combine(projDir, "math.shard"), "fun add(int a, int b) -> int = a + b");

        using var buildOut = new StringWriter();
        using var buildErr = new StringWriter();
        int buildExit = ShardCliRunner.Run(["build", projDir, "-o", outDir], buildOut, buildErr, _tempDir);

        Assert.Equal(0, buildExit);
        Assert.Equal(string.Empty, buildOut.ToString());

        using var runOut = new StringWriter();
        using var runErr = new StringWriter();
        int runExit = ShardCliRunner.Run(["run", "--artifact", outDir], TextReader.Null, runOut, runErr, _tempDir);

        Assert.Equal(1, runExit);
        Assert.Contains("error[E_NO_ENTRY]:", runErr.ToString());
    }

    [Fact]
    public void Build_ParseError_And_NestedSemanticError_EmitStandardizedDiagnostics()
    {
        string parseDir = Path.Combine(_tempDir, "parse-err");
        Directory.CreateDirectory(parseDir);
        File.WriteAllText(Path.Combine(parseDir, "main.shard"), "fun main() -> void {\n    val x =\n}\n");

        using var parseOut = new StringWriter();
        using var parseErr = new StringWriter();
        int parseExit = ShardCliRunner.Run(["build", parseDir, "-o", Path.Combine(_tempDir, "o1")], parseOut, parseErr, _tempDir);

        Assert.Equal(1, parseExit);
        Assert.Contains("error[E_PARSE]: main.shard:3:1:", parseErr.ToString());

        string semDir = Path.Combine(_tempDir, "sem-err");
        Directory.CreateDirectory(Path.Combine(semDir, "sub"));
        File.WriteAllText(Path.Combine(semDir, "main.shard"), "import sub/broken\nfun main() -> void { runBroken() }");
        File.WriteAllText(Path.Combine(semDir, "sub", "broken.shard"), "fun runBroken() -> void {\n    missingFn()\n}");

        using var semOut = new StringWriter();
        using var semErr = new StringWriter();
        int semExit = ShardCliRunner.Run(["build", semDir, "-o", Path.Combine(_tempDir, "o2")], semOut, semErr, _tempDir);

        Assert.Equal(1, semExit);
        Assert.Contains("error[E_COMPILE]: sub/broken.shard:", semErr.ToString());
    }

    [Fact]
    public void Build_EmptyDir_And_InvalidArgs_ReturnStandardizedCodes()
    {
        string emptyDir = Path.Combine(_tempDir, "empty");
        Directory.CreateDirectory(emptyDir);

        using var out1 = new StringWriter();
        using var err1 = new StringWriter();
        Assert.Equal(1, ShardCliRunner.Run(["build", emptyDir], out1, err1, _tempDir));
        Assert.Contains("error[E_NO_SOURCES]:", err1.ToString());

        using var out2 = new StringWriter();
        using var err2 = new StringWriter();
        Assert.Equal(2, ShardCliRunner.Run(["build", "--unknown"], out2, err2, _tempDir));
        Assert.Contains("error[E_USAGE]:", err2.ToString());

        using var out3 = new StringWriter();
        using var err3 = new StringWriter();
        Assert.Equal(2, ShardCliRunner.Run(["run", emptyDir, "--artifact", emptyDir], out3, err3, _tempDir));
        Assert.Contains("error[E_USAGE]:", err3.ToString());
    }

    [Fact]
    public void Build_WithOutputDirInsideProject_IgnoresOutputDirAndSucceeds()
    {
        string projDir = Path.Combine(_tempDir, "self-out");
        string outDir = Path.Combine(projDir, "build");
        Directory.CreateDirectory(projDir);
        File.WriteAllText(Path.Combine(projDir, "main.shard"), "fun main() -> int = 7");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exitCode = ShardCliRunner.Run(["build", projDir], stdout, stderr, _tempDir);

        Assert.Equal(0, exitCode);
        Assert.True(File.Exists(Path.Combine(outDir, "shard-artifact.json")));
    }

    [Fact]
    public void BuildAndRunArtifact_WithCSharpBackend_Works_And_InvalidBackendReturnsUsageError()
    {
        string projDir = Path.Combine(_tempDir, "cs-proj");
        string outDir = Path.Combine(_tempDir, "cs-out");
        Directory.CreateDirectory(projDir);
        File.WriteAllText(Path.Combine(projDir, "main.shard"), """
            import stl/system

            fun main(System sys) -> void {
                use sys.console
                Console.writeLine("cs-ok")
            }
            """);

        using var buildOut = new StringWriter();
        using var buildErr = new StringWriter();
        Assert.Equal(0, ShardCliRunner.Run(["build", projDir, "--backend", "csharp", "-o", outDir], buildOut, buildErr, _tempDir));
        Assert.Contains("\"dotnet-csharp\"", File.ReadAllText(Path.Combine(outDir, "shard-artifact.json")));

        using var runOut = new StringWriter();
        using var runErr = new StringWriter();
        Assert.Equal(0, ShardCliRunner.Run(["run", "--artifact", outDir], TextReader.Null, runOut, runErr, _tempDir));
        Assert.Equal("cs-ok", runOut.ToString().TrimEnd('\r', '\n'));

        using var badOut = new StringWriter();
        using var badErr = new StringWriter();
        Assert.Equal(2, ShardCliRunner.Run(["build", projDir, "--backend", "wasm"], badOut, badErr, _tempDir));
        Assert.Contains("error[E_USAGE]:", badErr.ToString());

        using var badOut2 = new StringWriter();
        using var badErr2 = new StringWriter();
        Assert.Equal(2, ShardCliRunner.Run(["run", "--artifact", outDir, "--backend", "c"], badOut2, badErr2, _tempDir));
        Assert.Contains("error[E_USAGE]:", badErr2.ToString());
    }
}
