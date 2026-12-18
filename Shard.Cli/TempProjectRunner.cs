using System.Diagnostics;
using System.Text;

namespace Shard.Cli;

/// <summary>
/// Compiles and executes generated C# in a temporary project directory.
/// </summary>
internal static class TempProjectRunner
{
    private const string ConsoleEncodingInitializerSource = """
        using System;
        using System.Runtime.CompilerServices;
        using System.Text;

        internal static class __ShardCliConsoleEncodingInitializer
        {
            [ModuleInitializer]
            internal static void Initialize()
            {
                try
                {
                    var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                    Console.OutputEncoding = utf8NoBom;
                    Console.InputEncoding = utf8NoBom;
                }
                catch
                {
                    // Ignore if the host environment disallows changing console encoding.
                }
            }
        }
        """;

    public static int Execute(string csCode, TextWriter stdout, TextWriter stderr)
    {
        string buildDir = Path.Combine(Path.GetTempPath(), "shard-cli-build", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(buildDir);
        try
        {
            string csprojPath = WriteTempProjectFiles(buildDir, csCode);
            return RunDotnetProject(csprojPath, stdout, stderr);
        }
        finally
        {
            if (Directory.Exists(buildDir))
                Directory.Delete(buildDir, recursive: true);
        }
    }

    private static string WriteTempProjectFiles(string buildDir, string csCode)
    {
        string csprojPath = Path.Combine(buildDir, "ShardApp.csproj");
        File.WriteAllText(Path.Combine(buildDir, "Program.cs"), csCode);
        File.WriteAllText(Path.Combine(buildDir, "ConsoleEncodingInitializer.cs"), ConsoleEncodingInitializerSource);
        File.WriteAllText(csprojPath, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net{Environment.Version.Major}.0</TargetFramework>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        return csprojPath;
    }

    private static int RunDotnetProject(string csprojPath, TextWriter stdout, TextWriter stderr)
    {
        bool redirect = !ReferenceEquals(stdout, Console.Out) || !ReferenceEquals(stderr, Console.Error);
        var psi = new ProcessStartInfo("dotnet", $"run --project \"{csprojPath}\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect,
            StandardOutputEncoding = redirect ? Encoding.UTF8 : null,
            StandardErrorEncoding = redirect ? Encoding.UTF8 : null
        };

        using var proc = Process.Start(psi);
        if (proc is null)
            return 1;

        if (redirect)
        {
            string outText = proc.StandardOutput.ReadToEnd();
            string errText = proc.StandardError.ReadToEnd();
            if (outText.Length > 0)
                stdout.Write(outText);
            if (errText.Length > 0)
                stderr.Write(errText);
        }

        proc.WaitForExit();
        return proc.ExitCode;
    }
}
