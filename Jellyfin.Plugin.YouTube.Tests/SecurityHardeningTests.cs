using System.Net;
using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Jellyfin.Plugin.YouTube.Controllers;
using Jellyfin.Plugin.YouTube.Helpers;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

public class SecurityHardeningTests
{
    [Theory]
    [InlineData("googlevideo.com", true)]
    [InlineData("rr1---sn-4g5e6nzz.googlevideo.com", true)]
    [InlineData("manifest.googlevideo.com", true)]
    [InlineData("i.ytimg.com", true)]
    [InlineData("music.youtube.com", true)]
    [InlineData("yt3.ggpht.com", true)]
    [InlineData("lh3.googleusercontent.com", true)]
    [InlineData("notgooglevideo.com", false)]
    [InlineData("googlevideo.com.evil.com", false)]
    [InlineData("localhost", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("", false)]
    public void IsAllowedYouTubeCdnHost_ShouldEnforceStrictAllowlist(string host, bool expected)
    {
        ProxySecurityHelper.IsAllowedYouTubeCdnHost(host).Should().Be(expected);
    }

    [Theory]
    [InlineData("https://rr1---sn-4g5e6nzz.googlevideo.com/videoplayback?id=1", true)]
    [InlineData("http://rr1---sn-4g5e6nzz.googlevideo.com/videoplayback?id=1", false)]
    [InlineData("https://user:pass@rr1---sn-4g5e6nzz.googlevideo.com/videoplayback", false)]
    [InlineData("https://rr1---sn-4g5e6nzz.googlevideo.com:8443/videoplayback", false)]
    [InlineData("https://127.0.0.1/secret", false)]
    [InlineData("https://169.254.169.254/latest/meta-data", false)]
    [InlineData("https://internal.corp.local/api", false)]
    public void TryValidateTargetUri_ShouldRejectUnsafeUrls(string url, bool expected)
    {
        ProxySecurityHelper.TryValidateTargetUri(url, out _, out _).Should().Be(expected);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("192.168.1.100", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fc00::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("::ffff:169.254.169.254", true)]
    [InlineData("142.250.185.78", false)]
    [InlineData("2a00:1450:4001:828::200e", false)]
    public void IsBlockedIpAddress_ShouldBlockNonPublicRanges(string ipString, bool expectedBlocked)
    {
        var ip = IPAddress.Parse(ipString);
        ProxySecurityHelper.IsBlockedIpAddress(ip).Should().Be(expectedBlocked);
    }

    [Fact]
    public void ProxySignature_ShouldVerifyValidAndRejectTampered()
    {
        const string target = "https://rr1---sn-4g5e6nzz.googlevideo.com/videoplayback?expire=123";
        var sig = ProxySecurityHelper.ComputeSignature(target);

        ProxySecurityHelper.VerifySignature(target, sig).Should().BeTrue();
        ProxySecurityHelper.VerifySignature(target + "&extra=1", sig).Should().BeFalse();
        ProxySecurityHelper.VerifySignature(target, "invalid_sig").Should().BeFalse();
        ProxySecurityHelper.VerifySignature(target, null).Should().BeFalse();
    }

    [Fact]
    public void ControllerAuthHelper_ShouldEnforceOwnershipAndAdminRoles()
    {
        var userManager = new Mock<IUserManager>();
        var aliceId = Guid.NewGuid();
        var bobId = Guid.NewGuid();

        var unauthPrincipal = new ClaimsPrincipal(new ClaimsIdentity());
        ControllerAuthHelper.TryGetCaller(unauthPrincipal, userManager.Object, out _).Should().BeFalse();

        var alicePrincipal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("Jellyfin-UserId", aliceId.ToString("N")),
            new Claim("Jellyfin-User", "Alice")
        ], "TestAuth"));

        ControllerAuthHelper.TryGetCaller(alicePrincipal, userManager.Object, out var aliceCaller).Should().BeTrue();
        aliceCaller!.IsAdmin.Should().BeFalse();
        ControllerAuthHelper.IsOwnerOrAdmin(aliceCaller, "Alice").Should().BeTrue();
        ControllerAuthHelper.IsOwnerOrAdmin(aliceCaller, aliceId.ToString("D")).Should().BeTrue();
        ControllerAuthHelper.IsOwnerOrAdmin(aliceCaller, "Bob").Should().BeFalse();
        ControllerAuthHelper.IsOwnerOrAdmin(aliceCaller, bobId.ToString("N")).Should().BeFalse();

        var adminPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("Jellyfin-UserId", aliceId.ToString("N")),
            new Claim("Jellyfin-User", "Alice"),
            new Claim(ClaimTypes.Role, "Administrator")
        ], "TestAuth"));

        ControllerAuthHelper.TryGetCaller(adminPrincipal, userManager.Object, out var adminCaller).Should().BeTrue();
        adminCaller!.IsAdmin.Should().BeTrue();
        ControllerAuthHelper.IsOwnerOrAdmin(adminCaller, "Bob").Should().BeTrue();
    }

    [Fact]
    public void YouTubePluginController_ShouldRequireAuthOnStateChangingAndAdminEndpoints()
    {
        var controllerType = typeof(YouTubePluginController);
        controllerType.GetCustomAttribute<AuthorizeAttribute>().Should().NotBeNull();

        string[] mustNotBeAnonymous =
        [
            nameof(YouTubePluginController.RequestDeviceCode),
            nameof(YouTubePluginController.PollDeviceCode),
            nameof(YouTubePluginController.GetUserMappings),
            nameof(YouTubePluginController.UnlinkUserAccount),
            nameof(YouTubePluginController.RateVideo),
            nameof(YouTubePluginController.Subscribe),
            nameof(YouTubePluginController.SyncLibrary),
            nameof(YouTubePluginController.SyncTrailers),
            nameof(YouTubePluginController.Search),
            nameof(YouTubePluginController.GetPlaylistVideos),
            nameof(YouTubePluginController.GetHomeSectionItems)
        ];

        foreach (var methodName in mustNotBeAnonymous)
        {
            var method = controllerType.GetMethod(methodName);
            method.Should().NotBeNull($"Method {methodName} should exist");
            method!.GetCustomAttribute<AllowAnonymousAttribute>().Should().BeNull($"{methodName} must not allow anonymous access");
        }

        var syncLibAuth = controllerType.GetMethod(nameof(YouTubePluginController.SyncLibrary))!.GetCustomAttribute<AuthorizeAttribute>();
        syncLibAuth.Should().NotBeNull();
        syncLibAuth!.Policy.Should().Be("RequiresElevation");

        var syncTrailersAuth = controllerType.GetMethod(nameof(YouTubePluginController.SyncTrailers))!.GetCustomAttribute<AuthorizeAttribute>();
        syncTrailersAuth.Should().NotBeNull();
        syncTrailersAuth!.Policy.Should().Be("RequiresElevation");
    }

    [Fact]
    public async Task ProxyUrl_ShouldRejectUnauthenticatedAndDisallowedTargets()
    {
        var controller = new YouTubePluginController(
            new Mock<IHttpClientFactory>().Object,
            new Mock<ILibraryManager>().Object,
            new Mock<IUserManager>().Object,
            new Mock<ILogger<YouTubePluginController>>().Object,
            new Mock<ILoggerFactory>().Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity())
                }
            }
        };

        var unauthResult = await controller.ProxyUrl(
            u: "https://rr1---sn-4g5e6nzz.googlevideo.com/videoplayback",
            sig: "bad",
            cancellationToken: TestContext.Current.CancellationToken);
        unauthResult.Should().BeOfType<UnauthorizedResult>();

        controller.ControllerContext.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("Jellyfin-UserId", Guid.NewGuid().ToString("N")),
            new Claim("Jellyfin-User", "Alice")
        ], "TestAuth"));

        var blockedHostResult = await controller.ProxyUrl(
            u: "https://169.254.169.254/latest/meta-data",
            cancellationToken: TestContext.Current.CancellationToken);
        blockedHostResult.Should().BeOfType<BadRequestObjectResult>();
    }

    private static ClaimsPrincipal Principal(Guid userId, string name, bool admin = false)
    {
        var claims = new List<Claim> { new("Jellyfin-UserId", userId.ToString("N")), new("Jellyfin-User", name) };
        if (admin)
        {
            claims.Add(new Claim(ClaimTypes.Role, "Administrator"));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    private static YouTubePluginController PluginController(ClaimsPrincipal user) =>
        new(
            new Mock<IHttpClientFactory>().Object,
            new Mock<ILibraryManager>().Object,
            new Mock<IUserManager>().Object,
            new Mock<ILogger<YouTubePluginController>>().Object,
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } }
        };

    [Fact]
    public void SelfHostedController_ShouldRequireAuthOnEveryAction()
    {
        var type = typeof(YouTubeSelfHostedController);
        type.GetCustomAttribute<AuthorizeAttribute>().Should().NotBeNull();
        type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttribute<AllowAnonymousAttribute>() != null)
            .Select(m => m.Name)
            .Should().BeEmpty();
    }

    [Fact]
    public void ResolveTargetUserId_ShouldOnlyLetAdministratorsActForOthers()
    {
        var aliceId = Guid.NewGuid();
        var bobId = Guid.NewGuid();
        var alice = new ControllerAuthHelper.CallerIdentity(aliceId, "Alice", false);
        var admin = new ControllerAuthHelper.CallerIdentity(Guid.NewGuid(), "Admin", true);

        ControllerAuthHelper.ResolveTargetUserId(alice, null).Should().Be(aliceId.ToString("N"));
        ControllerAuthHelper.ResolveTargetUserId(alice, "alice").Should().Be(aliceId.ToString("N"));
        ControllerAuthHelper.ResolveTargetUserId(alice, aliceId.ToString("D").ToUpperInvariant()).Should().Be(aliceId.ToString("N"));
        ControllerAuthHelper.ResolveTargetUserId(alice, bobId.ToString("N")).Should().BeNull();
        ControllerAuthHelper.ResolveTargetUserId(alice, "default").Should().BeNull();
        ControllerAuthHelper.ResolveTargetUserId(admin, bobId.ToString("D")).Should().Be(bobId.ToString("N"));
    }

    [Fact]
    public async Task SelfHostedController_ShouldForbidReadingAnotherUsersData()
    {
        var store = new Mock<Jellyfin.Plugin.YouTube.Data.IYouTubeUserDataStore>(MockBehavior.Strict);
        var controller = new YouTubeSelfHostedController(store.Object, null!, null!, new Mock<IHttpClientFactory>().Object,
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, new Mock<IUserManager>().Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal(Guid.NewGuid(), "Alice") } }
        };

        var result = await controller.GetSubscriptions(Guid.NewGuid().ToString("N"), TestContext.Current.CancellationToken);
        result.Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public async Task RequestDeviceCode_ShouldForbidNonAdminsChangingTheOAuthClient()
    {
        var controller = PluginController(Principal(Guid.NewGuid(), "Alice"));
        var result = await controller.RequestDeviceCode(
            new YouTubePluginController.DeviceCodeRequest { ClientId = "attacker.apps.googleusercontent.com" },
            TestContext.Current.CancellationToken);
        result.Result.Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public async Task StreamEndpoints_ShouldRejectAnonymousCallersWithoutAValidSignature()
    {
        var controller = PluginController(new ClaimsPrincipal(new ClaimsIdentity()));
        var ct = TestContext.Current.CancellationToken;

        (await controller.PlayOrProxyStream("dQw4w9WgXcQ", sig: null, cancellationToken: ct)).Should().BeOfType<UnauthorizedResult>();
        (await controller.PlayOrProxyStream("dQw4w9WgXcQ", sig: ProxySecurityHelper.ComputeStreamSignature("OtherVideo1"), cancellationToken: ct))
            .Should().BeOfType<UnauthorizedResult>();
        (await controller.GetSubtitleVtt("dQw4w9WgXcQ", "en", sig: "bad", cancellationToken: ct)).Should().BeOfType<UnauthorizedResult>();

        await controller.PlayOrProxyAudioStream("dQw4w9WgXcQ", cancellationToken: ct);
        controller.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Theory]
    [InlineData("http://jf:8096/api/youtubePlugin/stream/dQw4w9WgXcQ/play", "http://jf:8096/api/youtubePlugin/stream/dQw4w9WgXcQ/play?sig=")]
    [InlineData("http://jf/api/youtubePlugin/stream/dQw4w9WgXcQ/play?isTrailer=true", "http://jf/api/youtubePlugin/stream/dQw4w9WgXcQ/play?isTrailer=true&sig=")]
    [InlineData("http://jf/api/youtubePlugin/stream/dQw4w9WgXcQ/play?sig=stale&isTrailer=true", "http://jf/api/youtubePlugin/stream/dQw4w9WgXcQ/play?isTrailer=true&sig=")]
    [InlineData("http://jf/api/youtubePlugin/stream/dQw4w9WgXcQ/play?isTrailer=true&sig=stale", "http://jf/api/youtubePlugin/stream/dQw4w9WgXcQ/play?isTrailer=true&sig=")]
    public void SignStreamUrl_ShouldAppendOrReplaceTheSignature(string url, string expectedPrefix)
    {
        var signed = ProxySecurityHelper.SignStreamUrl(url);
        signed.Should().Be(expectedPrefix + ProxySecurityHelper.ComputeStreamSignature("dQw4w9WgXcQ"));
        ProxySecurityHelper.SignStreamUrl(signed).Should().Be(signed);
        ProxySecurityHelper.VerifyStreamSignature("dQw4w9WgXcQ", ProxySecurityHelper.ComputeStreamSignature("dQw4w9WgXcQ")).Should().BeTrue();
    }

    [Fact]
    public void SignStreamUrl_ShouldLeaveOtherUrlsUnchanged()
    {
        const string url = "https://rr1---sn.googlevideo.com/videoplayback?id=1";
        ProxySecurityHelper.SignStreamUrl(url).Should().Be(url);
    }

    [Fact]
    public async Task PersonalFeeds_ShouldBecomePrivatePlaylistsAndDropTheSharedCollection()
    {
        var aliceId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var legacy = new MediaBrowser.Controller.Entities.Movies.BoxSet { Id = Guid.NewGuid(), Name = "YouTube [alice]: Watch Later" };
        var unrelated = new MediaBrowser.Controller.Entities.Movies.BoxSet { Id = Guid.NewGuid(), Name = "YouTube: Subscribed Channels" };

        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemList(It.IsAny<MediaBrowser.Controller.Entities.InternalItemsQuery>()))
            .Returns(new List<MediaBrowser.Controller.Entities.BaseItem> { legacy, unrelated });
        var playlists = new Mock<MediaBrowser.Controller.Playlists.IPlaylistManager>();
        playlists.Setup(p => p.GetPlaylists(aliceId)).Returns([]);
        playlists.Setup(p => p.CreatePlaylist(It.IsAny<MediaBrowser.Model.Playlists.PlaylistCreationRequest>()))
            .ReturnsAsync(new MediaBrowser.Model.Playlists.PlaylistCreationResult(Guid.NewGuid().ToString("N")));

        var service = new Jellyfin.Plugin.YouTube.Services.YouTubePlaylistAndCollectionSyncService(
            playlists.Object,
            new Mock<MediaBrowser.Controller.Collections.ICollectionManager>(MockBehavior.Strict).Object,
            library.Object,
            new Mock<IUserManager>().Object,
            new Mock<IHttpClientFactory>().Object,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Jellyfin.Plugin.YouTube.Services.YouTubePlaylistAndCollectionSyncService>.Instance,
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);

        await service.UpsertPersonalListAsync(aliceId, "alice", "YouTube: Watch Later", [itemId]);

        playlists.Verify(p => p.CreatePlaylist(It.Is<MediaBrowser.Model.Playlists.PlaylistCreationRequest>(r =>
            r.UserId == aliceId && r.Public == false && r.Name == "YouTube: Watch Later" && r.ItemIdList.Contains(itemId))), Times.Once);
        library.Verify(l => l.DeleteItem(legacy, It.IsAny<MediaBrowser.Controller.Library.DeleteOptions>(), true), Times.Once);
        library.Verify(l => l.DeleteItem(unrelated, It.IsAny<MediaBrowser.Controller.Library.DeleteOptions>(), It.IsAny<bool>()), Times.Never);
    }
}
