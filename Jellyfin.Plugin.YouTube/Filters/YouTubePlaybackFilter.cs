using Jellyfin.Plugin.YouTube.Configuration;
using Jellyfin.Plugin.YouTube.Helpers;
using Jellyfin.Plugin.YouTube.Providers;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.YouTube.Filters;

/// <summary>
/// Action and result filter intercepting native Jellyfin video / audio playback requests
/// to route YouTube media directly to native HTTP streams or Google CDN master playlists.
/// </summary>
public class YouTubePlaybackFilter : IAsyncActionFilter, IAsyncResultFilter
{
    private readonly ILibraryManager _libraryManager;
    private readonly YouTubeMediaSourceProvider? _mediaSourceProvider;

    public YouTubePlaybackFilter(ILibraryManager libraryManager, YouTubeMediaSourceProvider? mediaSourceProvider = null)
    {
        _libraryManager = libraryManager;
        _mediaSourceProvider = mediaSourceProvider;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var path = context.HttpContext.Request.Path.Value ?? string.Empty;
        var isVideoPath = path.Contains("/Videos/", StringComparison.OrdinalIgnoreCase) &&
                          (path.EndsWith("/stream", StringComparison.OrdinalIgnoreCase) ||
                           path.EndsWith("/stream.m3u8", StringComparison.OrdinalIgnoreCase) ||
                           path.EndsWith("/master.m3u8", StringComparison.OrdinalIgnoreCase) ||
                           path.EndsWith("/main.m3u8", StringComparison.OrdinalIgnoreCase));
        var isAudioPath = path.Contains("/Audio/", StringComparison.OrdinalIgnoreCase) &&
                          (path.EndsWith("/stream", StringComparison.OrdinalIgnoreCase) ||
                           path.EndsWith("/stream.mp3", StringComparison.OrdinalIgnoreCase) ||
                           path.EndsWith("/stream.m4a", StringComparison.OrdinalIgnoreCase) ||
                           path.EndsWith("/universal", StringComparison.OrdinalIgnoreCase) ||
                           path.EndsWith("/universal.mp3", StringComparison.OrdinalIgnoreCase) ||
                           path.EndsWith("/universal.m4a", StringComparison.OrdinalIgnoreCase));
        var isPlaybackInfoPath = path.EndsWith("/PlaybackInfo", StringComparison.OrdinalIgnoreCase);

        if (isVideoPath || isAudioPath || isPlaybackInfoPath)
        {
            Guid? itemId = null;
            if (context.ActionArguments.TryGetValue("itemId", out var rawId) && rawId is Guid argId)
            {
                itemId = argId;
            }
            else if (context.RouteData.Values.TryGetValue("itemId", out var routeId) && Guid.TryParse(routeId?.ToString(), out var parsedId))
            {
                itemId = parsedId;
            }

            if (itemId.HasValue)
            {
                var item = _libraryManager.GetItemById(itemId.Value);
                if (item != null && !IsVisibleToCaller(context.HttpContext, item))
                {
                    // Jellyfin's own handler enforces library access and parental controls.
                    await next().ConfigureAwait(false);
                    return;
                }

                if (item != null)
                {
                    var isTrailer = item is Trailer ||
                                    (item.Path != null && (item.Path.Contains("-trailer", StringComparison.OrdinalIgnoreCase) ||
                                                          item.Path.Contains(".trailer.", StringComparison.OrdinalIgnoreCase)));

                    // Never hijack native playback for local physical media files
                    var isPhysicalMedia = !isTrailer &&
                                          item.Path != null &&
                                          !item.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) &&
                                          (item is Movie || item is Episode || item is Series || item is MusicVideo);

                    if (isPhysicalMedia)
                    {
                        await next().ConfigureAwait(false);
                        return;
                    }

                    var videoId = YouTubeIdKeys.GetVideoId(item.ProviderIds) ?? YouTubeIdKeys.ExtractVideoIdFromPath(item.Path);
                    if (string.IsNullOrWhiteSpace(videoId) && isTrailer && item.RemoteTrailers is { Count: > 0 })
                    {
                        foreach (var rt in item.RemoteTrailers)
                        {
                            var fromUrl = YouTubeIdKeys.ExtractVideoIdFromUrlOrText(rt.Url);
                            if (!string.IsNullOrWhiteSpace(fromUrl))
                            {
                                videoId = fromUrl;
                                break;
                            }
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(videoId))
                    {
                        var req = context.HttpContext.Request;
                        var proto = req.Headers["X-Forwarded-Proto"].FirstOrDefault();
                        var host = req.Headers["X-Forwarded-Host"].FirstOrDefault() ?? req.Host.Value;
                        var scheme = !string.IsNullOrWhiteSpace(proto) ? proto : req.Scheme;
                        var serverUrl = Plugin.Instance?.Configuration.GetPublicServerUrl(scheme, host)
                            ?? (!string.IsNullOrWhiteSpace(host) ? $"{scheme}://{host}" : string.Empty);

                        if (isPlaybackInfoPath)
                        {
                            var provider = _mediaSourceProvider ?? context.HttpContext.RequestServices.GetService<YouTubeMediaSourceProvider>();
                            if (provider != null)
                            {
                                var sources = (await provider.GetMediaSources(item, context.HttpContext.RequestAborted).ConfigureAwait(false)).ToList();
                                if (sources.Count > 0)
                                {
                                    foreach (var ytSource in sources)
                                    {
                                        if (!string.IsNullOrWhiteSpace(serverUrl))
                                        {
                                            ytSource.Path = RewritePluginUrlHost(ytSource.Path, serverUrl);
                                            if (ytSource.MediaStreams != null)
                                            {
                                                foreach (var ms in ytSource.MediaStreams)
                                                {
                                                    if (!string.IsNullOrWhiteSpace(ms.Path) && ms.Path.Contains("/api/youtubePlugin/stream/", StringComparison.OrdinalIgnoreCase))
                                                    {
                                                        ms.Path = RewritePluginUrlHost(ms.Path, serverUrl);
                                                    }

                                                    if (!string.IsNullOrWhiteSpace(ms.DeliveryUrl) && ms.DeliveryUrl.Contains("/api/youtubePlugin/stream/", StringComparison.OrdinalIgnoreCase))
                                                    {
                                                        ms.DeliveryUrl = RewritePluginUrlHost(ms.DeliveryUrl, serverUrl);
                                                    }
                                                }
                                            }
                                        }

                                        ytSource.Protocol = MediaProtocol.Http;
                                        ytSource.IsRemote = true;
                                        ytSource.SupportsDirectPlay = true;
                                        ytSource.SupportsDirectStream = true;
                                        ytSource.SupportsTranscoding = true;
                                        if (string.IsNullOrWhiteSpace(ytSource.Container) || string.Equals(ytSource.Container, "strm", StringComparison.OrdinalIgnoreCase))
                                        {
                                            ytSource.Container = (!string.IsNullOrWhiteSpace(ytSource.Path) && ytSource.Path.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase))
                                                ? "m4a"
                                                : ((!string.IsNullOrWhiteSpace(ytSource.Path) && ytSource.Path.Contains("/play", StringComparison.OrdinalIgnoreCase)) ? "mp4" : "m3u8");
                                        }
                                    }

                                    var pbResp = new PlaybackInfoResponse
                                    {
                                        MediaSources = sources.ToArray(),
                                        PlaySessionId = Guid.NewGuid().ToString("N")
                                    };

                                    context.Result = new OkObjectResult(pbResp);
                                    return;
                                }
                            }
                        }
                        else
                        {
                            var isAudio = isAudioPath || item is MediaBrowser.Controller.Entities.Audio.Audio ||
                                          (item.Path != null && (item.Path.Contains("YouTubeAudio", StringComparison.OrdinalIgnoreCase) ||
                                                                 item.Path.Contains("/audio.m4a", StringComparison.OrdinalIgnoreCase)));
                            var trailerParam = isTrailer ? "?isTrailer=true" : string.Empty;
                            var hasHls = Api.YouTubeApiClient.TryGetCachedStream(videoId, out var cachedStream) &&
                                         !string.IsNullOrWhiteSpace(cachedStream?.HlsManifestUrl);
                            var videoEndpoint = hasHls ? "master.m3u8" : "play";
                            var target = isAudio
                                ? ProxySecurityHelper.SignStreamUrl($"{serverUrl}/api/youtubePlugin/stream/{videoId}/audio.m4a")
                                : ProxySecurityHelper.SignStreamUrl($"{serverUrl}/api/youtubePlugin/stream/{videoId}/{videoEndpoint}{trailerParam}");

                            context.Result = new RedirectResult(target);
                            return;
                        }
                    }
                }
            }
        }

        await next().ConfigureAwait(false);
    }

    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        var path = context.HttpContext.Request.Path.Value ?? string.Empty;
        var config = Plugin.Instance?.Configuration;

        if (config?.HideFromContinueWatching == true &&
            path.Contains("/Resume", StringComparison.OrdinalIgnoreCase) &&
            context.Result is ObjectResult objResult &&
            objResult.Value is QueryResult<BaseItemDto> resumeResult &&
            resumeResult.Items != null)
        {
            var filtered = resumeResult.Items.Where(item => !YouTubeIdKeys.IsYouTubeDto(item)).ToList();
            if (filtered.Count != resumeResult.Items.Count)
            {
                resumeResult.Items = filtered;
                resumeResult.TotalRecordCount = filtered.Count;
            }
        }

        if (config?.HideFromNextUp == true &&
            path.Contains("/NextUp", StringComparison.OrdinalIgnoreCase) &&
            context.Result is ObjectResult nextUpObjResult &&
            nextUpObjResult.Value is QueryResult<BaseItemDto> nextUpResult &&
            nextUpResult.Items != null)
        {
            var filtered = nextUpResult.Items.Where(item => !YouTubeIdKeys.IsYouTubeDto(item)).ToList();
            if (filtered.Count != nextUpResult.Items.Count)
            {
                nextUpResult.Items = filtered;
                nextUpResult.TotalRecordCount = filtered.Count;
            }
        }

        if (path.EndsWith("/PlaybackInfo", StringComparison.OrdinalIgnoreCase) &&
            context.Result is ObjectResult { Value: MediaBrowser.Model.MediaInfo.PlaybackInfoResponse pbResp } &&
            pbResp.MediaSources is { Count: > 0 })
        {
            var ytSources = pbResp.MediaSources
                .Where(m => m.Path != null && m.Path.Contains("/api/youtubePlugin/stream/", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (ytSources.Count > 0)
            {
                var req = context.HttpContext.Request;
                var proto = req.Headers["X-Forwarded-Proto"].FirstOrDefault();
                var host = req.Headers["X-Forwarded-Host"].FirstOrDefault() ?? req.Host.Value;
                var scheme = !string.IsNullOrWhiteSpace(proto) ? proto : req.Scheme;
                var serverUrl = Plugin.Instance?.Configuration.GetPublicServerUrl(scheme, host)
                    ?? (!string.IsNullOrWhiteSpace(host) ? $"{scheme}://{host}" : string.Empty);

                foreach (var ytSource in ytSources)
                {
                    if (!string.IsNullOrWhiteSpace(serverUrl))
                    {
                        ytSource.Path = RewritePluginUrlHost(ytSource.Path, serverUrl);
                        if (ytSource.MediaStreams != null)
                        {
                            foreach (var ms in ytSource.MediaStreams)
                            {
                                if (!string.IsNullOrWhiteSpace(ms.Path) && ms.Path.Contains("/api/youtubePlugin/stream/", StringComparison.OrdinalIgnoreCase))
                                {
                                    ms.Path = RewritePluginUrlHost(ms.Path, serverUrl);
                                }

                                if (!string.IsNullOrWhiteSpace(ms.DeliveryUrl) && ms.DeliveryUrl.Contains("/api/youtubePlugin/stream/", StringComparison.OrdinalIgnoreCase))
                                {
                                    ms.DeliveryUrl = RewritePluginUrlHost(ms.DeliveryUrl, serverUrl);
                                }
                            }
                        }
                    }

                    ytSource.Protocol = MediaBrowser.Model.MediaInfo.MediaProtocol.Http;
                    ytSource.IsRemote = true;
                    ytSource.SupportsDirectPlay = true;
                    ytSource.SupportsDirectStream = true;
                    ytSource.SupportsTranscoding = true;
                    if (string.IsNullOrWhiteSpace(ytSource.Container) || string.Equals(ytSource.Container, "strm", StringComparison.OrdinalIgnoreCase))
                    {
                        ytSource.Container = (!string.IsNullOrWhiteSpace(ytSource.Path) && ytSource.Path.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase))
                            ? "m4a"
                            : "m3u8";
                    }
                }

                var hasExternalPluginSources = pbResp.MediaSources.Any(m =>
                    !ytSources.Contains(m) &&
                    m.Path != null &&
                    (m.Path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     m.Path.StartsWith("https://", StringComparison.OrdinalIgnoreCase)));
                if (!hasExternalPluginSources)
                {
                    pbResp.MediaSources = ytSources;
                }
            }
        }

        await next().ConfigureAwait(false);
    }

    private static bool IsVisibleToCaller(HttpContext httpContext, BaseItem item)
    {
        var userManager = httpContext.RequestServices.GetService<IUserManager>();
        if (userManager == null || !ControllerAuthHelper.TryGetCaller(httpContext.User, userManager, out var caller) || caller == null)
        {
            return false;
        }

        if (caller.UserId == Guid.Empty)
        {
            return caller.IsAdmin; // API key
        }

        var user = userManager.GetUserById(caller.UserId);
        return user != null && item.IsVisible(user);
    }

    private static string RewritePluginUrlHost(string url, string serverUrl)
    {
        var idx = url.IndexOf("/api/youtubePlugin/stream/", StringComparison.OrdinalIgnoreCase);
        return idx >= 0 ? $"{serverUrl.TrimEnd('/')}{url[idx..]}" : url;
    }
}
