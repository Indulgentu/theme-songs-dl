using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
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
    private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(10);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly Ffmpeg _ffmpeg;
    private readonly ILogger<YtDlpManager> _logger;
    private readonly string _toolDirectory;
    private readonly SemaphoreSlim _installLock = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="YtDlpManager"/> class.
    /// </summary>
    /// <param name="httpClientFactory">The http client factory.</param>
    /// <param name="applicationPaths">The application paths.</param>
    /// <param name="ffmpeg">Jellyfin's ffmpeg, which yt-dlp uses to merge and fix files.</param>
    /// <param name="logger">The logger.</param>
    public YtDlpManager(IHttpClientFactory httpClientFactory, IApplicationPaths applicationPaths, Ffmpeg ffmpeg, ILogger<YtDlpManager> logger)
    {
        _httpClientFactory = httpClientFactory;
        _ffmpeg = ffmpeg;
        _logger = logger;
        _toolDirectory = System.IO.Path.Combine(applicationPaths.PluginConfigurationsPath, "ThemeSongsDl", "yt-dlp");
    }

    /// <summary>
    /// Downloads the best m4a audio of a YouTube video.
    /// </summary>
    /// <param name="youtubeUrl">The YouTube URL.</param>
    /// <param name="destination">The destination file (.m4a).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the file is written.</returns>
    public Task DownloadAudioAsync(string youtubeUrl, string destination, CancellationToken cancellationToken)
        => DownloadAsync(youtubeUrl, destination, "bestaudio[ext=m4a]/bestaudio[acodec^=mp4a]", Array.Empty<string>(), cancellationToken);

    /// <summary>
    /// Downloads a YouTube video as H.264/AAC .mp4, no taller than <paramref name="maxHeight"/>.
    /// </summary>
    /// <param name="youtubeUrl">The YouTube URL.</param>
    /// <param name="destination">The destination file (.mp4).</param>
    /// <param name="maxHeight">The maximum video height, e.g. 720.</param>
    /// <param name="maxDuration">Downloads only this much from the start; null downloads the whole video.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the file is written.</returns>
    public Task DownloadVideoAsync(string youtubeUrl, string destination, int maxHeight, TimeSpan? maxDuration, CancellationToken cancellationToken)
    {
        var h = maxHeight.ToString(CultureInfo.InvariantCulture);
        var extraArguments = new List<string> { "--merge-output-format", "mp4" };
        if (maxDuration is { } duration && _ffmpeg.Path is not null)
        {
            // yt-dlp hands section downloads to ffmpeg, so only this part is fetched.
            extraArguments.Add("--download-sections");
            extraArguments.Add("*0-" + ((int)Math.Ceiling(duration.TotalSeconds)).ToString(CultureInfo.InvariantCulture));
        }

        return DownloadAsync(
            youtubeUrl,
            destination,
            $"bv*[vcodec^=avc1][height<={h}][ext=mp4]+ba[ext=m4a]/b[vcodec^=avc1][height<={h}][ext=mp4]",
            extraArguments.ToArray(),
            cancellationToken);
    }

    private async Task DownloadAsync(string youtubeUrl, string destination, string format, string[] extraArguments, CancellationToken cancellationToken)
    {
        var executable = await GetExecutableAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                "yt-dlp is not available. Set its path in the plugin settings or allow the plugin to download it.");

        var arguments = new List<string>
        {
            "--no-playlist",
            "--no-progress",
            "--force-overwrites",
            "--cache-dir", System.IO.Path.Combine(_toolDirectory, "cache"),
            "-f", format,
            "-o", destination,
        };
        if (_ffmpeg.Path is { } ffmpegPath)
        {
            // Lets yt-dlp merge video and audio and turn YouTube's DASH files into regular ones.
            arguments.Add("--ffmpeg-location");
            arguments.Add(ffmpegPath);
        }

        arguments.AddRange(extraArguments);
        arguments.Add(youtubeUrl);

        var (exitCode, output) = await ProcessRunner.RunAsync(executable, arguments, RunTimeout, cancellationToken).ConfigureAwait(false);
        if (exitCode != 0 || !File.Exists(destination))
        {
            throw new InvalidOperationException($"yt-dlp exited with code {exitCode}: {ProcessRunner.Tail(output)}");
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
            var path = System.IO.Path.Combine(_toolDirectory, assetName);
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
            var (exitCode, output) = await ProcessRunner.RunAsync(path, new[] { "-U" }, RunTimeout, cancellationToken).ConfigureAwait(false);
            if (exitCode != 0)
            {
                _logger.LogWarning("yt-dlp update failed (exit code {ExitCode}): {Output}", exitCode, ProcessRunner.Tail(output));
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
}
