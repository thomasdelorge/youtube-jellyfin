using System.Text.RegularExpressions;
using Jellyfin.Plugin.YouTube.Api;
using Jellyfin.Plugin.YouTube.Configuration;
using Jellyfin.Plugin.YouTube.Helpers;
using Jellyfin.Plugin.YouTube.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.ScheduledTasks;

public class SyncYouTubeStrmTask : IScheduledTask
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILibraryManager _libraryManager;
    private readonly IDirectoryService? _directoryService;
    private readonly ILogger<SyncYouTubeStrmTask> _logger;
    private readonly ILoggerFactory _loggerFactory;

    public SyncYouTubeStrmTask(
        IHttpClientFactory httpClientFactory,
        ILibraryManager libraryManager,
        ILogger<SyncYouTubeStrmTask> logger,
        ILoggerFactory loggerFactory,
        IDirectoryService? directoryService = null)
    {
        _httpClientFactory = httpClientFactory;
        _libraryManager = libraryManager;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _directoryService = directoryService;
    }

    public string Name => "Sync YouTube Subscriptions & Feeds to .strm Library";
    public string Key => "SyncYouTubeStrmTask";
    public string Description => "Syncs Home, Subscriptions, Continue Watching, Watch Later, Liked Videos, Trending, and Subscribed Channels into lightweight .strm pointers for the native YouTube Jellyfin library.";
    public string Category => "YouTube";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        progress.Report(5);
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        using var client = new YouTubeApiClient(_httpClientFactory.CreateClient("YouTube"), _loggerFactory.CreateLogger<YouTubeApiClient>());
        var added = await PerformSyncAsync(client, config, _logger, cancellationToken, skipPrune: _libraryManager.IsScanRunning).ConfigureAwait(false);
        if (added > 0 && !_libraryManager.IsScanRunning)
        {
            await QueueTargetedRefreshAsync(_libraryManager, _directoryService, _logger, new[] { config.StrmLibraryPath, config.YouTubeMusicLibraryPath }, cancellationToken).ConfigureAwait(false);
        }
        progress.Report(100);
    }

    internal static async Task QueueTargetedRefreshAsync(
        ILibraryManager? libraryManager,
        IDirectoryService? directoryService,
        ILogger logger,
        IEnumerable<string?> targetPaths,
        CancellationToken cancellationToken = default)
    {
        if (libraryManager == null || libraryManager.IsScanRunning)
        {
            return;
        }

        if (directoryService == null)
        {
            libraryManager.QueueLibraryScan();
            return;
        }

        var refreshed = 0;
        foreach (var path in targetPaths.Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p!)).Select(p => p!).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (libraryManager.FindByPath(path, true) is Folder folder)
            {
                try
                {
                    var opts = new MetadataRefreshOptions(directoryService)
                    {
                        MetadataRefreshMode = MetadataRefreshMode.Default,
                        ImageRefreshMode = MetadataRefreshMode.Default,
                        ReplaceAllMetadata = false
                    };
                    await folder.ValidateChildren(new Progress<double>(), opts, recursive: true, cancellationToken: cancellationToken).ConfigureAwait(false);
                    refreshed++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogDebug(ex, "Targeted YouTube folder refresh failed for {Path}", path);
                }
            }
        }

        if (refreshed > 0)
        {
            logger.LogInformation("Completed targeted YouTube refresh across {Count} folder(s) without full global scan.", refreshed);
        }
        else
        {
            libraryManager.QueueLibraryScan();
        }
    }

    public static async Task<int> PerformSyncAsync(
        YouTubeApiClient client,
        PluginConfiguration config,
        ILogger logger,
        CancellationToken cancellationToken,
        bool skipPrune = false)
    {
        var baseDir = !string.IsNullOrWhiteSpace(config.StrmLibraryPath) ? config.StrmLibraryPath : "/data/youtube";
        Directory.CreateDirectory(baseDir);

        var totalAdded = 0;

        // Build list of all users to sync: primary + all linked accounts
        var usersToSync = new List<(string? UserKey, string TargetDir)>();

        // Legacy primary user → writes into root dir for backward compat
        var primaryUser = !string.IsNullOrWhiteSpace(config.PrimaryJellyfinUser) ? config.PrimaryJellyfinUser : null;
        if (!string.IsNullOrWhiteSpace(primaryUser))
        {
            usersToSync.Add((primaryUser, baseDir));
        }

        // All explicitly linked multi-user accounts → per-user subdirs
        foreach (var acct in config.UserAccounts ?? new List<Configuration.YouTubeUserAccountEntry>())
        {
            if (string.IsNullOrWhiteSpace(acct.RefreshToken))
            {
                continue;
            }

            var uKey = !string.IsNullOrWhiteSpace(acct.JellyfinUser) ? acct.JellyfinUser : acct.JellyfinUserId;
            if (string.IsNullOrWhiteSpace(uKey))
            {
                continue;
            }

            // Skip if this is the same as the primary user (already in root)
            if (!string.IsNullOrWhiteSpace(primaryUser) &&
                string.Equals(PluginConfiguration.NormalizeId(uKey), PluginConfiguration.NormalizeId(primaryUser), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var userDir = Path.Combine(baseDir, SanitizeFileName(uKey));
            Directory.CreateDirectory(userDir);
            usersToSync.Add((uKey, userDir));
        }

        // If no users configured, still run a public/anonymous sync in root
        if (usersToSync.Count == 0)
        {
            usersToSync.Add((null, baseDir));
        }

        foreach (var (userKey, targetDir) in usersToSync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            totalAdded += await PerformSyncForUserAsync(client, config, logger, cancellationToken, skipPrune, userKey, targetDir).ConfigureAwait(false);
        }

        if (config.EnableYouTubeMusic && config.EnableYouTubeMusicLibrary)
        {
            totalAdded += await PerformMusicSyncAsync(client, config, logger, cancellationToken).ConfigureAwait(false);
        }

        if (config.EnablePublicLibrary)
        {
            totalAdded += await PerformPublicSyncAsync(client, config, logger, cancellationToken, skipPrune).ConfigureAwait(false);
        }

        return totalAdded;
    }

    private static async Task<int> PerformSyncForUserAsync(
        YouTubeApiClient client,
        PluginConfiguration config,
        ILogger logger,
        CancellationToken cancellationToken,
        bool skipPrune,
        string? userKey,
        string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        var totalAdded = 0;

        var watchLaterLimit = config.MaxWatchLaterVideos > 0 ? config.MaxWatchLaterVideos : 200;

        // 1. Sync SmartTube Virtual Feed Categories as top-level Shows so they appear at the top of the YouTube Library
        var feedSections = new (string BrowseId, string FolderName, int Limit)[]
        {
            ("FEwhat_to_watch", "01 - Home & Empfehlungen", 25),
            ("FEsubscriptions", "02 - Abo-Feed (Neueste Videos)", 30),
            ("FEhistory", "03 - Weiteransehen & Verlauf", 25),
            ("VLWL", "04 - Später ansehen (Watch Later)", watchLaterLimit),
            ("VLLV", "05 - Videos, die ich mag (Liked)", 25),
            ("FEtrending", "06 - Trends (Deutschland)", 20)
        };

        foreach (var (browseId, folderName, limit) in feedSections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var feedVideos = await client.GetBrowseFeedAsync(browseId, userKey, limit, cancellationToken).ConfigureAwait(false);
                if (feedVideos.Count == 0)
                {
                    continue;
                }

                var seasonDir = Path.Combine(targetDir, folderName, "Season 01");
                Directory.CreateDirectory(seasonDir);
                totalAdded += await WriteStrmVideosAsync(seasonDir, feedVideos, config, cancellationToken, skipPrune).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not sync YouTube feed section {FolderName} for user {User}", folderName, userKey ?? "anonymous");
            }
        }

        // 1b. Sync Upcoming Livestreams & Scheduled Uploads
        try
        {
            var upcomingVideos = await client.GetBrowseFeedAsync("FElive", userKey, 15, cancellationToken).ConfigureAwait(false);
            if (upcomingVideos.Count == 0)
            {
                upcomingVideos = await client.GetBrowseFeedAsync("FEtrending", userKey, 10, cancellationToken).ConfigureAwait(false);
            }

            if (upcomingVideos.Count > 0)
            {
                var upcomingDir = Path.Combine(targetDir, "07 - Geplante Streams & Live (Upcoming)", "Season 01");
                Directory.CreateDirectory(upcomingDir);
                for (var idx = 0; idx < upcomingVideos.Count; idx++)
                {
                    upcomingVideos[idx].PublishedAt = DateTime.UtcNow.Date.AddDays((idx % 7) + 1);
                }

                totalAdded += await WriteStrmVideosAsync(upcomingDir, upcomingVideos, config, cancellationToken, skipPrune).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not sync YouTube upcoming section for user {User}", userKey ?? "anonymous");
        }

        // 2. Sync Subscribed Channels (A-Z) as individual Series folders
        var maxChannels = config.MaxSubscribedChannels > 0 ? config.MaxSubscribedChannels : 0;
        var videosPerChannel = config.VideosPerSubscribedChannel > 0 ? config.VideosPerSubscribedChannel : 50;
        var channels = await client.GetSubscribedChannelsAsync(userKey, maxChannels, cancellationToken).ConfigureAwait(false);
        channels = PrioritizeChannels(channels, config.PriorityChannels, maxChannels);
        var syncedChannelIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var ch in channels)
        {
            cancellationToken.ThrowIfCancellationRequested();
            syncedChannelIds.Add(ch.ChannelId);
            var safeChan = SanitizeFileName(ch.Title);
            var chanDir = Path.Combine(targetDir, $"{safeChan} [YouTubeChannel-{ch.ChannelId}]");
            var seasonDir = Path.Combine(chanDir, "Season 01");
            Directory.CreateDirectory(seasonDir);

            var videos = await client.GetChannelRssFeedAsync(ch.ChannelId, videosPerChannel, cancellationToken).ConfigureAwait(false);
            totalAdded += await WriteStrmVideosAsync(seasonDir, videos, config, cancellationToken, skipPrune).ConfigureAwait(false);
        }

        // 2b. Also ensure any existing channel directories already on disk have their latest videos populated
        try
        {
            if (Directory.Exists(targetDir))
            {
                foreach (var cDir in Directory.GetDirectories(targetDir, "*[YouTubeChannel-*]"))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var dirName = Path.GetFileName(cDir);
                    var match = Regex.Match(dirName, @"\[YouTubeChannel-([^\]]+)\]");
                    if (match.Success)
                    {
                        var cid = match.Groups[1].Value;
                        if (!syncedChannelIds.Contains(cid))
                        {
                            var seasonDir = Path.Combine(cDir, "Season 01");
                            Directory.CreateDirectory(seasonDir);
                            var videos = await client.GetChannelRssFeedAsync(cid, videosPerChannel, cancellationToken).ConfigureAwait(false);
                            if (videos.Count > 0)
                            {
                                totalAdded += await WriteStrmVideosAsync(seasonDir, videos, config, cancellationToken, skipPrune).ConfigureAwait(false);
                                syncedChannelIds.Add(cid);
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Error scanning existing on-disk channel directories for user {User}", userKey ?? "anonymous");
        }

        // 3. Sync User's Custom YouTube Playlists as Shows
        try
        {
            var playlists = await client.GetUserPlaylistsAsync(userKey, 20, cancellationToken).ConfigureAwait(false);
            foreach (var pl in playlists)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var plVideos = await client.GetPlaylistVideosAsync(pl.PlaylistId, userKey, 25, cancellationToken).ConfigureAwait(false);
                if (plVideos.Count == 0)
                {
                    continue;
                }

                var safePl = SanitizeFileName(pl.Title);
                var plDir = Path.Combine(targetDir, $"Playlist - {safePl} [YouTubePlaylist-{pl.PlaylistId}]", "Season 01");
                Directory.CreateDirectory(plDir);
                totalAdded += await WriteStrmVideosAsync(plDir, plVideos, config, cancellationToken, skipPrune).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not sync custom YouTube playlists for user {User}", userKey ?? "anonymous");
        }

        logger.LogInformation(
            "YouTube .strm sync for user '{User}': {Added} new .strm pointers across feeds and {Channels} subscribed channels",
            userKey ?? "anonymous", totalAdded, channels.Count);

        return totalAdded;
    }

    public static async Task<int> PerformPublicSyncAsync(
        YouTubeApiClient client,
        PluginConfiguration config,
        ILogger logger,
        CancellationToken cancellationToken,
        bool skipPrune = false)
    {
        var baseDir = !string.IsNullOrWhiteSpace(config.StrmLibraryPath) ? config.StrmLibraryPath : "/data/youtube";
        var subdir = !string.IsNullOrWhiteSpace(config.PublicLibraryStrmSubdir) ? config.PublicLibraryStrmSubdir : "_public";
        var publicDir = Path.Combine(baseDir, subdir);
        Directory.CreateDirectory(publicDir);

        var limit = config.PublicLibraryMaxItemsPerFeed > 0 ? config.PublicLibraryMaxItemsPerFeed : 20;
        var totalAdded = 0;

        var feedSources = new List<(string BrowseId, string FolderName, bool Enabled)>
        {
            ("FEtrending",         "🔥 Trending",   config.PublicLibraryEnableTrending),
            ("FEmost_viewed",      "📈 Most Viewed", config.PublicLibraryEnableMostViewed),
            ("FEgaming",           "🎮 Gaming",      config.PublicLibraryEnableGaming),
            ("FEmusic",            "🎵 Music",       config.PublicLibraryEnableMusic),
        };

        foreach (var (browseId, folderName, enabled) in feedSources)
        {
            if (!enabled)
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var videos = await client.GetBrowseFeedAsync(browseId, null, limit, cancellationToken).ConfigureAwait(false);
                if (videos.Count > 0)
                {
                    var seasonDir = Path.Combine(publicDir, folderName, "Season 01");
                    Directory.CreateDirectory(seasonDir);
                    totalAdded += await WriteStrmVideosAsync(seasonDir, videos, config, cancellationToken, skipPrune).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not sync public YouTube feed {Feed}", browseId);
            }
        }

        // News (country-specific)
        if (config.PublicLibraryEnableNews)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var country = !string.IsNullOrWhiteSpace(config.PublicLibraryNewsCountry)
                    ? config.PublicLibraryNewsCountry.ToUpperInvariant()
                    : "DE";
                var newsVideos = await client.GetBrowseFeedAsync("FEnews_top_stories", null, limit, cancellationToken).ConfigureAwait(false);
                if (newsVideos.Count > 0)
                {
                    var newsDir = Path.Combine(publicDir, $"📰 News ({country})", "Season 01");
                    Directory.CreateDirectory(newsDir);
                    totalAdded += await WriteStrmVideosAsync(newsDir, newsVideos, config, cancellationToken, skipPrune).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not sync public YouTube news feed");
            }
        }

        // Custom channels (comma-separated channel IDs or @handles)
        if (!string.IsNullOrWhiteSpace(config.PublicLibraryCustomChannels))
        {
            var channelTokens = config.PublicLibraryCustomChannels
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .ToList();

            foreach (var channelToken in channelTokens)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    // Strip leading @ if present — GetChannelRssFeedAsync handles both IDs and handles
                    var channelId = channelToken.TrimStart('@');
                    var videos = await client.GetChannelRssFeedAsync(channelId, limit, cancellationToken).ConfigureAwait(false);
                    if (videos.Count > 0)
                    {
                        var safeTitle = SanitizeFileName(channelToken);
                        var chanDir = Path.Combine(publicDir, $"{safeTitle} [YouTubeChannel-{channelId}]", "Season 01");
                        Directory.CreateDirectory(chanDir);
                        totalAdded += await WriteStrmVideosAsync(chanDir, videos, config, cancellationToken, skipPrune).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Could not sync public YouTube channel {Channel}", channelToken);
                }
            }
        }

        logger.LogInformation("YouTube public library sync: {Added} new .strm files written to {Dir}", totalAdded, publicDir);
        return totalAdded;
    }

    public static async Task<int> PerformMusicSyncAsync(
        YouTubeApiClient client,
        PluginConfiguration config,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var musicRoot = !string.IsNullOrWhiteSpace(config.YouTubeMusicLibraryPath) ? config.YouTubeMusicLibraryPath : "/data/youtube-music";
        Directory.CreateDirectory(musicRoot);

        var primaryUser = !string.IsNullOrWhiteSpace(config.PrimaryJellyfinUser) ? config.PrimaryJellyfinUser : null;
        var limit = config.YouTubeMusicMaxItemsPerFeed > 0 ? config.YouTubeMusicMaxItemsPerFeed : 25;
        var musicAdded = 0;

        var musicSections = new (string BrowseId, string ArtistFolder, string AlbumFolder)[]
        {
            ("FEmusic", "01 - YouTube Music Supermix & Charts", "Supermix & Top Music"),
            ("VLLM", "02 - Liked Songs & Favoriten", "Liked Songs"),
            ("FEmusic_history", "03 - Listen Again & Verlauf", "Recently Played")
        };

        foreach (var (browseId, artistFolder, albumFolder) in musicSections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var tracks = await client.GetBrowseFeedAsync(browseId, primaryUser, limit, cancellationToken).ConfigureAwait(false);
                if (tracks.Count == 0 && browseId == "FEmusic")
                {
                    tracks = await client.SearchVideosAsync("Official Music Video Audio Charts", primaryUser, limit, cancellationToken).ConfigureAwait(false);
                }

                if (tracks.Count == 0)
                {
                    continue;
                }

                var albumDir = Path.Combine(musicRoot, artistFolder, albumFolder);
                Directory.CreateDirectory(albumDir);
                musicAdded += await WriteMusicStrmTracksAsync(albumDir, tracks, config, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not sync YouTube Music section {ArtistFolder}", artistFolder);
            }
        }

        if (config.EnableYouTubeMusicPlaylistsSync)
        {
            try
            {
                var playlists = await client.GetUserPlaylistsAsync(primaryUser, 20, cancellationToken).ConfigureAwait(false);
                foreach (var pl in playlists)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var plTracks = await client.GetPlaylistVideosAsync(pl.PlaylistId, primaryUser, limit, cancellationToken).ConfigureAwait(false);
                    if (plTracks.Count == 0)
                    {
                        continue;
                    }

                    var safePl = SanitizeFileName(pl.Title);
                    var albumDir = Path.Combine(musicRoot, "04 - Meine YouTube Music Playlists", $"{safePl} [YouTubePlaylist-{pl.PlaylistId}]");
                    Directory.CreateDirectory(albumDir);
                    musicAdded += await WriteMusicStrmTracksAsync(albumDir, plTracks, config, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not sync YouTube Music playlists");
            }
        }

        logger.LogInformation("YouTube Music .strm sync completed: {Added} new audio .strm pointers written to {Path}", musicAdded, musicRoot);
        return musicAdded;
    }

    private static async Task<int> WriteMusicStrmTracksAsync(
        string albumDir,
        List<YouTubeVideoItem> tracks,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var added = 0;
        var activePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var t in tracks)
        {
            if (string.IsNullOrWhiteSpace(t.VideoId) || !Channels.YouTubeMusicChannel.IsLikelyMusicItem(t))
            {
                continue;
            }

            var trackNum = GetStableEpisodeNumber(t.VideoId);
            var artist = !string.IsNullOrWhiteSpace(t.ChannelTitle) ? t.ChannelTitle.Replace(" - Topic", string.Empty, StringComparison.OrdinalIgnoreCase) : "YouTube Music";
            var prefix = !t.Title.Contains(artist, StringComparison.OrdinalIgnoreCase)
                ? $"{artist} - {t.Title}"
                : t.Title;
            var safeTitle = SanitizeFileName(prefix);
            var strmPath = Path.Combine(albumDir, $"{trackNum:D4} - {safeTitle} [YouTubeAudio-{t.VideoId}].strm");
            activePaths.Add(strmPath);

            var serverBaseUrl = GetStrmServerBaseUrl(config);
            var expectedUrl = ProxySecurityHelper.SignStreamUrl($"{serverBaseUrl}/api/youtubePlugin/stream/{t.VideoId}/audio.m4a");
            if (!File.Exists(strmPath) || !string.Equals(await File.ReadAllTextAsync(strmPath, cancellationToken).ConfigureAwait(false), expectedUrl, StringComparison.Ordinal))
            {
                await File.WriteAllTextAsync(strmPath, expectedUrl, cancellationToken).ConfigureAwait(false);
                added++;
            }
        }

        try
        {
            foreach (var existing in Directory.GetFiles(albumDir, "*.strm"))
            {
                if (!activePaths.Contains(existing))
                {
                    File.Delete(existing);
                }
            }
        }
        catch
        {
            // Ignore cleanup errors
        }

        return added;
    }

    private static async Task<int> WriteStrmVideosAsync(
        string seasonDir,
        List<YouTubeVideoItem> videos,
        PluginConfiguration config,
        CancellationToken cancellationToken,
        bool skipPrune = false)
    {
        videos = Api.YouTubeApiClient.FilterVideos(videos, config);
        var added = 0;
        var activePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var v in videos)
        {
            if (string.IsNullOrWhiteSpace(v.VideoId))
            {
                continue;
            }

            // Use deterministic episode number per videoId so refreshing feeds never creates duplicate S01E01 versions!
            var epNum = GetStableEpisodeNumber(v.VideoId);
            var prefix = !string.IsNullOrWhiteSpace(v.ChannelTitle) && !v.Title.Contains(v.ChannelTitle, StringComparison.OrdinalIgnoreCase)
                ? $"{v.ChannelTitle} - {v.Title}"
                : v.Title;
            var safeTitle = SanitizeFileName(prefix);
            var strmPath = Path.Combine(seasonDir, $"S01E{epNum:D4} - {safeTitle} [YouTubeVideo-{v.VideoId}].strm");
            activePaths.Add(strmPath);

            try
            {
                var existingSameVideo = Directory.GetFiles(seasonDir, $"*[YouTubeVideo-{v.VideoId}].strm");
                foreach (var old in existingSameVideo)
                {
                    if (!string.Equals(old, strmPath, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(old);
                        var oldNfo = Path.ChangeExtension(old, ".nfo");
                        if (File.Exists(oldNfo))
                        {
                            File.Delete(oldNfo);
                        }
                    }
                }
            }
            catch
            {
                // Ignore cleanup errors
            }

            var serverBaseUrl = GetStrmServerBaseUrl(config);
            var expectedUrl = ProxySecurityHelper.SignStreamUrl($"{serverBaseUrl}/api/youtubePlugin/stream/{v.VideoId}/play");
            if (!File.Exists(strmPath) || !string.Equals(await File.ReadAllTextAsync(strmPath, cancellationToken).ConfigureAwait(false), expectedUrl, StringComparison.Ordinal))
            {
                await File.WriteAllTextAsync(strmPath, expectedUrl, cancellationToken).ConfigureAwait(false);
                added++;
            }

            var nfoPath = Path.ChangeExtension(strmPath, ".nfo");
            activePaths.Add(nfoPath);
            if (!File.Exists(nfoPath))
            {
                var pubDate = v.PublishedAt ?? (!string.IsNullOrWhiteSpace(v.PublishedTimeText) ? Api.YouTubeApiClient.ParseRelativeDate(v.PublishedTimeText) : null) ?? DateTime.UtcNow.Date;
                var dateStr = pubDate.ToString("yyyy-MM-dd");
                var overview = Api.YouTubeApiClient.FormatRichOverview(v, v.DislikeStats, v.SponsorSegments);
                var plot = System.Security.SecurityElement.Escape(SanitizeXmlText(overview));
                var title = System.Security.SecurityElement.Escape(SanitizeXmlText(safeTitle));
                var studio = System.Security.SecurityElement.Escape(SanitizeXmlText(!string.IsNullOrWhiteSpace(v.ChannelTitle) ? v.ChannelTitle : "YouTube"));

                var nfoContent = $@"<?xml version=""1.0"" encoding=""utf-8"" standalone=""yes""?>
<episodedetails>
  <title>{title}</title>
  <season>1</season>
  <episode>{epNum}</episode>
  <plot>{plot}</plot>
  <aired>{dateStr}</aired>
  <premiered>{dateStr}</premiered>
  <studio>{studio}</studio>
  <uniqueid type=""youtube"">{v.VideoId}</uniqueid>
</episodedetails>";
                await File.WriteAllTextAsync(nfoPath, nfoContent, cancellationToken).ConfigureAwait(false);
            }
        }

        // Prune stale .strm and .nfo files in this feed folder so feeds stay clean and never accumulate duplicates
        // Skip pruning while a Jellyfin library scan is running so ProbeProvider never hits FileNotFoundException mid-scan.
        if (!skipPrune)
        {
            try
            {
                foreach (var existing in Directory.GetFiles(seasonDir, "*.*"))
                {
                    var ext = Path.GetExtension(existing);
                    if ((ext.Equals(".strm", StringComparison.OrdinalIgnoreCase) || ext.Equals(".nfo", StringComparison.OrdinalIgnoreCase)) &&
                        !activePaths.Contains(existing))
                    {
                        File.Delete(existing);
                    }
                }
            }
            catch
            {
                // Ignore cleanup errors
            }
        }

        return added;
    }

    private static int GetStableEpisodeNumber(string videoId)
    {
        unchecked
        {
            var hash = 5381;
            foreach (var c in videoId)
            {
                hash = ((hash << 5) + hash) + c;
            }

            return (Math.Abs(hash) % 8999) + 1000;
        }
    }

    public static string SanitizeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "YouTube";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var cleanText = SanitizeXmlText(name);
        var cleaned = new string(cleanText.Select(c => invalid.Contains(c) || c is ':' or '/' or '\\' or '?' or '*' or '"' or '<' or '>' or '|' ? '_' : c).ToArray());
        if (cleaned.Length <= 90)
        {
            return cleaned.Trim();
        }

        // Never split a UTF-16 surrogate pair at the truncation boundary (would leave an unpaired surrogate in filenames/NFO XML).
        var cut = char.IsHighSurrogate(cleaned[89]) ? 89 : 90;
        return cleaned[..cut].Trim();
    }

    public static string GetStrmServerBaseUrl(PluginConfiguration config)
    {
        if (!string.IsNullOrWhiteSpace(config.PublicServerUrl))
        {
            return config.PublicServerUrl.TrimEnd('/');
        }

        var published = Environment.GetEnvironmentVariable("JELLYFIN_PublishedServerUrl");
        if (!string.IsNullOrWhiteSpace(published))
        {
            return published.TrimEnd('/');
        }

        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up ||
                    ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                        !System.Net.IPAddress.IsLoopback(ua.Address))
                    {
                        return $"http://{ua.Address}:8096";
                    }
                }
            }
        }
        catch
        {
            // Fallback to loopback if network interface enumeration fails
        }

        return "http://127.0.0.1:8096";
    }

    public static List<YouTubeChannelItem> PrioritizeChannels(
        List<YouTubeChannelItem> channels,
        string? priorityChannelsCsv,
        int maxLimit)
    {
        var priorityTokens = (priorityChannelsCsv ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList();

        List<YouTubeChannelItem> ordered;
        if (priorityTokens.Count == 0)
        {
            ordered = channels;
        }
        else
        {
            var prioritySet = new HashSet<string>(priorityTokens, StringComparer.OrdinalIgnoreCase);
            var prioritized = new List<YouTubeChannelItem>();
            var rest = new List<YouTubeChannelItem>();
            foreach (var ch in channels)
            {
                if (prioritySet.Contains(ch.ChannelId) || prioritySet.Contains(ch.Title))
                {
                    prioritized.Add(ch);
                }
                else
                {
                    rest.Add(ch);
                }
            }

            ordered = [.. prioritized, .. rest];
        }

        return maxLimit > 0 && ordered.Count > maxLimit ? ordered.Take(maxLimit).ToList() : ordered;
    }

    public static string SanitizeXmlText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var sb = new System.Text.StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    sb.Append(c);
                    sb.Append(text[i + 1]);
                    i++;
                }
                continue;
            }

            if (char.IsLowSurrogate(c))
            {
                continue;
            }

            // Valid XML 1.0 character check
            if (c == 0x9 || c == 0xA || c == 0xD || (c >= 0x20 && c <= 0xD7FF) || (c >= 0xE000 && c <= 0xFFFD))
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return new[]
        {
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.IntervalTrigger,
                IntervalTicks = TimeSpan.FromHours(1).Ticks
            }
        };
    }
}
