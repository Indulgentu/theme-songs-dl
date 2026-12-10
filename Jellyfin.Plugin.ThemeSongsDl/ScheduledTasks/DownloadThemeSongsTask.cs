using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ThemeSongsDl.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.ThemeSongsDl.ScheduledTasks;

/// <summary>
/// Scheduled task (Dashboard → Scheduled Tasks) that downloads missing theme songs and videos.
/// </summary>
public class DownloadThemeSongsTask : IScheduledTask
{
    private readonly ThemeService _themeService;

    /// <summary>
    /// Initializes a new instance of the <see cref="DownloadThemeSongsTask"/> class.
    /// </summary>
    /// <param name="themeService">The theme service.</param>
    public DownloadThemeSongsTask(ThemeService themeService)
    {
        _themeService = themeService;
    }

    /// <inheritdoc />
    public string Name => "Download theme songs and videos";

    /// <inheritdoc />
    public string Key => "ThemeSongsDlDownload";

    /// <inheritdoc />
    public string Description => "Downloads theme songs (ThemerrDB) and theme videos (trailers) for titles that do not have them.";

    /// <inheritdoc />
    public string Category => "Theme Songs DL";

    /// <inheritdoc />
    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => _themeService.RunAsync(progress, cancellationToken);

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        // Every night at 03:00, server time.
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(3).Ticks,
        };
    }
}
