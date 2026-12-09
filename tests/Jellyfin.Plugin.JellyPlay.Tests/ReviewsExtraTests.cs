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
using Jellyfin.Plugin.JellyPlay.Services.Reviews;
using Jellyfin.Plugin.JellyPlay.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Jellyfin.Plugin.JellyPlay.Tests;

/// <summary>Wave 4.3 AniList/translation: sanitize + parse folds, chunk planning, cache round-trip, v21 migration.</summary>
public sealed class ReviewsExtraTests : TempDatabaseFixture
{
    private readonly FakeTimeProvider _clock = new();
    private readonly ReviewsExtraConfig _config = new() { LibreTranslateUrl = "http://localhost:5000" };

    public ReviewsExtraTests() : base("reviews-extra")
    {
    }

    private string DbPath => Path.Combine(_tempDir, "plugins", "JellyPlay", "jellyplay_plugin.db");

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public void Sanitize_StripsMarkdownHtmlAndMasksSpoilers()
    {
        var body = "Great **show**! ![img](http://x/y.png) [link](http://x) <b>bold</b> ~!secret ending!~ done";
        var cleaned = AniListReviewsService.SanitizeBody(body);
        Assert.Contains("Great **show**!", cleaned);
        Assert.Contains("link", cleaned);
        Assert.Contains("bold", cleaned);
        Assert.Contains("[spoiler hidden]", cleaned);
        Assert.DoesNotContain("secret ending", cleaned);
        Assert.DoesNotContain("http://x", cleaned);
        Assert.DoesNotContain("<b>", cleaned);
        Assert.Equal(string.Empty, AniListReviewsService.SanitizeBody("   "));
    }

    [Fact]
    public void Parse_ExtractsReviewsWithUserAndScore()
    {
        var json = """
            {"data":{"Media":{"siteUrl":"https://anilist.co/anime/1","reviews":{"nodes":[
              {"summary":"Good","score":80,"rating":10,"ratingAmount":3,"createdAt":"2024-01-01","siteUrl":"https://anilist.co/review/9","user":{"name":"Kai","siteUrl":"https://anilist.co/user/2"},"body":"<p>Nice ~!twist!~</p>"}
            ]}}}}
            """;
        using var doc = JsonDocument.Parse(json);
        var result = AniListReviewsService.Parse(doc.RootElement);
        var review = Assert.Single(result.Reviews);
        Assert.Equal("Kai", review.Author);
        Assert.Equal(80, review.Score);
        Assert.Equal(10, review.Rating);
        Assert.Contains("[spoiler hidden]", review.Body);
        Assert.Equal("https://anilist.co/anime/1", result.SiteUrl);
    }

    [Fact]
    public void Chunks_PlanAndReassemblePreserveParagraphs()
    {
        var text = "First para\n\nSecond para here";
        var (toTranslate, _) = TranslationService.PlanChunks(text);
        Assert.Equal(["First para", "Second para here"], toTranslate);
        var reassembled = TranslationService.Reassemble(text, ["Primero", "Segundo"]);
        Assert.Equal("Primero\n\nSegundo", reassembled);
    }

    [Fact]
    public async Task Translation_CachesAndSkipsSecondCall()
    {
        var calls = 0;
        Task<HttpResponseMessage> Sender(HttpRequestMessage request, CancellationToken ct)
        {
            calls++;
            // Echo translatedText in the LibreTranslate shape.
            return Task.FromResult(Json("""{"translatedText":["Hola mundo"]}"""));
        }

        var service = new TranslationService(_db, () => _config, clock: _clock, sender: Sender);
        var first = await service.TranslateAsync("Hello world", "es", CancellationToken.None);
        Assert.Equal("Hola mundo", first);
        Assert.Equal(1, calls);

        var cached = await service.TranslateAsync("Hello world", "es", CancellationToken.None);
        Assert.Equal("Hola mundo", cached);
        Assert.Equal(1, calls);

        // Unconfigured instance → null (clients keep the original).
        var off = new TranslationService(
            _db, () => new ReviewsExtraConfig { LibreTranslateUrl = "" }, clock: _clock, sender: Sender);
        Assert.Null(await off.TranslateAsync("Hello world", "es", CancellationToken.None));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void ClearExpired_PrunesAgedRows()
    {
        var service = new TranslationService(_db, () => _config, clock: _clock);
        var now = _clock.NowMs;
        _db.UpsertTranslation(TranslationService.CacheKey("es", "old"), "es", "viejo", now - (long)TimeSpan.FromDays(40).TotalMilliseconds);
        _db.UpsertTranslation(TranslationService.CacheKey("es", "new"), "es", "nuevo", now);
        Assert.Equal(1, service.ClearExpired(TimeSpan.FromDays(30)));
        Assert.Null(_db.GetTranslation(TranslationService.CacheKey("es", "old")));
        Assert.Equal("nuevo", _db.GetTranslation(TranslationService.CacheKey("es", "new")));
    }

    [Fact]
    public void V20Database_MigratesToV21_TranslationTableUsable()
    {
        using (var first = new JellyPlayDatabase(_tempDir))
        {
            first.UpsertTranslation("k", "es", "hola", 1);
        }

        using (var raw = new SqliteConnection($"Filename={DbPath}"))
        {
            raw.Open();
            using var downgrade = raw.CreateCommand();
            downgrade.CommandText = "drop table if exists translation_cache; pragma user_version = 20;";
            downgrade.ExecuteNonQuery();
        }

        using (var second = new JellyPlayDatabase(_tempDir))
        {
            Assert.Equal(JellyPlayDatabase.CurrentSchemaVersion, second.UserVersion);
            Assert.Null(second.GetTranslation("k"));
            second.UpsertTranslation("k2", "de", "hallo", 2);
            Assert.Equal("hallo", second.GetTranslation("k2"));
        }
    }
}
