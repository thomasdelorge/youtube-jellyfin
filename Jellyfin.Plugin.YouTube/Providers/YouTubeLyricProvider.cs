using Jellyfin.Plugin.YouTube.Helpers;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.Lyrics;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Lyrics;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Providers;

/// <summary>
/// Jellyfin <see cref="ILyricProvider"/> for YouTube / YouTube Music tracks (Revera-style synced LRC + plain lyrics via LRCLIB).
/// </summary>
public class YouTubeLyricProvider : ILyricProvider, IHasOrder
{
    private static readonly Regex SuffixNoiseRegex = new(
        @"\s*[\(\[](?:official\s*(?:music\s*)?video|official\s*audio|lyric\s*video|lyrics|visualizer|hd|4k|hq|explicit|remastered(?:\s*\d{4})?|youtube[^\]]*)[\)\]]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Format, string Content)> LyricsCache = new(StringComparer.Ordinal);
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<YouTubeLyricProvider> _logger;

    public YouTubeLyricProvider(
        IHttpClientFactory httpClientFactory,
        ILogger<YouTubeLyricProvider> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "YouTube / Revera Lyrics";

    /// <inheritdoc />
    public int Order => 1;

    /// <inheritdoc />
    public async Task<IEnumerable<RemoteLyricInfo>> SearchAsync(LyricSearchRequest request, CancellationToken cancellationToken)
    {
        var lyric = await GetLyrics(request, cancellationToken).ConfigureAwait(false);
        if (lyric == null)
        {
            return Array.Empty<RemoteLyricInfo>();
        }

        var id = $"{request.SongName}|{request.ArtistNames?.FirstOrDefault()}|{request.Duration}";
        using var ms = new MemoryStream();
        lyric.Stream.CopyTo(ms);
        var content = System.Text.Encoding.UTF8.GetString(ms.ToArray());
        LyricsCache.SetBounded(id, (lyric.Format, content));
        return new[]
        {
            new RemoteLyricInfo
            {
                Id = id,
                ProviderName = Name,
                Metadata = new LyricMetadata
                {
                    IsSynced = string.Equals(lyric.Format, "lrc", StringComparison.OrdinalIgnoreCase)
                },
                Lyrics = new LyricResponse
                {
                    Format = lyric.Format,
                    Stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content))
                }
            }
        };
    }

    /// <inheritdoc />
    public Task<LyricResponse?> GetLyricsAsync(string id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!LyricsCache.TryGetValue(id, out var cached))
        {
            return Task.FromResult<LyricResponse?>(null);
        }

        return Task.FromResult<LyricResponse?>(new LyricResponse
        {
            Format = cached.Format,
            Stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(cached.Content))
        });
    }

    /// <summary>
    /// Resolves synced or plain lyrics for a <see cref="LyricSearchRequest"/>.
    /// </summary>
    public async Task<LyricResponse?> GetLyrics(LyricSearchRequest request, CancellationToken cancellationToken)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.SongName))
        {
            return null;
        }

        var (cleanTitle, cleanArtist) = NormalizeTrackAndArtist(
            request.SongName,
            request.ArtistNames?.FirstOrDefault());

        if (string.IsNullOrWhiteSpace(cleanTitle))
        {
            return null;
        }

        int? durationSeconds = request.Duration.HasValue && request.Duration.Value > 0
            ? (int)Math.Round(TimeSpan.FromTicks(request.Duration.Value).TotalSeconds)
            : null;

        var (synced, plain, _) = await FetchLyricsAsync(
            cleanTitle,
            cleanArtist,
            request.AlbumName,
            durationSeconds,
            cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(synced))
        {
            return new LyricResponse
            {
                Format = "lrc",
                Stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(synced))
            };
        }

        if (!string.IsNullOrWhiteSpace(plain))
        {
            return new LyricResponse
            {
                Format = "txt",
                Stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(plain))
            };
        }

        return null;
    }

    internal async Task<(string? SyncedLyrics, string? PlainLyrics, string Source)> FetchLyricsAsync(
        string title,
        string? artist,
        string? album,
        int? durationSeconds,
        CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient("YouTube");

        // 1. Exact match via LRCLIB /api/get
        if (!string.IsNullOrWhiteSpace(artist))
        {
            var queryParts = new List<string>
            {
                $"track_name={Uri.EscapeDataString(title)}",
                $"artist_name={Uri.EscapeDataString(artist)}"
            };

            if (!string.IsNullOrWhiteSpace(album))
            {
                queryParts.Add($"album_name={Uri.EscapeDataString(album)}");
            }

            if (durationSeconds.HasValue && durationSeconds.Value > 0)
            {
                queryParts.Add($"duration={durationSeconds.Value}");
            }

            var exactUrl = $"https://lrclib.net/api/get?{string.Join("&", queryParts)}";
            var exactResult = await QueryLrcLibSingleAsync(client, exactUrl, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(exactResult.Synced) || !string.IsNullOrWhiteSpace(exactResult.Plain))
            {
                return (exactResult.Synced, exactResult.Plain, "lrclib-exact");
            }
        }

        // 2. Fuzzy search fallback via LRCLIB /api/search
        var searchQuery = string.IsNullOrWhiteSpace(artist) ? title : $"{artist} {title}";
        var searchUrl = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(searchQuery)}";
        var searchResult = await QueryLrcLibSearchAsync(client, searchUrl, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(searchResult.Synced) || !string.IsNullOrWhiteSpace(searchResult.Plain))
        {
            return (searchResult.Synced, searchResult.Plain, "lrclib-search");
        }

        return (null, null, "none");
    }

    internal static (string Title, string? Artist) NormalizeTrackAndArtist(string rawTitle, string? rawArtist)
    {
        var title = SuffixNoiseRegex.Replace(rawTitle ?? string.Empty, string.Empty).Trim();
        var artist = string.IsNullOrWhiteSpace(rawArtist) ? null : rawArtist.Trim();

        if (string.IsNullOrWhiteSpace(artist) && title.Contains(" - ", StringComparison.Ordinal))
        {
            var parts = title.Split(" - ", 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[0]) && !string.IsNullOrWhiteSpace(parts[1]))
            {
                artist = parts[0];
                title = parts[1];
            }
        }

        return (title, artist);
    }

    private async Task<(string? Synced, string? Plain)> QueryLrcLibSingleAsync(
        HttpClient client,
        string url,
        CancellationToken cancellationToken)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("Jellyfin-YouTube-Plugin/1.3 (Revera-Lyrics)");
            using var resp = await client.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound || !resp.IsSuccessStatusCode)
            {
                return (null, null);
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            return ExtractLyricsFromElement(doc.RootElement);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "LRCLIB exact lookup failed for {Url}", url);
            return (null, null);
        }
    }

    private async Task<(string? Synced, string? Plain)> QueryLrcLibSearchAsync(
        HttpClient client,
        string url,
        CancellationToken cancellationToken)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("Jellyfin-YouTube-Plugin/1.3 (Revera-Lyrics)");
            using var resp = await client.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (null, null);
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return (null, null);
            }

            (string? Synced, string? Plain) fallback = (null, null);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var candidate = ExtractLyricsFromElement(el);
                if (!string.IsNullOrWhiteSpace(candidate.Synced))
                {
                    return candidate;
                }

                if (string.IsNullOrWhiteSpace(fallback.Plain) && !string.IsNullOrWhiteSpace(candidate.Plain))
                {
                    fallback = candidate;
                }
            }

            return fallback;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "LRCLIB search lookup failed for {Url}", url);
            return (null, null);
        }
    }

    internal static (string? Synced, string? Plain) ExtractLyricsFromElement(JsonElement el)
    {
        var synced = el.TryGetProperty("syncedLyrics", out var sProp) && sProp.ValueKind == JsonValueKind.String
            ? sProp.GetString()
            : null;
        var plain = el.TryGetProperty("plainLyrics", out var pProp) && pProp.ValueKind == JsonValueKind.String
            ? pProp.GetString()
            : null;

        return (
            string.IsNullOrWhiteSpace(synced) ? null : synced,
            string.IsNullOrWhiteSpace(plain) ? null : plain
        );
    }
}
