using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.ThemeSongsDl.Configuration;

/// <summary>
/// Plugin settings, edited on the plugin's configuration page.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether theme songs are downloaded for TV series.
    /// </summary>
    public bool IncludeSeries { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether theme songs are downloaded for movies.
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
