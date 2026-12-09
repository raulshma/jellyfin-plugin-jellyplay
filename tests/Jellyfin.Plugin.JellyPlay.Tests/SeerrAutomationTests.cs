using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Services.Arr;
using Jellyfin.Plugin.JellyPlay.Services.Seerr;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Jellyfin.Plugin.JellyPlay.Tests;

/// <summary>Wave 3.6: automation folds, collection candidate pick, arr queue parsing, arrival keys.</summary>
public sealed class SeerrAutomationTests : TempDatabaseFixture
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 10, 12, 0, 0, TimeSpan.Zero));

    public SeerrAutomationTests() : base("seerr-automation")
    {
    }

    [Fact]
    public void AutoSeason_InsideLookahead_AndPriorWatchedGate()
    {
        var config = new AutomationsConfig { Enabled = true, AutoSeasonLookaheadEpisodes = 2 };
        Assert.True(SeerrAutomationService.ShouldAutoRequestSeason(config, remainingAfterCurrent: 2, priorPlayedCount: 0, priorEpisodeCount: 5));
        Assert.True(SeerrAutomationService.ShouldAutoRequestSeason(config, remainingAfterCurrent: 0, priorPlayedCount: 0, priorEpisodeCount: 5));
        Assert.False(SeerrAutomationService.ShouldAutoRequestSeason(config, remainingAfterCurrent: 3, priorPlayedCount: 5, priorEpisodeCount: 5));

        config.AutoSeasonRequireAllPriorWatched = true;
        Assert.False(SeerrAutomationService.ShouldAutoRequestSeason(config, remainingAfterCurrent: 0, priorPlayedCount: 3, priorEpisodeCount: 5));
        Assert.True(SeerrAutomationService.ShouldAutoRequestSeason(config, remainingAfterCurrent: 0, priorPlayedCount: 5, priorEpisodeCount: 5));

        config.AutoSeasonEnabled = false;
        Assert.False(SeerrAutomationService.ShouldAutoRequestSeason(config, remainingAfterCurrent: 0, priorPlayedCount: 5, priorEpisodeCount: 5));
    }

    [Fact]
    public void AutoMovie_ThresholdGate_AndRemovalPolicies()
    {
        var config = new AutomationsConfig { AutoMovieEnabled = true, AutoMovieAfterMinutes = 10 };
        Assert.False(SeerrAutomationService.ShouldAutoRequestNextMovie(config, watchedMinutes: 9.5));
        Assert.True(SeerrAutomationService.ShouldAutoRequestNextMovie(config, watchedMinutes: 10));

        Assert.True(SeerrAutomationService.RemovalAllowed("jellyfin", removedFromJellyfin: true, removedFromSeerr: false));
        Assert.False(SeerrAutomationService.RemovalAllowed("jellyfin", removedFromJellyfin: false, removedFromSeerr: true));
        Assert.True(SeerrAutomationService.RemovalAllowed("seerr", removedFromJellyfin: false, removedFromSeerr: true));
        Assert.True(SeerrAutomationService.RemovalAllowed("both", removedFromJellyfin: true, removedFromSeerr: true));
        Assert.False(SeerrAutomationService.RemovalAllowed("both", removedFromJellyfin: true, removedFromSeerr: false));
        Assert.False(SeerrAutomationService.RemovalAllowed("never", removedFromJellyfin: true, removedFromSeerr: true));
        Assert.False(SeerrAutomationService.RemovalAllowed("bogus", removedFromJellyfin: true, removedFromSeerr: true));
    }

    [Fact]
    public void NextCollectionCandidate_SkipsUnreleasedAndInLibrary()
    {
        var collection = JObject.Parse("""
            { "parts": [
              { "id": 101, "release_date": "2020-01-01" },
              { "id": 102, "release_date": "2022-01-01" },
              { "id": 103, "release_date": "2024-01-01" },
              { "id": 104, "release_date": "2099-01-01" }
            ] }
            """);
        // Current is 101; 102 already in library → next is 103.
        Assert.Equal(103, SeerrAutomationService.NextCollectionCandidate(
            collection, "101", _clock.GetUtcNow(), inLibrary: id => id == 102));
        // Without the library predicate the immediate successor wins.
        Assert.Equal(102, SeerrAutomationService.NextCollectionCandidate(collection, "101", _clock.GetUtcNow()));
        // Last released part → nothing further (2099 is unreleased).
        Assert.Null(SeerrAutomationService.NextCollectionCandidate(collection, "103", _clock.GetUtcNow()));
        // Unknown current movie → null.
        Assert.Null(SeerrAutomationService.NextCollectionCandidate(collection, "999", _clock.GetUtcNow()));
    }

    [Fact]
    public void ParseQueueRecords_FractionAndKeys()
    {
        var records = JArray.Parse("""
            [
              { "size": 1000, "sizeleft": 250, "status": "downloading", "movie": { "tmdbId": 42 } },
              { "size": 0, "sizeleft": 0, "status": "importing", "movie": { "tmdbId": 43 } },
              { "size": 500, "sizeleft": 500, "movie": { "tmdbId": 44 } }
            ]
            """);
        var rows = ArrProgressService.ParseQueueRecords(ArrKinds.Radarr, records);
        Assert.Equal(3, rows.Count);
        Assert.Equal(("tmdb:42", 0.75), (rows[0].Key, rows[0].Fraction));
        Assert.Equal(0.0, rows[1].Fraction);
        Assert.Equal("importing", rows[1].State);
        Assert.Equal(0.0, rows[2].Fraction);

        var sonarrRecords = JArray.Parse("""
            [ { "size": 200, "sizeleft": 100, "series": { "tvdbId": 77 } } ]
            """);
        var sonarrRows = ArrProgressService.ParseQueueRecords(ArrKinds.Sonarr, sonarrRecords);
        Assert.Equal("tvdb:77", sonarrRows.Single().Key);
        Assert.Equal(0.5, sonarrRows.Single().Fraction);
    }

    [Fact]
    public void ParseArrivalKey_ByKind()
    {
        var movieRecord = JObject.Parse("""{ "movie": { "tmdbId": 42 } }""");
        var (movieKey, movieKind) = ArrArrivalService.ParseArrivalKey(ArrKinds.Radarr, movieRecord);
        Assert.Equal("tmdb:42", movieKey);
        Assert.Equal("movie", movieKind);

        var seriesRecord = JObject.Parse("""{ "series": { "tvdbId": 77 } }""");
        var (seriesKey, seriesKind) = ArrArrivalService.ParseArrivalKey(ArrKinds.Sonarr, seriesRecord);
        Assert.Equal("tvdb:77", seriesKey);
        Assert.Equal("series", seriesKind);

        var (missing, _) = ArrArrivalService.ParseArrivalKey(ArrKinds.Radarr, JObject.Parse("{}"));
        Assert.Null(missing);
    }

    [Fact]
    public async Task ArrProgress_FetchesQueueThroughSenderAndFiltersKeys()
    {
        var box = SecretBox.LoadOrCreate(_tempDir);
        ArrSender sender = (request, _) =>
        {
            Assert.Contains("/api/v3/queue", request.RequestUri!.ToString());
            var json = """
                { "records": [
                  { "size": 1000, "sizeleft": 500, "status": "downloading", "movie": { "tmdbId": 42 } },
                  { "size": 1000, "sizeleft": 100, "status": "downloading", "movie": { "tmdbId": 43 } }
                ] }
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json)
            });
        };
        var bridge = new ArrBridgeService(_db, box, sender, NullLogger<ArrBridgeService>.Instance, _clock);
        var serverId = bridge.SaveServer(0, "Radarr", "Main", "http://arr:7878/", "secret-key", enabled: true);
        var service = new ArrProgressService(bridge, sender, NullLogger<ArrProgressService>.Instance, _clock);

        var server = bridge.ResolveServer(serverId, ArrKinds.Radarr);
        Assert.NotNull(server);
        var rows = await service.FetchQueueAsync(server!, CancellationToken.None);
        Assert.Equal(2, rows.Count);

        var filtered = await service.GetProgressAsync(["tmdb:43"], CancellationToken.None);
        var only = Assert.Single(filtered);
        Assert.Equal("tmdb:43", only.Key);
        Assert.Equal(0.9, only.Fraction);
    }
}
