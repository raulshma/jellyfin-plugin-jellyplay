using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Api;
using Jellyfin.Plugin.JellyPlay.Services.UserData;
using Xunit;

namespace Jellyfin.Plugin.JellyPlay.Tests;

/// <summary>Wave 3.3 Video Bookmarks: CRUD, exact/provider resolution, merge, offset, relink.</summary>
public sealed class VideoBookmarkTests : TempDatabaseFixture
{
    private readonly FakeTimeProvider _clock = new();

    public VideoBookmarkTests() : base("video-bookmarks")
    {
    }

    private VideoBookmarkService Service() => new(_db, _clock);

    private static VideoBookmarkRequest Request(
        string itemId, long ticks, string label = "Moment", string? tmdb = "111", string? tvdb = null,
        int? season = null, int? episode = null, string? id = null) => new()
    {
        Id = id,
        ItemId = itemId,
        TimestampTicks = ticks,
        Label = label,
        TmdbId = tmdb,
        TvdbId = tvdb,
        SeasonNumber = season,
        EpisodeNumber = episode
    };

    [Fact]
    public void Upsert_CreateUpdateDelete_RoundTrips()
    {
        var service = Service();
        var created = service.Upsert("user1", Request("item-1", 600_000_000));
        Assert.Equal(600_000_000, created.TimestampTicks);
        Assert.False(string.IsNullOrEmpty(created.Id));

        _clock.Advance(TimeSpan.FromMinutes(1));
        var updated = service.Upsert("user1", Request("item-1", 700_000_000, label: "Later", id: created.Id));
        Assert.Equal(created.Id, updated.Id);
        Assert.Equal(created.CreatedAt, updated.CreatedAt);
        Assert.Equal(700_000_000, updated.TimestampTicks);
        Assert.Single(service.ListAll("user1"));

        Assert.True(service.Delete("user1", created.Id));
        Assert.False(service.Delete("user1", created.Id));
        Assert.Empty(service.ListAll("user2"));
    }

    [Fact]
    public void ForItem_ExactPlusProviderFallback_NarrowedByCoordinates()
    {
        var service = Service();
        service.Upsert("user1", Request("item-1", 100, tmdb: "111"));
        service.Upsert("user1", Request("item-old", 200, tmdb: "111", season: 1, episode: 2));
        service.Upsert("user1", Request("item-old-2", 300, tmdb: "111", season: 1, episode: 3));
        service.Upsert("user1", Request("item-other", 400, tmdb: "999"));

        var resolved = service.ForItem("user1", "item-1", tmdbId: "111", tvdbId: null, seasonNumber: 1, episodeNumber: 2);
        Assert.Equal(2, resolved.Count);
        Assert.Contains(resolved, r => r.Row.TimestampTicks == 100 && r.MatchKind == VideoBookmarkService.MatchKinds.Exact);
        Assert.Contains(resolved, r => r.Row.TimestampTicks == 200 && r.MatchKind == VideoBookmarkService.MatchKinds.ProviderFallback);
        // Ordered by timestamp.
        Assert.Equal(new long[] { 100, 200 }, resolved.Select(r => r.Row.TimestampTicks).ToArray());

        // Without coordinates, both provider rows fall back.
        var bare = service.ForItem("user1", "item-new", tmdbId: "111", tvdbId: null, seasonNumber: null, episodeNumber: null);
        Assert.Equal(3, bare.Count);
        Assert.All(bare, r => Assert.Equal(VideoBookmarkService.MatchKinds.ProviderFallback, r.MatchKind));
    }

    [Fact]
    public void MergeDuplicates_KeepsEarliestCreated()
    {
        var service = Service();
        var first = service.Upsert("user1", Request("item-1", 100, label: "First"));
        _clock.Advance(TimeSpan.FromMinutes(1));
        var second = service.Upsert("user1", Request("item-1", 100, label: "Copy"));
        _clock.Advance(TimeSpan.FromMinutes(1));
        var third = service.Upsert("user1", Request("item-1", 100, label: "Copy 2"));

        var primary = service.MergeDuplicates("user1", [third.Id, first.Id, second.Id]);
        Assert.NotNull(primary);
        Assert.Equal(first.Id, primary!.Id);
        Assert.Equal("First", primary.Label);
        Assert.Single(service.ListAll("user1"));

        Assert.Null(service.MergeDuplicates("user1", ["missing"]));
    }

    [Fact]
    public void Shift_ByIdsAndByItem_ClampsAtZero()
    {
        var service = Service();
        var a = service.Upsert("user1", Request("item-1", 1_000));
        var b = service.Upsert("user1", Request("item-1", 2_000));
        var c = service.Upsert("user1", Request("item-2", 3_000));

        var byIds = service.Shift("user1", [a.Id, c.Id], itemId: null, deltaTicks: -500);
        Assert.Equal(2, byIds.Count);
        Assert.Equal(500, byIds[0].TimestampTicks);
        Assert.Equal(2_500, byIds[1].TimestampTicks);
        Assert.Equal(2_000, service.ListAll("user1").Single(r => r.Id == b.Id).TimestampTicks);

        var byItem = service.Shift("user1", [], itemId: "item-1", deltaTicks: -5_000);
        Assert.All(byItem, row => Assert.Equal(0, row.TimestampTicks));
    }

    [Fact]
    public void Relink_RepointsOrphan()
    {
        var service = Service();
        var orphan = service.Upsert("user1", Request("gone-item", 100, tmdb: "111"));
        var relinked = service.Relink("user1", orphan.Id, "new-item", tmdbId: "111", tvdbId: null);
        Assert.NotNull(relinked);
        Assert.Equal("new-item", relinked!.ItemId);
        Assert.Single(service.ForItem("user1", "new-item", "111", null, null, null));
    }
}
