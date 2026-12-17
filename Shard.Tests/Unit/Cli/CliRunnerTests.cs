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
        Assert.Contains("public static void main()", stdout.ToString());
        Assert.False(Directory.Exists(Path.Combine(_tempDir, "build")));
    }
}
