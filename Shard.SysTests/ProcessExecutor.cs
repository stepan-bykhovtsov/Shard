using System.Diagnostics;
using System.Text;

namespace Shard.SysTests;

/// <summary>
/// Executes an external Shard compiler command implementing the standard <c>build</c>/<c>run</c> CLI contract.
/// </summary>
public sealed class ProcessExecutor(string compilerExecutable, IReadOnlyList<string> compilerBaseArgs)
{
    public Task<ProcessResult> BuildAsync(string projectDir, string outputDir, TimeSpan timeout) =>
        ExecuteAsync(["build", projectDir, "-o", outputDir], stdin: string.Empty, timeout);

    public Task<ProcessResult> RunArtifactAsync(string artifactDir, string stdin, TimeSpan timeout) =>
        ExecuteAsync(["run", "--artifact", artifactDir], stdin, timeout);

    public Task<ProcessResult> RunDirectAsync(string projectDir, string stdin, TimeSpan timeout) =>
        ExecuteAsync(["run", projectDir], stdin, timeout);

    private async Task<ProcessResult> ExecuteAsync(IReadOnlyList<string> commandArgs, string stdin, TimeSpan timeout)
    {
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var psi = new ProcessStartInfo(compilerExecutable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8NoBom,
            StandardOutputEncoding = utf8NoBom,
            StandardErrorEncoding = utf8NoBom
        };

        foreach (string arg in compilerBaseArgs)
            psi.ArgumentList.Add(arg);
        foreach (string arg in commandArgs)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start compiler executable '{compilerExecutable}'.");

        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync();

        if (stdin.Length > 0)
        {
            try
            {
                await proc.StandardInput.WriteAsync(stdin).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // Child exited before consuming all stdin.
            }
        }
        proc.StandardInput.Close();

        using var cts = new CancellationTokenSource(timeout);
        bool timedOut = false;
        try
        {
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = true;
            TryKillProcessTree(proc);
        }

        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        return new ProcessResult(timedOut ? -1 : proc.ExitCode, stdout, stderr, timedOut);
    }

    private static void TryKillProcessTree(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // Ignore race if process exited concurrently.
        }
    }
}
