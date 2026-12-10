using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.ThemeSongsDl.Services;

/// <summary>
/// Looks up theme songs in ThemerrDB (https://github.com/Themerr/ThemerrDB).
/// </summary>
public class ThemerrDbClient
{
    private const string BaseUrl = "https://themerr.lizardbyte.dev/ThemerrDB/";

    private readonly IHttpClientFactory _httpClientFactory;

    /// <summary>
    /// Initializes a new instance of the <see cref="ThemerrDbClient"/> class.
    /// </summary>
    /// <param name="httpClientFactory">The http client factory.</param>
    public ThemerrDbClient(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    /// <summary>
    /// Builds the ThemerrDB path (without base url) for a lookup, e.g. "tv_shows/themoviedb/1396".
    /// </summary>
    /// <param name="mediaType">"tv_shows" or "movies".</param>
    /// <param name="database">"themoviedb" or "imdb".</param>
    /// <param name="id">The provider id.</param>
    /// <returns>The lookup key.</returns>
    public static string GetKey(string mediaType, string database, string id)
        => $"{mediaType}/{database}/{Uri.EscapeDataString(id.Trim())}";

    /// <summary>
    /// Gets the YouTube URL of the theme song for a ThemerrDB key.
    /// </summary>
    /// <param name="key">A key from <see cref="GetKey"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The lookup result.</returns>
    public async Task<ThemerrDbResult> GetThemeUrlAsync(string key, CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(nameof(ThemerrDbClient));
        using var response = await client
            .GetAsync(new Uri(BaseUrl + key + ".json"), cancellationToken)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return ThemerrDbResult.NotFound;
        }

        response.EnsureSuccessStatusCode();

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (json.RootElement.TryGetProperty("youtube_theme_url", out var url)
                && url.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(url.GetString()))
            {
                return new ThemerrDbResult(url.GetString());
            }
        }

        return ThemerrDbResult.NotFound;
    }
}

/// <summary>
/// The result of a ThemerrDB lookup.
/// </summary>
/// <param name="YoutubeUrl">The YouTube URL, or null when ThemerrDB has no theme for the title.</param>
public record ThemerrDbResult(string? YoutubeUrl)
{
    /// <summary>
    /// Gets a result for a title ThemerrDB does not have.
    /// </summary>
    public static ThemerrDbResult NotFound { get; } = new((string?)null);
}
