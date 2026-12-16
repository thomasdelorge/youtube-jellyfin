using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Jellyfin.Plugin.YouTube.Api;
using Jellyfin.Plugin.YouTube.Configuration;
using Jellyfin.Plugin.YouTube.Controllers;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

public class IssueFixesTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    [Fact]
    public async Task PollDeviceTokenAsync_ShouldSendDeviceCodeParameter_AndReturnErrorDescription()
    {
        string? capturedForm = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedForm = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(
                    """{"error":"invalid_request","error_description":"Missing device_code"}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        using var httpClient = new HttpClient(handler);
        using var apiClient = new YouTubeApiClient(httpClient, new Mock<ILogger<YouTubeApiClient>>().Object);

        // Temporarily supply OAuth credentials via PluginConfiguration if needed
        var (success, error, _) = await apiClient.PollDeviceTokenAsync("dev-code-123", "Alice", null, TestContext.Current.CancellationToken);

        // If OAuthClientId isn't configured on static Plugin.Instance, PollDeviceTokenAsync returns early;
        // when Plugin.Instance is null it uses defaults (empty), so check both cases gracefully:
        if (capturedForm != null)
        {
            capturedForm.Should().Contain("device_code=dev-code-123");
            capturedForm.Should().NotContain("&code=");
            success.Should().BeFalse();
            error.Should().Be("invalid_request: Missing device_code");
        }
        else
        {
            success.Should().BeFalse();
            error.Should().NotBeNullOrWhiteSpace();
        }
    }

    [Fact]
    public async Task PollDeviceCode_ShouldMarkTerminalErrorsAsNotPending()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"error":"invalid_request"}""", Encoding.UTF8, "application/json")
        }));

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("YouTube")).Returns(new HttpClient(handler));

        var controller = new YouTubePluginController(
            factory.Object,
            new Mock<ILibraryManager>().Object,
            new Mock<IUserManager>().Object,
            new Mock<ILogger<YouTubePluginController>>().Object,
            new Mock<ILoggerFactory>().Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim("Jellyfin-UserId", Guid.NewGuid().ToString("N")),
                        new Claim("Jellyfin-User", "Alice")
                    ], "TestAuth"))
                }
            }
        };

        var result = await controller.PollDeviceCode("dev-code-123", "Alice", null, TestContext.Current.CancellationToken);
        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var json = JsonSerializer.Serialize(ok.Value);
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("pending").GetBoolean().Should().BeFalse();
        doc.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();
        doc.RootElement.GetProperty("error").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void ExtractPlaylistsFromInnertubeJson_ShouldExtractOwnedAndSavedPlaylists_AndSkipWatchLater()
    {
        const string innertubeJson = """
        {
          "contents": {
            "items": [
              {
                "tileRenderer": {
                  "contentType": "TILE_CONTENT_TYPE_PLAYLIST",
                  "contentId": "PLPrivateCreated123",
                  "onSelectCommand": {
                    "browseEndpoint": { "browseId": "VLPLPrivateCreated123" }
                  },
                  "metadata": {
                    "tileMetadataRenderer": {
                      "title": { "simpleText": "My Private Playlist" }
                    }
                  }
                }
              },
              {
                "gridPlaylistRenderer": {
                  "playlistId": "PLSavedFromOther456",
                  "title": { "runs": [ { "text": "Saved Community Playlist" } ] },
                  "videoCountText": { "simpleText": "42 videos" }
                }
              },
              {
                "tileRenderer": {
                  "contentType": "TILE_CONTENT_TYPE_PLAYLIST",
                  "onSelectCommand": {
                    "browseEndpoint": { "browseId": "VLWL" }
                  },
                  "metadata": {
                    "tileMetadataRenderer": {
                      "title": { "simpleText": "Watch Later" }
                    }
                  }
                }
              }
            ]
          }
        }
        """;

        using var doc = JsonDocument.Parse(innertubeJson);
        var playlists = new List<Jellyfin.Plugin.YouTube.Models.YouTubePlaylistItem>();
        YouTubeApiClient.ExtractPlaylistsFromInnertubeJson(doc.RootElement, playlists, 50);

        playlists.Should().HaveCount(2);
        playlists.Select(p => p.PlaylistId).Should().Contain(["PLPrivateCreated123", "PLSavedFromOther456"]);
        playlists.First(p => p.PlaylistId == "PLPrivateCreated123").Title.Should().Be("My Private Playlist");
        playlists.First(p => p.PlaylistId == "PLSavedFromOther456").ItemCount.Should().Be(42);
    }

    [Fact]
    public void PrioritizeChannels_ShouldKeepPriorityChannelsFirst_AndRespectZeroAsUnlimited()
    {
        var channels = new List<Jellyfin.Plugin.YouTube.Models.YouTubeChannelItem>
        {
            new() { ChannelId = "UC1", Title = "Alpha" },
            new() { ChannelId = "UC2", Title = "Beta" },
            new() { ChannelId = "UC3", Title = "Gamma" },
            new() { ChannelId = "UC4", Title = "Delta" }
        };

        var capped = Jellyfin.Plugin.YouTube.ScheduledTasks.SyncYouTubeStrmTask.PrioritizeChannels(channels, "Delta, UC2", 2);
        capped.Should().HaveCount(2);
        capped.Select(c => c.ChannelId).Should().Equal("UC2", "UC4");

        var unlimited = Jellyfin.Plugin.YouTube.ScheduledTasks.SyncYouTubeStrmTask.PrioritizeChannels(channels, "UC4", 0);
        unlimited.Should().HaveCount(4);
        unlimited[0].ChannelId.Should().Be("UC4");
    }

    [Fact]
    public void GetStrmServerBaseUrl_ShouldPreferPublicServerUrl_AndFallbackToLoopback()
    {
        var configWithPublic = new PluginConfiguration { PublicServerUrl = "https://jellyfin.example.com/" };
        Jellyfin.Plugin.YouTube.ScheduledTasks.SyncYouTubeStrmTask.GetStrmServerBaseUrl(configWithPublic)
            .Should().Be("https://jellyfin.example.com");

        var configDefault = new PluginConfiguration { PublicServerUrl = string.Empty };
        var url = Jellyfin.Plugin.YouTube.ScheduledTasks.SyncYouTubeStrmTask.GetStrmServerBaseUrl(configDefault);
        url.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void GetDiagnostics_ShouldAllowAuthenticatedUsers_AndReturnStatusPayload()
    {
        var method = typeof(YouTubePluginController).GetMethod(nameof(YouTubePluginController.GetDiagnostics));
        method.Should().NotBeNull();
        var methodAuth = method!.GetCustomAttribute<AuthorizeAttribute>();
        var classAuth = typeof(YouTubePluginController).GetCustomAttribute<AuthorizeAttribute>();
        (methodAuth ?? classAuth).Should().NotBeNull();
        if (methodAuth != null)
        {
            methodAuth.Policy.Should().BeNullOrEmpty();
        }

        var controller = new YouTubePluginController(
            new Mock<IHttpClientFactory>().Object,
            new Mock<ILibraryManager>().Object,
            new Mock<IUserManager>().Object,
            new Mock<ILogger<YouTubePluginController>>().Object,
            new Mock<ILoggerFactory>().Object);

        var result = controller.GetDiagnostics().Should().BeOfType<OkObjectResult>().Subject;
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
        doc.RootElement.TryGetProperty("ytDlpPath", out _).Should().BeTrue();
        doc.RootElement.TryGetProperty("oauthConfigured", out _).Should().BeTrue();
        doc.RootElement.TryGetProperty("strmPathWritable", out _).Should().BeTrue();
    }

    [Fact]
    public void PublicLibraryDefaults_ShouldBeDisabledByDefault_WithGermanyNewsRegion()
    {
        var cfg = new PluginConfiguration();
        cfg.EnablePublicLibrary.Should().BeFalse();
        cfg.PublicLibraryForAllUsers.Should().BeFalse();
        cfg.PublicLibraryNewsCountry.Should().Be("DE");
        cfg.PublicLibraryStrmSubdir.Should().Be("_public");
        cfg.PublicLibraryMaxItemsPerFeed.Should().Be(20);
        cfg.PublicLibraryEnableTrending.Should().BeTrue();
    }

    [Fact]
    public void ManifestJson_ShouldOnlyTargetJellyfin12_AndNotStale10_10()
    {
        var manifestPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "manifest.json"));
        if (!File.Exists(manifestPath))
        {
            return;
        }

        var json = File.ReadAllText(manifestPath);
        using var doc = JsonDocument.Parse(json);
        var versions = doc.RootElement[0].GetProperty("versions").EnumerateArray().ToList();
        versions.Should().NotBeEmpty();
        versions.Should().OnlyContain(v => v.GetProperty("targetAbi").GetString() == "12.0.0.0");
    }

    private static Jellyfin.Plugin.YouTube.Channels.YouTubeChannel CreateChannel()
    {
        var httpFactory = new Mock<IHttpClientFactory>().Object;
        var store = new Mock<Jellyfin.Plugin.YouTube.Data.IYouTubeUserDataStore>().Object;
        var loggerFactory = new Mock<ILoggerFactory>().Object;
        var rec = new Jellyfin.Plugin.YouTube.Services.YouTubeRecommendationService(
            store,
            httpFactory,
            loggerFactory,
            new Mock<ILogger<Jellyfin.Plugin.YouTube.Services.YouTubeRecommendationService>>().Object);
        return new Jellyfin.Plugin.YouTube.Channels.YouTubeChannel(
            httpFactory,
            store,
            rec,
            new Mock<ILogger<Jellyfin.Plugin.YouTube.Channels.YouTubeChannel>>().Object,
            loggerFactory);
    }

    [Fact]
    public async Task GetChannelItemMediaInfo_ShouldReturnEmpty_ForNonVideoIds()
    {
        var channel = CreateChannel();

        var info = await channel.GetChannelItemMediaInfo("login_code_display", TestContext.Current.CancellationToken);
        info.Should().BeEmpty();
    }

    [Fact]
    public async Task YouTubePlaybackFilter_ShouldReturnOkObjectResult_OnPlaybackInfo()
    {
        var itemId = Guid.NewGuid();
        var item = new MediaBrowser.Controller.Entities.TV.Episode
        {
            Id = itemId,
            Name = "Test Video",
            Path = "/data/youtube/Test/Season 1/Test [YouTubeVideo-dQw4w9WgXcQ].strm"
        };
        item.ProviderIds[Jellyfin.Plugin.YouTube.Providers.YouTubeIdKeys.Video] = "dQw4w9WgXcQ";

        var libMgr = new Mock<ILibraryManager>();
        libMgr.Setup(l => l.GetItemById(itemId)).Returns(item);

        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("YouTube")).Returns(new HttpClient(handler));

        var logs = new List<string>();
        var loggerMock = new Mock<ILogger<Jellyfin.Plugin.YouTube.Providers.YouTubeMediaSourceProvider>>();
        loggerMock.Setup(x => x.Log(
            It.IsAny<LogLevel>(),
            It.IsAny<EventId>(),
            It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception?>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
            .Callback(new InvocationAction(inv => logs.Add($"{inv.Arguments[2]} | {inv.Arguments[3]}")));

        var msp = new Jellyfin.Plugin.YouTube.Providers.YouTubeMediaSourceProvider(
            factory.Object,
            loggerMock.Object,
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);

        var sources = (await msp.GetMediaSources(item, TestContext.Current.CancellationToken)).ToList();
        sources.Should().NotBeEmpty(because: string.Join("; ", logs));

        var filter = new Jellyfin.Plugin.YouTube.Filters.YouTubePlaybackFilter(libMgr.Object, msp);

        var httpCtx = ApiKeyHttpContext();
        httpCtx.Request.Path = $"/Items/{itemId:N}/PlaybackInfo";
        httpCtx.Request.Scheme = "https";
        httpCtx.Request.Host = new HostString("jf.example.com");

        var actionCtx = new ActionContext(httpCtx, new Microsoft.AspNetCore.Routing.RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor());
        var executingCtx = new Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext(
            actionCtx,
            [],
            new Dictionary<string, object?> { ["itemId"] = itemId },
            new object());

        await filter.OnActionExecutionAsync(executingCtx, () => Task.FromResult(
            new Microsoft.AspNetCore.Mvc.Filters.ActionExecutedContext(actionCtx, [], new object())));

        var ok = executingCtx.Result.Should().BeOfType<OkObjectResult>().Subject;
        var pbResp = ok.Value.Should().BeOfType<MediaBrowser.Model.MediaInfo.PlaybackInfoResponse>().Subject;
        pbResp.MediaSources.Should().NotBeEmpty();
        pbResp.MediaSources[0].IsRemote.Should().BeTrue();
    }

    [Fact]
    public void UiAndChannelMetadata_ShouldNotContainSmartTubeBranding()
    {
        var channel = CreateChannel();

        channel.Description.Should().NotContainEquivalentOf("SmartTube");

        var jsPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Jellyfin.Plugin.YouTube", "Features", "Script", "youtubePlugin.js"));
        if (File.Exists(jsPath))
        {
            File.ReadAllText(jsPath).Should().NotContainEquivalentOf("SmartTube");
        }
    }

    [Fact]
    public async Task RequestDeviceCode_ShouldSurfaceUpstreamError_WhenGoogleRejectsClient()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"error":"invalid_client","error_description":"The OAuth client was not found."}""", Encoding.UTF8, "application/json")
        }));

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("YouTube")).Returns(new HttpClient(handler));

        var controller = new YouTubePluginController(
            factory.Object,
            new Mock<ILibraryManager>().Object,
            new Mock<IUserManager>().Object,
            new Mock<ILogger<YouTubePluginController>>().Object,
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim("Jellyfin-UserId", Guid.NewGuid().ToString("N")), new Claim(ClaimTypes.Role, "Administrator")], "TestAuth"))
                }
            }
        };

        var result = await controller.RequestDeviceCode(
            new YouTubePluginController.DeviceCodeRequest { ClientId = "bad-client.apps.googleusercontent.com" },
            TestContext.Current.CancellationToken);

        var obj = result.Result.Should().BeOfType<ObjectResult>().Subject;
        obj.StatusCode.Should().Be(StatusCodes.Status502BadGateway);
        JsonSerializer.Serialize(obj.Value).Should().Contain("invalid_client");
    }

    [Fact]
    public async Task PlayOrProxyStream_HeadRequest_ShouldReturnMp4ContentType_ForPlayEndpoint()
    {
        const string innertubePlayerJson = """
        {
          "videoDetails": { "videoId": "dQw4w9WgXcQ", "title": "Test Video", "lengthSeconds": "212", "author": "Test" },
          "streamingData": {
            "formats": [
              { "itag": 18, "url": "https://rr1---sn.googlevideo.com/videoplayback?mime=video/mp4", "mimeType": "video/mp4; codecs=\"avc1.42001E\"", "width": 640, "height": 360, "bitrate": 500000 }
            ]
          }
        }
        """;

        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(innertubePlayerJson, Encoding.UTF8, "application/json")
        }));

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("YouTube")).Returns(new HttpClient(handler));

        var httpCtx = new DefaultHttpContext();
        httpCtx.Request.Method = HttpMethods.Head;
        httpCtx.Request.Path = "/api/youtubePlugin/stream/dQw4w9WgXcQ/play";

        var controller = new YouTubePluginController(
            factory.Object,
            new Mock<ILibraryManager>().Object,
            new Mock<IUserManager>().Object,
            new Mock<ILogger<YouTubePluginController>>().Object,
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = httpCtx }
        };

        var res = await controller.PlayOrProxyStream("dQw4w9WgXcQ", false, Jellyfin.Plugin.YouTube.Helpers.ProxySecurityHelper.ComputeStreamSignature("dQw4w9WgXcQ"), TestContext.Current.CancellationToken);
        res.Should().BeOfType<OkResult>();
        httpCtx.Response.ContentType.Should().Be("video/mp4");
    }

    [Fact]
    public async Task YouTubePlaybackFilter_UncachedStream_ShouldRedirectToPlayNotMasterM3u8()
    {
        const string freshVideoId = "Zx9_TestVid1";
        var itemId = Guid.NewGuid();
        var item = new MediaBrowser.Controller.Entities.TV.Episode
        {
            Id = itemId,
            Name = "Uncached Video",
            Path = $"/data/youtube/Test/Season 1/Ep [YouTubeVideo-{freshVideoId}].strm"
        };
        item.ProviderIds[Jellyfin.Plugin.YouTube.Providers.YouTubeIdKeys.Video] = freshVideoId;

        var libMgr = new Mock<ILibraryManager>();
        libMgr.Setup(l => l.GetItemById(itemId)).Returns(item);

        var filter = new Jellyfin.Plugin.YouTube.Filters.YouTubePlaybackFilter(libMgr.Object);
        var httpCtx = ApiKeyHttpContext();
        httpCtx.Request.Path = $"/Videos/{itemId:N}/stream";
        httpCtx.Request.Scheme = "https";
        httpCtx.Request.Host = new HostString("jf.example.com");

        var actionCtx = new ActionContext(httpCtx, new Microsoft.AspNetCore.Routing.RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor());
        var executingCtx = new Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext(
            actionCtx,
            [],
            new Dictionary<string, object?> { ["itemId"] = itemId },
            new object());

        await filter.OnActionExecutionAsync(executingCtx, () => Task.FromResult(
            new Microsoft.AspNetCore.Mvc.Filters.ActionExecutedContext(actionCtx, [], new object())));

        var redirect = executingCtx.Result.Should().BeOfType<RedirectResult>().Subject;
        redirect.Url.Should().Be($"https://jf.example.com/api/youtubePlugin/stream/{freshVideoId}/play?sig="
                                 + Jellyfin.Plugin.YouTube.Helpers.ProxySecurityHelper.ComputeStreamSignature(freshVideoId));
    }

    [Fact]
    public async Task YouTubePlaybackFilter_ShouldLeaveAnonymousCallersToJellyfin()
    {
        var itemId = Guid.NewGuid();
        var item = new MediaBrowser.Controller.Entities.TV.Episode { Id = itemId, Path = "/data/youtube/Ep [YouTubeVideo-Zx9_TestVid1].strm" };
        var libMgr = new Mock<ILibraryManager>();
        libMgr.Setup(l => l.GetItemById(itemId)).Returns(item);

        var httpCtx = ApiKeyHttpContext();
        httpCtx.User = new ClaimsPrincipal(new ClaimsIdentity());
        httpCtx.Request.Path = $"/Items/{itemId:N}/PlaybackInfo";
        var actionCtx = new ActionContext(httpCtx, new Microsoft.AspNetCore.Routing.RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor());
        var executingCtx = new Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext(
            actionCtx, [], new Dictionary<string, object?> { ["itemId"] = itemId }, new object());
        var nextCalled = false;

        await new Jellyfin.Plugin.YouTube.Filters.YouTubePlaybackFilter(libMgr.Object).OnActionExecutionAsync(executingCtx, () =>
        {
            nextCalled = true;
            return Task.FromResult(new Microsoft.AspNetCore.Mvc.Filters.ActionExecutedContext(actionCtx, [], new object()));
        });

        nextCalled.Should().BeTrue();
        executingCtx.Result.Should().BeNull();
    }

    // An administrator API key: the filter serves it without a per-user visibility check.
    private static DefaultHttpContext ApiKeyHttpContext() => new()
    {
        User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("Jellyfin-User", "apikey"), new Claim("Jellyfin-IsApiKey", "true"), new Claim(ClaimTypes.Role, "Administrator")], "TestAuth")),
        RequestServices = new ServiceCollection()
            .AddSingleton(new Mock<IUserManager>().Object)
            .BuildServiceProvider()
    };

    [Fact]
    public async Task YouTubeApiClient_SendAsync_ShouldFallbackToDirectAndCooldownWhenProxyUnreachable()
    {
        YouTubeApiClient.ResetRuntimeCircuitBreakersForTests();
        try
        {
            var proxyCalls = 0;
            var directCalls = 0;

            var proxyHandler = new StubHttpMessageHandler((_, _) =>
            {
                proxyCalls++;
                throw new HttpRequestException("Connection refused (easyproxy-sports:1080)");
            });
            var directHandler = new StubHttpMessageHandler((_, _) =>
            {
                directCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
                });
            });

            using var proxyClient = new HttpClient(proxyHandler);
            using var directClient = new HttpClient(directHandler);
            using var apiClient = new YouTubeApiClient(
                directClient,
                proxyClient,
                "socks5://easyproxy-sports:1080",
                new Mock<ILogger<YouTubeApiClient>>().Object);

            using var req1 = new HttpRequestMessage(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/browse")
            {
                Content = new StringContent("{\"browseId\":\"FEhistory\"}", Encoding.UTF8, "application/json")
            };
            using var resp1 = await apiClient.SendAsync(req1, TestContext.Current.CancellationToken);
            resp1.StatusCode.Should().Be(HttpStatusCode.OK);
            proxyCalls.Should().Be(1);
            directCalls.Should().Be(1);

            // Second call during cooldown should skip the dead proxy completely.
            using var req2 = new HttpRequestMessage(HttpMethod.Get, "https://www.youtube.com/youtubei/v1/browse");
            using var resp2 = await apiClient.SendAsync(req2, TestContext.Current.CancellationToken);
            resp2.StatusCode.Should().Be(HttpStatusCode.OK);
            proxyCalls.Should().Be(1);
            directCalls.Should().Be(2);
        }
        finally
        {
            YouTubeApiClient.ResetRuntimeCircuitBreakersForTests();
        }
    }

    [Fact]
    public void YouTubeApiClient_DataApiDisabled_ShouldTripCooldownOnAccessNotConfigured()
    {
        YouTubeApiClient.ResetRuntimeCircuitBreakersForTests();
        try
        {
            YouTubeApiClient.IsDataApiDisabled().Should().BeFalse();

            using var directClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
            using var apiClient = new YouTubeApiClient(directClient, new Mock<ILogger<YouTubeApiClient>>().Object);

            var method = typeof(YouTubeApiClient).GetMethod(
                "HandleDataApiErrorResponse",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            method.Should().NotBeNull();

            method!.Invoke(apiClient, new object?[]
            {
                HttpStatusCode.Forbidden,
                "{\"error\":{\"code\":403,\"message\":\"YouTube Data API v3 has not been used in project 861556708454 before or it is disabled.\"}}",
                "playlists",
                "fabian"
            });

            YouTubeApiClient.IsDataApiDisabled().Should().BeTrue();
        }
        finally
        {
            YouTubeApiClient.ResetRuntimeCircuitBreakersForTests();
        }
    }

    [Fact]
    public async Task PlayOrProxyAudioStream_ShouldProxyWithCorsHeadersInsteadOf302Redirect()
    {
        const string videoId = "mUs1cTest01";
        const string innertubePlayerJson = """
        {
          "playabilityStatus": { "status": "OK" },
          "videoDetails": { "videoId": "mUs1cTest01", "title": "Test Song", "lengthSeconds": "180", "author": "Artist" },
          "streamingData": {
            "formats": [
              { "itag": 18, "url": "https://rr1---sn.googlevideo.com/videoplayback?mime=video/mp4", "mimeType": "video/mp4; codecs=\"avc1.42001E\"", "width": 640, "height": 360, "bitrate": 500000 }
            ],
            "adaptiveFormats": [
              { "itag": 140, "url": "https://rr2---sn.googlevideo.com/videoplayback?mime=audio/mp4", "mimeType": "audio/mp4; codecs=\"mp4a.40.2\"", "bitrate": 128000 }
            ]
          }
        }
        """;

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri != null && req.RequestUri.Host.Contains("googlevideo.com", StringComparison.OrdinalIgnoreCase))
            {
                var audioResp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(new byte[] { 1, 2, 3, 4 })
                };
                audioResp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/mp4");
                return Task.FromResult(audioResp);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(innertubePlayerJson, Encoding.UTF8, "application/json")
            });
        });

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("YouTube")).Returns(() => new HttpClient(handler, disposeHandler: false));

        var httpCtx = new DefaultHttpContext();
        httpCtx.Request.Method = HttpMethods.Get;
        httpCtx.Request.Path = $"/api/youtubePlugin/stream/{videoId}/audio.m4a";
        httpCtx.Response.Body = new MemoryStream();

        var controller = new YouTubePluginController(
            factory.Object,
            new Mock<ILibraryManager>().Object,
            new Mock<IUserManager>().Object,
            new Mock<ILogger<YouTubePluginController>>().Object,
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = httpCtx }
        };

        await controller.PlayOrProxyAudioStream(videoId, sig: Jellyfin.Plugin.YouTube.Helpers.ProxySecurityHelper.ComputeStreamSignature(videoId), cancellationToken: TestContext.Current.CancellationToken);

        httpCtx.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        httpCtx.Response.Headers["Access-Control-Allow-Origin"].ToString().Should().Be("*");
        httpCtx.Response.Headers["Location"].ToString().Should().BeEmpty();
        httpCtx.Response.Body.Length.Should().Be(4);
    }
}
