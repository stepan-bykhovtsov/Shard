using Shard.Cli;

namespace Shard.Tests.Unit.Cli;

public sealed class CliRunnerTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "shard-cli-tests", Guid.NewGuid().ToString("N"));

    public CliRunnerTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void Run_WithAstFlag_PrintsAstWithoutCompilingOrCreatingSourceBuildDir()
    {
        string shardFile = Path.Combine(_tempDir, "hello.shard");
        File.WriteAllText(shardFile, "fun main() -> void { val x = 1 }");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        int exitCode = ShardCliRunner.Run(["--ast", shardFile], stdout, stderr, _tempDir);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());
        Assert.Contains("CompilationUnit", stdout.ToString());
        Assert.Contains("Fun main()", stdout.ToString());
        Assert.False(Directory.Exists(Path.Combine(_tempDir, "build")));
    }

    [Fact]
    public void Run_WithMissingTarget_WritesErrorAndReturnsOne()
    {
        string missing = Path.Combine(_tempDir, "missing.shard");
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        int exitCode = ShardCliRunner.Run([missing], stdout, stderr, _tempDir);

        Assert.Equal(1, exitCode);
        Assert.Contains(missing, stderr.ToString());
    }

    [Fact]
    public void Run_WithSemanticError_WritesCompilationErrorAndReturnsOne()
    {
        string shardFile = Path.Combine(_tempDir, "bad.shard");
        File.WriteAllText(shardFile, "fun main() -> void { unknownFn() }");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        int exitCode = ShardCliRunner.Run([shardFile], stdout, stderr, _tempDir);

        Assert.Equal(1, exitCode);
        Assert.NotEqual(string.Empty, stderr.ToString());
    }

    [Fact]
    public void Run_CompilesAndExecutesValidProgram_WithoutPollutingWorkingDirectory()
    {
        string shardFile = Path.Combine(_tempDir, "ok.shard");
        File.WriteAllText(shardFile, """
            fun main() -> void {
                val x = 2 + 3
            }
            """);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        int exitCode = ShardCliRunner.Run([shardFile], stdout, stderr, _tempDir);

        Assert.Equal(0, exitCode);
        Assert.Contains("--- Сгенерированный C ---", stdout.ToString());
        Assert.Contains("int main(", stdout.ToString());
        Assert.False(Directory.Exists(Path.Combine(_tempDir, "build")));
    }

    [Fact]
    public void Run_WithCSharpBackendFlag_PrintsGeneratedCSharpAndExecutes()
    {
        string shardFile = Path.Combine(_tempDir, "ok_cs.shard");
        File.WriteAllText(shardFile, """
            fun main() -> void {
                val x = 2 + 3
            }
            """);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        int exitCode = ShardCliRunner.Run(["--backend", "csharp", shardFile], stdout, stderr, _tempDir);

        Assert.Equal(0, exitCode);
        Assert.Contains("--- Сгенерированный C# ---", stdout.ToString());
        Assert.Contains("public static void main()", stdout.ToString());
        Assert.False(Directory.Exists(Path.Combine(_tempDir, "build")));
    }

    [Fact]
    public void Run_ProjectDirectoryWithNamespacesAndImports_CompilesAndExecutes()
    {
        Directory.CreateDirectory(Path.Combine(_tempDir, "app"));
        Directory.CreateDirectory(Path.Combine(_tempDir, "models"));

        File.WriteAllText(Path.Combine(_tempDir, "app", "greeter.shard"), """
            import models/user

            fun greet(User u) -> string = "Hi " + u.name
            """);

        File.WriteAllText(Path.Combine(_tempDir, "models", "user.shard"), """
            data User {
                string name
            }
            """);

        string mainFile = Path.Combine(_tempDir, "main.shard");
        File.WriteAllText(mainFile, """
            import std/system/*
            import app/greeter
            import models/user as m

            fun main(System sys) -> void {
                use sys.console
                val u = m#User::{ name = "Shard" }
                Console.writeLine(greet(u))
            }
            """);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        int exitCode = ShardCliRunner.Run([mainFile], stdout, stderr, _tempDir);

        Assert.Equal("", stderr.ToString());
        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());
        Assert.Contains("Hi Shard", stdout.ToString());
    }

    [Fact]
    public void Run_WithReleaseFlag_EmitsReleaseDefineAndExecutes()
    {
        string shardFile = Path.Combine(_tempDir, "ok_release.shard");
        File.WriteAllText(shardFile, """
            fun main() -> int {
                val x = 2 + 3
                return x - 5
            }
            """);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        int exitCode = ShardCliRunner.Run(["--release", shardFile], stdout, stderr, _tempDir);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());
        Assert.Contains("#define SHARD_BUILD_RELEASE 1", stdout.ToString());
    }

    [Fact]
    public void Run_WithHelpFlag_IncludesReleaseOption()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        int exitCode = ShardCliRunner.Run(["--help"], stdout, stderr, _tempDir);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());
        Assert.Contains("--release", stdout.ToString());
    }
}
