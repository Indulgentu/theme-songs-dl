using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.ThemeSongsDl.Services;

/// <summary>
/// Runs external programs (ffmpeg, yt-dlp) and collects their output.
/// </summary>
internal static class ProcessRunner
{
    /// <summary>
    /// Runs a program and waits for it to exit.
    /// </summary>
    /// <param name="executable">The program.</param>
    /// <param name="arguments">The arguments, passed without shell parsing.</param>
    /// <param name="timeout">How long to wait before killing the program.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exit code and the combined stdout/stderr output.</returns>
    public static async Task<(int ExitCode, string Output)> RunAsync(
        string executable,
        IEnumerable<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        var output = new StringBuilder();
        process.OutputDataReceived += (_, e) => Append(output, e.Data);
        process.ErrorDataReceived += (_, e) => Append(output, e.Data);

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"{executable} did not finish within {timeout.TotalMinutes} minutes.");
        }

        lock (output)
        {
            return (process.ExitCode, output.ToString());
        }
    }

    /// <summary>
    /// Shortens program output for log messages.
    /// </summary>
    /// <param name="output">The output.</param>
    /// <returns>The last 1000 characters.</returns>
    public static string Tail(string output)
    {
        output = output.Trim();
        return output.Length <= 1000 ? output : "..." + output[^1000..];
    }

    private static void Append(StringBuilder output, string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (output)
        {
            output.AppendLine(line);
        }
    }
}
