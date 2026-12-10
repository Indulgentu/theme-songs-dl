using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.MediaEncoding;

namespace Jellyfin.Plugin.ThemeSongsDl.Services;

/// <summary>
/// Uses the ffmpeg that ships with Jellyfin to turn YouTube's streaming files into regular files.
/// </summary>
public class Ffmpeg
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    private readonly IMediaEncoder _mediaEncoder;

    /// <summary>
    /// Initializes a new instance of the <see cref="Ffmpeg"/> class.
    /// </summary>
    /// <param name="mediaEncoder">Jellyfin's media encoder, which knows where ffmpeg is.</param>
    public Ffmpeg(IMediaEncoder mediaEncoder)
    {
        _mediaEncoder = mediaEncoder;
    }

    /// <summary>
    /// Gets the path of Jellyfin's ffmpeg, or null if Jellyfin has none configured.
    /// </summary>
    public string? Path => string.IsNullOrWhiteSpace(_mediaEncoder.EncoderPath) ? null : _mediaEncoder.EncoderPath;

    /// <summary>
    /// Checks whether a file is a fragmented (DASH) MP4, the format YouTube streams in.
    /// Browsers play these, but many TV players do not.
    /// </summary>
    /// <param name="file">The file.</param>
    /// <returns>True for a DASH MP4.</returns>
    public static bool IsDashMp4(string file)
    {
        Span<byte> header = stackalloc byte[12];
        using var stream = File.OpenRead(file);
        if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length)
        {
            return false;
        }

        // Bytes 4-7 are the "ftyp" box type, bytes 8-11 the major brand.
        return Encoding.ASCII.GetString(header[4..8]) == "ftyp"
            && Encoding.ASCII.GetString(header[8..12]) == "dash";
    }

    /// <summary>
    /// Rewrites an audio file as a regular (non-fragmented) .m4a without re-encoding.
    /// </summary>
    /// <param name="input">The source file.</param>
    /// <param name="output">The destination file. It is overwritten.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the file is written.</returns>
    public Task RemuxAudioAsync(string input, string output, CancellationToken cancellationToken)
        => RunAsync(
            new[] { "-y", "-v", "error", "-i", input, "-map", "0:a:0", "-c", "copy", "-movflags", "+faststart", "-f", "mp4", output },
            cancellationToken);

    /// <summary>
    /// Combines a video-only and an audio-only file into one regular .mp4 without re-encoding.
    /// </summary>
    /// <param name="video">The video-only file.</param>
    /// <param name="audio">The audio-only file.</param>
    /// <param name="output">The destination file. It is overwritten.</param>
    /// <param name="maxDuration">Cuts the result to this length; null keeps everything.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the file is written.</returns>
    public Task MuxAsync(string video, string audio, string output, TimeSpan? maxDuration, CancellationToken cancellationToken)
        => RunAsync(
            WithOutput(new List<string> { "-y", "-v", "error", "-i", video, "-i", audio, "-map", "0:v:0", "-map", "1:a:0" }, output, maxDuration),
            cancellationToken);

    /// <summary>
    /// Rewrites a video file as a regular (non-fragmented) .mp4 without re-encoding.
    /// </summary>
    /// <param name="input">The source file.</param>
    /// <param name="output">The destination file. It is overwritten.</param>
    /// <param name="maxDuration">Cuts the result to this length; null keeps everything.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the file is written.</returns>
    public Task RemuxVideoAsync(string input, string output, TimeSpan? maxDuration, CancellationToken cancellationToken)
        => RunAsync(
            WithOutput(new List<string> { "-y", "-v", "error", "-i", input, "-map", "0" }, output, maxDuration),
            cancellationToken);

    private static string[] WithOutput(List<string> arguments, string output, TimeSpan? maxDuration)
    {
        if (maxDuration is { } duration)
        {
            // As an output option, -t also makes ffmpeg stop reading the inputs once it has enough.
            arguments.Add("-t");
            arguments.Add(duration.TotalSeconds.ToString(CultureInfo.InvariantCulture));
        }

        arguments.AddRange(new[] { "-c", "copy", "-movflags", "+faststart", "-f", "mp4", output });
        return arguments.ToArray();
    }

    private async Task RunAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var ffmpeg = Path ?? throw new InvalidOperationException("Jellyfin has no ffmpeg configured (Dashboard → Playback → Transcoding).");
        var (exitCode, output) = await ProcessRunner.RunAsync(ffmpeg, arguments, Timeout, cancellationToken).ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"ffmpeg exited with code {exitCode}: {ProcessRunner.Tail(output)}");
        }
    }
}
