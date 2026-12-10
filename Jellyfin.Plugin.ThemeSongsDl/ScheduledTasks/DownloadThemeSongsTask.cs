using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ThemeSongsDl.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.ThemeSongsDl.ScheduledTasks;

/// <summary>
/// Scheduled task (Dashboard → Scheduled Tasks) that downloads missing theme songs.
/// </summary>
public class DownloadThemeSongsTask : IScheduledTask
{
    private readonly ThemeSongService _themeSongService;

    /// <summary>
    /// Initializes a new instance of the <see cref="DownloadThemeSongsTask"/> class.
    /// </summary>
    /// <param name="themeSongService">The theme song service.</param>
    public DownloadThemeSongsTask(ThemeSongService themeSongService)
    {
        _themeSongService = themeSongService;
    }

    /// <inheritdoc />
    public string Name => "Download theme songs";

    /// <inheritdoc />
    public string Key => "ThemeSongsDlDownload";

    /// <inheritdoc />
    public string Description => "Downloads theme songs from ThemerrDB for TV shows and movies that do not have one.";

    /// <inheritdoc />
    public string Category => "Theme Songs DL";

    /// <inheritdoc />
    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => _themeSongService.RunAsync(progress, cancellationToken);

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
