using System.Text;

namespace Shard.SysTests;

internal static class Program
{
    private const int ExitOk = 0;
    private const int ExitFailure = 1;
    private const int ExitUsage = 2;

    public static async Task<int> Main(string[] args)
    {
        TryConfigureUtf8Console();

        if (args.Any(a => a is "--help" or "-h"))
        {
            PrintUsage(Console.Out);
            return ExitOk;
        }

        if (!TryParseOptions(args, out var options, out string? error))
        {
            Console.Error.WriteLine($"error: {error}");
            PrintUsage(Console.Error);
            return ExitUsage;
        }

        IReadOnlyList<TestCase> tests;
        try
        {
            tests = TestDiscovery.Discover(options.TestsDir, options.Filter);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return ExitFailure;
        }

        if (tests.Count == 0)
        {
            Console.Error.WriteLine($"error: No system tests found under '{options.TestsDir}'"
                + (options.Filter is not null ? $" matching filter '{options.Filter}'." : "."));
            return ExitFailure;
        }

        Console.WriteLine($"Running {tests.Count} system test(s) using '{options.Compiler}'"
            + (options.CompilerArgs.Count > 0 ? $" {string.Join(' ', options.CompilerArgs)}" : string.Empty)
            + $" (run mode: {options.RunMode.ToString().ToLowerInvariant()}, jobs: {options.Jobs})");
        Console.WriteLine();

        var executor = new ProcessExecutor(options.Compiler, options.CompilerArgs);
        var runner = new SysTestRunner(executor, options);
        var results = await runner.RunAllAsync(tests, Console.Out).ConfigureAwait(false);
        return results.All(r => r.Passed) ? ExitOk : ExitFailure;
    }

    private static bool TryParseOptions(string[] args, out SysTestOptions options, out string? error)
    {
        string? envCompiler = Environment.GetEnvironmentVariable("SHARD_COMPILER");
        string? envArgs = Environment.GetEnvironmentVariable("SHARD_COMPILER_ARGS");

        string compiler = string.IsNullOrWhiteSpace(envCompiler) ? "shard" : envCompiler;
        var compilerArgs = string.IsNullOrWhiteSpace(envArgs)
            ? new List<string>()
            : envArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        string? testsDir = null;
        string? filter = null;
        int timeoutSeconds = 60;
        RunMode runMode = RunMode.Artifact;
        int jobs = Math.Clamp(Environment.ProcessorCount, 1, 8);
        bool keepArtifacts = false;
        bool verbose = false;
        error = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "--compiler":
                    if (!TryTakeValue(args, ref i, arg, out string? c, out error)) { options = default!; return false; }
                    compiler = c!;
                    break;
                case "--compiler-arg":
                    if (!TryTakeValue(args, ref i, arg, out string? ca, out error)) { options = default!; return false; }
                    compilerArgs.Add(ca!);
                    break;
                case "--tests":
                    if (!TryTakeValue(args, ref i, arg, out testsDir, out error)) { options = default!; return false; }
                    break;
                case "--filter":
                    if (!TryTakeValue(args, ref i, arg, out filter, out error)) { options = default!; return false; }
                    break;
                case "--timeout":
                    if (!TryTakeValue(args, ref i, arg, out string? timeoutRaw, out error)) { options = default!; return false; }
                    if (!int.TryParse(timeoutRaw, out timeoutSeconds) || timeoutSeconds <= 0)
                    {
                        error = $"Invalid --timeout value '{timeoutRaw}'. Expected a positive integer (seconds).";
                        options = default!;
                        return false;
                    }
                    break;
                case "--run-mode":
                    if (!TryTakeValue(args, ref i, arg, out string? modeRaw, out error)) { options = default!; return false; }
                    if (string.Equals(modeRaw, "artifact", StringComparison.OrdinalIgnoreCase))
                        runMode = RunMode.Artifact;
                    else if (string.Equals(modeRaw, "direct", StringComparison.OrdinalIgnoreCase))
                        runMode = RunMode.Direct;
                    else
                    {
                        error = $"Invalid --run-mode value '{modeRaw}'. Expected 'artifact' or 'direct'.";
                        options = default!;
                        return false;
                    }
                    break;
                case "--jobs":
                case "-j":
                    if (!TryTakeValue(args, ref i, arg, out string? jobsRaw, out error)) { options = default!; return false; }
                    if (!int.TryParse(jobsRaw, out jobs) || jobs <= 0)
                    {
                        error = $"Invalid {arg} value '{jobsRaw}'. Expected a positive integer.";
                        options = default!;
                        return false;
                    }
                    break;
                case "--keep-artifacts":
                    keepArtifacts = true;
                    break;
                case "--verbose":
                    verbose = true;
                    break;
                default:
                    error = $"Unknown option '{arg}'.";
                    options = default!;
                    return false;
            }
        }

        string resolvedTestsDir = testsDir is not null
            ? Path.GetFullPath(testsDir)
            : ResolveDefaultTestsDir();

        options = new SysTestOptions(
            Compiler: compiler,
            CompilerArgs: compilerArgs,
            TestsDir: resolvedTestsDir,
            Filter: filter,
            DefaultTimeout: TimeSpan.FromSeconds(timeoutSeconds),
            RunMode: runMode,
            Jobs: jobs,
            KeepArtifacts: keepArtifacts,
            Verbose: verbose);
        return true;
    }

    private static bool TryTakeValue(string[] args, ref int index, string option, out string? value, out string? error)
    {
        if (index + 1 >= args.Length)
        {
            value = null;
            error = $"Option '{option}' requires a value.";
            return false;
        }

        value = args[++index];
        error = null;
        return true;
    }

    private static string ResolveDefaultTestsDir()
    {
        string cwdCandidate = Path.Combine(Directory.GetCurrentDirectory(), "sys_tests");
        if (Directory.Exists(cwdCandidate))
            return cwdCandidate;

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "sys_tests");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        return Path.GetFullPath("sys_tests");
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: Shard.SysTests [options]");
        writer.WriteLine("  --compiler <cmd>       Compiler executable (env: SHARD_COMPILER, default: shard)");
        writer.WriteLine("  --compiler-arg <arg>   Extra leading argument for compiler (repeatable; env: SHARD_COMPILER_ARGS)");
        writer.WriteLine("  --tests <dir>          Root directory of system tests (default: ./sys_tests)");
        writer.WriteLine("  --filter <substring>   Run only tests whose id contains <substring>");
        writer.WriteLine("  --timeout <seconds>    Default per-step timeout in seconds (default: 60)");
        writer.WriteLine("  --run-mode <mode>      'artifact' (build then run --artifact) or 'direct' (build then run <dir>)");
        writer.WriteLine("  -j, --jobs <count>     Max parallel tests (default: min(CPU cores, 8))");
        writer.WriteLine("  --keep-artifacts       Keep temporary build artifact directories");
        writer.WriteLine("  --verbose              Print execution duration for passing tests");
    }

    private static void TryConfigureUtf8Console()
    {
        try
        {
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            Console.OutputEncoding = utf8NoBom;
            Console.InputEncoding = utf8NoBom;
        }
        catch
        {
            // Ignore when the host environment disallows changing console encoding.
        }
    }
}
