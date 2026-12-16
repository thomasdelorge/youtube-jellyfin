using Jellyfin.Plugin.YouTube.Api;
using Jellyfin.Plugin.YouTube.Configuration;
using Jellyfin.Plugin.YouTube.Data;
using Jellyfin.Plugin.YouTube.Helpers;
using Jellyfin.Plugin.YouTube.Models;
using Jellyfin.Plugin.YouTube.Services;
using Jellyfin.Plugin.YouTube.Virtual;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Controllers;

/// <summary>
/// Self-hosted YouTube &amp; SmartTube API endpoints (Subscriptions, Playlists, Watch Later,
/// Likes, History, Universal Link Opener, Up Next, and Google Import).
/// </summary>
[ApiController]
[Authorize]
[Route("api/youtubePlugin")]
public sealed class YouTubeSelfHostedController : ControllerBase
{
    private readonly IYouTubeUserDataStore _store;
    private readonly YouTubeVirtualStore _virtualStore;
    private readonly YouTubeRecommendationService _recommendations;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IUserManager _userManager;

    public YouTubeSelfHostedController(
        IYouTubeUserDataStore store,
        YouTubeVirtualStore virtualStore,
        YouTubeRecommendationService recommendations,
        IHttpClientFactory httpClientFactory,
        ILoggerFactory loggerFactory,
        IUserManager userManager)
    {
        _store = store;
        _virtualStore = virtualStore;
        _recommendations = recommendations;
        _httpClientFactory = httpClientFactory;
        _loggerFactory = loggerFactory;
        _userManager = userManager;
    }

    private YouTubeApiClient CreateClient() =>
        new(_httpClientFactory.CreateClient("YouTube"), _loggerFactory.CreateLogger<YouTubeApiClient>());

    [HttpGet("selfhosted/status")]
    public async Task<ActionResult> GetSelfHostedStatus([FromQuery] string? userId = null, CancellationToken ct = default)
    {
        if (TargetUser(userId) is not { } uid) return Forbid();
        var subs = await _store.GetSubscriptionsAsync(uid, ct).ConfigureAwait(false);
        var pls = await _store.GetPlaylistsAsync(uid, ct).ConfigureAwait(false);
        var likes = await _store.GetLikedVideosAsync(uid, 50, ct).ConfigureAwait(false);
        return Ok(new { backend = _store.BackendName, subscriptions = subs.Count, playlists = pls.Count, likes = likes.Count });
    }

    [HttpGet("open")]
    public async Task<ActionResult> OpenUrl([FromQuery] string url, [FromQuery] bool redirect = false, CancellationToken ct = default)
    {
        var parsed = YouTubeLinkResolver.Parse(url);
        if (parsed.Kind == YouTubeLinkKind.None)
        {
            return BadRequest(new { error = "Unrecognized YouTube URL or ID" });
        }

        using var client = CreateClient();
        Guid virtualId;
        object payload;

        if (parsed.Kind == YouTubeLinkKind.Video)
        {
            var info = await client.ResolveStreamAsync(parsed.Value, ct).ConfigureAwait(false);
            var vid = new YouTubeVideoItem
            {
                VideoId = parsed.Value,
                Title = info?.Title ?? parsed.Value,
                ChannelId = info?.ChannelId ?? string.Empty,
                ChannelTitle = info?.ChannelTitle ?? string.Empty,
                DurationSeconds = info?.DurationSeconds ?? 0,
                ThumbnailUrl = $"https://i.ytimg.com/vi/{parsed.Value}/hqdefault.jpg"
            };
            virtualId = _virtualStore.Register(vid).VirtualId;
            payload = new { kind = "video", id = parsed.Value, virtualId, item = vid };
        }
        else if (parsed.Kind is YouTubeLinkKind.Channel or YouTubeLinkKind.Handle)
        {
            var cid = parsed.Kind == YouTubeLinkKind.Handle
                ? await client.ResolveHandleToChannelIdAsync(parsed.Value, ct).ConfigureAwait(false)
                : parsed.Value;
            if (string.IsNullOrWhiteSpace(cid))
            {
                return NotFound(new { error = "Channel not found" });
            }

            var videos = await client.GetChannelRssFeedAsync(cid, 25, ct).ConfigureAwait(false);
            var ch = new YouTubeChannelItem { ChannelId = cid, Title = videos.FirstOrDefault()?.ChannelTitle ?? parsed.Value };
            virtualId = _virtualStore.RegisterChannel(ch).VirtualId;
            payload = new { kind = "channel", id = cid, virtualId, channel = ch, videos };
        }
        else
        {
            var videos = await client.GetPlaylistVideosAsync(parsed.Value, null, 40, ct).ConfigureAwait(false);
            var pl = new YouTubePlaylistItem { PlaylistId = parsed.Value, Title = $"Playlist ({parsed.Value})", ItemCount = videos.Count };
            virtualId = _virtualStore.RegisterPlaylist(pl).VirtualId;
            payload = new { kind = "playlist", id = parsed.Value, virtualId, playlist = pl, videos };
        }

        if (redirect)
        {
            return Redirect($"/web/index.html#!/details?id={virtualId}");
        }

        return Ok(payload);
    }

    [HttpGet("search/all")]
    public async Task<ActionResult> SearchAll([FromQuery] string q, [FromQuery] int maxResults = 20, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(q))
        {
            return BadRequest(new { error = "Missing q" });
        }

        using var client = CreateClient();
        var res = await client.SearchAllAsync(q, Math.Clamp(maxResults, 1, 40), ct).ConfigureAwait(false);
        return Ok(new { videos = res.Videos, channels = res.Channels, playlists = res.Playlists });
    }

    [HttpGet("feed/{tab}")]
    public async Task<ActionResult> GetFeed([FromRoute] string tab, [FromQuery] string? userId = null, CancellationToken ct = default)
    {
        if (TargetUser(userId) is not { } uid) return Forbid();
        List<YouTubeVideoItem> items = tab.ToLowerInvariant() switch
        {
            "home" => await _recommendations.GetTasteHomeFeedAsync(uid, 30, ct).ConfigureAwait(false),
            "subscriptions" => await _recommendations.GetSubscriptionsFeedAsync(uid, 30, ct).ConfigureAwait(false),
            "watch-later" => await _store.GetPlaylistItemsAsync(uid, "WL", ct).ConfigureAwait(false),
            "liked" => await _store.GetLikedVideosAsync(uid, 60, ct).ConfigureAwait(false),
            "history" => (await _store.GetHistoryAsync(uid, 60, ct).ConfigureAwait(false)).Select(h => new YouTubeVideoItem
            {
                VideoId = h.VideoId,
                Title = h.Title,
                ChannelId = h.ChannelId,
                ChannelTitle = h.ChannelTitle,
                ThumbnailUrl = h.ThumbnailUrl,
                DurationSeconds = h.DurationSeconds,
                ResumePercent = h.DurationSeconds > 0 ? (int)Math.Clamp(h.PositionSeconds * 100 / h.DurationSeconds, 0, 100) : 0
            }).ToList(),
            _ => await GetPublicTrendingAsync(ct).ConfigureAwait(false)
        };

        return Ok(new { tab, items });
    }

    [HttpGet("subscriptions")]
    public async Task<ActionResult> GetSubscriptions([FromQuery] string? userId = null, CancellationToken ct = default) =>
        TargetUser(userId) is { } uid
            ? Ok(new { subscriptions = await _store.GetSubscriptionsAsync(uid, ct).ConfigureAwait(false) })
            : Forbid();

    [HttpPost("subscriptions/{channelId}")]
    public async Task<ActionResult> Subscribe([FromRoute] string channelId, [FromQuery] string? title = null, [FromQuery] string? userId = null, CancellationToken ct = default)
    {
        if (TargetUser(userId) is not { } uid) return Forbid();
        await _store.SubscribeAsync(uid, new YouTubeChannelItem { ChannelId = channelId, Title = title ?? channelId }, ct).ConfigureAwait(false);
        return Ok(new { subscribed = true, channelId });
    }

    [HttpDelete("subscriptions/{channelId}")]
    public async Task<ActionResult> Unsubscribe([FromRoute] string channelId, [FromQuery] string? userId = null, CancellationToken ct = default)
    {
        if (TargetUser(userId) is not { } uid) return Forbid();
        await _store.UnsubscribeAsync(uid, channelId, ct).ConfigureAwait(false);
        return Ok(new { subscribed = false, channelId });
    }

    [HttpGet("playlists")]
    public async Task<ActionResult> GetPlaylists([FromQuery] string? userId = null, CancellationToken ct = default) =>
        TargetUser(userId) is { } uid
            ? Ok(new { playlists = await _store.GetPlaylistsAsync(uid, ct).ConfigureAwait(false) })
            : Forbid();

    [HttpPost("playlists")]
    public async Task<ActionResult> CreatePlaylist([FromQuery] string title, [FromQuery] string? userId = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(title)) return BadRequest(new { error = "Missing title" });
        if (TargetUser(userId) is not { } uid) return Forbid();
        var pl = await _store.CreatePlaylistAsync(uid, title.Trim(), cancellationToken: ct).ConfigureAwait(false);
        return Ok(pl);
    }

    [HttpPost("playlists/{playlistId}/items/{videoId}")]
    public async Task<ActionResult> AddToPlaylist([FromRoute] string playlistId, [FromRoute] string videoId, [FromQuery] string? title = null, [FromQuery] string? channelTitle = null, [FromQuery] string? userId = null, CancellationToken ct = default)
    {
        if (TargetUser(userId) is not { } uid) return Forbid();
        await _store.AddToPlaylistAsync(uid, playlistId, new YouTubeVideoItem { VideoId = videoId, Title = title ?? videoId, ChannelTitle = channelTitle ?? string.Empty }, ct).ConfigureAwait(false);
        return Ok(new { added = true, playlistId, videoId });
    }

    [HttpDelete("playlists/{playlistId}/items/{videoId}")]
    public async Task<ActionResult> RemoveFromPlaylist([FromRoute] string playlistId, [FromRoute] string videoId, [FromQuery] string? userId = null, CancellationToken ct = default)
    {
        if (TargetUser(userId) is not { } uid) return Forbid();
        await _store.RemoveFromPlaylistAsync(uid, playlistId, videoId, ct).ConfigureAwait(false);
        return Ok(new { removed = true, playlistId, videoId });
    }

    [HttpPost("likes/{videoId}")]
    public async Task<ActionResult> SetLike([FromRoute] string videoId, [FromQuery] bool liked = true, [FromQuery] string? title = null, [FromQuery] string? channelTitle = null, [FromQuery] string? userId = null, CancellationToken ct = default)
    {
        if (TargetUser(userId) is not { } uid) return Forbid();
        await _store.SetLikeAsync(uid, new YouTubeVideoItem { VideoId = videoId, Title = title ?? videoId, ChannelTitle = channelTitle ?? string.Empty }, liked, ct).ConfigureAwait(false);

        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (cfg.SyncLocalActionsToGoogle && cfg.EnableFavoriteToLikeSync)
        {
            using var client = CreateClient();
            await client.RateVideoAsync(videoId, liked ? "like" : "none", uid, ct).ConfigureAwait(false);
        }

        return Ok(new { liked, videoId });
    }

    [HttpGet("video/{videoId}/related")]
    public async Task<ActionResult> GetRelated([FromRoute] string videoId, CancellationToken ct = default)
    {
        using var client = CreateClient();
        var items = await client.GetRelatedVideosAsync(videoId, 15, ct).ConfigureAwait(false);
        return Ok(new { videoId, items });
    }

    [HttpPost("google/import")]
    public async Task<ActionResult> ImportFromGoogle([FromQuery] string? userId = null, CancellationToken ct = default)
    {
        if (TargetUser(userId) is not { } uid) return Forbid();
        var (subs, playlists, likes) = await _recommendations.ImportFromGoogleAsync(uid, ct).ConfigureAwait(false);
        return Ok(new { imported = true, subscriptions = subs, playlists, likes });
    }

    private async Task<List<YouTubeVideoItem>> GetPublicTrendingAsync(CancellationToken ct)
    {
        using var client = CreateClient();
        return await client.GetBrowseFeedAsync("FEtrending", null, 25, ct).ConfigureAwait(false);
    }

    // The caller's own data, or another user's for an administrator; null means forbidden.
    private string? TargetUser(string? userId) =>
        ControllerAuthHelper.TryGetCaller(User, _userManager, out var caller) && caller != null
            ? ControllerAuthHelper.ResolveTargetUserId(caller, userId)
            : null;
}
