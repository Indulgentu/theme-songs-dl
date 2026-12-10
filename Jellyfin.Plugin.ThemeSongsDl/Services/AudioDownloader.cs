using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using YoutubeExplode;
using YoutubeExplode.Videos.Streams;

namespace Jellyfin.Plugin.ThemeSongsDl.Services;

/// <summary>
/// Downloads the audio of a YouTube video as an .m4a file.
/// Uses YoutubeExplode (built in) first and yt-dlp as a fallback.
/// </summary>
public class AudioDownloader
{
    private readonly YtDlpManager _ytDlp;
    private readonly ILogger<AudioDownloader> _logger;
    private readonly YoutubeClient _youtube = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="AudioDownloader"/> class.
    /// </summary>
    /// <param name="ytDlp">The yt-dlp manager.</param>
    /// <param name="logger">The logger.</param>
    public AudioDownloader(YtDlpManager ytDlp, ILogger<AudioDownloader> logger)
    {
        _ytDlp = ytDlp;
        _logger = logger;
    }

    /// <summary>
    /// Downloads the audio of <paramref name="youtubeUrl"/> to <paramref name="destination"/>.
    /// </summary>
    /// <param name="youtubeUrl">The YouTube URL.</param>
    /// <param name="destination">The destination .m4a file. It is overwritten.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The name of the downloader that succeeded.</returns>
    public async Task<string> DownloadAsync(string youtubeUrl, string destination, CancellationToken cancellationToken)
    {
        try
        {
            await DownloadWithYoutubeExplodeAsync(youtubeUrl, destination, cancellationToken).ConfigureAwait(false);
            return "YoutubeExplode";
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            TryDelete(destination);
            if (Plugin.Instance?.Configuration.UseYtDlpFallback != true)
            {
                throw;
            }

            _logger.LogInformation("Built-in downloader failed for {Url} ({Error}); trying yt-dlp", youtubeUrl, e.Message);
        }

        try
        {
            await _ytDlp.DownloadAudioAsync(youtubeUrl, destination, cancellationToken).ConfigureAwait(false);
            return "yt-dlp";
        }
        catch
        {
            TryDelete(destination);
            throw;
        }
    }

    private async Task DownloadWithYoutubeExplodeAsync(string youtubeUrl, string destination, CancellationToken cancellationToken)
    {
        var manifest = await _youtube.Videos.Streams.GetManifestAsync(youtubeUrl, cancellationToken).ConfigureAwait(false);
        var stream = manifest.GetAudioOnlyStreams()
            .Where(s => s.Container == Container.Mp4)
            .TryGetWithHighestBitrate()
            ?? throw new InvalidOperationException("YouTube returned no m4a audio stream.");

        await _youtube.Videos.Streams.DownloadAsync(stream, destination, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
