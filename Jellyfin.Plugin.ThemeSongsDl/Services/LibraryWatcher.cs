using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ThemeSongsDl.Services;

/// <summary>
/// Handles movies and series soon after Jellyfin adds them, instead of waiting for the nightly task.
/// </summary>
/// <remarks>
/// Jellyfin adds a title first and fetches its metadata (TMDb id, trailers) a little later, so a title is
/// handled only once it has had no changes for <see cref="SettleTime"/>.
/// </remarks>
public sealed class LibraryWatcher : IHostedService, IDisposable
{
    private static readonly TimeSpan SettleTime = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);

    private readonly ILibraryManager _libraryManager;
    private readonly ThemeService _themeService;
    private readonly ILogger<LibraryWatcher> _logger;
    private readonly ConcurrentDictionary<Guid, DateTime> _pending = new();
    private readonly CancellationTokenSource _stopping = new();
    private Task? _loop;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryWatcher"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="themeService">The theme service.</param>
    /// <param name="logger">The logger.</param>
    public LibraryWatcher(ILibraryManager libraryManager, ThemeService themeService, ILogger<LibraryWatcher> logger)
    {
        _libraryManager = libraryManager;
        _themeService = themeService;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded += OnItemChanged;
        _libraryManager.ItemUpdated += OnItemChanged;
        _loop = Task.Run(() => LoopAsync(_stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded -= OnItemChanged;
        _libraryManager.ItemUpdated -= OnItemChanged;
        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            await Task.WhenAny(_loop, Task.Delay(Timeout.Infinite, cancellationToken)).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _stopping.Dispose();
    }

    private void OnItemChanged(object? sender, ItemChangeEventArgs e)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null
            || !config.ProcessNewItems
            || (!config.EnableThemeSongs && !config.EnableThemeVideos)
            || e.Item is not (Movie or Series)
            || e.Item.IsVirtualItem)
        {
            return;
        }

        // Each change restarts the wait for this title.
        _pending[e.Item.Id] = DateTime.UtcNow;
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);

                var ready = new List<Guid>();
                foreach (var entry in _pending.Where(p => DateTime.UtcNow - p.Value >= SettleTime).ToList())
                {
                    // Removes the entry only if the title has not changed again in the meantime.
                    if (((ICollection<KeyValuePair<Guid, DateTime>>)_pending).Remove(entry))
                    {
                        ready.Add(entry.Key);
                    }
                }

                if (ready.Count > 0)
                {
                    await _themeService.ProcessItemsAsync(ready, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Theme Songs DL: handling new titles failed");
            }
        }
    }
}
