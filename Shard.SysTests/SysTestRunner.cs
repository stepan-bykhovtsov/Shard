using System.Diagnostics;

namespace Shard.SysTests;

public sealed record SysTestOptions(
    string Compiler,
    IReadOnlyList<string> CompilerArgs,
    string TestsDir,
    string? Filter,
    TimeSpan DefaultTimeout,
    RunMode RunMode,
    int Jobs,
    bool KeepArtifacts,
    bool Verbose);

/// <summary>
/// Orchestrates execution of discovered system tests against any compiler supporting the standard CLI contract.
/// </summary>
public sealed class SysTestRunner(ProcessExecutor executor, SysTestOptions options)
{
    public async Task<IReadOnlyList<TestResult>> RunAllAsync(IReadOnlyList<TestCase> tests, TextWriter output)
    {
        var totalSw = Stopwatch.StartNew();
        var results = new TestResult[tests.Count];
        var outputLock = new object();
        int maxJobs = Math.Max(1, options.Jobs);

        if (maxJobs == 1 || tests.Count <= 1)
        {
            for (int i = 0; i < tests.Count; i++)
            {
                var result = await RunOneAsync(tests[i]).ConfigureAwait(false);
                results[i] = result;
                PrintResult(result, output);
            }
        }
        else
        {
            var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = maxJobs };
            await Parallel.ForEachAsync(Enumerable.Range(0, tests.Count), parallelOptions, async (index, _) =>
            {
                var result = await RunOneAsync(tests[index]).ConfigureAwait(false);
                results[index] = result;
                lock (outputLock)
                    PrintResult(result, output);
            }).ConfigureAwait(false);
        }

        totalSw.Stop();
        int passed = results.Count(r => r.Passed);
        int failed = results.Length - passed;
        output.WriteLine();
        output.WriteLine($"System tests summary: {passed} passed, {failed} failed, {results.Length} total ({totalSw.Elapsed.TotalSeconds:F1} s)");
        return results;
    }

    private async Task<TestResult> RunOneAsync(TestCase test)
    {
        var sw = Stopwatch.StartNew();
        TimeSpan timeout = test.TimeoutSeconds is { } sec
            ? TimeSpan.FromSeconds(sec)
            : options.DefaultTimeout;

        string artifactDir = Path.Combine(
            Path.GetTempPath(),
            "shard-sys-tests",
            Guid.NewGuid().ToString("N"));

        try
        {
            List<string> failures = await ExecuteTestAsync(test, artifactDir, timeout).ConfigureAwait(false);
            sw.Stop();
            return new TestResult(test, failures.Count == 0, sw.Elapsed, failures);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new TestResult(test, false, sw.Elapsed, [$"Runner error: {ex.Message}"]);
        }
        finally
        {
            if (!options.KeepArtifacts)
                TryDeleteDirectory(artifactDir);
        }
    }

    private async Task<List<string>> ExecuteTestAsync(TestCase test, string artifactDir, TimeSpan timeout)
    {
        var buildResult = await executor.BuildAsync(test.ProjectDir, artifactDir, timeout).ConfigureAwait(false);
        var buildFailures = ExpectationMatcher.MatchBuildOnly(test, buildResult);

        if (buildFailures.Count > 0 || test.Outcome is ExpectedOutcome.CompileFail or ExpectedOutcome.CompilePass)
            return buildFailures;

        var runResult = options.RunMode == RunMode.Direct
            ? await executor.RunDirectAsync(test.ProjectDir, test.Stdin, timeout).ConfigureAwait(false)
            : await executor.RunArtifactAsync(artifactDir, test.Stdin, timeout).ConfigureAwait(false);

        return ExpectationMatcher.MatchRun(test, runResult);
    }

    private void PrintResult(TestResult result, TextWriter output)
    {
        string status = result.Passed ? "PASS" : "FAIL";
        string suffix = options.Verbose || !result.Passed
            ? $" ({result.Duration.TotalMilliseconds:F0} ms)"
            : string.Empty;
        output.WriteLine($"[{status}] {result.TestCase.Id}{suffix}");

        if (!result.Passed)
        {
            foreach (string failure in result.Failures)
                output.WriteLine($"  - {failure.Replace("\n", "\n    ")}");
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
