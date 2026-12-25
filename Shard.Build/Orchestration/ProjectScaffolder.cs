using System.Text;
using Shard.Build.Manifest;

namespace Shard.Build.Orchestration;

public enum ScaffoldKind
{
    App,
    Lib,
    Workspace
}

/// <summary>
/// Implements <c>shard new</c> project/workspace scaffolding and <c>shard clean</c> cache removal.
/// </summary>
public static class ProjectScaffolder
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static (bool Ok, IReadOnlyList<BuildDiagnostic> Diagnostics) CreateNew(
        string targetPath,
        ScaffoldKind kind)
    {
        string fullDir = Path.GetFullPath(targetPath);
        string name = Path.GetFileName(fullDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(name))
            return (false, [new BuildDiagnostic("E_USAGE", targetPath, "Invalid project name.")]);

        if (Directory.Exists(fullDir) && Directory.EnumerateFileSystemEntries(fullDir).Any())
            return (false, [new BuildDiagnostic(ManifestLoader.ErrorIo, fullDir, $"Directory '{fullDir}' already exists and is not empty.")]);

        Directory.CreateDirectory(fullDir);
        File.WriteAllText(Path.Combine(fullDir, ".gitignore"), ".shard/\n", Utf8NoBom);

        switch (kind)
        {
            case ScaffoldKind.Workspace:
                File.WriteAllText(Path.Combine(fullDir, "shard.toml"), """
                    [workspace]
                    members = [
                        "libs/*",
                        "services/*"
                    ]
                    """, Utf8NoBom);
                Directory.CreateDirectory(Path.Combine(fullDir, "libs"));
                Directory.CreateDirectory(Path.Combine(fullDir, "services"));
                break;

            case ScaffoldKind.Lib:
                File.WriteAllText(Path.Combine(fullDir, "shard.toml"), $"""
                    [package]
                    name = "{name}"
                    version = "0.1.0"
                    kind = "lib"
                    src = "src"
                    """, Utf8NoBom);
                Directory.CreateDirectory(Path.Combine(fullDir, "src"));
                File.WriteAllText(Path.Combine(fullDir, "src", "lib.shard"), """
                    fun add(int a, int b) -> int = a + b
                    """, Utf8NoBom);
                File.WriteAllText(Path.Combine(fullDir, "src", "lib.tests.shard"), """
                    import std/testing
                    use Expect

                    test "add works" {
                        expect(add(2, 3)).toBe(5)
                    }
                    """, Utf8NoBom);
                break;

            default:
                File.WriteAllText(Path.Combine(fullDir, "shard.toml"), $"""
                    [package]
                    name = "{name}"
                    version = "0.1.0"
                    kind = "app"
                    src = "src"
                    """, Utf8NoBom);
                Directory.CreateDirectory(Path.Combine(fullDir, "src"));
                File.WriteAllText(Path.Combine(fullDir, "src", "main.shard"), """
                    import std/system

                    fun main(System sys) -> void {
                        use sys.console
                        Console.writeLine("Hello, Shard!")
                    }
                    """, Utf8NoBom);
                break;
        }

        return (true, []);
    }

    public static (bool Ok, IReadOnlyList<BuildDiagnostic> Diagnostics) Clean(string targetPath)
    {
        try
        {
            var manifest = ManifestLoader.LoadOrCreateVirtual(targetPath);
            string shardDir = Path.Combine(manifest.RootDir, ".shard");
            if (Directory.Exists(shardDir))
                Directory.Delete(shardDir, recursive: true);
            return (true, []);
        }
        catch (BuildManifestException ex)
        {
            return (false, [ex.ToDiagnostic()]);
        }
        catch (Exception ex)
        {
            return (false, [new BuildDiagnostic(ManifestLoader.ErrorIo, targetPath, ex.Message)]);
        }
    }
}
