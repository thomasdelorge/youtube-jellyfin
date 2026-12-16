using System.Collections.Concurrent;
using FluentAssertions;
using Jellyfin.Plugin.YouTube.Helpers;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

public class ResourceLimitsTests
{
    [Theory]
    [InlineData("dQw4w9WgXcQ", true)]
    [InlineData("a-b_c-d_e-f", true)]
    [InlineData("short", false)]
    [InlineData("dQw4w9WgXcQx", false)]
    [InlineData("dQw4w9WgXc&", false)]
    [InlineData("dQw4w9WgXcQ\n", false)]
    [InlineData(null, false)]
    public void IsVideoId_AcceptsOnlyYouTubeIds(string? id, bool expected) =>
        ResourceLimits.IsVideoId(id).Should().Be(expected);

    [Theory]
    [InlineData("WL", true)]
    [InlineData("PLrAXtmErZgOeiKm4sgNOknGvNjby9efdf", true)]
    [InlineData("PL1&list=PL2", false)]
    [InlineData("", false)]
    public void IsPlaylistId_RejectsUrlInjection(string id, bool expected) =>
        ResourceLimits.IsPlaylistId(id).Should().Be(expected);

    [Fact]
    public void SetBounded_NeverGrowsPastTheCap()
    {
        var cache = new ConcurrentDictionary<int, int>();
        for (var i = 0; i < (ResourceLimits.MaxCacheEntries * 2) + 1; i++)
        {
            cache.SetBounded(i, i);
            cache.Count.Should().BeLessThanOrEqualTo(ResourceLimits.MaxCacheEntries);
        }

        cache.Should().ContainKey(ResourceLimits.MaxCacheEntries * 2);
    }
}
