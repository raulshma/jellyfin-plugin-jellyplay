using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Services.Dtdd;
using Jellyfin.Plugin.JellyPlay.Storage;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Jellyfin.Plugin.JellyPlay.Tests;

/// <summary>Wave 4.3 DTDD: search/detail folds, freshness windows, budget guard, cached round-trip, v19 migration.</summary>
public sealed class DtddTests : TempDatabaseFixture
{
    private readonly FakeTimeProvider _clock = new();
    private readonly DtddConfig _config = new() { ApiKey = "test-key" };

    public DtddTests() : base("dtdd")
    {
    }

    private string DbPath => Path.Combine(_tempDir, "plugins", "JellyPlay", "jellyplay_plugin.db");

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public void Folds_SearchMatchTopicStatsAndCatalog()
    {
        var search = """[{"id":11,"itemTypeName":"movie"},{"id":22,"itemTypeName":"tv"}]""";
        Assert.Equal(11, DtddService.ParseSearchMatch(search, "movie"));
        Assert.Equal(22, DtddService.ParseSearchMatch(search, "tv"));
        Assert.Null(DtddService.ParseSearchMatch("[]", "movie"));
        Assert.Null(DtddService.ParseSearchMatch("{}", "movie"));

        var detail = """{"name":"The Film","topicItemStats":[{"topicId":1,"topicName":"A dog dies","yesSum":91,"noSum":9},{"topicId":2,"topicName":"Sex","yesSum":0,"noSum":0},{"topicId":3,"topicName":"Gore","yesSum":10,"noSum":90}]}""";
        var topics = DtddService.ParseTopicStats(detail);
        Assert.Equal(2, topics.Count);
        Assert.Equal("A dog dies", topics[0].Name);
        Assert.Equal(91, topics[0].YesPercent);
        Assert.Equal("The Film", DtddService.ParseDetailName(detail));

        var catalog = DtddService.FoldCatalog(
            """[{"id":1,"name":"A dog dies","topicCategoryId":7}]""",
            """[{"id":7,"name":"Animals","topicSuperCategoryId":3}]""",
            """[{"id":3,"shortName":"Violence"}]""");
        var topic = Assert.Single(catalog);
        Assert.Equal("Animals", topic.Category);
        Assert.Equal("Violence", topic.Group);
    }

    [Fact]
    public void Freshness_WindowsByOutcome()
    {
        var now = _clock.NowMs;
        Assert.True(DtddService.IsFresh(true, true, now - (long)TimeSpan.FromDays(29).TotalMilliseconds, now));
        Assert.False(DtddService.IsFresh(true, true, now - (long)TimeSpan.FromDays(31).TotalMilliseconds, now));
        Assert.True(DtddService.IsFresh(false, true, now - (long)TimeSpan.FromDays(13).TotalMilliseconds, now));
        Assert.False(DtddService.IsFresh(false, true, now - (long)TimeSpan.FromDays(15).TotalMilliseconds, now));
        Assert.True(DtddService.IsFresh(false, false, now - (long)TimeSpan.FromMinutes(30).TotalMilliseconds, now));
        Assert.False(DtddService.IsFresh(false, false, now - (long)TimeSpan.FromHours(2).TotalMilliseconds, now));
    }

    [Fact]
    public async Task Service_FetchesCachesAndBudgetGuards()
    {
        var calls = 0;
        Task<HttpResponseMessage> Sender(HttpRequestMessage request, CancellationToken ct)
        {
            calls++;
            var url = request.RequestUri!.ToString();
            if (url.Contains("/items?tmdb="))
            {
                var response = Json("""[{"id":42,"itemTypeName":"movie"}]""");
                response.Headers.Add("x-ratelimit-remaining-month", "50");
                response.Headers.Add("x-ratelimit-limit-month", "5000");
                return Task.FromResult(response);
            }

            return Task.FromResult(Json(
                """{"name":"The Film","topicItemStats":[{"topicId":1,"topicName":"A dog dies","yesSum":91,"noSum":9}]}"""));
        }

        var config = new DtddConfig { ApiKey = "k", MonthlyReserve = 100 };
        var service = new DtddService(_db, () => config, clock: _clock, sender: Sender);

        var warnings = await service.GetWarningsAsync("movie", "603", CancellationToken.None);
        Assert.True(warnings.Found, $"calls={calls} confirmed={warnings.Confirmed}");
        Assert.Equal(91, warnings.Topics.Single().YesPercent);
        Assert.Equal(2, calls);

        // Cached hit: no more upstream calls.
        var cached = await service.GetWarningsAsync("movie", "603", CancellationToken.None);
        Assert.True(cached.Found);
        Assert.Equal(2, calls);

        // Budget at reserve (50 ≤ 100): a fresh title is NOT fetched.
        var skipped = await service.GetWarningsAsync("movie", "999", CancellationToken.None);
        Assert.False(skipped.Confirmed);
        Assert.Equal(2, calls);

        var usage = service.GetUsage();
        Assert.Equal(50, usage.RemainingMonth);
        Assert.Equal(5000, usage.LimitMonth);
    }

    [Fact]
    public async Task Service_ConfirmedMissCachesNegative()
    {
        Task<HttpResponseMessage> Sender(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(Json("[]"));

        var service = new DtddService(_db, () => _config, clock: _clock, sender: Sender);
        var warnings = await service.GetWarningsAsync("tv", "777", CancellationToken.None);
        Assert.False(warnings.Found);
        Assert.True(warnings.Confirmed);

        var row = _db.GetDtddCache("tv", "777");
        Assert.NotNull(row);
        Assert.False(row!.Found);
        Assert.True(row.Confirmed);
    }

    [Fact]
    public void V18Database_MigratesToV19_DtddTablesUsable()
    {
        using (var first = new JellyPlayDatabase(_tempDir))
        {
            first.UpsertDtddCache(new DtddCacheRow("movie", "1", true, true, 5, "n", "[]", 1));
        }

        using (var raw = new SqliteConnection($"Filename={DbPath}"))
        {
            raw.Open();
            using var downgrade = raw.CreateCommand();
            downgrade.CommandText =
                "drop table if exists dtdd_cache; drop table if exists dtdd_catalog; pragma user_version = 18;";
            downgrade.ExecuteNonQuery();
        }

        using (var second = new JellyPlayDatabase(_tempDir))
        {
            Assert.Equal(JellyPlayDatabase.CurrentSchemaVersion, second.UserVersion);
            second.UpsertDtddCache(new DtddCacheRow("movie", "2", false, true, null, "", "[]", 2));
            Assert.NotNull(second.GetDtddCache("movie", "2"));
            second.UpsertDtddCatalog("[]", 3);
            Assert.NotNull(second.GetDtddCatalog());
        }
    }
}
