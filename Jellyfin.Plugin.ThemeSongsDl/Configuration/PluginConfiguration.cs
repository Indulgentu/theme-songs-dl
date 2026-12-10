using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.ThemeSongsDl.Configuration;

/// <summary>
/// Plugin settings, edited on the plugin's configuration page.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether theme songs are downloaded (from ThemerrDB).
    /// </summary>
    public bool EnableThemeSongs { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether theme videos are downloaded (the title's trailer).
    /// </summary>
    public bool EnableThemeVideos { get; set; }

    /// <summary>
    /// Gets or sets the maximum height of downloaded theme videos, e.g. 720 for 720p.
    /// </summary>
    public int ThemeVideoMaxHeight { get; set; } = 720;

    /// <summary>
    /// Gets or sets the maximum length of a theme video in seconds. Longer trailers are cut to this length.
    /// 0 keeps the whole trailer.
    /// </summary>
    public int ThemeVideoMaxSeconds { get; set; } = 60;

    /// <summary>
    /// Gets or sets a value indicating whether new titles are handled as soon as Jellyfin adds them,
    /// instead of waiting for the nightly task.
    /// </summary>
    public bool ProcessNewItems { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether TV series are included.
    /// </summary>
    public bool IncludeSeries { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether movies are included.
    /// </summary>
    public bool IncludeMovies { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether yt-dlp is tried when the built-in downloader fails.
    /// </summary>
    public bool UseYtDlpFallback { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the plugin may download and update yt-dlp itself.
    /// </summary>
    public bool AutoDownloadYtDlp { get; set; } = true;

    /// <summary>
    /// Gets or sets an optional path to an existing yt-dlp executable. Empty means automatic.
    /// </summary>
    public string YtDlpPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets how many days to wait before asking ThemerrDB again about a title it did not have.
    /// </summary>
    public int RecheckMissingAfterDays { get; set; } = 7;
}
