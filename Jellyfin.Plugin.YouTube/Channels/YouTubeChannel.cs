using Jellyfin.Plugin.YouTube.Api;
using Jellyfin.Plugin.YouTube.Configuration;
using Jellyfin.Plugin.YouTube.Data;
using Jellyfin.Plugin.YouTube.Helpers;
using Jellyfin.Plugin.YouTube.Models;
using Jellyfin.Plugin.YouTube.Providers;
using Jellyfin.Plugin.YouTube.Services;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Channels;

/// <summary>
/// SmartTube 1:1 Parity Native Jellyfin Channel.
/// Supports per-Jellyfin-user linked YouTube accounts with optional public fallback for unlinked users.
/// and public/anonymous mode for unlinked users.
/// </summary>
public class YouTubeChannel : IChannel, ISupportsLatestMedia, IRequiresMediaInfoCallback, IHasCacheKey
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IYouTubeUserDataStore _userDataStore;
    private readonly YouTubeRecommendationService _recommendations;
    private readonly ILogger<YouTubeChannel> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IUserManager? _userManager;

    public YouTubeChannel(
        IHttpClientFactory httpClientFactory,
        IYouTubeUserDataStore userDataStore,
        YouTubeRecommendationService recommendations,
        ILogger<YouTubeChannel> logger,
        ILoggerFactory loggerFactory,
        IUserManager? userManager = null)
    {
        _httpClientFactory = httpClientFactory;
        _userDataStore = userDataStore;
        _recommendations = recommendations;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _userManager = userManager;
    }

    public string Name => "YouTube";
    public string Description => "Native YouTube integration for Jellyfin: Personal Home Feed, Subscriptions, Continue Watching, Watch Later, Liked Videos, Channels, SponsorBlock & 4K Ad-Free Streaming.";
    public string DataVersion => "1.0.0";
    public string HomePageUrl => "https://www.youtube.com";
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    private YouTubeApiClient CreateClient() =>
        new(_httpClientFactory.CreateClient("YouTube"), _loggerFactory.CreateLogger<YouTubeApiClient>());

    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        ContentTypes = new List<ChannelMediaContentType> { ChannelMediaContentType.Episode, ChannelMediaContentType.Movie, ChannelMediaContentType.Clip, ChannelMediaContentType.Song },
        MediaTypes = new List<ChannelMediaType> { ChannelMediaType.Video, ChannelMediaType.Audio },
        SupportsContentDownloading = true,
        SupportsSortOrderToggle = true,
        MaxPageSize = 50
    };

    private YouTubeUserAccountEntry? ResolveAccountForUser(PluginConfiguration config, string? rawUserId)
    {
        var account = config.GetAccountForUser(rawUserId);
        if (account != null || _userManager == null || !Guid.TryParse(rawUserId, out var userGuid))
        {
            return account;
        }

        var username = _userManager.GetUserById(userGuid)?.Username;
        return !string.IsNullOrWhiteSpace(username) ? config.GetAccountForUser(username) : null;
    }

    public bool IsEnabledFor(string userId)
    {
        var config = Config;
        return config.EnableStreamingChannel && (config.EnablePublicFallbackForUnlinkedUsers || config.EnablePublicLibrary || ResolveAccountForUser(config, userId) != null);
    }

    public string GetCacheKey(string? userId)
    {
        var hasAuth = ResolveAccountForUser(Config, userId) != null;
        return $"{DataVersion}_{PluginConfiguration.NormalizeId(userId)}_{hasAuth}_{DateTime.UtcNow:yyyyMMddHHmm}";
    }

    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        var items = new List<ChannelItemInfo>();
        var config = Config;
        if (!config.EnableStreamingChannel)
        {
            return new ChannelItemResult { Items = items };
        }

        var rawUserId = query.UserId.Equals(Guid.Empty) ? null : query.UserId.ToString("N");
        var localUserId = rawUserId ?? "default";
        var account = ResolveAccountForUser(config, rawUserId);
        var isAuthenticated = account != null && !string.IsNullOrWhiteSpace(account.RefreshToken);
        var effectiveUserKey = isAuthenticated ? (account!.JellyfinUser ?? rawUserId) : null;

        // Root Navigation (Self-Hosted First + Google OAuth Parity)
        if (string.IsNullOrWhiteSpace(query.FolderId))
        {
            var tabs = new (bool Enabled, string Id, string Title, string Overview)[]
            {
                (config.EnableRecommendationsTab, "cat_home", "🏠 Home & Empfehlungen", "Personalisierte Empfehlungen aus deinen Abos & Verlauf"),
                (config.EnableSubscriptionsFeedTab, "cat_subscriptions", "📺 Abos (Feed)", "Neueste Videos deiner abonnierten Kanäle"),
                (config.EnableSubscribedChannelsTab, "cat_channels", "👤 Abonnierte Kanäle (A–Z)", "Alle deine abonnierten YouTube-Kanäle"),
                (config.EnableHistoryTab, "cat_continue", "🕒 Verlauf & Weitersehen", "Zuletzt gesehene Videos fortsetzen"),
                (config.EnableWatchLaterTab, "cat_watch_later", "⏱️ Später ansehen", "Deine Watch-Later-Liste"),
                (config.EnableLikedVideosTab, "cat_liked", "👍 Liked Videos", "Videos, die dir gefallen"),
                (config.EnablePlaylistsTab, "cat_playlists", "📁 Playlists", "Deine lokalen & gespeicherten Playlists"),
                (config.EnableTrendingTab, "cat_trending", "🔥 Trends", "Aktuelle Trends auf YouTube"),
                (config.EnableTrailersCategoryTab, "cat_trailers", "🎬 Kino- & Serien-Trailer", "Aktuelle Trailer in HD"),
                (config.EnableYouTubeMusic && config.EnableMusicCategoryTab, "cat_ytmusic", "🎵 YouTube Music", "Supermix, Liked Songs & Charts"),
                (config.EnableGamingTab, "cat_gaming", "🎮 Gaming", "Beliebte Gaming-Videos"),
                (config.EnableLiveTab, "cat_live", "🔴 Live", "Aktive Livestreams")
            };

            foreach (var (en, id, title, desc) in tabs)
            {
                if (en)
                {
                    items.Add(new ChannelItemInfo { Id = id, Name = title, Overview = desc, Type = ChannelItemType.Folder });
                }

                if (config.EnablePublicLibrary && config.PublicLibraryForAllUsers)
                {
                    AddPublicLibraryTabs(items, config);
                }
            }

            if (!isAuthenticated)
            {
                var publicCategories = new List<(string Id, string Title, string Overview)>();

                // Public Library tabs (admin-configured shared content)
                if (config.EnablePublicLibrary)
                {
                    AddPublicLibraryTabs(items, config);
                }

                if (config.EnableTrendingTab && !config.EnablePublicLibrary)
                    publicCategories.Add(("cat_trending", "🔥 Trending (Public)", "Currently trending videos on YouTube (Unlinked Public Mode)"));

                if (config.EnableRecommendationsTab)
                    publicCategories.Add(("cat_home", "🏠 Discover & Popular (Public)", "Popular technology, news, and entertainment videos"));

                if (config.EnableTrailersCategoryTab)
                    publicCategories.Add(("cat_trailers", "🎬 Movie & TV Trailers", "Current theatrical and movie trailers in high definition"));

                if (config.EnableGamingTab && !config.EnablePublicLibrary)
                    publicCategories.Add(("cat_gaming", "🎮 Gaming (Public)", "Popular gaming videos"));

                if (config.EnableMusicCategoryTab && !config.EnablePublicLibrary)
                    publicCategories.Add(("cat_music", "🎵 Music (Public)", "Popular music videos"));

                if (config.EnableLiveTab)
                    publicCategories.Add(("cat_live", "🔴 Live Streams (Public)", "Public live broadcasts"));

                publicCategories.Add(("cat_login_info", "🔑 Link YouTube Account (Optional)", "Self-Hosted mode works without login; link Google OAuth optionally for personal playlists/subscriptions"));

                foreach (var (id, title, desc) in publicCategories)
                {
                    items.Add(new ChannelItemInfo
                    {
                        Id = id,
                        Name = title,
                        Overview = desc,
                        Type = ChannelItemType.Folder
                    });
                }
            }

            return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
        }

        using var client = CreateClient();

        if (query.FolderId == "cat_login_info")
        {
            var codeResp = await client.RequestDeviceCodeAsync(cancellationToken).ConfigureAwait(false);
            if (codeResp != null && !string.IsNullOrWhiteSpace(codeResp.UserCode))
            {
                items.Add(new ChannelItemInfo
                {
                    Id = "login_code_display",
                    Name = $"🔑 TV Code: {codeResp.UserCode} -> Go to google.com/device",
                    Overview = $"To link your personal YouTube account for Jellyfin user '{rawUserId ?? "current"}':\n1. Open https://www.google.com/device (or youtube.com/activate)\n2. Enter code: {codeResp.UserCode}\n3. Complete pairing in Jellyfin Dashboard -> Plugins -> YouTube.",
                    Type = ChannelItemType.Folder
                });
            }
            else
            {
                items.Add(new ChannelItemInfo
                {
                    Id = "login_code_error",
                    Name = "⚠️ Unable to request TV activation code — open Plugin Settings",
                    Overview = "Check OAuth Client ID and Client Secret in Jellyfin Dashboard -> Plugins -> YouTube.",
                    Type = ChannelItemType.Folder
                });
            }

            return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
        }

        // Subscribed Channels Folder (A-Z) — Self-Hosted + OAuth
        if (query.FolderId == "cat_channels")
        {
            var localSubs = await _userDataStore.GetSubscriptionsAsync(localUserId, cancellationToken).ConfigureAwait(false);
            var channels = localSubs.Select(s => new YouTubeChannelItem { ChannelId = s.ChannelId, Title = s.Title, ThumbnailUrl = s.ThumbnailUrl }).ToList();
            if (channels.Count == 0 && isAuthenticated)
            {
                var maxChannels = config.MaxSubscribedChannels > 0 ? config.MaxSubscribedChannels : 0;
                channels = await client.GetSubscribedChannelsAsync(effectiveUserKey, maxChannels, cancellationToken).ConfigureAwait(false);
                channels = ScheduledTasks.SyncYouTubeStrmTask.PrioritizeChannels(channels, config.PriorityChannels, maxChannels);
            }
            foreach (var ch in channels)
            {
                var folder = new ChannelItemInfo
                {
                    Id = $"chan_{ch.ChannelId}",
                    Name = ch.Title,
                    Overview = ch.Description,
                    Type = ChannelItemType.Folder,
                    ImageUrl = ch.ThumbnailUrl
                };
                YouTubeIdKeys.SetChannelId(folder, ch.ChannelId);
                items.Add(folder);
            }

            return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
        }

        // Inside a specific Channel -> list latest videos from RSS/Innertube
        if (query.FolderId.StartsWith("chan_", StringComparison.Ordinal))
        {
            var channelId = query.FolderId["chan_".Length..];
            var videosPerChannel = config.VideosPerSubscribedChannel > 0 ? config.VideosPerSubscribedChannel : 50;
            var videos = await client.GetChannelRssFeedAsync(channelId, videosPerChannel, cancellationToken).ConfigureAwait(false);
            if (videos.Count == 0)
            {
                videos = await client.GetBrowseFeedAsync(channelId, effectiveUserKey, videosPerChannel, cancellationToken).ConfigureAwait(false);
            }

            var mapped = await EnrichAndMapVideosAsync(client, videos, cancellationToken).ConfigureAwait(false);
            return new ChannelItemResult { Items = mapped, TotalRecordCount = mapped.Count };
        }

        // Cinema & Movie Trailers Folder (Always Anonymous / Guest)
        if (query.FolderId == "cat_trailers")
        {
            const string queryText = "Official Movie Trailers 2026";
            var videos = await client.SearchVideosAsync(queryText, null, 30, cancellationToken).ConfigureAwait(false);
            var mapped = await EnrichAndMapVideosAsync(client, videos, cancellationToken).ConfigureAwait(false);
            return new ChannelItemResult { Items = mapped, TotalRecordCount = mapped.Count };
        }

        // User Playlists Folder — Self-Hosted + OAuth
        if (query.FolderId == "cat_playlists")
        {
            var localPls = await _userDataStore.GetPlaylistsAsync(localUserId, cancellationToken).ConfigureAwait(false);
            var playlists = localPls.Select(p => new YouTubePlaylistItem { PlaylistId = p.PlaylistId, Title = p.Title, Description = p.Description, ThumbnailUrl = p.ThumbnailUrl, ItemCount = p.ItemCount }).ToList();
            if (playlists.Count == 0 && isAuthenticated)
            {
                playlists = await client.GetUserPlaylistsAsync(effectiveUserKey, 50, cancellationToken).ConfigureAwait(false);
            }
            foreach (var pl in playlists)
            {
                var folder = new ChannelItemInfo
                {
                    Id = $"pl_{pl.PlaylistId}",
                    Name = $"{pl.Title} ({pl.ItemCount})",
                    Overview = pl.Description,
                    Type = ChannelItemType.Folder,
                    ImageUrl = pl.ThumbnailUrl
                };
                YouTubeIdKeys.SetPlaylistId(folder, pl.PlaylistId);
                items.Add(folder);
            }

            return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
        }

        // Inside a specific Playlist
        if (query.FolderId.StartsWith("pl_", StringComparison.Ordinal))
        {
            var playlistId = query.FolderId["pl_".Length..];
            var videos = playlistId.StartsWith("LOCAL_", StringComparison.OrdinalIgnoreCase) || string.Equals(playlistId, "WL", StringComparison.OrdinalIgnoreCase)
                ? await _userDataStore.GetPlaylistItemsAsync(localUserId, playlistId, cancellationToken).ConfigureAwait(false)
                : await client.GetPlaylistVideosAsync(playlistId, effectiveUserKey, 40, cancellationToken).ConfigureAwait(false);
            var mapped = await EnrichAndMapVideosAsync(client, videos, cancellationToken).ConfigureAwait(false);
            return new ChannelItemResult { Items = mapped, TotalRecordCount = mapped.Count };
        }

        // YouTube Music Audio Submenu inside YouTube Channel
        if (query.FolderId == "cat_ytmusic")
        {
            var ytmFolders = new (string Id, string Title, string Desc)[]
            {
                ("ytm_sub_supermix", "🎧 My Supermix & Top Music Charts", "Top music charts and personal mix (Audio Stream)"),
                ("ytm_sub_liked", "❤️ Liked Songs & Music", "Songs and tracks you have liked (Audio Stream)"),
                ("ytm_sub_history", "🔁 Listen Again & History", "Recently played tracks (Audio Stream)"),
                ("ytm_sub_chill", "☕ Chill, Lo-Fi & Study Beats", "Relaxing background music (Audio Stream)"),
                ("ytm_sub_workout", "⚡ Workout & Electronic Mix", "High-energy workout music (Audio Stream)")
            };
            items.AddRange(ytmFolders.Select(f => new ChannelItemInfo { Id = f.Id, Name = f.Title, Overview = f.Desc, Type = ChannelItemType.Folder }));

            return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
        }

        if (query.FolderId.StartsWith("ytm_sub_", StringComparison.Ordinal))
        {
            var ytmLimit = config.YouTubeMusicMaxItemsPerFeed > 0 ? config.YouTubeMusicMaxItemsPerFeed : 25;
            var tracks = query.FolderId switch
            {
                "ytm_sub_liked" => await client.GetBrowseFeedAsync("VLLV", effectiveUserKey, ytmLimit, cancellationToken).ConfigureAwait(false),
                "ytm_sub_history" => await client.GetBrowseFeedAsync("FEhistory", effectiveUserKey, ytmLimit, cancellationToken).ConfigureAwait(false),
                "ytm_sub_chill" => await client.SearchVideosAsync("Chill Lo-Fi Study Music Beats", effectiveUserKey, ytmLimit, cancellationToken).ConfigureAwait(false),
                "ytm_sub_workout" => await client.SearchVideosAsync("Workout Electronic Music Mix", effectiveUserKey, ytmLimit, cancellationToken).ConfigureAwait(false),
                _ => await client.GetBrowseFeedAsync("FEmusic", effectiveUserKey, ytmLimit, cancellationToken).ConfigureAwait(false)
            };

            var idx = 1;
            foreach (var t in tracks)
            {
                var artist = !string.IsNullOrWhiteSpace(t.ChannelTitle) ? t.ChannelTitle.Replace(" - Topic", string.Empty, StringComparison.OrdinalIgnoreCase) : "YouTube Music";
                var audioItem = new ChannelItemInfo
                {
                    Id = $"ytm_{t.VideoId}",
                    Name = $"🎵 {artist} — {t.Title}",
                    SeriesName = artist,
                    Artists = new List<string> { artist },
                    Overview = $"🎵 {artist} — {t.Title}\n🔗 https://music.youtube.com/watch?v={t.VideoId}",
                    Type = ChannelItemType.Media,
                    ContentType = ChannelMediaContentType.Song,
                    MediaType = ChannelMediaType.Audio,
                    IndexNumber = idx++,
                    ParentIndexNumber = 1,
                    PremiereDate = t.PublishedAt ?? DateTime.UtcNow.Date,
                    CommunityRating = 8.8f,
                    RunTimeTicks = t.DurationSeconds > 0 ? TimeSpan.FromSeconds(t.DurationSeconds).Ticks : null,
                    ImageUrl = !string.IsNullOrWhiteSpace(t.ThumbnailUrl) ? t.ThumbnailUrl : $"https://i.ytimg.com/vi/{t.VideoId}/hqdefault.jpg"
                };
                YouTubeIdKeys.SetAudioId(audioItem, t.VideoId);
                items.Add(audioItem);
            }

            return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
        }

        // Public Library custom channel folder
        if (query.FolderId.StartsWith("pub_ch_", StringComparison.Ordinal))
        {
            var channelId = query.FolderId.Substring("pub_ch_".Length).TrimStart('@');
            var limit = config.PublicLibraryMaxItemsPerFeed > 0 ? config.PublicLibraryMaxItemsPerFeed : 20;
            var chVideos = await client.GetChannelRssFeedAsync(channelId, limit, cancellationToken).ConfigureAwait(false);
            var chItems = await EnrichAndMapVideosAsync(client, chVideos, cancellationToken).ConfigureAwait(false);
            chItems = ApplySortAndPaging(chItems, query);
            return new ChannelItemResult { Items = chItems, TotalRecordCount = chItems.Count };
        }

        // Self-Hosted Local Feeds first (zero-login ready), with OAuth fallback
        if (query.FolderId == "cat_home")
        {
            var homeVideos = await _recommendations.GetTasteHomeFeedAsync(localUserId, 30, cancellationToken).ConfigureAwait(false);
            var mappedHome = await EnrichAndMapVideosAsync(client, homeVideos, cancellationToken).ConfigureAwait(false);
            return new ChannelItemResult { Items = mappedHome, TotalRecordCount = mappedHome.Count };
        }

        if (query.FolderId == "cat_subscriptions")
        {
            var subVideos = await _recommendations.GetSubscriptionsFeedAsync(localUserId, 30, cancellationToken).ConfigureAwait(false);
            if (subVideos.Count == 0 && isAuthenticated)
            {
                subVideos = await client.GetBrowseFeedAsync("FEsubscriptions", effectiveUserKey, 30, cancellationToken).ConfigureAwait(false);
            }
            var mappedSubs = await EnrichAndMapVideosAsync(client, subVideos, cancellationToken).ConfigureAwait(false);
            return new ChannelItemResult { Items = mappedSubs, TotalRecordCount = mappedSubs.Count };
        }

        if (query.FolderId == "cat_watch_later")
        {
            var wlVideos = await _userDataStore.GetPlaylistItemsAsync(localUserId, "WL", cancellationToken).ConfigureAwait(false);
            if (wlVideos.Count == 0 && isAuthenticated)
            {
                wlVideos = await client.GetBrowseFeedAsync("VLWL", effectiveUserKey, 30, cancellationToken).ConfigureAwait(false);
            }
            var mappedWl = await EnrichAndMapVideosAsync(client, wlVideos, cancellationToken).ConfigureAwait(false);
            return new ChannelItemResult { Items = mappedWl, TotalRecordCount = mappedWl.Count };
        }

        if (query.FolderId == "cat_liked")
        {
            var likedVideos = await _userDataStore.GetLikedVideosAsync(localUserId, 50, cancellationToken).ConfigureAwait(false);
            if (likedVideos.Count == 0 && isAuthenticated)
            {
                likedVideos = await client.GetBrowseFeedAsync("VLLV", effectiveUserKey, 30, cancellationToken).ConfigureAwait(false);
            }
            var mappedLiked = await EnrichAndMapVideosAsync(client, likedVideos, cancellationToken).ConfigureAwait(false);
            return new ChannelItemResult { Items = mappedLiked, TotalRecordCount = mappedLiked.Count };
        }

        if (query.FolderId == "cat_continue")
        {
            var hist = await _userDataStore.GetHistoryAsync(localUserId, 40, cancellationToken).ConfigureAwait(false);
            var histVideos = hist.Select(h => new YouTubeVideoItem
            {
                VideoId = h.VideoId,
                Title = h.Title,
                ChannelId = h.ChannelId,
                ChannelTitle = h.ChannelTitle,
                ThumbnailUrl = h.ThumbnailUrl,
                DurationSeconds = h.DurationSeconds,
                ResumePercent = h.DurationSeconds > 0 ? (int)Math.Clamp(h.PositionSeconds * 100 / h.DurationSeconds, 0, 100) : 0
            }).ToList();
            if (histVideos.Count == 0 && isAuthenticated)
            {
                histVideos = await client.GetBrowseFeedAsync("FEhistory", effectiveUserKey, 30, cancellationToken).ConfigureAwait(false);
            }
            var mappedHist = await EnrichAndMapVideosAsync(client, histVideos, cancellationToken).ConfigureAwait(false);
            return new ChannelItemResult { Items = mappedHist, TotalRecordCount = mappedHist.Count };
        }

        // Standard Category Feeds
        var browseId = query.FolderId switch
        {
            "cat_home" => "FEwhat_to_watch",
            "cat_subscriptions" => "FEsubscriptions",
            "cat_continue" => "FEhistory",
            "cat_watch_later" => "VLWL",
            "cat_liked" => "VLLV",
            "cat_trending" => "FEtrending",
            "cat_gaming" => "FEgaming",
            "cat_music" => "FEmusic",
            "cat_live" => "FElive",
            // Public Library feeds (unauthenticated)
            "pub_trending" => "FEtrending",
            "pub_most_viewed" => "FEmost_viewed",
            "pub_gaming" => "FEgaming",
            "pub_music" => "FEmusic",
            "pub_news" => "FEnews_top_stories",
            _ => "FEwhat_to_watch"
        };

        // Public library tabs are always fetched anonymously
        var feedUserKey = query.FolderId?.StartsWith("pub_", StringComparison.Ordinal) == true
            ? null
            : effectiveUserKey;

        var feedVideos = await client.GetBrowseFeedAsync(browseId, feedUserKey, 50, cancellationToken).ConfigureAwait(false);
        var feedItems = await EnrichAndMapVideosAsync(client, feedVideos, cancellationToken).ConfigureAwait(false);
        feedItems = ApplySortAndPaging(feedItems, query);
        return new ChannelItemResult { Items = feedItems, TotalRecordCount = feedItems.Count };
    }

    private static List<ChannelItemInfo> ApplySortAndPaging(List<ChannelItemInfo> items, InternalChannelItemQuery query)
    {
        IEnumerable<ChannelItemInfo> ordered = query.SortBy switch
        {
            ChannelItemSortField.Name =>
                query.SortDescending ? items.OrderByDescending(i => i.Name) : items.OrderBy(i => i.Name),
            ChannelItemSortField.PremiereDate or ChannelItemSortField.DateCreated =>
                query.SortDescending ? items.OrderByDescending(i => i.PremiereDate ?? DateTime.MinValue) : items.OrderBy(i => i.PremiereDate ?? DateTime.MinValue),
            ChannelItemSortField.CommunityRating =>
                query.SortDescending ? items.OrderByDescending(i => i.CommunityRating ?? 0f) : items.OrderBy(i => i.CommunityRating ?? 0f),
            ChannelItemSortField.Runtime =>
                query.SortDescending ? items.OrderByDescending(i => i.RunTimeTicks ?? 0L) : items.OrderBy(i => i.RunTimeTicks ?? 0L),
            _ => items
        };

        if (query.StartIndex is int start && start > 0)
        {
            ordered = ordered.Skip(start);
        }

        if (query.Limit is int limit && limit > 0)
        {
            ordered = ordered.Take(limit);
        }

        return ordered.ToList();
    }

    private async Task<List<ChannelItemInfo>> EnrichAndMapVideosAsync(
        YouTubeApiClient client,
        List<YouTubeVideoItem> videos,
        CancellationToken cancellationToken)
    {
        var list = new List<ChannelItemInfo>();
        var config = Config;
        videos = YouTubeApiClient.FilterVideos(videos, config);

        var enrichTargets = videos.Take(12).ToList();
        if (config.EnableReturnYouTubeDislike || config.EnableSponsorBlock || config.EnableDeArrow)
        {
            var tasks = enrichTargets.Select(async v =>
            {
                if (config.EnableDeArrow)
                {
                    var deArrow = await client.GetDeArrowBrandingAsync(v.VideoId, cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(deArrow?.Title))
                    {
                        v.Title = deArrow.Title;
                    }

                    if (!string.IsNullOrWhiteSpace(deArrow?.ThumbnailUrl))
                    {
                        v.ThumbnailUrl = deArrow.ThumbnailUrl;
                    }
                }

                if (config.EnableReturnYouTubeDislike && v.DislikeStats == null)
                {
                    v.DislikeStats = await client.GetReturnYouTubeDislikeAsync(v.VideoId, cancellationToken).ConfigureAwait(false);
                }

                if (config.EnableSponsorBlock && v.SponsorSegments.Count == 0)
                {
                    v.SponsorSegments = await client.GetSponsorBlockSegmentsAsync(v.VideoId, cancellationToken).ConfigureAwait(false);
                }
            });
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        var idx = 1;
        foreach (var v in videos)
        {
            if (v.PublishedAt == null && !string.IsNullOrWhiteSpace(v.PublishedTimeText))
            {
                v.PublishedAt = YouTubeApiClient.ParseRelativeDate(v.PublishedTimeText);
            }

            float? rating = null;
            if (v.DislikeStats != null && (v.DislikeStats.Likes + v.DislikeStats.Dislikes) > 0)
            {
                rating = (float)Math.Round((double)v.DislikeStats.Likes / (v.DislikeStats.Likes + v.DislikeStats.Dislikes) * 10.0, 1);
            }

            var displayTitle = !string.IsNullOrWhiteSpace(v.ChannelTitle) && !v.Title.Contains(v.ChannelTitle, StringComparison.OrdinalIgnoreCase)
                ? $"{v.Title} — {v.ChannelTitle}"
                : v.Title;

            if (v.ResumePercent > 0 && v.ResumePercent < 95)
            {
                displayTitle = $"[▶ {v.ResumePercent}%] {displayTitle}";
            }

            var item = new ChannelItemInfo
            {
                Id = $"yt_{v.VideoId}",
                Name = displayTitle,
                SeriesName = v.ChannelTitle,
                Overview = YouTubeApiClient.FormatRichOverview(v, v.DislikeStats, v.SponsorSegments),
                Type = ChannelItemType.Media,
                ContentType = ChannelMediaContentType.Episode,
                MediaType = ChannelMediaType.Video,
                IndexNumber = idx++,
                ParentIndexNumber = 1,
                PremiereDate = v.PublishedAt,
                CommunityRating = rating,
                RunTimeTicks = v.DurationSeconds > 0 ? TimeSpan.FromSeconds(v.DurationSeconds).Ticks : null,
                ImageUrl = !string.IsNullOrWhiteSpace(v.ThumbnailUrl) ? v.ThumbnailUrl : $"https://i.ytimg.com/vi/{v.VideoId}/hqdefault.jpg"
            };

            YouTubeIdKeys.SetVideoId(item, v.VideoId);
            if (!string.IsNullOrWhiteSpace(v.ChannelId))
            {
                YouTubeIdKeys.SetChannelId(item, v.ChannelId);
            }

            list.Add(item);
        }

        if (config.EnableSpeculativePrefetch)
        {
            foreach (var top in videos.Take(3))
            {
                client.PrefetchStreamInBackground(top.VideoId);
            }
        }

        return list;
    }

    public async Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken cancellationToken)
    {
        var isAudio = id.StartsWith("ytm_", StringComparison.Ordinal);
        var videoId = isAudio
            ? id["ytm_".Length..]
            : (id.StartsWith("yt_", StringComparison.Ordinal) ? id["yt_".Length..] : id);
        if (!YouTubeIdKeys.IsValidYouTubeVideoId(videoId))
        {
            return Array.Empty<MediaSourceInfo>();
        }

        using var client = CreateClient();
        var streamInfo = await client.ResolveStreamAsync(videoId, cancellationToken).ConfigureAwait(false);
        if (streamInfo == null)
        {
            return Array.Empty<MediaSourceInfo>();
        }

        var internalServerUrl = ScheduledTasks.SyncYouTubeStrmTask.GetStrmServerBaseUrl(Config);
        if (isAudio)
        {
            var bitrate = (Config.YouTubeMusicPreferredBitrate > 0 ? Config.YouTubeMusicPreferredBitrate : 256) * 1000;
            return new[]
            {
                new MediaSourceInfo
                {
                    Id = videoId,
                    Name = $"{streamInfo.Title} (YouTube Music HQ Audio)",
                    Path = ProxySecurityHelper.SignStreamUrl($"{internalServerUrl}/api/youtubePlugin/stream/{videoId}/audio.m4a"),
                    Protocol = MediaProtocol.Http,
                    Container = "m4a",
                    IsRemote = true,
                    SupportsDirectPlay = true,
                    SupportsDirectStream = true,
                    SupportsTranscoding = true,
                    DefaultAudioStreamIndex = 0,
                    RunTimeTicks = streamInfo.DurationSeconds > 0 ? TimeSpan.FromSeconds(streamInfo.DurationSeconds).Ticks : null,
                    MediaStreams = new List<MediaStream>
                    {
                        new()
                        {
                            Type = MediaStreamType.Audio,
                            Index = 0,
                            Codec = "aac",
                            Channels = 2,
                            SampleRate = 44100,
                            BitRate = bitrate,
                            Language = "und",
                            Title = "YouTube Music Audio (AAC)",
                            IsDefault = true
                        }
                    }
                }
            };
        }

        var mediaStreams = new List<MediaStream>
        {
            new()
            {
                Type = MediaStreamType.Video,
                Index = 0,
                Codec = "h264",
                Width = streamInfo.Width > 0 ? streamInfo.Width : 1920,
                Height = streamInfo.Height > 0 ? streamInfo.Height : 1080,
                IsDefault = true
            }
        };

        var streamIdx = 1;
        var defaultAudioIdx = 1;

        // Audio Tracks (Multi-language Audio Dubs & Original Tracks)
        if (streamInfo.AudioTracks != null && streamInfo.AudioTracks.Count > 0)
        {
            var prefLang = Config.PreferredLanguage ?? "de";
            var hasDefault = false;

            foreach (var a in streamInfo.AudioTracks)
            {
                var isDefault = !hasDefault && (
                    a.Language.StartsWith(prefLang, StringComparison.OrdinalIgnoreCase) ||
                    (a.IsDefault && !streamInfo.AudioTracks.Any(at => at.Language.StartsWith(prefLang, StringComparison.OrdinalIgnoreCase)))
                );

                var currentIdx = streamIdx++;
                if (isDefault)
                {
                    hasDefault = true;
                    defaultAudioIdx = currentIdx;
                }

                mediaStreams.Add(new MediaStream
                {
                    Type = MediaStreamType.Audio,
                    Index = currentIdx,
                    Codec = a.Codec,
                    Channels = a.Channels > 0 ? a.Channels : 2,
                    SampleRate = a.SampleRate > 0 ? a.SampleRate : 44100,
                    BitRate = a.Bitrate > 0 ? a.Bitrate : 128000,
                    Language = !string.IsNullOrWhiteSpace(a.Language) ? a.Language : "und",
                    Title = a.Title,
                    IsDefault = isDefault
                });
            }
        }
        else
        {
            mediaStreams.Add(new MediaStream
            {
                Type = MediaStreamType.Audio,
                Index = streamIdx++,
                Codec = "aac",
                Language = "und",
                Title = "YouTube Audio",
                IsDefault = true
            });
        }

        // Subtitles (Official & Auto-Generated Captions)
        var subTracks = streamInfo.SubtitleTracks?.Select(st => (Lang: st.Language, Title: st.Title, IsDef: st.Language.StartsWith(Config.PreferredLanguage ?? "de", StringComparison.OrdinalIgnoreCase) && !st.IsAutoGenerated))
            ?? streamInfo.Subtitles?.Select(kv => (Lang: kv.Key, Title: $"YouTube ({kv.Key})", IsDef: false))
            ?? Enumerable.Empty<(string Lang, string Title, bool IsDef)>();

        foreach (var st in subTracks)
        {
            var subUrl = ProxySecurityHelper.SignStreamUrl($"{internalServerUrl}/api/youtubePlugin/stream/{videoId}/subtitles/{Uri.EscapeDataString(st.Lang)}.vtt");
            mediaStreams.Add(new MediaStream
            {
                Type = MediaStreamType.Subtitle,
                Index = streamIdx++,
                Language = st.Lang,
                Title = st.Title,
                Codec = "vtt",
                IsDefault = st.IsDef,
                IsExternal = true,
                DeliveryMethod = MediaBrowser.Model.Dlna.SubtitleDeliveryMethod.External,
                Path = subUrl,
                DeliveryUrl = subUrl
            });
        }

        var directPlayUrl = !string.IsNullOrWhiteSpace(streamInfo.HlsManifestUrl)
            ? streamInfo.HlsManifestUrl
            : (!string.IsNullOrWhiteSpace(streamInfo.DirectStreamUrl) ? streamInfo.DirectStreamUrl : ProxySecurityHelper.SignStreamUrl($"{internalServerUrl}/api/youtubePlugin/stream/{videoId}/play"));

        var source = new MediaSourceInfo
        {
            Id = videoId,
            Name = $"{streamInfo.Title} ({streamInfo.Height}p Direct)",
            Path = directPlayUrl,
            Protocol = MediaProtocol.Http,
            Container = !string.IsNullOrWhiteSpace(streamInfo.HlsManifestUrl) ? "m3u8" : "mp4",
            IsRemote = true,
            SupportsDirectPlay = true,
            SupportsDirectStream = true,
            SupportsTranscoding = true,
            DefaultAudioStreamIndex = defaultAudioIdx,
            RunTimeTicks = streamInfo.DurationSeconds > 0 ? TimeSpan.FromSeconds(streamInfo.DurationSeconds).Ticks : null,
            MediaStreams = mediaStreams
        };

        return new[] { source };
    }

    public async Task<IEnumerable<ChannelItemInfo>> GetLatestMedia(ChannelLatestMediaSearch request, CancellationToken cancellationToken)
    {
        if (!Config.EnableStreamingChannel)
        {
            return Array.Empty<ChannelItemInfo>();
        }

        using var client = CreateClient();
        var userId = string.IsNullOrWhiteSpace(request.UserId) ? null : request.UserId;
        var account = Config.GetAccountForUser(userId);
        var effectiveKey = account != null && !string.IsNullOrWhiteSpace(account.RefreshToken) ? (account.JellyfinUser ?? userId) : null;
        var browseId = effectiveKey != null ? "FEsubscriptions" : "FEtrending";
        var videos = await client.GetBrowseFeedAsync(browseId, effectiveKey, 20, cancellationToken).ConfigureAwait(false);
        return await EnrichAndMapVideosAsync(client, videos, cancellationToken).ConfigureAwait(false);
    }

    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
    {
        var res = type switch { ImageType.Backdrop => "youtube_backdrop.png", ImageType.Thumb => "youtube_banner.png", ImageType.Logo => "youtube_logo.png", _ => "youtube_poster.png" };
        var asm = typeof(YouTubeChannel).Assembly;
        var fullRes = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(res, StringComparison.OrdinalIgnoreCase));
        var stream = fullRes != null ? asm.GetManifestResourceStream(fullRes) : null;
        return Task.FromResult(stream != null ? new DynamicImageResponse { HasImage = true, Stream = stream, Format = MediaBrowser.Model.Drawing.ImageFormat.Png } : new DynamicImageResponse { HasImage = false });
    }

    public IEnumerable<ImageType> GetSupportedChannelImages() => new[] { ImageType.Primary, ImageType.Thumb, ImageType.Backdrop };

    private static void AddPublicLibraryTabs(List<ChannelItemInfo> items, PluginConfiguration config)
    {
        if (config.PublicLibraryEnableTrending)
        {
            items.Add(new ChannelItemInfo { Id = "pub_trending", Name = "🔥 Trending (Public)", Overview = "Currently trending videos on YouTube", Type = ChannelItemType.Folder });
        }
        if (config.PublicLibraryEnableMostViewed)
        {
            items.Add(new ChannelItemInfo { Id = "pub_most_viewed", Name = "📈 Most Viewed (Public)", Overview = "Most viewed videos on YouTube", Type = ChannelItemType.Folder });
        }
        if (config.PublicLibraryEnableGaming)
        {
            items.Add(new ChannelItemInfo { Id = "pub_gaming", Name = "🎮 Gaming (Public)", Overview = "Popular gaming videos", Type = ChannelItemType.Folder });
        }
        if (config.PublicLibraryEnableMusic)
        {
            items.Add(new ChannelItemInfo { Id = "pub_music", Name = "🎵 Music (Public)", Overview = "Popular music videos", Type = ChannelItemType.Folder });
        }
        if (config.PublicLibraryEnableNews)
        {
            var country = !string.IsNullOrWhiteSpace(config.PublicLibraryNewsCountry)
                ? config.PublicLibraryNewsCountry.ToUpperInvariant()
                : "DE";
            items.Add(new ChannelItemInfo { Id = "pub_news", Name = $"📰 News ({country})", Overview = $"Top news stories ({country})", Type = ChannelItemType.Folder });
        }
        if (!string.IsNullOrWhiteSpace(config.PublicLibraryCustomChannels))
        {
            var tokens = config.PublicLibraryCustomChannels
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(t => !string.IsNullOrWhiteSpace(t));
            foreach (var token in tokens)
            {
                items.Add(new ChannelItemInfo
                {
                    Id = $"pub_ch_{token}",
                    Name = $"📺 {token} (Public)",
                    Overview = $"Public YouTube channel: {token}",
                    Type = ChannelItemType.Folder
                });
            }
        }
    }
}
