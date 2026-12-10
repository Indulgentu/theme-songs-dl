using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ThemeSongsDl.Services;

/// <summary>
/// Finds, installs, updates and runs yt-dlp, which is used when the built-in downloader fails.
/// </summary>
public class YtDlpManager
{
    private const string ReleaseBaseUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromDays(7);
    private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(5);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<YtDlpManager> _logger;
    private readonly string _toolDirectory;
    private readonly SemaphoreSlim _installLock = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="YtDlpManager"/> class.
    /// </summary>
    /// <param name="httpClientFactory">The http client factory.</param>
    /// <param name="applicationPaths">The application paths.</param>
    /// <param name="logger">The logger.</param>
    public YtDlpManager(IHttpClientFactory httpClientFactory, IApplicationPaths applicationPaths, ILogger<YtDlpManager> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _toolDirectory = Path.Combine(applicationPaths.PluginConfigurationsPath, "ThemeSongsDl", "yt-dlp");
    }

    /// <summary>
    /// Downloads the best m4a audio stream of a YouTube video with yt-dlp.
    /// </summary>
    /// <param name="youtubeUrl">The YouTube URL.</param>
    /// <param name="destination">The destination file (.m4a).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the file is written.</returns>
    public async Task DownloadAudioAsync(string youtubeUrl, string destination, CancellationToken cancellationToken)
    {
        var executable = await GetExecutableAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                "yt-dlp is not available. Set its path in the plugin settings or allow the plugin to download it.");

        var (exitCode, output) = await RunAsync(
            executable,
            new[]
            {
                "--no-playlist",
                "--no-progress",
                "--force-overwrites",
                "--cache-dir", Path.Combine(_toolDirectory, "cache"),
                "-f", "bestaudio[ext=m4a]/bestaudio[acodec^=mp4a]",
                "-o", destination,
                youtubeUrl,
            },
            cancellationToken).ConfigureAwait(false);

        if (exitCode != 0 || !File.Exists(destination))
        {
            throw new InvalidOperationException($"yt-dlp exited with code {exitCode}: {Tail(output)}");
        }
    }

    private async Task<string?> GetExecutableAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration;
        if (!string.IsNullOrWhiteSpace(config?.YtDlpPath))
        {
            return config.YtDlpPath.Trim();
        }

        if (config is { AutoDownloadYtDlp: false })
        {
            // Rely on a yt-dlp installed on the system PATH.
            return "yt-dlp";
        }

        var assetName = GetAssetName();
        if (assetName is null)
        {
            _logger.LogWarning("No yt-dlp build is available for {Os} {Arch}", RuntimeInformation.OSDescription, RuntimeInformation.OSArchitecture);
            return null;
        }

        await _installLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = Path.Combine(_toolDirectory, assetName);
            if (!File.Exists(path))
            {
                await InstallAsync(assetName, path, cancellationToken).ConfigureAwait(false);
            }
            else if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > UpdateInterval)
            {
                await UpdateAsync(path, cancellationToken).ConfigureAwait(false);
            }

            return path;
        }
        finally
        {
            _installLock.Release();
        }
    }

    private async Task InstallAsync(string assetName, string path, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Downloading yt-dlp ({Asset}) to {Path}", assetName, path);
        Directory.CreateDirectory(_toolDirectory);

        var tempPath = path + ".download";
        var client = _httpClientFactory.CreateClient(nameof(YtDlpManager));
        using (var response = await client.GetAsync(new Uri(ReleaseBaseUrl + assetName), HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            var file = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None);
            await using (file.ConfigureAwait(false))
            {
                await response.Content.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                tempPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        File.Move(tempPath, path, overwrite: true);
    }

    private async Task UpdateAsync(string path, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Updating yt-dlp");
        try
        {
            var (exitCode, output) = await RunAsync(path, new[] { "-U" }, cancellationToken).ConfigureAwait(false);
            if (exitCode != 0)
            {
                _logger.LogWarning("yt-dlp update failed (exit code {ExitCode}): {Output}", exitCode, Tail(output));
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning(e, "yt-dlp update failed");
        }

        // Wait another interval before the next attempt, whether or not this one worked.
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
    }

    private static string? GetAssetName()
    {
        var arch = RuntimeInformation.OSArchitecture;
        if (OperatingSystem.IsLinux())
        {
            return arch switch
            {
                Architecture.X64 => "yt-dlp_linux",
                Architecture.Arm64 => "yt-dlp_linux_aarch64",
                _ => null,
            };
        }

        if (OperatingSystem.IsWindows())
        {
            return "yt-dlp.exe";
        }

        if (OperatingSystem.IsMacOS())
        {
            return "yt-dlp_macos";
        }

        return null;
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(string executable, string[] arguments, CancellationToken cancellationToken)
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

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RunTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"yt-dlp did not finish within {RunTimeout.TotalMinutes} minutes.");
        }

        lock (output)
        {
            return (process.ExitCode, output.ToString());
        }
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

    private static string Tail(string output)
    {
        output = output.Trim();
        return output.Length <= 1000 ? output : "..." + output[^1000..];
    }
}
