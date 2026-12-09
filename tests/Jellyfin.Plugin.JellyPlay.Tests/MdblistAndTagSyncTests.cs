using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Services.Arr;
using Jellyfin.Plugin.JellyPlay.Services.Ratings;
using Jellyfin.Plugin.JellyPlay.Services.Tags;
using MediaBrowser.Controller.Entities.Movies;
using Xunit;

namespace Jellyfin.Plugin.JellyPlay.Tests;

/// <summary>Wave 4.2: MDBList account-status parse, community/critic normalization + aliases, overwrite guard, fetch reserve loop, arr/audio tag folds.</summary>
public sealed class MdblistAndTagSyncTests
{
    private static RatingEntry R(string source, double? value) => new(source, value, null, null);

    [Fact]
    public void AccountStatus_ParsesQuotaFields()
    {
        var status = MdbListService.ParseAccountStatus(
            """{"plan":"supporter","rate_limit":1000,"rate_limit_remaining":250,"rate_limit_reset":1893456000}""");
        Assert.NotNull(status);
        Assert.Equal(1000, status!.RateLimit);
        Assert.Equal(250, status.RateLimitRemaining);
        Assert.Equal(1893456000L, status.RateLimitResetUnixSeconds);
        Assert.Null(MdbListService.ParseAccountStatus(null));
        Assert.Null(MdbListService.ParseAccountStatus("not json"));
        Assert.Null(MdbListService.ParseAccountStatus(""));
    }

    [Fact]
    public void CommunityAndCritic_NormalizeScalesAndAliases()
    {
        var ratings = new List<RatingEntry>
        {
            R("imdb", 7.8),
            R("tmdb", 8.1),
            R("rottentomatoes", 87.0),
            R("metacritic", 75.0),
            R("rogerebert", 3.5)
        };

        // Community: tmdb (already /10), fallback imdb.
        Assert.Equal(8.1f, MdblistSyncService.CommunityOf(ratings, "tmdb", "imdb"));
        Assert.Equal(7.8f, MdblistSyncService.CommunityOf(ratings, "missing", "imdb"));
        Assert.Null(MdblistSyncService.CommunityOf(ratings, "missing", null));

        // Critic: tomatoes alias resolves rottentomatoes, already /100.
        Assert.Equal(87f, MdblistSyncService.CriticOf(ratings, "tomatoes", "metacritic"));
        Assert.Equal(75f, MdblistSyncService.CriticOf(ratings, "missing", "metacritic"));

        // Roger Ebert on its native /4 scale normalizes to /10 and /100.
        Assert.Equal(8.75f, MdblistSyncService.CommunityOf([R("rogerebert", 3.5)], "rogerebert", null));
        Assert.Equal(87.5f, MdblistSyncService.CriticOf([R("rogerebert", 3.5)], "ebert", null));
    }

    [Fact]
    public void PlanRatingUpdate_OverwriteGuard()
    {
        var ratings = new List<RatingEntry> { R("tmdb", 8.0), R("rottentomatoes", 90.0) };
        var guard = new RatingsConfig { MdblistSyncEnabled = true };

        // Empty fields fill.
        var filled = MdblistSyncService.PlanRatingUpdate(null, null, ratings, guard);
        Assert.True(filled.Changed);
        Assert.Equal(8f, filled.Community);
        Assert.Equal(90f, filled.Critic);

        // Existing fields are guarded (no overwrite, no change).
        var kept = MdblistSyncService.PlanRatingUpdate(5f, 50f, ratings, guard);
        Assert.False(kept.Changed);
        Assert.Equal(5f, kept.Community);
        Assert.Equal(50f, kept.Critic);

        // Overwrite on: values move.
        var overwrite = new RatingsConfig { MdblistSyncEnabled = true, MdblistSyncOverwriteExisting = true };
        var moved = MdblistSyncService.PlanRatingUpdate(5f, 50f, ratings, overwrite);
        Assert.True(moved.Changed);
        Assert.Equal(8f, moved.Community);
        Assert.Equal(90f, moved.Critic);

        // Same value is not a change.
        var same = MdblistSyncService.PlanRatingUpdate(8f, 90f, ratings, overwrite);
        Assert.False(same.Changed);
    }

    [Fact]
    public async Task FetchMissing_RespectsReserveAndCache()
    {
        var probed = new HashSet<string> { "fresh" };
        var fetched = new List<string>();
        var service = new MdblistSyncService(
            () => new RatingsConfig(),
            ratingsProbe: id => Task.FromResult<RatingsResult?>(
                probed.Contains(id) ? new RatingsResult(id, []) : null),
            ratingsFetch: id =>
            {
                fetched.Add(id);
                return Task.FromResult<RatingsResult?>(new RatingsResult(id, []));
            });

        // remaining=3, reserve=1: cold fetches spend down to the floor then stop.
        var count = await service.FetchMissingAsync(
            ["fresh", "a", "b", "c", "d"], remainingQuota: 3, reserve: 1, CancellationToken.None);
        Assert.Equal(2, count);
        Assert.Equal(["a", "b"], fetched);

        // Unknown quota (status unreachable) proceeds unbounded.
        fetched.Clear();
        var unbounded = await service.FetchMissingAsync(
            ["x", "y"], remainingQuota: null, reserve: 100, CancellationToken.None);
        Assert.Equal(2, unbounded);
    }

    [Fact]
    public async Task SyncItems_WritesOnlyGuardedChanges()
    {
        var writes = new List<string>();
        var config = new RatingsConfig { MdblistSyncEnabled = true };
        var service = new MdblistSyncService(
            () => config,
            ratingsProbe: id => Task.FromResult<RatingsResult?>(
                new RatingsResult(id, [R("tmdb", 8.0), R("rottentomatoes", 90.0)])),
            itemWriter: item =>
            {
                writes.Add(item.Id.ToString("N"));
                return Task.FromResult(true);
            });

        var movie = new Movie { Name = "Film" };
        movie.ProviderIds["Imdb"] = "tt1234567";
        var updated = await service.SyncItemsAsync([movie], config, CancellationToken.None);
        Assert.Equal(1, updated);
        Assert.Equal(8f, movie.CommunityRating);
        Assert.Equal(90f, movie.CriticRating);
        Assert.Single(writes);

        // Guarded: second pass over the now-rated item writes nothing.
        var again = await service.SyncItemsAsync([movie], config, CancellationToken.None);
        Assert.Equal(0, again);
        Assert.Single(writes);
    }

    [Fact]
    public void ArrTags_ParseAndMergeFolds()
    {
        var labels = ArrTagsSyncService.ParseTagList(
            """[{"id":1,"label":"anime"},{"id":2,"label":"4k"},{"id":3,"label":""}]""");
        Assert.Equal(2, labels.Count);
        Assert.Equal("anime", labels[1]);

        var byKey = ArrTagsSyncService.ParseItemTags(
            """[{"tvdbId":81189,"tags":[1,2]},{"tvdbId":999,"tags":[7]}]""",
            ArrKinds.Sonarr, labels);
        Assert.Equal(["4k", "anime"], byKey["tvdb:81189"].Order(StringComparer.OrdinalIgnoreCase));
        Assert.False(byKey.ContainsKey("tvdb:999"));

        // Merge: stale synced tag cleared, wanted appended, user tags preserved.
        var config = new TagSyncConfig { ArrTagsEnabled = true };
        var merged = ArrTagsSyncService.BuildUpdatedTags(
            ["JE Arr Tag: old", "Mine"], ["anime"], config);
        Assert.NotNull(merged);
        Assert.Equal(["Mine", "JE Arr Tag: anime"], merged!);

        // No change → null (no write).
        var unchanged = ArrTagsSyncService.BuildUpdatedTags(
            ["Mine", "JE Arr Tag: anime"], ["anime"], config);
        Assert.Null(unchanged);

        // Clearing off keeps the stale synced tag.
        var keepOld = new TagSyncConfig { ArrTagsEnabled = true, ArrTagsClearOld = false };
        var kept = ArrTagsSyncService.BuildUpdatedTags(["JE Arr Tag: old"], [], keepOld);
        Assert.Null(kept);
    }

    [Fact]
    public void AudioTags_DisplayNamesAndMergeFold()
    {
        Assert.Equal("English", AudioLanguageTagSyncService.DisplayName("en"));
        Assert.Equal("French", AudioLanguageTagSyncService.DisplayName("fra"));
        Assert.StartsWith("Spanish", AudioLanguageTagSyncService.DisplayName("es"));
        Assert.Equal("XX", AudioLanguageTagSyncService.DisplayName("xx"));

        var config = new TagSyncConfig { AudioLanguageTagsEnabled = true };
        var merged = AudioLanguageTagSyncService.BuildUpdatedTags(
            ["JE Language: German", "Mine"], ["en", "eng", "es"], config);
        Assert.NotNull(merged);
        Assert.Contains("Mine", merged!);
        Assert.Contains("JE Language: English", merged!);
        Assert.DoesNotContain("JE Language: German", merged!);
        // eng folds onto en (TagCompute identity) — one English tag only.
        Assert.Single(merged!, tag => tag.Contains("English"));

        var unchanged = AudioLanguageTagSyncService.BuildUpdatedTags(
            ["JE Language: English"], ["en"], config);
        Assert.Null(unchanged);
    }
}
