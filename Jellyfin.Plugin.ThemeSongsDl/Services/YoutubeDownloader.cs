using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;
using YoutubeExplode;
using YoutubeExplode.Videos.Streams;

namespace Jellyfin.Plugin.ThemeSongsDl.Services;

/// <summary>
/// Downloads theme audio and trailer videos from YouTube and saves them as regular .m4a/.mp4 files.
/// Uses YoutubeExplode (built in) first and yt-dlp as a fallback; Jellyfin's ffmpeg does the final packaging.
/// </summary>
public class YoutubeDownloader
{
    private readonly YtDlpManager _ytDlp;
    private readonly Ffmpeg _ffmpeg;
    private readonly ILogger<YoutubeDownloader> _logger;
    private readonly string _tempRoot;
    private readonly YoutubeClient _youtube = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="YoutubeDownloader"/> class.
    /// </summary>
    /// <param name="ytDlp">The yt-dlp manager.</param>
    /// <param name="ffmpeg">Jellyfin's ffmpeg.</param>
    /// <param name="applicationPaths">The application paths.</param>
    /// <param name="logger">The logger.</param>
    public YoutubeDownloader(YtDlpManager ytDlp, Ffmpeg ffmpeg, IApplicationPaths applicationPaths, ILogger<YoutubeDownloader> logger)
    {
        _ytDlp = ytDlp;
        _ffmpeg = ffmpeg;
        _logger = logger;
        _tempRoot = Path.Combine(applicationPaths.TempDirectory, "theme-songs-dl");
    }

    private static bool FallbackEnabled => Plugin.Instance?.Configuration.UseYtDlpFallback == true;

    /// <summary>
    /// Downloads the audio of a YouTube video to a regular .m4a file.
    /// </summary>
    /// <param name="youtubeUrl">The YouTube URL.</param>
    /// <param name="destination">The destination file. It is overwritten.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The name of the downloader that succeeded.</returns>
    public async Task<string> DownloadAudioAsync(string youtubeUrl, string destination, CancellationToken cancellationToken)
    {
        var work = CreateWorkDirectory();
        try
        {
            try
            {
                var raw = Path.Combine(work, "audio.m4a");
                var manifest = await _youtube.Videos.Streams.GetManifestAsync(youtubeUrl, cancellationToken).ConfigureAwait(false);
                var stream = GetBestAudio(manifest) ?? throw new InvalidOperationException("YouTube returned no m4a audio stream.");
                await _youtube.Videos.Streams.DownloadAsync(stream, raw, cancellationToken: cancellationToken).ConfigureAwait(false);
                await FinishAudioAsync(raw, destination, cancellationToken).ConfigureAwait(false);
                return "YoutubeExplode";
            }
            catch (Exception e) when (e is not OperationCanceledException && FallbackEnabled)
            {
                _logger.LogInformation("Built-in downloader failed for {Url} ({Error}); trying yt-dlp", youtubeUrl, e.Message);
            }

            var fallback = Path.Combine(work, "audio-ytdlp.m4a");
            await _ytDlp.DownloadAudioAsync(youtubeUrl, fallback, cancellationToken).ConfigureAwait(false);
            await FinishAudioAsync(fallback, destination, cancellationToken).ConfigureAwait(false);
            return "yt-dlp";
        }
        finally
        {
            TryDeleteDirectory(work);
        }
    }

    /// <summary>
    /// Downloads a YouTube video as an H.264/AAC .mp4 file no taller than <paramref name="maxHeight"/>.
    /// </summary>
    /// <param name="youtubeUrl">The YouTube URL.</param>
    /// <param name="destination">The destination file. It is overwritten.</param>
    /// <param name="maxHeight">The maximum video height, e.g. 720.</param>
    /// <param name="maxDuration">Longer videos are cut to this length; null keeps the whole video.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The name of the downloader that succeeded.</returns>
    public async Task<string> DownloadVideoAsync(string youtubeUrl, string destination, int maxHeight, TimeSpan? maxDuration, CancellationToken cancellationToken)
    {
        var work = CreateWorkDirectory();
        try
        {
            try
            {
                await DownloadVideoWithYoutubeExplodeAsync(youtubeUrl, destination, maxHeight, maxDuration, work, cancellationToken).ConfigureAwait(false);
                return "YoutubeExplode";
            }
            catch (Exception e) when (e is not OperationCanceledException && FallbackEnabled)
            {
                _logger.LogInformation("Built-in downloader failed for {Url} ({Error}); trying yt-dlp", youtubeUrl, e.Message);
            }

            var fallback = Path.Combine(work, "video-ytdlp.mp4");
            await _ytDlp.DownloadVideoAsync(youtubeUrl, fallback, maxHeight, maxDuration, cancellationToken).ConfigureAwait(false);
            File.Copy(fallback, destination, overwrite: true);
            return "yt-dlp";
        }
        finally
        {
            TryDeleteDirectory(work);
        }
    }

    /// <summary>
    /// Works out how much of a stream to download so that it covers <paramref name="maxDuration"/>.
    /// YouTube's streams are fragmented MP4, so the start of the file is playable on its own.
    /// </summary>
    /// <param name="videoDuration">The full length of the video, if known.</param>
    /// <param name="maxDuration">The length that is kept.</param>
    /// <returns>The share of each stream to download, between 0 and 1.</returns>
    internal static double GetDownloadFraction(TimeSpan? videoDuration, TimeSpan? maxDuration)
    {
        if (videoDuration is not { TotalSeconds: > 0 } full || maxDuration is not { } limit)
        {
            return 1;
        }

        // Bitrate varies over a video, so take a quarter more plus 15 seconds to be safe.
        var neededSeconds = (limit.TotalSeconds * 1.25) + 15;
        return Math.Min(1, neededSeconds / full.TotalSeconds);
    }

    private async Task DownloadVideoWithYoutubeExplodeAsync(
        string youtubeUrl,
        string destination,
        int maxHeight,
        TimeSpan? maxDuration,
        string work,
        CancellationToken cancellationToken)
    {
        var fraction = 1.0;
        if (maxDuration is not null)
        {
            try
            {
                var details = await _youtube.Videos.GetAsync(youtubeUrl, cancellationToken).ConfigureAwait(false);
                fraction = GetDownloadFraction(details.Duration, maxDuration);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Without the length, download the whole trailer; ffmpeg still cuts it.
                _logger.LogDebug(e, "Could not get the length of {Url}", youtubeUrl);
            }
        }

        var manifest = await _youtube.Videos.Streams.GetManifestAsync(youtubeUrl, cancellationToken).ConfigureAwait(false);

        // H.264 in MP4 plays on practically every TV; YouTube's VP9/AV1 streams often do not.
        var video = manifest.GetVideoOnlyStreams()
            .Where(s => s.Container == Container.Mp4
                && s.VideoCodec.StartsWith("avc1", StringComparison.OrdinalIgnoreCase)
                && s.VideoQuality.MaxHeight <= maxHeight)
            .OrderByDescending(s => s.VideoQuality.MaxHeight)
            .ThenByDescending(s => s.Bitrate.BitsPerSecond)
            .FirstOrDefault();
        var audio = GetBestAudio(manifest);

        if (video is not null && audio is not null && _ffmpeg.Path is not null)
        {
            var videoFile = Path.Combine(work, "video.mp4");
            var audioFile = Path.Combine(work, "audio.m4a");
            await DownloadStreamAsync(video, videoFile, fraction, cancellationToken).ConfigureAwait(false);
            await DownloadStreamAsync(audio, audioFile, fraction, cancellationToken).ConfigureAwait(false);
            await _ffmpeg.MuxAsync(videoFile, audioFile, destination, maxDuration, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Without ffmpeg (or separate streams), fall back to a stream that already has video and audio together.
        var muxed = manifest.GetMuxedStreams()
            .Where(s => s.Container == Container.Mp4 && s.VideoQuality.MaxHeight <= maxHeight)
            .OrderByDescending(s => s.VideoQuality.MaxHeight)
            .FirstOrDefault()
            ?? throw new InvalidOperationException(
                _ffmpeg.Path is null
                    ? "YouTube only offers separate video and audio streams for this trailer, and Jellyfin has no ffmpeg configured to combine them."
                    : $"YouTube returned no H.264 stream up to {maxHeight}p.");

        var muxedFile = Path.Combine(work, "muxed.mp4");
        await _youtube.Videos.Streams.DownloadAsync(muxed, muxedFile, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (_ffmpeg.Path is not null)
        {
            await _ffmpeg.RemuxVideoAsync(muxedFile, destination, maxDuration, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            File.Copy(muxedFile, destination, overwrite: true);
        }
    }

    private async Task DownloadStreamAsync(IStreamInfo stream, string file, double fraction, CancellationToken cancellationToken)
    {
        if (fraction >= 1)
        {
            await _youtube.Videos.Streams.DownloadAsync(stream, file, cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        // Download only the start of the stream; ffmpeg cuts it to the exact length afterwards.
        var bytesToRead = (long)Math.Ceiling(stream.Size.Bytes * fraction);
        var input = await _youtube.Videos.Streams.GetAsync(stream, cancellationToken).ConfigureAwait(false);
        await using (input.ConfigureAwait(false))
        {
            var output = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None);
            await using (output.ConfigureAwait(false))
            {
                var buffer = new byte[81920];
                while (bytesToRead > 0)
                {
                    var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, bytesToRead)), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    bytesToRead -= read;
                }
            }
        }
    }

    private async Task FinishAudioAsync(string raw, string destination, CancellationToken cancellationToken)
    {
        if (_ffmpeg.Path is not null)
        {
            await _ffmpeg.RemuxAudioAsync(raw, destination, cancellationToken).ConfigureAwait(false);
            return;
        }

        _logger.LogWarning("Jellyfin has no ffmpeg configured; saving YouTube's streaming file as is. Some TV apps may not play it.");
        File.Copy(raw, destination, overwrite: true);
    }

    private static IStreamInfo? GetBestAudio(StreamManifest manifest)
        => manifest.GetAudioOnlyStreams().Where(s => s.Container == Container.Mp4).TryGetWithHighestBitrate();

    private string CreateWorkDirectory()
    {
        var path = Path.Combine(_tempRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(e, "Could not delete {Path}", path);
        }
    }
}
