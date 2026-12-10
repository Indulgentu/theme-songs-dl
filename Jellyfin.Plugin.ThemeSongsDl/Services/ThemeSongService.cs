using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ThemeSongsDl.Services;

/// <summary>
/// Finds series and movies without a theme song and downloads one from ThemerrDB.
/// </summary>
public class ThemeSongService
{
    /// <summary>
    /// The file name written next to the media.
    /// </summary>
    public const string ThemeFileName = "theme.m4a";

    private const string TempFileName = ".theme-songs-dl.tmp.m4a";
    private static readonly TimeSpan DelayBetweenDownloads = TimeSpan.FromSeconds(1);

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".m4a", ".m4b", ".aac", ".ogg", ".oga", ".opus", ".flac", ".wav", ".wma", ".mka", ".alac", ".ape", ".wv",
    };

    private static readonly EnumerationOptions CaseInsensitive = new() { MatchCasing = MatchCasing.CaseInsensitive };

    private readonly ILibraryManager _libraryManager;
    private readonly ThemerrDbClient _themerrDb;
    private readonly AudioDownloader _downloader;
    private readonly ILogger<ThemeSongService> _logger;
    private readonly string _missingCachePath;
    private readonly SemaphoreSlim _runLock = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="ThemeSongService"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="themerrDb">The ThemerrDB client.</param>
    /// <param name="downloader">The audio downloader.</param>
    /// <param name="applicationPaths">The application paths.</param>
    /// <param name="logger">The logger.</param>
    public ThemeSongService(
        ILibraryManager libraryManager,
        ThemerrDbClient themerrDb,
        AudioDownloader downloader,
        IApplicationPaths applicationPaths,
        ILogger<ThemeSongService> logger)
    {
        _libraryManager = libraryManager;
        _themerrDb = themerrDb;
        _downloader = downloader;
        _logger = logger;
        _missingCachePath = Path.Combine(applicationPaths.PluginConfigurationsPath, "ThemeSongsDl", "missing.json");
    }

    /// <summary>
    /// Gets a value indicating whether a run is in progress.
    /// </summary>
    public bool IsRunning => _runLock.CurrentCount == 0;

    /// <summary>
    /// Gets the summary of the last finished run, if any.
    /// </summary>
    public RunSummary? LastRun { get; private set; }

    /// <summary>
    /// Downloads missing theme songs for the whole library.
    /// </summary>
    /// <param name="progress">The progress reporter (0-100).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the run ends.</returns>
    public async Task RunAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (!await _runLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogInformation("Theme song download is already running");
            return;
        }

        var summary = new RunSummary { StartedUtc = DateTime.UtcNow };
        try
        {
            await RunCoreAsync(summary, progress, cancellationToken).ConfigureAwait(false);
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
            _runLock.Release();
            _logger.LogInformation(
                "Theme songs: {Downloaded} downloaded, {Existing} already had one, {NotFound} not in ThemerrDB, {NoId} without a usable id, {Shared} in shared folders, {Failed} failed",
                summary.Downloaded,
                summary.AlreadyHadTheme,
                summary.NotInThemerrDb,
                summary.MissingId,
                summary.SharedFolder,
                summary.Failed);
        }
    }

    private async Task RunCoreAsync(RunSummary summary, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new Configuration.PluginConfiguration();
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
            _logger.LogInformation("Theme songs: both series and movies are turned off in the settings");
            return;
        }

        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = kinds.ToArray(),
            IsVirtualItem = false,
            Recursive = true,
        });

        // A theme file applies to everything in its folder, so movies that share a folder are skipped.
        var movieCountByFolder = items
            .OfType<Movie>()
            .Select(GetItemFolder)
            .Where(folder => folder is not null)
            .GroupBy(folder => folder!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var missing = LoadMissingCache();
        var recheckAfter = TimeSpan.FromDays(Math.Max(0, config.RecheckMissingAfterDays));

        for (var i = 0; i < items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress.Report(100.0 * i / items.Count);

            var item = items[i];
            summary.Checked++;
            try
            {
                await ProcessItemAsync(item, summary, movieCountByFolder, missing, recheckAfter, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                summary.Failed++;
                _logger.LogWarning(e, "Theme song download failed for {Name}", item.Name);
            }
        }

        SaveMissingCache(missing);
        progress.Report(100);
    }

    private async Task ProcessItemAsync(
        BaseItem item,
        RunSummary summary,
        Dictionary<string, int> movieCountByFolder,
        Dictionary<string, DateTime> missing,
        TimeSpan recheckAfter,
        CancellationToken cancellationToken)
    {
        var folder = GetItemFolder(item);
        if (folder is null || !Directory.Exists(folder))
        {
            summary.Failed++;
            _logger.LogWarning("Theme songs: folder for {Name} not found ({Path})", item.Name, item.Path);
            return;
        }

        if (HasThemeSong(folder))
        {
            summary.AlreadyHadTheme++;
            return;
        }

        if (item is Movie && (movieCountByFolder.GetValueOrDefault(folder) > 1 || IsLibraryRoot(item, folder)))
        {
            summary.SharedFolder++;
            _logger.LogDebug("Theme songs: skipping {Name}, the movie is not in a folder of its own", item.Name);
            return;
        }

        var key = GetThemerrDbKey(item);
        if (key is null)
        {
            summary.MissingId++;
            _logger.LogInformation(
                "Theme songs: skipping {Name}, it has no {Id} id. Enable the TMDb metadata provider for this library and refresh its metadata.",
                item.Name,
                item is Series ? "TMDb" : "TMDb or IMDb");
            return;
        }

        if (missing.TryGetValue(key, out var checkedUtc) && DateTime.UtcNow - checkedUtc < recheckAfter)
        {
            summary.NotInThemerrDb++;
            return;
        }

        var result = await _themerrDb.GetThemeUrlAsync(key, cancellationToken).ConfigureAwait(false);
        if (result.YoutubeUrl is null)
        {
            missing[key] = DateTime.UtcNow;
            summary.NotInThemerrDb++;
            _logger.LogDebug("Theme songs: {Name} is not in ThemerrDB ({Key})", item.Name, key);
            return;
        }

        missing.Remove(key);

        var tempPath = Path.Combine(folder, TempFileName);
        var themePath = Path.Combine(folder, ThemeFileName);
        string downloader;
        try
        {
            downloader = await _downloader.DownloadAsync(result.YoutubeUrl, tempPath, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, themePath, overwrite: false);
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

        summary.Downloaded++;
        _logger.LogInformation("Theme songs: saved theme for {Name} from {Url} using {Downloader}", item.Name, result.YoutubeUrl, downloader);

        // Let Jellyfin pick up the new theme file. A later library scan also finds it if this fails.
        try
        {
            await item.RefreshMetadata(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning(e, "Theme songs: could not refresh {Name} after saving its theme", item.Name);
        }

        await Task.Delay(DelayBetweenDownloads, cancellationToken).ConfigureAwait(false);
    }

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

    private static bool HasThemeSong(string folder)
    {
        var hasThemeFile = Directory.EnumerateFiles(folder, "theme.*", CaseInsensitive)
            .Any(file => AudioExtensions.Contains(Path.GetExtension(file)));
        if (hasThemeFile)
        {
            return true;
        }

        var themeMusicFolder = Directory.EnumerateDirectories(folder, "theme-music", CaseInsensitive).FirstOrDefault();
        return themeMusicFolder is not null && Directory.EnumerateFiles(themeMusicFolder).Any();
    }

    private bool IsLibraryRoot(BaseItem item, string folder)
    {
        return _libraryManager.GetCollectionFolders(item)
            .SelectMany(library => library.PhysicalLocations)
            .Any(root => string.Equals(Path.TrimEndingDirectorySeparator(root), folder, StringComparison.Ordinal));
    }

    private Dictionary<string, DateTime> LoadMissingCache()
    {
        try
        {
            if (File.Exists(_missingCachePath))
            {
                return JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(_missingCachePath))
                    ?? new Dictionary<string, DateTime>();
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e, "Could not read {Path}; starting with an empty cache", _missingCachePath);
        }

        return new Dictionary<string, DateTime>();
    }

    private void SaveMissingCache(Dictionary<string, DateTime> missing)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_missingCachePath)!);
            File.WriteAllText(_missingCachePath, JsonSerializer.Serialize(missing));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e, "Could not write {Path}", _missingCachePath);
        }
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

    /// <summary>Gets or sets the number of theme songs downloaded.</summary>
    public int Downloaded { get; set; }

    /// <summary>Gets or sets the number of titles that already had a theme song.</summary>
    public int AlreadyHadTheme { get; set; }

    /// <summary>Gets or sets the number of titles ThemerrDB has no theme for.</summary>
    public int NotInThemerrDb { get; set; }

    /// <summary>Gets or sets the number of titles without a TMDb/IMDb id.</summary>
    public int MissingId { get; set; }

    /// <summary>Gets or sets the number of movies skipped because they share a folder.</summary>
    public int SharedFolder { get; set; }

    /// <summary>Gets or sets the number of failures.</summary>
    public int Failed { get; set; }
}
