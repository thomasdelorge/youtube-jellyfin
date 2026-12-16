using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.YouTube.Api;
using Jellyfin.Plugin.YouTube.Helpers;
using Jellyfin.Plugin.YouTube.Configuration;
using Jellyfin.Plugin.YouTube.Models;
using Jellyfin.Plugin.YouTube.Providers;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.YouTube.Virtual;

public enum YouTubeVirtualKind
{
    Video,
    Audio,
    Channel,
    Playlist
}

public sealed record YouTubeVirtualEntry(
    Guid VirtualId,
    YouTubeVirtualKind Kind,
    string VideoId,
    YouTubeVideoItem Video,
    DateTime CachedAtUtc,
    YouTubeChannelItem? Channel = null,
    YouTubePlaylistItem? Playlist = null);

/// <summary>
/// Thread-safe deterministic GUID &amp; metadata cache for virtual YouTube Videos and YouTube Music Tracks.
/// Models YouTube natively (Channel, Duration, RYD rating, SponsorBlock, Audio.m4a) without bulk .strm files.
/// </summary>
public sealed class YouTubeVirtualStore
{
    private static readonly TimeSpan EntryTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan SearchCacheTtl = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<Guid, YouTubeVirtualEntry> _entries = new();
    private readonly ConcurrentDictionary<string, (List<YouTubeVideoItem> Items, DateTime CachedAt)> _searchCache = new(StringComparer.OrdinalIgnoreCase);

    public static Guid CreateVirtualGuid(YouTubeVirtualKind kind, string videoId)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes($"yt:{kind}:{videoId}"));
        return new Guid(hash);
    }

    public YouTubeVirtualEntry Register(YouTubeVideoItem video, YouTubeVirtualKind kind = YouTubeVirtualKind.Video)
    {
        var id = CreateVirtualGuid(kind, video.VideoId);
        var entry = new YouTubeVirtualEntry(id, kind, video.VideoId, video, DateTime.UtcNow);
        _entries[id] = entry;
        EvictIfNeeded();
        return entry;
    }

    public YouTubeVirtualEntry RegisterChannel(YouTubeChannelItem channel)
    {
        var id = CreateVirtualGuid(YouTubeVirtualKind.Channel, channel.ChannelId);
        var entry = new YouTubeVirtualEntry(
            id,
            YouTubeVirtualKind.Channel,
            channel.ChannelId,
            new YouTubeVideoItem { VideoId = channel.ChannelId, Title = channel.Title, ChannelId = channel.ChannelId, ChannelTitle = channel.Title, ThumbnailUrl = channel.ThumbnailUrl, Description = channel.Description },
            DateTime.UtcNow,
            Channel: channel);
        _entries[id] = entry;
        EvictIfNeeded();
        return entry;
    }

    public YouTubeVirtualEntry RegisterPlaylist(YouTubePlaylistItem playlist)
    {
        var id = CreateVirtualGuid(YouTubeVirtualKind.Playlist, playlist.PlaylistId);
        var entry = new YouTubeVirtualEntry(
            id,
            YouTubeVirtualKind.Playlist,
            playlist.PlaylistId,
            new YouTubeVideoItem { VideoId = playlist.PlaylistId, Title = playlist.Title, ThumbnailUrl = playlist.ThumbnailUrl, Description = playlist.Description },
            DateTime.UtcNow,
            Playlist: playlist);
        _entries[id] = entry;
        EvictIfNeeded();
        return entry;
    }

    public bool TryGet(Guid id, out YouTubeVirtualEntry entry)
    {
        if (_entries.TryGetValue(id, out var found))
        {
            if (DateTime.UtcNow - found.CachedAtUtc < EntryTtl)
            {
                entry = found;
                return true;
            }

            _entries.TryRemove(id, out _);
        }

        entry = default!;
        return false;
    }

    public bool TryGetSearchCache(string key, out List<YouTubeVideoItem> items)
    {
        if (_searchCache.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.CachedAt < SearchCacheTtl)
        {
            items = cached.Items;
            return true;
        }

        items = new List<YouTubeVideoItem>();
        return false;
    }

    public void SetSearchCache(string key, List<YouTubeVideoItem> items)
    {
        _searchCache[key] = (items, DateTime.UtcNow);
        if (_searchCache.Count > ResourceLimits.MaxCacheEntries)
        {
            _searchCache.Clear();
        }
        else if (_searchCache.Count > 256)
        {
            var cutoff = DateTime.UtcNow - SearchCacheTtl;
            foreach (var kv in _searchCache)
            {
                if (kv.Value.CachedAt < cutoff)
                {
                    _searchCache.TryRemove(kv.Key, out _);
                }
            }
        }
    }

    public static BaseItemDto ToBaseItemDto(YouTubeVirtualEntry entry)
    {
        if (entry.Kind == YouTubeVirtualKind.Channel)
        {
            var ch = entry.Channel!;
            return new BaseItemDto
            {
                Id = entry.VirtualId,
                Name = $"📺 {ch.Title}",
                Overview = ch.Description,
                Type = BaseItemKind.Series,
                IsFolder = true,
                ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["YouTubeChannel"] = ch.ChannelId },
                ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "yt-v1" },
                CanDownload = false,
                CanDelete = false
            };
        }

        if (entry.Kind == YouTubeVirtualKind.Playlist)
        {
            var pl = entry.Playlist!;
            return new BaseItemDto
            {
                Id = entry.VirtualId,
                Name = $"📁 {pl.Title}",
                Overview = pl.Description,
                Type = BaseItemKind.Series,
                IsFolder = true,
                ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["YouTubePlaylist"] = pl.PlaylistId },
                ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "yt-v1" },
                CanDownload = false,
                CanDelete = false
            };
        }

        var v = entry.Video;
        var isAudio = entry.Kind == YouTubeVirtualKind.Audio;
        var title = !string.IsNullOrWhiteSpace(v.ChannelTitle) && !v.Title.Contains(v.ChannelTitle, StringComparison.OrdinalIgnoreCase)
            ? $"{v.Title} — {v.ChannelTitle}"
            : v.Title;

        float? rating = null;
        if (v.DislikeStats != null && (v.DislikeStats.Likes + v.DislikeStats.Dislikes) > 0)
        {
            rating = (float)Math.Round((double)v.DislikeStats.Likes / (v.DislikeStats.Likes + v.DislikeStats.Dislikes) * 10.0, 1);
        }

        var providerIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["YouTubeId"] = v.VideoId
        };
        if (!string.IsNullOrWhiteSpace(v.ChannelId))
        {
            providerIds["YouTubeChannel"] = v.ChannelId;
        }

        var dto = new BaseItemDto
        {
            Id = entry.VirtualId,
            Name = isAudio ? $"🎵 {title}" : title,
            SeriesName = v.ChannelTitle,
            Overview = YouTubeApiClient.FormatRichOverview(v, v.DislikeStats, v.SponsorSegments),
            Type = isAudio ? BaseItemKind.Audio : BaseItemKind.Episode,
            MediaType = isAudio ? MediaType.Audio : MediaType.Video,
            IsFolder = false,
            PremiereDate = v.PublishedAt,
            CommunityRating = rating,
            RunTimeTicks = v.DurationSeconds > 0 ? TimeSpan.FromSeconds(v.DurationSeconds).Ticks : null,
            ProviderIds = providerIds,
            ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "yt-v1" },
            CanDownload = false,
            CanDelete = false
        };

        if (isAudio && !string.IsNullOrWhiteSpace(v.ChannelTitle))
        {
            dto.Artists = new[] { v.ChannelTitle.Replace(" - Topic", string.Empty, StringComparison.OrdinalIgnoreCase) };
        }

        return dto;
    }

    public static List<MediaSourceInfo> BuildMediaSources(YouTubeStreamInfoDto info, YouTubeVirtualEntry entry, PluginConfiguration config)
    {
        const string internalBaseUrl = "http://127.0.0.1:8096";
        if (entry.Kind == YouTubeVirtualKind.Audio)
        {
            var bitrate = (config.YouTubeMusicPreferredBitrate > 0 ? config.YouTubeMusicPreferredBitrate : 256) * 1000;
            return new List<MediaSourceInfo>
            {
                new()
                {
                    Id = entry.VirtualId.ToString("N"),
                    Name = $"{info.Title} (YouTube Music HQ)",
                    Path = ProxySecurityHelper.SignStreamUrl($"{internalBaseUrl}/api/youtubePlugin/stream/{entry.VideoId}/audio.m4a"),
                    Protocol = MediaProtocol.Http,
                    Container = "m4a",
                    IsRemote = true,
                    SupportsDirectPlay = true,
                    SupportsDirectStream = true,
                    SupportsTranscoding = true,
                    SupportsProbing = false,
                    DefaultAudioStreamIndex = 0,
                    RunTimeTicks = info.DurationSeconds > 0 ? TimeSpan.FromSeconds(info.DurationSeconds).Ticks : null,
                    MediaStreams = new List<MediaStream>
                    {
                        new() { Type = MediaStreamType.Audio, Index = 0, Codec = "aac", Channels = 2, SampleRate = 44100, BitRate = bitrate, Language = "und", Title = "YouTube Music Audio (AAC)", IsDefault = true }
                    }
                }
            };
        }

        var mediaStreams = new List<MediaStream>
        {
            new() { Type = MediaStreamType.Video, Index = 0, Codec = info.VideoCodec, Width = info.Width > 0 ? info.Width : 1920, Height = info.Height > 0 ? info.Height : 1080, IsDefault = true }
        };

        var streamIdx = 1;
        var defaultAudioIdx = 1;
        if (info.AudioTracks != null && info.AudioTracks.Count > 0)
        {
            var prefLang = (config.PreferredLanguage ?? "en").Split('-')[0];
            var hasDefault = false;
            foreach (var a in info.AudioTracks)
            {
                var isDefault = !hasDefault && (a.Language.StartsWith(prefLang, StringComparison.OrdinalIgnoreCase) || a.IsDefault);
                var idx = streamIdx++;
                if (isDefault)
                {
                    hasDefault = true;
                    defaultAudioIdx = idx;
                }
                mediaStreams.Add(new MediaStream
                {
                    Type = MediaStreamType.Audio,
                    Index = idx,
                    Codec = a.Codec,
                    Channels = a.Channels > 0 ? a.Channels : 2,
                    SampleRate = a.SampleRate > 0 ? a.SampleRate : 44100,
                    BitRate = a.Bitrate > 0 ? a.Bitrate : 128000,
                    Language = string.IsNullOrWhiteSpace(a.Language) ? "und" : a.Language,
                    Title = a.Title,
                    IsDefault = isDefault
                });
            }
        }
        else
        {
            mediaStreams.Add(new MediaStream { Type = MediaStreamType.Audio, Index = streamIdx++, Codec = "aac", Language = "und", Title = "YouTube Audio", IsDefault = true });
        }

        if (info.SubtitleTracks != null)
        {
            foreach (var st in info.SubtitleTracks)
            {
                var subUrl = ProxySecurityHelper.SignStreamUrl($"{internalBaseUrl}/api/youtubePlugin/stream/{entry.VideoId}/subtitles/{Uri.EscapeDataString(st.Language)}.vtt");
                mediaStreams.Add(new MediaStream
                {
                    Type = MediaStreamType.Subtitle,
                    Index = streamIdx++,
                    Language = st.Language,
                    Title = st.Title,
                    Codec = "vtt",
                    IsDefault = st.IsDefault,
                    IsExternal = true,
                    DeliveryMethod = SubtitleDeliveryMethod.External,
                    Path = subUrl,
                    DeliveryUrl = subUrl
                });
            }
        }

        var directUrl = !string.IsNullOrWhiteSpace(info.HlsManifestUrl)
            ? info.HlsManifestUrl
            : (!string.IsNullOrWhiteSpace(info.DirectStreamUrl) ? info.DirectStreamUrl : ProxySecurityHelper.SignStreamUrl($"{internalBaseUrl}/api/youtubePlugin/stream/{entry.VideoId}/master.m3u8"));

        return new List<MediaSourceInfo>
        {
            new()
            {
                Id = entry.VirtualId.ToString("N"),
                Name = $"{info.Title} ({info.Height}p Direct)",
                Path = directUrl,
                Protocol = MediaProtocol.Http,
                Container = !string.IsNullOrWhiteSpace(info.HlsManifestUrl) ? "hls" : "mp4",
                IsRemote = true,
                SupportsDirectPlay = true,
                SupportsDirectStream = true,
                SupportsTranscoding = true,
                SupportsProbing = false,
                DefaultAudioStreamIndex = defaultAudioIdx,
                RunTimeTicks = info.DurationSeconds > 0 ? TimeSpan.FromSeconds(info.DurationSeconds).Ticks : null,
                MediaStreams = mediaStreams
            }
        };
    }

    private void EvictIfNeeded()
    {
        if (_entries.Count <= 2000) return;
        var cutoff = DateTime.UtcNow - EntryTtl;
        foreach (var kv in _entries)
        {
            if (kv.Value.CachedAtUtc < cutoff)
            {
                _entries.TryRemove(kv.Key, out _);
            }
        }

        // Fresh entries can still overflow: drop the oldest down to 1800 so this does not run on every call.
        if (_entries.Count > 2000)
        {
            foreach (var kv in _entries.OrderBy(e => e.Value.CachedAtUtc).Take(_entries.Count - 1800).ToList())
            {
                _entries.TryRemove(kv.Key, out _);
            }
        }
    }
}
