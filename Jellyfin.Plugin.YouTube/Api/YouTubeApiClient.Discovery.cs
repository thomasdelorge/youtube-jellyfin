using Jellyfin.Plugin.YouTube.Helpers;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.YouTube.Configuration;
using Jellyfin.Plugin.YouTube.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Api;

public sealed record YouTubeSearchAllResult(
    List<YouTubeVideoItem> Videos,
    List<YouTubeChannelItem> Channels,
    List<YouTubePlaylistItem> Playlists);

public partial class YouTubeApiClient
{
    public async Task<YouTubeSearchAllResult> SearchAllAsync(
        string query,
        int maxResults = 20,
        CancellationToken cancellationToken = default)
    {
        var videos = new List<YouTubeVideoItem>();
        var channels = new List<YouTubeChannelItem>();
        var playlists = new List<YouTubePlaylistItem>();

        if (string.IsNullOrWhiteSpace(query))
        {
            return new YouTubeSearchAllResult(videos, channels, playlists);
        }

        try
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var payload = JsonSerializer.Serialize(new
            {
                context = new
                {
                    client = new
                    {
                        clientName = "WEB",
                        clientVersion = "2.20250101.00.00",
                        hl = config.PreferredLanguage.Split('-')[0],
                        gl = config.PreferredRegion
                    }
                },
                query
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/search?prettyPrint=false")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };

            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new YouTubeSearchAllResult(videos, channels, playlists);
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            ExtractAllFromSearchJson(doc.RootElement, videos, channels, playlists, maxResults);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "YouTube SearchAllAsync failed for {Query}", query);
        }

        return new YouTubeSearchAllResult(videos, channels, playlists);
    }

    public async Task<List<YouTubeVideoItem>> GetRelatedVideosAsync(
        string videoId,
        int maxResults = 15,
        CancellationToken cancellationToken = default)
    {
        var cacheKey = $"related_{videoId}";
        if (_cache.TryGetValue(cacheKey, out var cached) &&
            (DateTime.UtcNow - cached.CachedAt).TotalMinutes < 15 &&
            cached.Data is List<YouTubeVideoItem> cachedList)
        {
            return cachedList.Take(maxResults).ToList();
        }

        var list = new List<YouTubeVideoItem>();
        if (string.IsNullOrWhiteSpace(videoId))
        {
            return list;
        }

        try
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var payload = JsonSerializer.Serialize(new
            {
                context = new
                {
                    client = new
                    {
                        clientName = "WEB",
                        clientVersion = "2.20250101.00.00",
                        hl = config.PreferredLanguage.Split('-')[0],
                        gl = config.PreferredRegion
                    }
                },
                videoId
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/next?prettyPrint=false")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };

            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                ExtractVideosFromInnertubeJson(doc.RootElement, list, maxResults);
                ExtractLockupVideos(doc.RootElement, list, maxResults);
                list.RemoveAll(v => string.Equals(v.VideoId, videoId, StringComparison.OrdinalIgnoreCase));
                if (list.Count > 0)
                {
                    _cache.SetBounded(cacheKey, (list, DateTime.UtcNow));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Innertube /next related lookup failed for {VideoId}", videoId);
        }

        return list;
    }

    public async Task<string?> ResolveHandleToChannelIdAsync(string handleOrUrl, CancellationToken cancellationToken = default)
    {
        var url = handleOrUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? handleOrUrl
            : $"https://www.youtube.com/{handleOrUrl.TrimStart('/')}";

        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                context = new { client = new { clientName = "WEB", clientVersion = "2.20250101.00.00" } },
                url
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/navigation/resolve_url?prettyPrint=false")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("endpoint", out var ep) &&
                ep.TryGetProperty("browseEndpoint", out var be) &&
                be.TryGetProperty("browseId", out var bid))
            {
                return bid.GetString();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Handle resolution failed for {Handle}", handleOrUrl);
        }

        return null;
    }

    private static void ExtractAllFromSearchJson(
        JsonElement el,
        List<YouTubeVideoItem> videos,
        List<YouTubeChannelItem> channels,
        List<YouTubePlaylistItem> playlists,
        int maxResults)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            if (el.TryGetProperty("channelRenderer", out var cr) &&
                cr.TryGetProperty("channelId", out var cidProp))
            {
                var cid = cidProp.GetString();
                if (!string.IsNullOrWhiteSpace(cid) && channels.All(c => c.ChannelId != cid) && channels.Count < 8)
                {
                    var title = ExtractText(cr, "title") ?? cid;
                    var desc = ExtractText(cr, "descriptionSnippet") ?? string.Empty;
                    var thumb = ExtractThumb(cr);
                    channels.Add(new YouTubeChannelItem { ChannelId = cid, Title = title, Description = desc, ThumbnailUrl = thumb });
                }
            }

            if (el.TryGetProperty("playlistRenderer", out var pr) &&
                pr.TryGetProperty("playlistId", out var pidProp))
            {
                var pid = pidProp.GetString();
                if (!string.IsNullOrWhiteSpace(pid) && playlists.All(p => p.PlaylistId != pid) && playlists.Count < 8)
                {
                    var title = ExtractText(pr, "title") ?? pid;
                    var countText = ExtractText(pr, "videoCount") ?? "0";
                    int.TryParse(new string(countText.Where(char.IsDigit).ToArray()), out var cnt);
                    var thumb = ExtractThumb(pr);
                    playlists.Add(new YouTubePlaylistItem { PlaylistId = pid, Title = title, ItemCount = cnt, ThumbnailUrl = thumb });
                }
            }

            foreach (var prop in el.EnumerateObject())
            {
                ExtractAllFromSearchJson(prop.Value, videos, channels, playlists, maxResults);
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                ExtractAllFromSearchJson(item, videos, channels, playlists, maxResults);
            }
        }

        if (videos.Count == 0)
        {
            ExtractVideosFromInnertubeJson(el, videos, maxResults);
        }
    }

    private static string? ExtractText(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var p)) return null;
        if (p.TryGetProperty("simpleText", out var st)) return st.GetString();
        if (p.TryGetProperty("runs", out var runs) && runs.ValueKind == JsonValueKind.Array)
        {
            return string.Concat(runs.EnumerateArray().Select(r => r.TryGetProperty("text", out var t) ? t.GetString() : string.Empty));
        }
        return null;
    }

    private static string ExtractThumb(JsonElement obj)
    {
        if (obj.TryGetProperty("thumbnail", out var th) &&
            th.TryGetProperty("thumbnails", out var arr) &&
            arr.ValueKind == JsonValueKind.Array)
        {
            var last = arr.EnumerateArray().LastOrDefault();
            if (last.ValueKind == JsonValueKind.Object && last.TryGetProperty("url", out var u))
            {
                var s = u.GetString() ?? string.Empty;
                return s.StartsWith("//", StringComparison.Ordinal) ? $"https:{s}" : s;
            }
        }

        return string.Empty;
    }

    private static void ExtractLockupVideos(JsonElement el, List<YouTubeVideoItem> videos, int maxResults)
    {
        if (videos.Count >= maxResults) return;

        if (el.ValueKind == JsonValueKind.Object)
        {
            if (el.TryGetProperty("lockupViewModel", out var lv) &&
                lv.TryGetProperty("contentId", out var cidEl))
            {
                var vid = cidEl.GetString();
                var cType = lv.TryGetProperty("contentType", out var ctEl) ? ctEl.GetString() : null;
                if (!string.IsNullOrWhiteSpace(vid) && vid.Length == 11 &&
                    (string.IsNullOrWhiteSpace(cType) || cType.Contains("VIDEO", StringComparison.OrdinalIgnoreCase)) &&
                    videos.All(v => v.VideoId != vid))
                {
                    var title = vid;
                    var channel = string.Empty;
                    if (lv.TryGetProperty("metadata", out var md) &&
                        md.TryGetProperty("lockupMetadataViewModel", out var lmd))
                    {
                        if (lmd.TryGetProperty("title", out var tEl) && tEl.TryGetProperty("content", out var tc))
                        {
                            title = tc.GetString() ?? vid;
                        }

                        if (lmd.TryGetProperty("image", out var imgEl) &&
                            imgEl.TryGetProperty("decoratedAvatarViewModel", out var dav) &&
                            dav.TryGetProperty("a11yLabel", out var al))
                        {
                            var lbl = al.GetString() ?? string.Empty;
                            if (lbl.StartsWith("Go to channel ", StringComparison.OrdinalIgnoreCase))
                            {
                                channel = lbl["Go to channel ".Length..].Trim();
                            }
                        }
                    }

                    videos.Add(new YouTubeVideoItem
                    {
                        VideoId = vid,
                        Title = title,
                        ChannelTitle = channel,
                        ThumbnailUrl = $"https://i.ytimg.com/vi/{vid}/hqdefault.jpg"
                    });
                }
            }

            foreach (var prop in el.EnumerateObject())
            {
                ExtractLockupVideos(prop.Value, videos, maxResults);
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                ExtractLockupVideos(item, videos, maxResults);
            }
        }
    }
}
