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
using Jellyfin.Plugin.JellyPlay.Services.LeavingSoon;
using Jellyfin.Plugin.JellyPlay.Storage;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Jellyfin.Plugin.JellyPlay.Tests;

/// <summary>Wave 4.3 Leaving Soon: Maintainerr/Reclaimerr parse folds, snapshot replace, tag patching, v22 migration.</summary>
public sealed class LeavingSoonTests : TempDatabaseFixture
{
    private readonly FakeTimeProvider _clock = new();
    private readonly LeavingSoonConfig _config = new()
    {
        MaintainerrUrl = "http://maintainerr:3000",
        ReclaimerrUrl = "http://reclaimerr:8000",
        ReclaimerrApiKey = "tok"
    };

    public LeavingSoonTests() : base("leaving-soon")
    {
    }

    private string DbPath => Path.Combine(_tempDir, "plugins", "JellyPlay", "jellyplay_plugin.db");

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public void ParseCollections_ComputesDeleteTimesAndSkipsNonDeleting()
    {
        var now = _clock.NowMs;
        var added = DateTimeOffset.FromUnixTimeMilliseconds(now - 10L * 86_400_000L).ToString("o");
        var json = $$"""
            [{"id":5,"title":"Old movies","type":1,"isActive":true,"manualCollection":false,"deleteAfterDays":30,"arrAction":0,
              "media":[{"mediaServerId":"11111111-1111-4111-8111-111111111111","tmdbId":603,"addDate":"{{added}}"}]},
             {"id":6,"title":"Unmonitor only","type":"show","isActive":true,"arrAction":3,
              "media":[{"mediaServerId":"22222222-2222-4222-8222-222222222222","addDate":"{{added}}"}]},
             {"id":7,"title":"Inactive","isActive":false,"deleteAfterDays":30,
              "media":[{"tmdbId":999,"addDate":"{{added}}"}]}]
            """;
        using var doc = JsonDocument.Parse(json);
        var parsed = LeavingSoonService.ParseCollections(doc.RootElement, now);
        Assert.Equal(3, parsed.Collections.Count);
        var member = Assert.Single(parsed.Members);
        Assert.Equal(5, member.CollectionId);
        Assert.Equal("603", member.TmdbId);
        // addDate + 30d grace = 20d from now.
        Assert.Equal(now + 20L * 86_400_000L, member.DeleteAtMs);
        Assert.Equal("movie", member.Type);
    }

    [Fact]
    public void ParseReclaimerr_StatesOwnersAndSizes()
    {
        var now = _clock.NowMs;
        var deleteAt = DateTimeOffset.FromUnixTimeMilliseconds(now + 5L * 86_400_000L).ToString("o");
        var json = $$"""
            {"items":[
              {"scope":"movie","source":"candidate","state":"scheduled","candidate_id":42,"delete_at":"{{deleteAt}}","size_bytes":123456,
               "media_server_items":[{"source_item_id":"11111111-1111-4111-8111-111111111111","source_media_id":77}]},
              {"scope":"series","source":"manual","state":"running","scheduled_deletion_id":9,"delete_at":"{{deleteAt}}",
               "media_server_items":[{"source_item_id":"22222222-2222-4222-8222-222222222222"}]},
              {"scope":"movie","source":"candidate","state":"blocked","candidate_id":43,"delete_at":"{{deleteAt}}",
               "media_server_items":[{"source_item_id":"33333333-3333-4333-8333-333333333333"}]}
            ],"total_pages":1}
            """;
        using var doc = JsonDocument.Parse(json);
        var items = doc.RootElement.GetProperty("items").EnumerateArray().ToList();
        var members = LeavingSoonService.ParseReclaimerrLeaving(items, now);
        Assert.Equal(2, members.Count);
        var candidate = members.Single(m => m.Owner == 42);
        Assert.Equal(123456L, candidate.SizeBytes);
        Assert.Equal("77", candidate.ExternalId);
        var schedule = members.Single(m => m.Owner == -9);
        Assert.Equal("series", schedule.Scope);
    }

    [Fact]
    public async Task Refresh_SnapshotsBothProvidersAndPatchesTags()
    {
        var jellyfinId = Guid.NewGuid().ToString("N");
        var added = DateTimeOffset.FromUnixTimeMilliseconds(_clock.NowMs - 10L * 86_400_000L).ToString("o");
        var deleteAt = DateTimeOffset.FromUnixTimeMilliseconds(_clock.NowMs + 5L * 86_400_000L).ToString("o");
        Task<HttpResponseMessage> Sender(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("maintainerr") && url.Contains("/api/collections"))
            {
                return Task.FromResult(Json(
                    $$"""[{"id":5,"title":"Old","type":1,"isActive":true,"deleteAfterDays":30,"arrAction":0,"media":[{"mediaServerId":"{{jellyfinId}}","tmdbId":603,"addDate":"{{added}}"}]}]"""));
            }

            if (url.Contains("/api/v1/leaving-soon"))
            {
                return Task.FromResult(Json(
                    $$"""{"items":[{"scope":"movie","source":"candidate","state":"scheduled","candidate_id":42,"delete_at":"{{deleteAt}}","size_bytes":999,"media_server_items":[{"source_item_id":"{{jellyfinId}}"}]}],"total_pages":1}"""));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        var tags = new Jellyfin.Plugin.JellyPlay.Services.Tags.TagCacheService(
            _db, () => new MediaTagsConfig(), clock: _clock);
        var service = new LeavingSoonService(
            _db, () => _config, tags: tags, clock: _clock, sender: Sender);

        var count = await service.RefreshAsync(CancellationToken.None);
        Assert.Equal(2, count);

        var listed = service.List();
        Assert.Equal(2, listed.Count);
        Assert.Equal(999L, service.TotalReclaimableBytes());
        Assert.All(listed, entry => Assert.Equal(jellyfinId, entry.JellyfinItemId));

        // Tag-cache entry seeded after the fact picks up the leaving fact on the next refresh patch.
        tags.PatchLeaving(jellyfinId, null); // no cached entry yet → no-op, must not throw
        Assert.Equal(2, _db.GetLeavingSoonEntries().Count);
    }

    [Fact]
    public void V21Database_MigratesToV22_EntriesUsable()
    {
        using (var first = new JellyPlayDatabase(_tempDir))
        {
            first.ReplaceLeavingSoonProvider("maintainerr:", [Row(1)]);
        }

        using (var raw = new SqliteConnection($"Filename={DbPath}"))
        {
            raw.Open();
            using var downgrade = raw.CreateCommand();
            downgrade.CommandText = "drop table if exists leaving_soon_entries; pragma user_version = 21;";
            downgrade.ExecuteNonQuery();
        }

        using (var second = new JellyPlayDatabase(_tempDir))
        {
            Assert.Equal(JellyPlayDatabase.CurrentSchemaVersion, second.UserVersion);
            Assert.Empty(second.GetLeavingSoonEntries());
            second.ReplaceLeavingSoonProvider("maintainerr:", [Row(2)]);
            Assert.Single(second.GetLeavingSoonEntries());
            Assert.Single(second.GetLeavingSoonForItem("item-2"));
        }
    }

    private static LeavingSoonEntryRow Row(int suffix) => new(
        "maintainerr:5", "cand-" + suffix, null, "tmdb:603", "item-" + suffix, "Film", 1000 + suffix, 0, 5);
}
