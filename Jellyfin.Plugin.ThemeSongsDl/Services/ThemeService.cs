using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.ThemeSongsDl.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ThemeSongsDl.Services;

/// <summary>
/// Finds series and movies without a theme song or theme video and downloads them.
/// Theme songs come from ThemerrDB; theme videos are the title's trailer from its Jellyfin (TMDb) metadata.
/// </summary>
public class ThemeService
{
    /// <summary>The theme song file written next to the media.</summary>
    public const string ThemeSongFileName = "theme.m4a";

    /// <summary>The folder Jellyfin reads theme videos from.</summary>
    public const string ThemeVideoFolderName = "backdrops";

    /// <summary>The theme video file written in <see cref="ThemeVideoFolderName"/>.</summary>
    public const string ThemeVideoFileName = "theme.mp4";

    private const string TempSongFileName = ".theme-songs-dl.tmp.m4a";
    private const string TempVideoFileName = ".theme-songs-dl.tmp.mp4";

    private static readonly TimeSpan DelayBetweenDownloads = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RetryFailedAfter = TimeSpan.FromHours(6);

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".m4a", ".m4b", ".aac", ".ogg", ".oga", ".opus", ".flac", ".wav", ".wma", ".mka", ".alac", ".ape", ".wv",
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mkv", ".webm", ".avi", ".mov", ".ts", ".m2ts", ".wmv", ".mpg", ".mpeg",
    };

    private static readonly EnumerationOptions CaseInsensitive = new() { MatchCasing = MatchCasing.CaseInsensitive };

    private readonly ILibraryManager _libraryManager;
    private readonly ThemerrDbClient _themerrDb;
    private readonly YoutubeDownloader _downloader;
    private readonly Ffmpeg _ffmpeg;
    private readonly ILogger<ThemeService> _logger;
    private readonly string _missingCachePath;

    // Only one batch of work (a full run or a batch of new titles) touches the library at a time.
    private readonly SemaphoreSlim _workLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, DateTime> _failedAt = new();
    private Dictionary<string, DateTime>? _missing;
    private int _fullRunActive;

    /// <summary>
    /// Initializes a new instance of the <see cref="ThemeService"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="themerrDb">The ThemerrDB client.</param>
    /// <param name="downloader">The YouTube downloader.</param>
    /// <param name="ffmpeg">Jellyfin's ffmpeg.</param>
    /// <param name="applicationPaths">The application paths.</param>
    /// <param name="logger">The logger.</param>
    public ThemeService(
        ILibraryManager libraryManager,
        ThemerrDbClient themerrDb,
        YoutubeDownloader downloader,
        Ffmpeg ffmpeg,
        IApplicationPaths applicationPaths,
        ILogger<ThemeService> logger)
    {
        _libraryManager = libraryManager;
        _themerrDb = themerrDb;
        _downloader = downloader;
        _ffmpeg = ffmpeg;
        _logger = logger;
        _missingCachePath = Path.Combine(applicationPaths.PluginConfigurationsPath, "ThemeSongsDl", "missing.json");
    }

    /// <summary>
    /// Gets a value indicating whether a full library run is in progress.
    /// </summary>
    public bool IsRunning => Volatile.Read(ref _fullRunActive) == 1;

    /// <summary>
    /// Gets the summary of the last finished full run, if any.
    /// </summary>
    public RunSummary? LastRun { get; private set; }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Downloads missing theme songs and videos for the whole library.
    /// </summary>
    /// <param name="progress">The progress reporter (0-100).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the run ends.</returns>
    public async Task RunAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _fullRunActive, 1) == 1)
        {
            _logger.LogInformation("Theme Songs DL: a run is already in progress");
            return;
        }

        var summary = new RunSummary { StartedUtc = DateTime.UtcNow };
        try
        {
            await _workLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var config = Config;
                if (!config.EnableThemeSongs && !config.EnableThemeVideos)
                {
                    _logger.LogInformation("Theme Songs DL: theme songs and theme videos are both turned off in the settings");
                    return;
                }

                var items = GetLibraryItems(config);
                var context = CreateContext(config);
                for (var i = 0; i < items.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    progress.Report(100.0 * i / items.Count);
                    await ProcessItemAsync(items[i], context, summary, cancellationToken).ConfigureAwait(false);
                }

                if (context.MissingCacheChanged)
                {
                    SaveMissingCache();
                }

                progress.Report(100);
            }
            finally
            {
                _workLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            summary.Cancelled = true;
            throw;
        }
        finally
        {
            summary.FinishedUtc = DateTime.UtcNow;
            LastRun = summary;
            Volatile.Write(ref _fullRunActive, 0);
            LogSummary("Run finished", summary);
        }
    }

    /// <summary>
    /// Handles titles Jellyfin has just added or updated.
    /// </summary>
    /// <param name="itemIds">The ids of the titles.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the titles are handled.</returns>
    public async Task ProcessItemsAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken)
    {
        var config = Config;
        if (!config.ProcessNewItems || (!config.EnableThemeSongs && !config.EnableThemeVideos))
        {
            return;
        }

        await _workLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var items = itemIds
                .Select(id => _libraryManager.GetItemById(id))
                .Where(item => item is not null && !item.IsVirtualItem && IsIncluded(item, config))
                .Where(item => !_failedAt.TryGetValue(item!.Id, out var failed) || DateTime.UtcNow - failed > RetryFailedAfter)
                .ToList();
            if (items.Count == 0)
            {
                return;
            }

            var summary = new RunSummary { StartedUtc = DateTime.UtcNow };
            var context = CreateContext(config);
            foreach (var item in items)
            {
                await ProcessItemAsync(item!, context, summary, cancellationToken).ConfigureAwait(false);
            }

            if (context.MissingCacheChanged)
            {
                SaveMissingCache();
            }

            if (summary.SongsDownloaded + summary.SongsRepaired + summary.VideosDownloaded + summary.SongsFailed + summary.VideosFailed > 0)
            {
                LogSummary("New titles", summary);
            }
        }
        finally
        {
            _workLock.Release();
        }
    }

    private async Task ProcessItemAsync(BaseItem item, RunContext context, RunSummary summary, CancellationToken cancellationToken)
    {
        summary.Checked++;

        var folder = GetItemFolder(item);
        if (folder is null || !Directory.Exists(folder))
        {
            summary.FolderNotFound++;
            _logger.LogWarning("Theme Songs DL: folder for {Name} not found ({Path})", item.Name, item.Path);
            return;
        }

        // A theme file applies to everything in its folder, so movies that share a folder are skipped.
        if (item is Movie && (context.MovieCountByFolder.GetValueOrDefault(folder) > 1 || IsLibraryRoot(item, folder)))
        {
            summary.SharedFolder++;
            return;
        }

        var changed = false;
        var failed = false;

        if (context.Config.EnableThemeSongs)
        {
            try
            {
                changed |= await ProcessThemeSongAsync(item, folder, context, summary, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                failed = true;
                summary.SongsFailed++;
                _logger.LogWarning(e, "Theme Songs DL: theme song failed for {Name}", item.Name);
            }
        }

        if (context.Config.EnableThemeVideos)
        {
            try
            {
                changed |= await ProcessThemeVideoAsync(item, folder, context, summary, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                failed = true;
                summary.VideosFailed++;
                _logger.LogWarning(e, "Theme Songs DL: theme video failed for {Name}", item.Name);
            }
        }

        if (failed)
        {
            _failedAt[item.Id] = DateTime.UtcNow;
        }
        else
        {
            _failedAt.TryRemove(item.Id, out _);
        }

        if (changed)
        {
            // Let Jellyfin pick up the new files. A later library scan also finds them if this fails.
            try
            {
                await item.RefreshMetadata(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _logger.LogWarning(e, "Theme Songs DL: could not refresh {Name} after saving its theme", item.Name);
            }
        }
    }

    private async Task<bool> ProcessThemeSongAsync(BaseItem item, string folder, RunContext context, RunSummary summary, CancellationToken cancellationToken)
    {
        var existing = FindThemeSong(folder);
        if (existing is not null)
        {
            // Earlier versions saved YouTube's streaming (DASH) file as is; many TV apps cannot play those.
            if (string.Equals(Path.GetFileName(existing), ThemeSongFileName, StringComparison.OrdinalIgnoreCase)
                && _ffmpeg.Path is not null
                && Ffmpeg.IsDashMp4(existing))
            {
                await RepairThemeSongAsync(existing, folder, cancellationToken).ConfigureAwait(false);
                summary.SongsRepaired++;
                _logger.LogInformation("Theme Songs DL: converted the theme song of {Name} to a regular m4a file", item.Name);
                return true;
            }

            summary.SongsExisting++;
            return false;
        }

        var key = GetThemerrDbKey(item);
        if (key is null)
        {
            summary.MissingId++;
            _logger.LogInformation(
                "Theme Songs DL: no theme song for {Name}, it has no {Id} id. Enable the TMDb metadata provider for this library and refresh its metadata.",
                item.Name,
                item is Series ? "TMDb" : "TMDb or IMDb");
            return false;
        }

        var missing = GetMissingCache();
        if (missing.TryGetValue(key, out var checkedUtc) && DateTime.UtcNow - checkedUtc < context.RecheckMissingAfter)
        {
            summary.NotInThemerrDb++;
            return false;
        }

        var result = await _themerrDb.GetThemeUrlAsync(key, cancellationToken).ConfigureAwait(false);
        if (result.YoutubeUrl is null)
        {
            missing[key] = DateTime.UtcNow;
            context.MissingCacheChanged = true;
            summary.NotInThemerrDb++;
            return false;
        }

        if (missing.Remove(key))
        {
            context.MissingCacheChanged = true;
        }

        var downloader = await DownloadToFolderAsync(
            folder,
            TempSongFileName,
            ThemeSongFileName,
            temp => _downloader.DownloadAudioAsync(result.YoutubeUrl, temp, cancellationToken)).ConfigureAwait(false);

        summary.SongsDownloaded++;
        _logger.LogInformation("Theme Songs DL: saved theme song for {Name} from {Url} using {Downloader}", item.Name, result.YoutubeUrl, downloader);
        await Task.Delay(DelayBetweenDownloads, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> ProcessThemeVideoAsync(BaseItem item, string folder, RunContext context, RunSummary summary, CancellationToken cancellationToken)
    {
        var videoFolder = Path.Combine(folder, ThemeVideoFolderName);
        if (HasThemeVideo(videoFolder))
        {
            summary.VideosExisting++;
            return false;
        }

        // Jellyfin's TMDb provider stores the title's trailers as YouTube links, best first.
        var trailer = item.RemoteTrailers?.Select(t => t.Url).FirstOrDefault(IsYoutubeUrl);
        if (trailer is null)
        {
            summary.NoTrailer++;
            return false;
        }

        var createdFolder = !Directory.Exists(videoFolder);
        Directory.CreateDirectory(videoFolder);
        string downloader;
        try
        {
            downloader = await DownloadToFolderAsync(
                videoFolder,
                TempVideoFileName,
                ThemeVideoFileName,
                temp => _downloader.DownloadVideoAsync(trailer, temp, context.VideoMaxHeight, context.VideoMaxDuration, cancellationToken)).ConfigureAwait(false);
        }
        catch
        {
            if (createdFolder && !Directory.EnumerateFileSystemEntries(videoFolder).Any())
            {
                Directory.Delete(videoFolder);
            }

            throw;
        }

        summary.VideosDownloaded++;
        _logger.LogInformation(
            "Theme Songs DL: saved theme video for {Name} from {Url} (up to {Height}p, {Length}) using {Downloader}",
            item.Name,
            trailer,
            context.VideoMaxHeight,
            context.VideoMaxDuration is { } limit ? $"first {limit.TotalSeconds:0} s" : "full length",
            downloader);
        await Task.Delay(DelayBetweenDownloads, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Downloads into a hidden temporary file in <paramref name="folder"/>, then renames it, so Jellyfin
    /// never sees a half-written theme file.
    /// </summary>
    private static async Task<string> DownloadToFolderAsync(string folder, string tempName, string finalName, Func<string, Task<string>> download)
    {
        var tempPath = Path.Combine(folder, tempName);
        try
        {
            var downloader = await download(tempPath).ConfigureAwait(false);
            File.Move(tempPath, Path.Combine(folder, finalName), overwrite: false);
            return downloader;
        }
        catch (UnauthorizedAccessException e)
        {
            throw new UnauthorizedAccessException(
                $"Jellyfin cannot write to {folder}. If Jellyfin runs in Docker, make sure the media folder is not mounted read-only (:ro).",
                e);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    private async Task RepairThemeSongAsync(string themeSong, string folder, CancellationToken cancellationToken)
    {
        var tempPath = Path.Combine(folder, TempSongFileName);
        try
        {
            await _ffmpeg.RemuxAudioAsync(themeSong, tempPath, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, themeSong, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    private List<BaseItem> GetLibraryItems(PluginConfiguration config)
    {
        var kinds = new List<BaseItemKind>();
        if (config.IncludeSeries)
        {
            kinds.Add(BaseItemKind.Series);
        }

        if (config.IncludeMovies)
        {
            kinds.Add(BaseItemKind.Movie);
        }

        if (kinds.Count == 0)
        {
            return new List<BaseItem>();
        }

        return _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = kinds.ToArray(),
            IsVirtualItem = false,
            Recursive = true,
        }).ToList();
    }

    private RunContext CreateContext(PluginConfiguration config)
    {
        var movieCountByFolder = new Dictionary<string, int>(StringComparer.Ordinal);
        if (config.IncludeMovies)
        {
            var movies = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Movie },
                IsVirtualItem = false,
                Recursive = true,
            });
            foreach (var folder in movies.Select(GetItemFolder).OfType<string>())
            {
                movieCountByFolder[folder] = movieCountByFolder.GetValueOrDefault(folder) + 1;
            }
        }

        return new RunContext
        {
            Config = config,
            MovieCountByFolder = movieCountByFolder,
            RecheckMissingAfter = TimeSpan.FromDays(Math.Max(0, config.RecheckMissingAfterDays)),
            VideoMaxHeight = Math.Clamp(config.ThemeVideoMaxHeight, 144, 2160),
            VideoMaxDuration = config.ThemeVideoMaxSeconds > 0
                ? TimeSpan.FromSeconds(Math.Min(config.ThemeVideoMaxSeconds, 3600))
                : null,
        };
    }

    private static bool IsIncluded(BaseItem? item, PluginConfiguration config)
        => (item is Series && config.IncludeSeries) || (item is Movie && config.IncludeMovies);

    private static string? GetThemerrDbKey(BaseItem item)
    {
        var tmdb = item.GetProviderId(MetadataProvider.Tmdb);
        if (item is Series)
        {
            return string.IsNullOrWhiteSpace(tmdb) ? null : ThemerrDbClient.GetKey("tv_shows", "themoviedb", tmdb);
        }

        if (!string.IsNullOrWhiteSpace(tmdb))
        {
            return ThemerrDbClient.GetKey("movies", "themoviedb", tmdb);
        }

        var imdb = item.GetProviderId(MetadataProvider.Imdb);
        return string.IsNullOrWhiteSpace(imdb) ? null : ThemerrDbClient.GetKey("movies", "imdb", imdb);
    }

    private static string? GetItemFolder(BaseItem item)
    {
        var path = item.Path;
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        // Series and disc-folder movies point at a folder; regular movies point at the video file.
        var folder = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        return string.IsNullOrEmpty(folder) ? null : Path.TrimEndingDirectorySeparator(folder);
    }

    private static string? FindThemeSong(string folder)
    {
        var themeFile = Directory.EnumerateFiles(folder, "theme.*", CaseInsensitive)
            .FirstOrDefault(file => AudioExtensions.Contains(Path.GetExtension(file)));
        if (themeFile is not null)
        {
            return themeFile;
        }

        var themeMusicFolder = Directory.EnumerateDirectories(folder, "theme-music", CaseInsensitive).FirstOrDefault();
        return themeMusicFolder is null ? null : Directory.EnumerateFiles(themeMusicFolder).FirstOrDefault();
    }

    private static bool HasThemeVideo(string videoFolder)
        => Directory.Exists(videoFolder)
            && Directory.EnumerateFiles(videoFolder).Any(file => VideoExtensions.Contains(Path.GetExtension(file)));

    private static bool IsYoutubeUrl(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Host.EndsWith("youtube.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith("youtu.be", StringComparison.OrdinalIgnoreCase));

    private bool IsLibraryRoot(BaseItem item, string folder)
    {
        return _libraryManager.GetCollectionFolders(item)
            .SelectMany(library => library.PhysicalLocations)
            .Any(root => string.Equals(Path.TrimEndingDirectorySeparator(root), folder, StringComparison.Ordinal));
    }

    private void LogSummary(string label, RunSummary s)
    {
        _logger.LogInformation(
            "Theme Songs DL: {Label}. Songs: {SongsDownloaded} downloaded, {SongsRepaired} converted, {SongsExisting} already had one, {NotFound} not in ThemerrDB, {NoId} without a usable id, {SongsFailed} failed. Videos: {VideosDownloaded} downloaded, {VideosExisting} already had one, {NoTrailer} without a trailer, {VideosFailed} failed. {Shared} movies share a folder.",
            label,
            s.SongsDownloaded,
            s.SongsRepaired,
            s.SongsExisting,
            s.NotInThemerrDb,
            s.MissingId,
            s.SongsFailed,
            s.VideosDownloaded,
            s.VideosExisting,
            s.NoTrailer,
            s.VideosFailed,
            s.SharedFolder);
    }

    private Dictionary<string, DateTime> GetMissingCache()
    {
        if (_missing is not null)
        {
            return _missing;
        }

        try
        {
            if (File.Exists(_missingCachePath))
            {
                _missing = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(_missingCachePath));
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e, "Could not read {Path}; starting with an empty cache", _missingCachePath);
        }

        return _missing ??= new Dictionary<string, DateTime>();
    }

    private void SaveMissingCache()
    {
        if (_missing is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_missingCachePath)!);
            File.WriteAllText(_missingCachePath, JsonSerializer.Serialize(_missing));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e, "Could not write {Path}", _missingCachePath);
        }
    }

    private sealed class RunContext
    {
        public required PluginConfiguration Config { get; init; }

        public required Dictionary<string, int> MovieCountByFolder { get; init; }

        public required TimeSpan RecheckMissingAfter { get; init; }

        public required int VideoMaxHeight { get; init; }

        public required TimeSpan? VideoMaxDuration { get; init; }

        public bool MissingCacheChanged { get; set; }
    }
}

/// <summary>
/// Counts from one run, shown on the configuration page.
/// </summary>
public class RunSummary
{
    /// <summary>Gets or sets when the run started.</summary>
    public DateTime StartedUtc { get; set; }

    /// <summary>Gets or sets when the run finished.</summary>
    public DateTime? FinishedUtc { get; set; }

    /// <summary>Gets or sets a value indicating whether the run was cancelled.</summary>
    public bool Cancelled { get; set; }

    /// <summary>Gets or sets the number of titles checked.</summary>
    public int Checked { get; set; }

    /// <summary>Gets or sets the number of titles whose folder was not found.</summary>
    public int FolderNotFound { get; set; }

    /// <summary>Gets or sets the number of movies skipped because they share a folder.</summary>
    public int SharedFolder { get; set; }

    /// <summary>Gets or sets the number of theme songs downloaded.</summary>
    public int SongsDownloaded { get; set; }

    /// <summary>Gets or sets the number of earlier theme songs converted to a regular m4a.</summary>
    public int SongsRepaired { get; set; }

    /// <summary>Gets or sets the number of titles that already had a theme song.</summary>
    public int SongsExisting { get; set; }

    /// <summary>Gets or sets the number of titles ThemerrDB has no theme for.</summary>
    public int NotInThemerrDb { get; set; }

    /// <summary>Gets or sets the number of titles without a TMDb/IMDb id.</summary>
    public int MissingId { get; set; }

    /// <summary>Gets or sets the number of failed theme song downloads.</summary>
    public int SongsFailed { get; set; }

    /// <summary>Gets or sets the number of theme videos downloaded.</summary>
    public int VideosDownloaded { get; set; }

    /// <summary>Gets or sets the number of titles that already had a theme video.</summary>
    public int VideosExisting { get; set; }

    /// <summary>Gets or sets the number of titles without a YouTube trailer in their metadata.</summary>
    public int NoTrailer { get; set; }

    /// <summary>Gets or sets the number of failed theme video downloads.</summary>
    public int VideosFailed { get; set; }
}
