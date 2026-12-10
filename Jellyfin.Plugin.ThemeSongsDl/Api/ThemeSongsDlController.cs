using System.Net.Mime;
using Jellyfin.Plugin.ThemeSongsDl.ScheduledTasks;
using Jellyfin.Plugin.ThemeSongsDl.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.ThemeSongsDl.Api;

/// <summary>
/// Endpoints used by the configuration page. Admins only.
/// </summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("ThemeSongsDl")]
[Produces(MediaTypeNames.Application.Json)]
public class ThemeSongsDlController : ControllerBase
{
    private readonly ITaskManager _taskManager;
    private readonly ThemeService _themeService;

    /// <summary>
    /// Initializes a new instance of the <see cref="ThemeSongsDlController"/> class.
    /// </summary>
    /// <param name="taskManager">The task manager.</param>
    /// <param name="themeService">The theme service.</param>
    public ThemeSongsDlController(ITaskManager taskManager, ThemeService themeService)
    {
        _taskManager = taskManager;
        _themeService = themeService;
    }

    /// <summary>
    /// Starts the download task now. It runs in the background.
    /// </summary>
    /// <returns>No content.</returns>
    [HttpPost("Run")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult Run()
    {
        _taskManager.QueueScheduledTask<DownloadThemeSongsTask>();
        return NoContent();
    }

    /// <summary>
    /// Gets whether a run is in progress and the result of the last run.
    /// </summary>
    /// <returns>The status.</returns>
    [HttpGet("Status")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<StatusResponse> Status()
    {
        return new StatusResponse(_themeService.IsRunning, _themeService.LastRun);
    }

    /// <summary>
    /// The status response.
    /// </summary>
    /// <param name="IsRunning">Whether a run is in progress.</param>
    /// <param name="LastRun">The last finished run, if any.</param>
    public record StatusResponse(bool IsRunning, RunSummary? LastRun);
}
