using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using Jellyfin.Plugin.YouTube.Api;
using Jellyfin.Plugin.YouTube.Configuration;
using Jellyfin.Plugin.YouTube.Helpers;
using Jellyfin.Plugin.YouTube.Models;
using Jellyfin.Plugin.YouTube.Providers;
using Jellyfin.Plugin.YouTube.Services;
using Jellyfin.Plugin.YouTube.Virtual;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.Controllers;

[ApiController]
[Authorize]
[Route("api/youtubePlugin")]
public class YouTubePluginController : ControllerBase
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly ILogger<YouTubePluginController> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly YouTubeVirtualStore? _virtualStore;

    public YouTubePluginController(
        IHttpClientFactory httpClientFactory,
        ILibraryManager libraryManager,
        IUserManager userManager,
        ILogger<YouTubePluginController> logger,
        ILoggerFactory loggerFactory,
        YouTubeVirtualStore? virtualStore = null)
    {
        _httpClientFactory = httpClientFactory;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _virtualStore = virtualStore;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    private YouTubeApiClient CreateClient() =>
        new(_httpClientFactory.CreateClient("YouTube"), _loggerFactory.CreateLogger<YouTubeApiClient>());

    [HttpGet("diagnostics")]
    public ActionResult GetDiagnostics()
    {
        var config = Config;
        var ytDlpResolved = YouTubeApiClient.ResolveYtDlpBinary(config);
        var ytDlpFound = ytDlpResolved != "yt-dlp" && System.IO.File.Exists(ytDlpResolved);
        var denoPath = System.IO.File.Exists("/usr/local/bin/deno")
            ? "/usr/local/bin/deno"
            : (System.IO.File.Exists("/config/bin/deno") ? "/config/bin/deno" : null);

        var oauthConfigured =
            !string.IsNullOrWhiteSpace(YouTubeApiClient.GetEffectiveClientId(config)) &&
            !string.IsNullOrWhiteSpace(YouTubeApiClient.GetEffectiveClientSecret(config));

        var strmPath = !string.IsNullOrWhiteSpace(config.StrmLibraryPath) ? config.StrmLibraryPath : "/data/youtube";
        var strmWritable = false;
        try
        {
            Directory.CreateDirectory(strmPath);
            strmWritable = Directory.Exists(strmPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Diagnostics: StrmLibraryPath {Path} is not accessible", strmPath);
        }

        var linkedCount = (config.UserAccounts?.Count(a => !string.IsNullOrWhiteSpace(a.RefreshToken)) ?? 0)
                          + (!string.IsNullOrWhiteSpace(config.PersistedRefreshToken) ? 1 : 0);

        var publicUrlConfigured = !string.IsNullOrWhiteSpace(config.PublicServerUrl) ||
                                  !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("JELLYFIN_PublishedServerUrl"));

        return Ok(new
        {
            ytDlpPath = ytDlpResolved,
            ytDlpFound,
            denoFound = denoPath != null,
            denoPath,
            oauthConfigured,
            linkedUsersCount = linkedCount,
            strmLibraryPath = strmPath,
            strmPathWritable = strmWritable,
            publicServerUrlConfigured = publicUrlConfigured,
            publicServerUrl = config.PublicServerUrl
        });
    }

    [HttpGet("Script")]
    [AllowAnonymous]
    [Produces("application/javascript")]
    public ActionResult GetClientScript()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("youtubePlugin.js", StringComparison.OrdinalIgnoreCase));
        using var stream = resourceName != null ? assembly.GetManifestResourceStream(resourceName) : null;
        if (stream == null)
        {
            return NotFound("// youtubePlugin.js resource not found");
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        return Content(reader.ReadToEnd(), "application/javascript; charset=utf-8");
    }

    public sealed class DeviceCodeRequest
    {
        public string? ClientId { get; set; }
        public string? ClientSecret { get; set; }
    }

    [HttpPost("auth/device-code")]
    public async Task<ActionResult<YouTubeDeviceCodeResponse>> RequestDeviceCode(
        [FromBody] DeviceCodeRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        var setsClient = !string.IsNullOrWhiteSpace(request?.ClientId) || !string.IsNullOrWhiteSpace(request?.ClientSecret);
        if (setsClient && !(ControllerAuthHelper.TryGetCaller(User, _userManager, out var caller) && caller is { IsAdmin: true }))
        {
            return Forbid();
        }

        if (request != null && Plugin.Instance != null)
        {
            var changed = false;
            if (!string.IsNullOrWhiteSpace(request.ClientId) &&
                !string.Equals(Plugin.Instance.Configuration.OAuthClientId, request.ClientId.Trim(), StringComparison.Ordinal))
            {
                Plugin.Instance.Configuration.OAuthClientId = request.ClientId.Trim();
                changed = true;
            }
            if (!string.IsNullOrWhiteSpace(request.ClientSecret) &&
                !string.Equals(Plugin.Instance.Configuration.OAuthClientSecret, request.ClientSecret.Trim(), StringComparison.Ordinal))
            {
                Plugin.Instance.Configuration.OAuthClientSecret = request.ClientSecret.Trim();
                changed = true;
            }
            if (changed)
            {
                Plugin.Instance.SaveConfiguration();
            }
        }

        using var client = CreateClient();
        var (resp, err) = await client.RequestDeviceCodeWithDiagnosticsAsync(request?.ClientId, cancellationToken).ConfigureAwait(false);
        return resp == null
            ? StatusCode(StatusCodes.Status502BadGateway, new { error = err ?? "Failed to request YouTube TV device code" })
            : Ok(resp);
    }

    [HttpPost("auth/poll")]
    public async Task<ActionResult> PollDeviceCode(
        [FromQuery] string deviceCode,
        [FromQuery] string? jellyfinUser = null,
        [FromQuery] string? jellyfinUserId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(deviceCode))
        {
            return BadRequest(new { error = "Missing deviceCode" });
        }

        if (!ControllerAuthHelper.TryGetCaller(User, _userManager, out var caller) || caller == null)
        {
            return Unauthorized();
        }

        if (!ControllerAuthHelper.IsOwnerOrAdmin(caller, jellyfinUser) ||
            !ControllerAuthHelper.IsOwnerOrAdmin(caller, jellyfinUserId))
        {
            return Forbid();
        }

        var targetUser = caller.IsAdmin
            ? (!string.IsNullOrWhiteSpace(jellyfinUser) ? jellyfinUser : (!string.IsNullOrWhiteSpace(caller.Username) ? caller.Username : (Config.PrimaryJellyfinUser ?? string.Empty)))
            : caller.Username;
        var targetUserId = caller.IsAdmin
            ? (!string.IsNullOrWhiteSpace(jellyfinUserId) ? jellyfinUserId : (caller.UserId != Guid.Empty ? caller.UserId.ToString("N") : null))
            : (caller.UserId != Guid.Empty ? caller.UserId.ToString("N") : null);

        using var client = CreateClient();
        var (success, error, account) = await client.PollDeviceTokenAsync(deviceCode, targetUser, targetUserId, cancellationToken).ConfigureAwait(false);
        if (!success)
        {
            var isPending = string.IsNullOrWhiteSpace(error) ||
                            error.StartsWith("authorization_pending", StringComparison.OrdinalIgnoreCase) ||
                            error.StartsWith("slow_down", StringComparison.OrdinalIgnoreCase);
            return Ok(new { pending = isPending, success = false, error });
        }

        return Ok(new { pending = false, success = true, jellyfinUser = account?.JellyfinUser, accountName = account?.AccountName });
    }

    [HttpGet("users")]
    public ActionResult GetUserMappings(CancellationToken cancellationToken)
    {
        if (!ControllerAuthHelper.TryGetCaller(User, _userManager, out var caller) || caller == null)
        {
            return Unauthorized();
        }

        var config = Config;
        var jfUsers = new List<object>();
        try
        {
            var users = _userManager.GetUsers();
            foreach (var user in users)
            {
                var uid = user.Id.ToString("N");
                var uname = user.Username;
                if (string.IsNullOrWhiteSpace(uname))
                {
                    continue;
                }

                if (!caller.IsAdmin && !ControllerAuthHelper.IsOwnerOrAdmin(caller, uid) && !ControllerAuthHelper.IsOwnerOrAdmin(caller, uname))
                {
                    continue;
                }

                var linkedAcc = config.GetAccountForUser(uname)?.AccountName ?? config.GetAccountForUser(uid)?.AccountName;
                jfUsers.Add(new { id = uid, username = uname, linkedAccount = linkedAcc, isLinked = !string.IsNullOrWhiteSpace(linkedAcc) });
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not query users via IUserManager");
        }

        var visibleAccounts = (config.UserAccounts ?? new List<YouTubeUserAccountEntry>())
            .Where(a => caller.IsAdmin ||
                        ControllerAuthHelper.IsOwnerOrAdmin(caller, a.JellyfinUser) ||
                        ControllerAuthHelper.IsOwnerOrAdmin(caller, a.JellyfinUserId))
            .Select(a => new
            {
                a.JellyfinUser,
                a.JellyfinUserId,
                a.AccountName,
                hasRefreshToken = !string.IsNullOrWhiteSpace(a.RefreshToken)
            });

        return Ok(new
        {
            enablePublicFallback = config.EnablePublicFallbackForUnlinkedUsers,
            primaryUser = caller.IsAdmin ? config.PrimaryJellyfinUser : caller.Username,
            users = jfUsers,
            accounts = visibleAccounts
        });
    }

    [HttpDelete("users/{jellyfinUser}")]
    public ActionResult UnlinkUserAccount([FromRoute] string jellyfinUser)
    {
        if (!ControllerAuthHelper.TryGetCaller(User, _userManager, out var caller) || caller == null)
        {
            return Unauthorized();
        }

        if (!ControllerAuthHelper.IsOwnerOrAdmin(caller, jellyfinUser))
        {
            return Forbid();
        }

        var config = Config;
        config.UserAccounts?.RemoveAll(u =>
            string.Equals(PluginConfiguration.NormalizeId(u.JellyfinUser), PluginConfiguration.NormalizeId(jellyfinUser), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(PluginConfiguration.NormalizeId(u.JellyfinUserId), PluginConfiguration.NormalizeId(jellyfinUser), StringComparison.OrdinalIgnoreCase));

        if (config.IsPrimaryUser(jellyfinUser))
        {
            config.PersistedRefreshToken = string.Empty;
            config.PersistedAccessToken = string.Empty;
        }

        Plugin.Instance?.SaveConfiguration();
        return Ok(new { unlinked = true, jellyfinUser });
    }

    [HttpGet("stream/{videoId}/info")]
    public async Task<ActionResult<YouTubeStreamInfoDto>> GetStreamInfo([FromRoute] string videoId, CancellationToken cancellationToken)
    {
        var cleanId = CleanVideoId(videoId);
        using var client = CreateClient();
        try
        {
            var info = await client.ResolveStreamAsync(cleanId, cancellationToken).ConfigureAwait(false);
            return info == null ? NotFound(new { error = $"Could not resolve YouTube stream for {cleanId}" }) : Ok(info);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return StatusCode(499);
        }
    }

    [HttpGet("stream/{videoId}/play")]
    [HttpGet("stream/{videoId}/master.m3u8")]
    [HttpHead("stream/{videoId}/play")]
    [HttpHead("stream/{videoId}/master.m3u8")]
    [AllowAnonymous]
    public async Task<ActionResult> PlayOrProxyStream(
        [FromRoute] string videoId,
        [FromQuery] bool isTrailer = false,
        [FromQuery] string? sig = null,
        CancellationToken cancellationToken = default)
    {
        if (!CanOpenStream(videoId, sig))
        {
            return Unauthorized();
        }

        var cleanId = CleanVideoId(videoId);
        using var client = CreateClient();
        YouTubeStreamInfoDto? info;
        try
        {
            info = await client.ResolveStreamAsync(cleanId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return StatusCode(499);
        }

        if (info == null)
        {
            return NotFound(new { error = $"Unable to resolve YouTube stream for {cleanId}" });
        }

        Response.Headers["Access-Control-Allow-Origin"] = "*";
        Response.Headers["Access-Control-Allow-Methods"] = "GET, HEAD, OPTIONS";
        Response.Headers["Access-Control-Allow-Headers"] = "Range, Accept-Encoding";

        var preferPlay = Request.Path.Value?.EndsWith("/play", StringComparison.OrdinalIgnoreCase) == true;
        var hasHls = !string.IsNullOrWhiteSpace(info.HlsManifestUrl);
        var hasDirect = !string.IsNullOrWhiteSpace(info.DirectStreamUrl);

        if (isTrailer)
        {
            if (HttpMethods.IsHead(Request.Method))
            {
                Response.ContentType = "video/x-matroska";
                return Ok();
            }

            var normalizedTrailer = await TrailerAudioNormalizer
                .EnsureNormalizedTrailerAsync(cleanId, info, _logger, cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(normalizedTrailer) && System.IO.File.Exists(normalizedTrailer))
            {
                return PhysicalFile(normalizedTrailer, "video/x-matroska", enableRangeProcessing: true);
            }
        }

        if (HttpMethods.IsHead(Request.Method))
        {
            Response.ContentType = (preferPlay && hasDirect) || !hasHls
                ? "video/mp4"
                : "application/vnd.apple.mpegurl; charset=utf-8";
            return Ok();
        }

        if (preferPlay && hasDirect)
        {
            if (string.IsNullOrWhiteSpace(Config.ProxyUrl) &&
                !Request.Headers.ContainsKey("Origin") &&
                info.DirectStreamUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return Redirect(info.DirectStreamUrl);
            }

            return await ProxyRemoteUrlInternalAsync(client, info.DirectStreamUrl, cancellationToken).ConfigureAwait(false);
        }

        if (hasHls)
        {
            try
            {
                var rawM3u8 = await client.HttpClient.GetStringAsync(info.HlsManifestUrl, cancellationToken).ConfigureAwait(false);
                return Content(RewriteM3u8Urls(rawM3u8, info.HlsManifestUrl), "application/vnd.apple.mpegurl; charset=utf-8");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return StatusCode(499);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch/rewrite HLS manifest for {VideoId}, falling back to direct stream", cleanId);
            }
        }

        if (hasDirect)
        {
            if (string.IsNullOrWhiteSpace(Config.ProxyUrl) &&
                !Request.Headers.ContainsKey("Origin") &&
                info.DirectStreamUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return Redirect(info.DirectStreamUrl);
            }

            return await ProxyRemoteUrlInternalAsync(client, info.DirectStreamUrl, cancellationToken).ConfigureAwait(false);
        }

        return NotFound(new { error = $"No streaming URL available for {cleanId}" });
    }

    [HttpGet("stream/{videoId}/audio.m4a")]
    [HttpGet("stream/{videoId}/audio")]
    [HttpGet("stream/{videoId}/audio-{formatId}.m4a")]
    [HttpHead("stream/{videoId}/audio.m4a")]
    [HttpHead("stream/{videoId}/audio")]
    [HttpHead("stream/{videoId}/audio-{formatId}.m4a")]
    [AllowAnonymous]
    public async Task PlayOrProxyAudioStream(
        [FromRoute] string videoId,
        [FromRoute] string? formatId = null,
        [FromQuery] string? lang = null,
        [FromQuery] string? sig = null,
        CancellationToken cancellationToken = default)
    {
        if (!CanOpenStream(videoId, sig))
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var cleanId = CleanVideoId(videoId);
        using var client = CreateClient();
        YouTubeStreamInfoDto? info;
        try
        {
            info = await client.ResolveStreamAsync(cleanId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (info == null)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        string? audioUrl = null;
        if (!string.IsNullOrWhiteSpace(formatId) && info.AudioTracks.Count > 0)
        {
            audioUrl = info.AudioTracks.FirstOrDefault(a => string.Equals(a.FormatId, formatId, StringComparison.OrdinalIgnoreCase))?.StreamUrl;
        }

        if (string.IsNullOrWhiteSpace(audioUrl) && !string.IsNullOrWhiteSpace(lang) && info.AudioTracks.Count > 0)
        {
            audioUrl = info.AudioTracks
                .OrderByDescending(a => a.Codec == "aac")
                .ThenByDescending(a => a.Bitrate)
                .FirstOrDefault(a => a.Language.StartsWith(lang, StringComparison.OrdinalIgnoreCase))?.StreamUrl;
        }

        if (string.IsNullOrWhiteSpace(audioUrl))
        {
            var bestAacTrack = info.AudioTracks.Where(a => a.Codec == "aac").OrderByDescending(a => a.IsDefault).ThenByDescending(a => a.Bitrate).FirstOrDefault();
            audioUrl = !string.IsNullOrWhiteSpace(info.AudioStreamUrl)
                ? info.AudioStreamUrl
                : (bestAacTrack?.StreamUrl ?? info.AudioTracks.FirstOrDefault(a => a.IsDefault)?.StreamUrl ?? info.DirectStreamUrl);
        }

        if (string.IsNullOrWhiteSpace(audioUrl))
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!ProxySecurityHelper.TryValidateTargetUri(audioUrl, out _, out var validationError))
        {
            _logger.LogWarning("Rejected audio proxy request for disallowed target URL: {Reason}", validationError);
            Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        // Always proxy audio streams with CORS headers instead of redirecting to googlevideo.com (fixes browser CORS 302 errors).
        Response.Headers["Access-Control-Allow-Origin"] = "*";
        Response.Headers["Access-Control-Allow-Methods"] = "GET, HEAD, OPTIONS";
        Response.Headers["Access-Control-Allow-Headers"] = "Range, Accept-Encoding";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, audioUrl);
            if (Request.Headers.TryGetValue("Range", out var rangeHeaders))
            {
                req.Headers.TryAddWithoutValidation("Range", rangeHeaders.ToArray());
            }
            else if (HttpMethods.IsHead(Request.Method))
            {
                req.Headers.TryAddWithoutValidation("Range", "bytes=0-0");
            }

            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
            req.Headers.TryAddWithoutValidation("Referer", "https://music.youtube.com/");

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

            Response.StatusCode = (int)resp.StatusCode;
            Response.ContentType = resp.Content.Headers.ContentType?.ToString() ?? "audio/mp4";

            if (resp.Content.Headers.ContentLength.HasValue)
            {
                Response.ContentLength = resp.Content.Headers.ContentLength.Value;
            }

            if (resp.Content.Headers.ContentRange != null)
            {
                Response.Headers["Content-Range"] = resp.Content.Headers.ContentRange.ToString();
            }

            Response.Headers["Accept-Ranges"] = "bytes";

            if (!HttpMethods.IsHead(Request.Method))
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await stream.CopyToAsync(Response.Body, 262144, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Client disconnected / seeked
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error proxying audio stream for {VideoId}", cleanId);
            if (!Response.HasStarted)
            {
                Response.StatusCode = StatusCodes.Status502BadGateway;
            }
        }
    }

    [HttpGet("stream/{videoId}/subtitles/{lang}.vtt")]
    [AllowAnonymous]
    [Produces("text/vtt")]
    public async Task<ActionResult> GetSubtitleVtt(
        [FromRoute] string videoId,
        [FromRoute] string lang,
        [FromQuery] string? sig = null,
        CancellationToken cancellationToken = default)
    {
        if (!CanOpenStream(videoId, sig))
        {
            return Unauthorized();
        }

        var cleanId = CleanVideoId(videoId);
        using var client = CreateClient();
        var info = await client.ResolveStreamAsync(cleanId, cancellationToken).ConfigureAwait(false);
        if (info == null || (info.Subtitles.Count == 0 && info.SubtitleTracks.Count == 0))
        {
            return Content("WEBVTT\n\n", "text/vtt; charset=utf-8");
        }

        var matchTrack = info.SubtitleTracks.FirstOrDefault(s => string.Equals(s.Language, lang, StringComparison.OrdinalIgnoreCase))
                         ?? info.SubtitleTracks.FirstOrDefault(s => s.Language.StartsWith(lang, StringComparison.OrdinalIgnoreCase));
        var subUrl = matchTrack?.StreamUrl;

        if (string.IsNullOrWhiteSpace(subUrl) && !info.Subtitles.TryGetValue(lang, out subUrl))
        {
            subUrl = info.Subtitles.FirstOrDefault(k => k.Key.StartsWith(lang, StringComparison.OrdinalIgnoreCase)).Value
                     ?? info.Subtitles.Values.FirstOrDefault();
        }

        if (string.IsNullOrWhiteSpace(subUrl))
        {
            return Content("WEBVTT\n\n", "text/vtt; charset=utf-8");
        }

        try
        {
            if (subUrl.Contains("/api/timedtext", StringComparison.OrdinalIgnoreCase))
            {
                subUrl = subUrl.Contains("fmt=", StringComparison.OrdinalIgnoreCase)
                    ? System.Text.RegularExpressions.Regex.Replace(subUrl, @"([?&])fmt=[^&]+", "$1fmt=vtt", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                    : subUrl + (subUrl.Contains('?') ? "&" : "?") + "fmt=vtt";
            }

            var rawSub = await client.HttpClient.GetStringAsync(subUrl, cancellationToken).ConfigureAwait(false);
            return Content(rawSub.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase) ? rawSub : "WEBVTT\n\n" + rawSub, "text/vtt; charset=utf-8");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Subtitle fetch failed for {VideoId} ({Lang})", cleanId, lang);
            return Content("WEBVTT\n\n", "text/vtt; charset=utf-8");
        }
    }

    [HttpGet("proxy")]
    [HttpGet("proxy/{filename}")]
    [HttpHead("proxy")]
    [HttpHead("proxy/{filename}")]
    [AllowAnonymous]
    public async Task<ActionResult> ProxyUrl(
        [FromRoute] string? filename = null,
        [FromQuery] string? u = null,
        [FromQuery] string? sig = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(u))
        {
            return BadRequest();
        }

        string targetUrl;
        try
        {
            targetUrl = Encoding.UTF8.GetString(Convert.FromBase64String(u));
        }
        catch (FormatException)
        {
            targetUrl = Uri.UnescapeDataString(u);
        }

        if (User.Identity?.IsAuthenticated != true && !ProxySecurityHelper.VerifySignature(targetUrl, sig))
        {
            return Unauthorized();
        }

        if (!ProxySecurityHelper.TryValidateTargetUri(targetUrl, out _, out var validationError))
        {
            _logger.LogWarning("Rejected proxy request for disallowed target URL {TargetUrl}: {Reason}", targetUrl, validationError);
            return BadRequest(new { error = validationError });
        }

        Response.Headers["Access-Control-Allow-Origin"] = "*";
        Response.Headers["Access-Control-Allow-Methods"] = "GET, HEAD, OPTIONS";
        Response.Headers["Access-Control-Allow-Headers"] = "Range, Accept-Encoding";

        if (IsM3u8PlaylistUrl(targetUrl))
        {
            try
            {
                using var validated = await ProxySecurityHelper.SendValidatedAsync(
                    HttpMethod.Get,
                    targetUrl,
                    null,
                    Config.ProxyUrl,
                    cancellationToken).ConfigureAwait(false);
                validated.Response.EnsureSuccessStatusCode();
                var rawM3u8 = await validated.Response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                return Content(RewriteM3u8Urls(rawM3u8, targetUrl), "application/vnd.apple.mpegurl; charset=utf-8");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch/rewrite sub-playlist {TargetUrl}", targetUrl);
                return StatusCode(StatusCodes.Status502BadGateway);
            }
        }

        // Stream video segment (.ts / .m4s / etc.) or timedtext through the server using SSRF-validated HttpClient
        using var client = CreateClient();
        return await ProxyRemoteUrlInternalAsync(client, targetUrl, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ActionResult> ProxyRemoteUrlInternalAsync(YouTubeApiClient client, string targetUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var validated = await ProxySecurityHelper.SendValidatedAsync(
                HttpMethod.Get,
                targetUrl,
                req =>
                {
                    if (Request.Headers.TryGetValue("Range", out var rangeHeader))
                    {
                        req.Headers.TryAddWithoutValidation("Range", rangeHeader.ToArray());
                    }
                    else if (HttpMethods.IsHead(Request.Method))
                    {
                        req.Headers.TryAddWithoutValidation("Range", "bytes=0-0");
                    }

                    req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
                },
                Config.ProxyUrl,
                cancellationToken).ConfigureAwait(false);

            var resp = validated.Response;
            Response.StatusCode = (int)resp.StatusCode;

            if (resp.Content.Headers.ContentRange != null)
            {
                Response.Headers["Content-Range"] = resp.Content.Headers.ContentRange.ToString();
            }

            if (resp.Content.Headers.ContentLength.HasValue)
            {
                Response.ContentLength = resp.Content.Headers.ContentLength.Value;
            }

            Response.Headers["Accept-Ranges"] = "bytes";

            var isVtt = targetUrl.Contains("timedtext", StringComparison.OrdinalIgnoreCase) || targetUrl.Contains("fmt=vtt", StringComparison.OrdinalIgnoreCase);
            var isAudioM4a = targetUrl.Contains("mime=audio%2Fmp4", StringComparison.OrdinalIgnoreCase) || targetUrl.Contains("mime=audio/mp4", StringComparison.OrdinalIgnoreCase);
            var isAudioWebm = targetUrl.Contains("mime=audio%2Fwebm", StringComparison.OrdinalIgnoreCase) || targetUrl.Contains("mime=audio/webm", StringComparison.OrdinalIgnoreCase);
            var isVideoMp4 = targetUrl.Contains("mime=video%2Fmp4", StringComparison.OrdinalIgnoreCase) || targetUrl.Contains("mime=video/mp4", StringComparison.OrdinalIgnoreCase);
            Response.ContentType = isVtt ? "text/vtt; charset=utf-8"
                : isAudioM4a ? "audio/mp4"
                : isAudioWebm ? "audio/webm"
                : isVideoMp4 ? "video/mp4"
                : (resp.Content.Headers.ContentType?.ToString() ?? "video/mp2t");

            if (!HttpMethods.IsHead(Request.Method))
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await stream.CopyToAsync(Response.Body, 262144, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Client seeked or cancelled request
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to proxy stream data from {TargetUrl}", targetUrl);
            if (!Response.HasStarted)
            {
                Response.StatusCode = StatusCodes.Status502BadGateway;
            }
        }

        return new EmptyResult();
    }

    // Players and ffmpeg open stream URLs without a token, so a signature issued by this server stands in for it.
    private bool CanOpenStream(string videoId, string? sig) =>
        User.Identity?.IsAuthenticated == true || ProxySecurityHelper.VerifyStreamSignature(videoId, sig);

    private static bool IsM3u8PlaylistUrl(string url) =>
        !url.Contains("seg.ts", StringComparison.OrdinalIgnoreCase) &&
        !url.Contains("/videoplayback/", StringComparison.OrdinalIgnoreCase) &&
        !url.Contains("/api/timedtext", StringComparison.OrdinalIgnoreCase) &&
        !url.Contains("fmt=vtt", StringComparison.OrdinalIgnoreCase) &&
        (url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
         url.Contains("hls_playlist", StringComparison.OrdinalIgnoreCase) ||
         url.Contains("hls_variant", StringComparison.OrdinalIgnoreCase) ||
         url.Contains("timedtext_playlist", StringComparison.OrdinalIgnoreCase));

    private static string GetProxyExtensionForUrl(string url)
    {
        if (IsM3u8PlaylistUrl(url))
        {
            return "index.m3u8";
        }

        if (url.Contains("/api/timedtext", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("fmt=vtt", StringComparison.OrdinalIgnoreCase) ||
            url.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase))
        {
            return "sub.vtt";
        }

        return "seg.ts";
    }

    private string RewriteM3u8Urls(string m3u8Content, string baseUrl)
    {
        var baseUri = new Uri(baseUrl);
        var sb = new StringBuilder();
        var lines = m3u8Content.Split('\n');
        var prefLang = Config.PreferredLanguage ?? "de";

        var reqProto = Request.Headers["X-Forwarded-Proto"].FirstOrDefault();
        var reqHost = Request.Headers["X-Forwarded-Host"].FirstOrDefault() ?? Request.Host.Value;
        var scheme = !string.IsNullOrWhiteSpace(reqProto) ? reqProto : Request.Scheme;
        var serverUrl = Config.GetPublicServerUrl(scheme, reqHost);

        // Keep track of audio groups and whether a default audio track was chosen per group
        var defaultAudioSetForGroup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Pre-scan to identify audio languages present: if preferred language exists, keep it + original (en).
        // Otherwise keep original + first fallback audio tracks.
        var hasPrefAudio = m3u8Content.Contains($"LANGUAGE=\"{prefLang}", StringComparison.OrdinalIgnoreCase);

        for (var i = 0; i < lines.Length; i++)
        {
            var rawLine = lines[i];
            var line = rawLine.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
            {
                sb.AppendLine();
                continue;
            }

            if (line.StartsWith('#'))
            {
                if (line.StartsWith("#EXT-X-MEDIA:", StringComparison.OrdinalIgnoreCase) && line.Contains("TYPE=SUBTITLES", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
                {
                    line = System.Text.RegularExpressions.Regex.Replace(line, @",SUBTITLES=""[^""]*""", string.Empty);
                }

                if (line.StartsWith("#EXT-X-MEDIA:", StringComparison.OrdinalIgnoreCase) && line.Contains("TYPE=AUDIO", StringComparison.OrdinalIgnoreCase))
                {
                    var isPrefLang = line.Contains($"LANGUAGE=\"{prefLang}", StringComparison.OrdinalIgnoreCase);
                    var isOriginal = line.Contains("original", StringComparison.OrdinalIgnoreCase) || line.Contains("LANGUAGE=\"en", StringComparison.OrdinalIgnoreCase);
                    var shouldKeep = isPrefLang || isOriginal || (!hasPrefAudio && line.Contains("DEFAULT=YES", StringComparison.OrdinalIgnoreCase));
                    if (!shouldKeep)
                    {
                        continue;
                    }

                    var groupMatch = System.Text.RegularExpressions.Regex.Match(line, @"GROUP-ID=""([^""]+)""");
                    var groupId = groupMatch.Success ? groupMatch.Groups[1].Value : "default";

                    if (!defaultAudioSetForGroup.Contains(groupId))
                    {
                        if (isPrefLang || (!hasPrefAudio && isOriginal))
                        {
                            line = line.Contains("DEFAULT=NO", StringComparison.OrdinalIgnoreCase)
                                ? line.Replace("DEFAULT=NO", "DEFAULT=YES", StringComparison.OrdinalIgnoreCase)
                                : (!line.Contains("DEFAULT=", StringComparison.OrdinalIgnoreCase) ? line + ",DEFAULT=YES" : line);
                            defaultAudioSetForGroup.Add(groupId);
                        }
                    }
                    else if (line.Contains("DEFAULT=YES", StringComparison.OrdinalIgnoreCase))
                    {
                        line = line.Replace("DEFAULT=YES", "DEFAULT=NO", StringComparison.OrdinalIgnoreCase);
                    }
                }

                // Rewrite URI="..." inside #EXT-X-MEDIA or #EXT-X-MAP tags
                var uriUpdated = System.Text.RegularExpressions.Regex.Replace(line, @"URI=""([^""]+)""", m =>
                {
                    var abs = new Uri(baseUri, m.Groups[1].Value).ToString();
                    var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(abs));
                    var sig = ProxySecurityHelper.ComputeSignature(abs);
                    var ext = GetProxyExtensionForUrl(abs);
                    return $"URI=\"{serverUrl}/api/youtubePlugin/proxy/{ext}?u={Uri.EscapeDataString(b64)}&sig={Uri.EscapeDataString(sig)}\"";
                });
                sb.AppendLine(uriUpdated);
            }
            else
            {
                var abs = new Uri(baseUri, line).ToString();
                var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(abs));
                var sig = ProxySecurityHelper.ComputeSignature(abs);
                var ext = GetProxyExtensionForUrl(abs);
                sb.AppendLine($"{serverUrl}/api/youtubePlugin/proxy/{ext}?u={Uri.EscapeDataString(b64)}&sig={Uri.EscapeDataString(sig)}");
            }
        }

        return sb.ToString();
    }

    [HttpGet("sponsorblock/{videoId}")]
    public async Task<ActionResult<List<SponsorBlockSegmentDto>>> GetSponsorBlock([FromRoute] string videoId, CancellationToken cancellationToken)
    {
        using var client = CreateClient();
        return Ok(await client.GetSponsorBlockSegmentsAsync(CleanVideoId(videoId), cancellationToken).ConfigureAwait(false));
    }

    [HttpGet("ryd/{videoId}")]
    public async Task<ActionResult<ReturnYouTubeDislikeDto>> GetDislikes([FromRoute] string videoId, CancellationToken cancellationToken)
    {
        using var client = CreateClient();
        var clean = CleanVideoId(videoId);
        return Ok(await client.GetReturnYouTubeDislikeAsync(clean, cancellationToken).ConfigureAwait(false) ?? new ReturnYouTubeDislikeDto { Id = clean });
    }

    [HttpGet("comments/{videoId}")]
    public async Task<ActionResult<List<YouTubeCommentDto>>> GetComments([FromRoute] string videoId, [FromQuery] string? userId = null, CancellationToken cancellationToken = default)
    {
        if (!ControllerAuthHelper.TryGetCaller(User, _userManager, out var caller) || caller == null)
        {
            return Unauthorized();
        }

        if (!ControllerAuthHelper.IsOwnerOrAdmin(caller, userId))
        {
            return Forbid();
        }

        var targetUser = !string.IsNullOrWhiteSpace(userId) ? userId : caller.Username;
        using var client = CreateClient();
        return Ok(await client.GetVideoCommentsAsync(CleanVideoId(videoId), targetUser, 30, cancellationToken).ConfigureAwait(false));
    }

    [HttpGet("search")]
    public async Task<ActionResult> Search([FromQuery] string q, [FromQuery] string? userId = null, [FromQuery] int? limit = null, [FromQuery] bool? includeNonLocal = null, CancellationToken cancellationToken = default)
    {
        if (!ControllerAuthHelper.TryGetCaller(User, _userManager, out var caller) || caller == null)
        {
            return Unauthorized();
        }

        if (!ControllerAuthHelper.IsOwnerOrAdmin(caller, userId))
        {
            return Forbid();
        }

        if (string.IsNullOrWhiteSpace(q))
        {
            return Ok(new { items = new List<YouTubeVideoItem>(), suppressAi = false });
        }

        var isYt = Jellyfin.Plugin.YouTube.Search.YouTubeSearchProvider.IsYouTubeQuery(q);
        var cleanTerm = isYt
            ? System.Text.RegularExpressions.Regex.Replace(q, @"\byt\b|\byoutube\b", string.Empty, System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim().Trim(':').Trim()
            : q;

        if (string.IsNullOrWhiteSpace(cleanTerm))
        {
            return Ok(new { items = new List<YouTubeVideoItem>(), suppressAi = isYt && Config.YtSearchSuppressAiWhenYtKeyword });
        }

        var targetUser = !string.IsNullOrWhiteSpace(userId) ? userId : caller.Username;
        var maxResults = limit ?? Config.YtSearchMaxResults;
        using var client = CreateClient();
        var videos = await client.SearchVideosAsync(cleanTerm, targetUser, maxResults, cancellationToken).ConfigureAwait(false);

        var allowNonLocal = includeNonLocal ?? Config.YtSearchShowNonLocalResults;
        if (!allowNonLocal)
        {
            // Filter to only local items
            videos = videos.Where(v =>
            {
                var matches = _libraryManager.GetItemList(new MediaBrowser.Controller.Entities.InternalItemsQuery
                {
                    HasAnyProviderId = new Dictionary<string, string> { ["YouTubeId"] = v.VideoId },
                    Limit = 1,
                    DtoOptions = new MediaBrowser.Controller.Dto.DtoOptions(false)
                });
                return matches.Count > 0;
            }).ToList();
        }

        return Ok(new
        {
            items = videos,
            suppressAi = isYt && Config.YtSearchSuppressAiWhenYtKeyword,
            isYtKeyword = isYt
        });
    }

    [HttpPost("rate/{videoId}")]
    public async Task<ActionResult> RateVideo([FromRoute] string videoId, [FromQuery] string rating = "like", [FromQuery] string? userId = null, CancellationToken cancellationToken = default)
    {
        if (!ControllerAuthHelper.TryGetCaller(User, _userManager, out var caller) || caller == null)
        {
            return Unauthorized();
        }

        if (!ControllerAuthHelper.IsOwnerOrAdmin(caller, userId))
        {
            return Forbid();
        }

        using var client = CreateClient();
        var clean = CleanVideoId(videoId);
        var targetUser = !string.IsNullOrWhiteSpace(userId)
            ? userId
            : (!string.IsNullOrWhiteSpace(caller.Username) ? caller.Username : Config.PrimaryJellyfinUser);
        var ok = await client.RateVideoAsync(clean, rating, targetUser, cancellationToken).ConfigureAwait(false);
        return Ok(new { success = ok, videoId = clean, rating });
    }

    [HttpPost("subscribe/{channelId}")]
    public async Task<ActionResult> Subscribe([FromRoute] string channelId, [FromQuery] string? userId = null, CancellationToken cancellationToken = default)
    {
        if (!ControllerAuthHelper.TryGetCaller(User, _userManager, out var caller) || caller == null)
        {
            return Unauthorized();
        }

        if (!ControllerAuthHelper.IsOwnerOrAdmin(caller, userId))
        {
            return Forbid();
        }

        using var client = CreateClient();
        var targetUser = !string.IsNullOrWhiteSpace(userId)
            ? userId
            : (!string.IsNullOrWhiteSpace(caller.Username) ? caller.Username : Config.PrimaryJellyfinUser);
        var ok = await client.SubscribeChannelAsync(channelId, targetUser, cancellationToken).ConfigureAwait(false);
        return Ok(new { success = ok, channelId });
    }

    [HttpGet("library/user-info")]
    public ActionResult GetUserLibraryInfo()
    {
        if (!ControllerAuthHelper.TryGetCaller(User, _userManager, out var caller) || caller == null)
        {
            return Unauthorized();
        }

        var config = Config;
        var baseDir = !string.IsNullOrWhiteSpace(config.StrmLibraryPath) ? config.StrmLibraryPath : "/data/youtube";

        string userDir;
        bool isPrimary;
        if (config.IsPrimaryUser(caller.Username) || config.IsPrimaryUser(caller.UserId.ToString("N")))
        {
            userDir = baseDir;
            isPrimary = true;
        }
        else
        {
            var acct = config.GetAccountForUser(caller.Username) ?? config.GetAccountForUser(caller.UserId.ToString("N"));
            if (acct != null)
            {
                var key = !string.IsNullOrWhiteSpace(acct.JellyfinUser) ? acct.JellyfinUser : caller.Username;
                userDir = Path.Combine(baseDir, ScheduledTasks.SyncYouTubeStrmTask.SanitizeFileName(key));
            }
            else
            {
                userDir = string.Empty;
            }

            isPrimary = false;
        }

        return Ok(new
        {
            username = caller.Username,
            userId = caller.UserId.ToString("N"),
            strmLibraryPath = userDir,
            isPrimaryUser = isPrimary,
            isLinked = !string.IsNullOrWhiteSpace(userDir),
            baseLibraryPath = baseDir
        });
    }

    [HttpPost("library/sync")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult> SyncLibrary([FromServices] Services.YouTubePlaylistAndCollectionSyncService playlistSyncService, CancellationToken cancellationToken)
    {
        using var client = CreateClient();
        var count = await ScheduledTasks.SyncYouTubeStrmTask.PerformSyncAsync(client, Config, _logger, cancellationToken).ConfigureAwait(false);
        if (Config.EnablePublicLibrary)
        {
            count += await ScheduledTasks.SyncYouTubeStrmTask.PerformPublicSyncAsync(client, Config, _logger, cancellationToken).ConfigureAwait(false);
        }

        _libraryManager.QueueLibraryScan();
        _ = Task.Run(() => playlistSyncService.SyncAllAsync(CancellationToken.None));
        return Ok(new { success = true, videosSynced = count });
    }

    [HttpPost("trailers/sync")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult> SyncTrailers(CancellationToken cancellationToken)
    {
        using var client = CreateClient();
        var count = await ScheduledTasks.SyncYouTubeTrailersTask.PerformSyncAsync(client, Config, _libraryManager, _logger, cancellationToken).ConfigureAwait(false);
        _libraryManager.QueueLibraryScan();
        return Ok(new { success = true, trailersSynced = count });
    }

    [HttpGet("trailers/{itemId}")]
    public async Task<ActionResult> GetItemTrailer([FromRoute] string itemId, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(itemId, out var id) || _libraryManager.GetItemById(id) is not { } item)
        {
            return NotFound(new { error = "Item not found" });
        }

        var videoId = YouTubeIdKeys.GetVideoId(item.ProviderIds) ?? YouTubeIdKeys.ExtractVideoIdFromPath(item.Path);
        if (string.IsNullOrWhiteSpace(videoId) && item.RemoteTrailers is { Count: > 0 })
        {
            videoId = item.RemoteTrailers.Select(rt => YouTubeIdKeys.ExtractVideoIdFromUrlOrText(rt.Url)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        }

        if (string.IsNullOrWhiteSpace(videoId))
        {
            using var client = CreateClient();
            var lang = Config.TrailerLanguage ?? "de-DE";
            var query = lang.StartsWith("de", StringComparison.OrdinalIgnoreCase)
                ? $"{item.Name} {item.ProductionYear} Offizieller Trailer Deutsch"
                : $"{item.Name} {item.ProductionYear} Official Trailer";
            var results = await client.SearchVideosAsync(query, null, 3, cancellationToken).ConfigureAwait(false);
            videoId = results.FirstOrDefault()?.VideoId;
        }

        if (string.IsNullOrWhiteSpace(videoId))
        {
            return NotFound(new { error = "No trailer found" });
        }

        var streamUrl = ProxySecurityHelper.SignStreamUrl($"/api/youtubePlugin/stream/{videoId}/master.m3u8?isTrailer=true");
        return Ok(new { success = true, itemId, videoId, streamUrl });
    }

    private static readonly ConcurrentDictionary<string, (DateTime CachedAt, List<YouTubeVideoItem> Items)> _playlistCache = new(StringComparer.OrdinalIgnoreCase);

    [HttpGet("playlist/{playlistId}")]
    public async Task<ActionResult> GetPlaylistVideos(
        [FromRoute] string playlistId,
        [FromQuery] string? userId = null,
        [FromQuery] int maxResults = 100,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(playlistId))
        {
            return BadRequest(new { error = "Missing playlistId" });
        }

        if (TargetGoogleUser(userId) is not { } targetUser)
        {
            return Forbid();
        }

        var clampedMax = Math.Clamp(maxResults, 1, 200);
        var cacheKey = $"{PluginConfiguration.NormalizeId(targetUser)}:{playlistId}:{clampedMax}";
        if (_playlistCache.TryGetValue(cacheKey, out var cached) &&
            (DateTime.UtcNow - cached.CachedAt) < TimeSpan.FromMinutes(30))
        {
            return Ok(new { playlistId, items = cached.Items, cached = true });
        }

        using var client = CreateClient();
        var items = await client.GetPlaylistVideosAsync(playlistId, targetUser, clampedMax, cancellationToken).ConfigureAwait(false);
        if (items.Count > 0)
        {
            _playlistCache.SetBounded(cacheKey, (DateTime.UtcNow, items));
        }

        return Ok(new { playlistId, items, cached = false });
    }

    [HttpGet("sections/{sectionId}")]
    public async Task<ActionResult> GetHomeSectionItems(
        [FromRoute] string sectionId,
        [FromQuery] string? userId = null,
        CancellationToken cancellationToken = default)
    {
        if (_virtualStore == null)
        {
            return Ok(new QueryResult<BaseItemDto>(Array.Empty<BaseItemDto>()));
        }

        if (TargetGoogleUser(userId) is not { } effectiveUser)
        {
            return Forbid();
        }

        using var client = CreateClient();
        var isMusic = string.Equals(sectionId, "ytmusic", StringComparison.OrdinalIgnoreCase);
        var browseId = sectionId switch
        {
            "subscriptions" => "FEsubscriptions",
            "ytmusic" => "FEmusic",
            _ => "FEwhat_to_watch"
        };

        var videos = await client.GetBrowseFeedAsync(browseId, effectiveUser, 20, cancellationToken).ConfigureAwait(false);
        var kind = isMusic ? YouTubeVirtualKind.Audio : YouTubeVirtualKind.Video;
        var dtos = videos.Select(v => YouTubeVirtualStore.ToBaseItemDto(_virtualStore.Register(v, kind))).ToArray();
        return Ok(new QueryResult<BaseItemDto>(dtos));
    }

    // The caller's username, or any requested user for an administrator; null means forbidden.
    private string? TargetGoogleUser(string? userId)
    {
        if (!ControllerAuthHelper.TryGetCaller(User, _userManager, out var caller) || caller == null ||
            !ControllerAuthHelper.IsOwnerOrAdmin(caller, userId))
        {
            return null;
        }

        return caller.IsAdmin && !string.IsNullOrWhiteSpace(userId) ? userId : caller.Username;
    }

    private string CleanVideoId(string raw)
    {
        if (raw.StartsWith("ytm_", StringComparison.Ordinal))
        {
            return raw["ytm_".Length..];
        }

        if (raw.StartsWith("yt_", StringComparison.Ordinal))
        {
            return raw["yt_".Length..];
        }

        if (Guid.TryParse(raw, out var guid) && _libraryManager.GetItemById(guid) is { } item)
        {
            return YouTubeIdKeys.GetVideoId(item.ProviderIds) ?? YouTubeIdKeys.ExtractVideoIdFromPath(item.Path) ?? raw;
        }

        return raw;
    }
}
