using System.Collections.Concurrent;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.YouTube.Api;
using Jellyfin.Plugin.YouTube.Configuration;
using Jellyfin.Plugin.YouTube.Providers;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Services;

/// <summary>
/// Startup &amp; background service for YouTube OAuth, script injection, and library artwork.
/// </summary>
public class YouTubeStartupService : IHostedService
{
    private readonly IServerApplicationPaths _appPaths;
    private readonly ISessionManager _sessionManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;
    private readonly IUserManager _userManager;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<YouTubeStartupService> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IDirectoryService? _directoryService;

    private static readonly ConcurrentDictionary<string, DateTime> _recentSkips = new();
    private static readonly ConcurrentDictionary<(Guid UserId, Guid ItemId), bool> _clearingUserData = new();

    public static YouTubeStartupService? Instance { get; private set; }

    public YouTubeStartupService(
        IServerApplicationPaths appPaths,
        ISessionManager sessionManager,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        IUserManager userManager,
        IHttpClientFactory httpClientFactory,
        ILogger<YouTubeStartupService> logger,
        ILoggerFactory loggerFactory,
        IDirectoryService? directoryService = null)
    {
        _appPaths = appPaths;
        _sessionManager = sessionManager;
        _libraryManager = libraryManager;
        _userDataManager = userDataManager;
        _userManager = userManager;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _directoryService = directoryService;
        Instance = this;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var ytDlpPath = YouTubeApiClient.ResolveYtDlpBinary(config);
        if (File.Exists(ytDlpPath))
        {
            _logger.LogInformation("YouTube Plugin: Found yt-dlp binary at '{Path}'", ytDlpPath);
        }
        else
        {
            _logger.LogWarning("YouTube Plugin: yt-dlp binary not found at '{Path}'. YouTube playback may fail until installed in /config/bin/yt-dlp", ytDlpPath);
        }

        TryBootstrapSeedAccount();
        TryInjectIndexHtmlScript();
        await EnsureYouTubeLibraryAsync().ConfigureAwait(false);
        await EnsureYouTubeMusicLibraryAsync().ConfigureAwait(false);

        _sessionManager.PlaybackProgress += OnPlaybackProgress;
        _sessionManager.PlaybackStopped += OnPlaybackStopped;
        _userDataManager.UserDataSaved += OnUserDataSaved;

        _ = Task.Run(async () =>
        {
            await Task.Delay(5000).ConfigureAwait(false);
            SweepResumeItemsIfEnabled();
        });
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackProgress -= OnPlaybackProgress;
        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        _userDataManager.UserDataSaved -= OnUserDataSaved;
        return Task.CompletedTask;
    }

    private void TryBootstrapSeedAccount()
    {
        try
        {
            var config = Plugin.Instance?.Configuration;
            if (config == null)
            {
                return;
            }

            var seedFile = File.Exists("/config/data/plugins/YouTube/oauth_seed.json")
                ? "/config/data/plugins/YouTube/oauth_seed.json"
                : null;

            if (seedFile != null)
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(seedFile));
                var root = doc.RootElement;
                var clientId = root.TryGetProperty("clientId", out var cid) ? cid.GetString() ?? string.Empty : string.Empty;
                var clientSecret = root.TryGetProperty("clientSecret", out var cs) ? cs.GetString() ?? string.Empty : string.Empty;
                var refreshToken = root.TryGetProperty("refreshToken", out var rt) ? rt.GetString() ?? string.Empty : string.Empty;
                var accountName = root.TryGetProperty("accountName", out var an) ? an.GetString() ?? "Primary Account" : "Primary Account";
                var targetUser = root.TryGetProperty("jellyfinUser", out var ju) ? ju.GetString() : null;
                if (string.IsNullOrWhiteSpace(targetUser))
                {
                    targetUser = config.PrimaryJellyfinUser;
                }

                if (!string.IsNullOrWhiteSpace(targetUser))
                {
                    config.PrimaryJellyfinUser = targetUser;
                }

                if (!string.IsNullOrWhiteSpace(refreshToken))
                {
                    if (string.IsNullOrWhiteSpace(config.PersistedRefreshToken))
                    {
                        config.PersistedRefreshToken = refreshToken;
                    }

                    if (!string.IsNullOrWhiteSpace(clientId))
                    {
                        config.OAuthClientId = clientId;
                    }

                    if (!string.IsNullOrWhiteSpace(clientSecret))
                    {
                        config.OAuthClientSecret = clientSecret;
                    }

                    config.UserAccounts ??= new List<YouTubeUserAccountEntry>();
                    var userEntry = config.UserAccounts.FirstOrDefault(u =>
                        string.Equals(u.JellyfinUser, targetUser, StringComparison.OrdinalIgnoreCase));
                    if (userEntry == null)
                    {
                        userEntry = new YouTubeUserAccountEntry
                        {
                            JellyfinUser = targetUser,
                            JellyfinUserId = config.PrimaryJellyfinUserId ?? string.Empty,
                            AccountName = accountName,
                            ClientId = clientId,
                            ClientSecret = clientSecret,
                            RefreshToken = refreshToken
                        };
                        config.UserAccounts.Add(userEntry);
                    }
                    else if (string.IsNullOrWhiteSpace(userEntry.RefreshToken))
                    {
                        userEntry.ClientId = clientId;
                        userEntry.ClientSecret = clientSecret;
                        userEntry.RefreshToken = refreshToken;
                        userEntry.AccountName = accountName;
                    }

                    Plugin.Instance?.SaveConfiguration();
                    _logger.LogInformation("Linked YouTube OAuth account '{Account}' to Jellyfin user '{User}'", accountName, targetUser);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not bootstrap primary YouTube OAuth seed");
        }
    }

    private void TryInjectIndexHtmlScript()
    {
        try
        {
            var webPath = _appPaths.WebPath;
            if (string.IsNullOrWhiteSpace(webPath))
            {
                return;
            }

            var indexFile = Path.Combine(webPath, "index.html");
            if (!File.Exists(indexFile))
            {
                return;
            }

            const string scriptTag = "<script src=\"/api/youtubePlugin/Script\" defer></script>";
            var html = File.ReadAllText(indexFile);
            if (!html.Contains("/api/youtubePlugin/Script", StringComparison.OrdinalIgnoreCase))
            {
                var updated = html.Replace("</body>", $"{scriptTag}</body>", StringComparison.OrdinalIgnoreCase);
                File.WriteAllText(indexFile, updated);
                _logger.LogInformation("Injected YouTube client script into Jellyfin index.html");
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not inject script into index.html");
        }
    }

    private async Task EnsureYouTubeLibraryAsync()
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (!config.EnableYouTubeLibrary || string.IsNullOrWhiteSpace(config.StrmLibraryPath))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(config.StrmLibraryPath);
            EnsureLibraryArtwork(config.StrmLibraryPath, isMusic: false);

            var vfs = _libraryManager.GetVirtualFolders();
            var existingVf = vfs.FirstOrDefault(v => string.Equals(v.Name, "YouTube", StringComparison.OrdinalIgnoreCase));
            var needsRecreate = existingVf == null ||
                                existingVf.LibraryOptions == null ||
                                existingVf.LibraryOptions.EnableAutomaticSeriesGrouping ||
                                (existingVf.Locations != null && existingVf.Locations.Length > 1);

            if (existingVf != null && needsRecreate)
            {
                await _libraryManager.RemoveVirtualFolder("YouTube", false).ConfigureAwait(false);
                existingVf = null;
            }

            if (existingVf == null)
            {
#pragma warning disable CS0618
                var libraryOptions = new LibraryOptions
                {
                    EnableInternetProviders = true,
                    EnableRealtimeMonitor = false,
                    SaveLocalMetadata = false,
                    PathInfos = new[] { new MediaPathInfo { Path = config.StrmLibraryPath } },
                    TypeOptions = new[] { CreateYouTubeTypeOptions("Series"), CreateYouTubeTypeOptions("Season"), CreateYouTubeTypeOptions("Episode") }
                };
#pragma warning restore CS0618

                await _libraryManager.AddVirtualFolder("YouTube", CollectionTypeOptions.tvshows, libraryOptions, true).ConfigureAwait(false);
                _logger.LogInformation("Created native YouTube media library pointing to {Path}", config.StrmLibraryPath);
                _libraryManager.QueueLibraryScan();
            }

            EnsureLibraryArtwork("/config/data/root/default/YouTube", isMusic: false);

            if (config.EnableStrmSync)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
                        using var client = new YouTubeApiClient(_httpClientFactory.CreateClient("YouTube"), _loggerFactory.CreateLogger<YouTubeApiClient>());
                        var added = await ScheduledTasks.SyncYouTubeStrmTask.PerformSyncAsync(client, config, _logger, CancellationToken.None, skipPrune: _libraryManager.IsScanRunning).ConfigureAwait(false);
                        if (added > 0 && !_libraryManager.IsScanRunning)
                        {
                            await ScheduledTasks.SyncYouTubeStrmTask.QueueTargetedRefreshAsync(_libraryManager, _directoryService, _logger, new[] { config.StrmLibraryPath }, CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Initial YouTube .strm sync encountered an error");
                    }
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to automatically create YouTube media library");
        }
    }

    private async Task EnsureYouTubeMusicLibraryAsync()
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (!config.EnableYouTubeMusic || !config.EnableYouTubeMusicLibrary || string.IsNullOrWhiteSpace(config.YouTubeMusicLibraryPath))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(config.YouTubeMusicLibraryPath);
            EnsureLibraryArtwork(config.YouTubeMusicLibraryPath, isMusic: true);

            var vfs = _libraryManager.GetVirtualFolders();
            var existingVf = vfs.FirstOrDefault(v => string.Equals(v.Name, "YouTube Music", StringComparison.OrdinalIgnoreCase));

            if (existingVf == null)
            {
#pragma warning disable CS0618
                var libraryOptions = new LibraryOptions
                {
                    EnableInternetProviders = true,
                    EnableRealtimeMonitor = false,
                    SaveLocalMetadata = false,
                    PathInfos = new[] { new MediaPathInfo { Path = config.YouTubeMusicLibraryPath } },
                    TypeOptions = new[] { CreateYouTubeTypeOptions("MusicArtist"), CreateYouTubeTypeOptions("MusicAlbum"), CreateYouTubeTypeOptions("Audio") }
                };
#pragma warning restore CS0618

                await _libraryManager.AddVirtualFolder("YouTube Music", CollectionTypeOptions.music, libraryOptions, true).ConfigureAwait(false);
                _logger.LogInformation("Created native YouTube Music media library pointing to {Path}", config.YouTubeMusicLibraryPath);
                _libraryManager.QueueLibraryScan();
            }

            EnsureLibraryArtwork("/config/data/root/default/YouTube Music", isMusic: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to automatically create YouTube Music media library");
        }
    }

    private static TypeOptions CreateYouTubeTypeOptions(string type) =>
        new()
        {
            Type = type,
            MetadataFetchers = new[] { "YouTube" },
            MetadataFetcherOrder = new[] { "YouTube" },
            ImageFetchers = new[] { "YouTube" },
            ImageFetcherOrder = new[] { "YouTube" }
        };

    private static void EnsureLibraryArtwork(string targetDir, bool isMusic)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(targetDir)) return;
            Directory.CreateDirectory(targetDir);
            var assembly = typeof(YouTubeStartupService).Assembly;
            var prefix = isMusic ? "music_" : "youtube_";
            var images = new[] { ($"{prefix}poster.png", "poster.png"), ($"{prefix}poster.png", "folder.png"), ($"{prefix}backdrop.png", "backdrop.png"), ($"{prefix}backdrop.png", "fanart.png"), ($"{prefix}banner.png", "banner.png"), ($"{prefix}logo.png", "logo.png") };
            foreach (var (res, file) in images)
            {
                var dst = Path.Combine(targetDir, file);
                var fullRes = assembly.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(res, StringComparison.OrdinalIgnoreCase));
                if (fullRes == null) continue;
                using var stream = assembly.GetManifestResourceStream(fullRes);
                if (stream != null && (!File.Exists(dst) || new FileInfo(dst).Length != stream.Length))
                {
                    using var fs = File.Create(dst);
                    stream.CopyTo(fs);
                }
            }
        }
        catch
        {
            // Ignore artwork copy errors
        }
    }

    private async void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e)
    {
        try
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            if (!config.EnableSponsorBlock || e.Item == null || e.Session == null || !e.PlaybackPositionTicks.HasValue)
            {
                return;
            }

            var videoId = YouTubeIdKeys.GetVideoId(e.Item.ProviderIds) ?? YouTubeIdKeys.ExtractVideoIdFromPath(e.Item.Path);
            if (string.IsNullOrWhiteSpace(videoId) && e.Item.Path != null && e.Item.Path.Contains("/api/youtubePlugin/stream/", StringComparison.OrdinalIgnoreCase))
            {
                var parts = e.Item.Path.Split("/api/youtubePlugin/stream/", StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 1)
                {
                    videoId = parts[1].Split('/')[0];
                }
            }

            if (string.IsNullOrWhiteSpace(videoId))
            {
                return;
            }

            using var client = new YouTubeApiClient(_httpClientFactory.CreateClient("YouTube"), _loggerFactory.CreateLogger<YouTubeApiClient>());
            var segments = await client.GetSponsorBlockSegmentsAsync(videoId, CancellationToken.None).ConfigureAwait(false);
            if (segments.Count == 0)
            {
                return;
            }

            var currentSec = TimeSpan.FromTicks(e.PlaybackPositionTicks.Value).TotalSeconds;
            foreach (var seg in segments)
            {
                if (seg.EndSeconds > seg.StartSeconds + 1.0 &&
                    currentSec >= seg.StartSeconds &&
                    currentSec < seg.EndSeconds - 1.2)
                {
                    var skipKey = $"{e.Session.Id}_{videoId}_{seg.Uuid}";
                    if (_recentSkips.TryGetValue(skipKey, out var lastSkip) && (DateTime.UtcNow - lastSkip).TotalSeconds < 12)
                    {
                        return;
                    }

                    _recentSkips[skipKey] = DateTime.UtcNow;
                    var targetTicks = TimeSpan.FromSeconds(seg.EndSeconds).Ticks;

                    await _sessionManager.SendPlaystateCommand(
                        null,
                        e.Session.Id,
                        new PlaystateRequest
                        {
                            Command = PlaystateCommand.Seek,
                            SeekPositionTicks = targetTicks
                        },
                        CancellationToken.None).ConfigureAwait(false);

                    _logger.LogInformation("SponsorBlock auto-skipped segment [{Category}] ({Start:0.0}s -> {End:0.0}s) for video {VideoId} on session {Session}",
                        seg.Category, seg.StartSeconds, seg.EndSeconds, videoId, e.Session.DeviceName);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error in SponsorBlock playback progress handler");
        }
    }

    private async void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        try
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            if (config.HideFromContinueWatching && e.Item != null && e.UserData != null && e.UserData.PlaybackPositionTicks > 0)
            {
                if (YouTubeIdKeys.IsYouTubeItem(e.Item, e.Item.Path))
                {
                    var key = (e.UserId, e.Item.Id);
                    if (_clearingUserData.TryAdd(key, true))
                    {
                        try
                        {
                            e.UserData.PlaybackPositionTicks = 0;
                            var saveUser = _userManager.GetUserById(e.UserId);
                            if (saveUser != null)
                            {
                                _userDataManager.SaveUserData(saveUser, e.Item, e.UserData, UserDataSaveReason.PlaybackFinished, CancellationToken.None);
                            }

                            _logger.LogDebug("Auto-reset resume position to 0 for YouTube item '{ItemName}'", e.Item.Name);
                        }
                        finally
                        {
                            _clearingUserData.TryRemove(key, out _);
                        }
                    }
                }
            }

            if (!config.EnableFavoriteToLikeSync || e.Item == null || e.UserData == null)
            {
                return;
            }

            if (e.Item is Trailer || (e.Item.Path != null && e.Item.Path.Contains("-trailer", StringComparison.OrdinalIgnoreCase)))
            {
                return; // Always keep trailer playback/ratings anonymous
            }

            if (e.SaveReason != UserDataSaveReason.UpdateUserRating)
            {
                return;
            }

            var videoId = YouTubeIdKeys.GetVideoId(e.Item.ProviderIds) ?? YouTubeIdKeys.ExtractVideoIdFromPath(e.Item.Path);
            if (string.IsNullOrWhiteSpace(videoId))
            {
                return;
            }

            var userKey = e.UserId.Equals(Guid.Empty) ? (config.PrimaryJellyfinUser ?? string.Empty) : e.UserId.ToString("N");
            var rating = e.UserData.IsFavorite ? "like" : "none";

            using var client = new YouTubeApiClient(_httpClientFactory.CreateClient("YouTube"), _loggerFactory.CreateLogger<YouTubeApiClient>());
            await client.RateVideoAsync(videoId, rating, userKey, CancellationToken.None).ConfigureAwait(false);
            _logger.LogInformation("Synced Jellyfin Favorite={IsFav} -> YouTube Rating='{Rating}' for video {VideoId}", e.UserData.IsFavorite, rating, videoId);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error syncing Jellyfin favorite to YouTube like");
        }
    }

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        try
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            if (config.HideFromContinueWatching && e.Item != null && YouTubeIdKeys.IsYouTubeItem(e.Item, e.Item.Path))
            {
                var userId = e.Session?.UserId;
                if (userId.HasValue && !userId.Value.Equals(Guid.Empty))
                {
                    var stopUser = _userManager.GetUserById(userId.Value);
                    if (stopUser != null && ResetItemResume(stopUser, e.Item))
                    {
                        _logger.LogInformation("Cleared resume position on stop for YouTube item '{Item}'", e.Item.Name);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error clearing YouTube playback position on stop");
        }
    }

    public void SweepResumeItemsIfEnabled()
    {
        try
        {
            var config = Plugin.Instance?.Configuration;
            if (config?.HideFromContinueWatching != true)
            {
                return;
            }

            var items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Episode, BaseItemKind.Movie, BaseItemKind.Audio, BaseItemKind.Trailer },
                Recursive = true
            });

            var users = _userManager.GetUsers().ToList();
            var cleared = 0;
            foreach (var item in items)
            {
                if (!YouTubeIdKeys.IsYouTubeItem(item, item.Path))
                {
                    continue;
                }

                foreach (var user in users)
                {
                    if (ResetItemResume(user, item))
                    {
                        cleared++;
                    }
                }
            }

            if (cleared > 0)
            {
                _logger.LogInformation("Swept and cleared {Count} YouTube resume entries from Continue Watching", cleared);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error sweeping YouTube resume items");
        }
    }

    private bool ResetItemResume(User user, BaseItem item)
    {
        var data = _userDataManager.GetUserData(user, item);
        if (data != null && data.PlaybackPositionTicks > 0)
        {
            data.PlaybackPositionTicks = 0;
            _userDataManager.SaveUserData(user, item, data, UserDataSaveReason.PlaybackFinished, CancellationToken.None);
            return true;
        }

        return false;
    }
}
