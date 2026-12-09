using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Services.Ratings;
using Jellyfin.Plugin.JellyPlay.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Jellyfin.Plugin.JellyPlay.Tests;

/// <summary>Wave 4.3 Wikidata: SPARQL grouping folds, query shapes, ribbons folds, cache freshness, v20 migration.</summary>
public sealed class WikidataTests : TempDatabaseFixture
{
    private readonly FakeTimeProvider _clock = new();
    private readonly WikidataConfig _config = new();

    public WikidataTests() : base("wikidata")
    {
    }

    private string DbPath => Path.Combine(_tempDir, "plugins", "JellyPlay", "jellyplay_plugin.db");

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public void ParseResults_GroupsRecipientsAndWorks()
    {
        var titleJson = """
            {"results":{"bindings":[
              {"awardLabel":{"value":"Academy Award for Best Picture"},"result":{"value":"Won"},"year":{"value":"1995"},"personLabel":{"value":"Producer One"}},
              {"awardLabel":{"value":"Academy Award for Best Picture"},"result":{"value":"Won"},"year":{"value":"1995"},"personLabel":{"value":"Producer Two"}},
              {"awardLabel":{"value":"Palme d'Or"},"result":{"value":"Nominated"},"personLabel":{"value":"Director A"}}
            ]}}
            """;
        using var doc = JsonDocument.Parse(titleJson);
        var awards = WikidataAwardsService.ParseResults(doc, isPerson: false);
        Assert.Equal(2, awards.Count);
        var bestPicture = awards.Single(a => a.Award.Contains("Best Picture"));
        Assert.Equal("Won", bestPicture.Result);
        Assert.Equal(1995, bestPicture.Year);
        Assert.Equal(["Producer One", "Producer Two"], bestPicture.Recipients);
        Assert.Empty(bestPicture.Works);

        var personJson = """
            {"results":{"bindings":[
              {"awardLabel":{"value":"Cannes Best Actress"},"result":{"value":"Won"},"year":{"value":"2001"},"workLabel":{"value":"The Film"}}
            ]}}
            """;
        using var personDoc = JsonDocument.Parse(personJson);
        var personAwards = WikidataAwardsService.ParseResults(personDoc, isPerson: true);
        var won = Assert.Single(personAwards);
        Assert.Equal(["The Film"], won.Works);
        Assert.Empty(won.Recipients);
    }

    [Fact]
    public void Queries_UseProviderPropertiesAndEscape()
    {
        var movie = WikidataAwardsService.BuildTitleQuery("movie", "603");
        Assert.Contains("wdt:P4947", movie);
        Assert.Contains("P1686", movie);
        var tv = WikidataAwardsService.BuildTitleQuery("tv", "1399");
        Assert.Contains("wdt:P4983", tv);
        var person = WikidataAwardsService.BuildPersonQuery("31");
        Assert.Contains("wdt:P4985", person);
        Assert.Equal("a\\\"b", WikidataAwardsService.EscapeSparqlString("a\"b"));
    }

    [Fact]
    public async Task Service_FetchesCachesAndServesFresh()
    {
        var calls = 0;
        Task<HttpResponseMessage> Sender(HttpRequestMessage request, CancellationToken ct)
        {
            calls++;
            Assert.Contains("query.wikidata.org", request.RequestUri!.ToString());
            return Task.FromResult(Json(
                """{"results":{"bindings":[{"awardLabel":{"value":"Oscar"},"result":{"value":"Won"},"year":{"value":"2000"}}]}}"""));
        }

        var service = new WikidataAwardsService(_db, () => _config, clock: _clock, sender: Sender);
        var first = await service.GetTitleAwardsAsync("movie", "603", CancellationToken.None);
        Assert.True(first.Found);
        Assert.Equal("Oscar", first.Awards.Single().Award);
        Assert.Equal(1, calls);

        var cached = await service.GetTitleAwardsAsync("movie", "603", CancellationToken.None);
        Assert.True(cached.Found);
        Assert.Equal(1, calls);

        // After the 30d hit TTL the entry refetches.
        _clock.Advance(TimeSpan.FromDays(31));
        await service.GetTitleAwardsAsync("movie", "603", CancellationToken.None);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Ribbons_CertifiedFoldAndListRank()
    {
        Assert.True(AwardRibbonsService.IsCertifiedFresh(
            [new RatingEntry("tomatoes", 95, 100, null, Certified: true)]));
        Assert.False(AwardRibbonsService.IsCertifiedFresh(
            [new RatingEntry("tomatoes", 95, 100, null)]));
        Assert.False(AwardRibbonsService.IsCertifiedFresh(
            [new RatingEntry("imdb", 8, 100, null, Certified: true)]));

        var ranks = MdbListService.ParseAwardList("""
            {"movies":[{"rank":1000,"ids":{"tmdb":603}},{"rank":2000,"tmdb_id":"27205"}],
             "shows":[{"rank":3,"ids":{"tmdb":"1399"}}]}
            """);
        Assert.Equal(1, ranks["movie:603"]);
        Assert.Equal(2, ranks["movie:27205"]);
        Assert.Equal(3, ranks["tv:1399"]);
        Assert.Throws<JsonException>(() => MdbListService.ParseAwardList("{}"));
        Assert.True(MdbListService.IsValidListId("abdulwahabaa/letterboxd-top-250"));
        Assert.False(MdbListService.IsValidListId("https://evil.example/x"));
        Assert.False(MdbListService.IsValidListId(""));
    }

    [Fact]
    public async Task RibbonsService_ComposesBothLegs()
    {
        var service = new AwardRibbonsService(
            () => new WikidataConfig(),
            ratingsProbe: _ => Task.FromResult<RatingsResult?>(
                new RatingsResult("tt1", [new RatingEntry("rottentomatoes", 98, 10, null, Certified: true)])),
            listProbe: _ => Task.FromResult<IReadOnlyDictionary<string, int>?>(
                new Dictionary<string, int> { ["movie:603"] = 7 }));

        var ribbons = await service.GetRibbonsAsync("movie", "603", "tt1", CancellationToken.None);
        Assert.True(ribbons.CertifiedFresh);
        Assert.Equal(7, ribbons.LetterboxdRank);

        var none = await service.GetRibbonsAsync("tv", "999", null, CancellationToken.None);
        Assert.False(none.CertifiedFresh);
        Assert.Null(none.LetterboxdRank);
    }

    [Fact]
    public void V19Database_MigratesToV20_AwardsTableUsable()
    {
        using (var first = new JellyPlayDatabase(_tempDir))
        {
            first.UpsertWikidataAwards(new Jellyfin.Plugin.JellyPlay.Storage.Models.WikidataAwardsCacheRow("movie:1", true, "[]", 1));
        }

        using (var raw = new SqliteConnection($"Filename={DbPath}"))
        {
            raw.Open();
            using var downgrade = raw.CreateCommand();
            downgrade.CommandText = "drop table if exists wikidata_awards_cache; pragma user_version = 19;";
            downgrade.ExecuteNonQuery();
        }

        using (var second = new JellyPlayDatabase(_tempDir))
        {
            Assert.Equal(JellyPlayDatabase.CurrentSchemaVersion, second.UserVersion);
            Assert.Null(second.GetWikidataAwards("movie:1"));
            second.UpsertWikidataAwards(new Jellyfin.Plugin.JellyPlay.Storage.Models.WikidataAwardsCacheRow("movie:2", false, "[]", 2));
            Assert.NotNull(second.GetWikidataAwards("movie:2"));
        }
    }
}
