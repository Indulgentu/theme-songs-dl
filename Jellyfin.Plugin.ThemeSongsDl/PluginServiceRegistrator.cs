using Jellyfin.Plugin.ThemeSongsDl.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.ThemeSongsDl;

/// <summary>
/// Registers the plugin's services with Jellyfin.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<ThemerrDbClient>();
        serviceCollection.AddSingleton<Ffmpeg>();
        serviceCollection.AddSingleton<YtDlpManager>();
        serviceCollection.AddSingleton<YoutubeDownloader>();
        serviceCollection.AddSingleton<ThemeService>();
        serviceCollection.AddHostedService<LibraryWatcher>();
    }
}
