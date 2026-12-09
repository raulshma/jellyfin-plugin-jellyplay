using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Services.Spoiler;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using Newtonsoft.Json.Linq;
using SkiaSharp;
using Xunit;

namespace Jellyfin.Plugin.JellyPlay.Tests;

/// <summary>Wave 3.1 Spoiler Guard: protection store, pending cap/promotion, pure folds, payload transform, and the Skia blur.</summary>
public sealed class SpoilerGuardTests : TempDatabaseFixture
{
    private readonly FakeTimeProvider _clock = new();
    private readonly SpoilerConfig _config = new();

    public SpoilerGuardTests() : base("spoiler-guard")
    {
    }

    private SpoilerGuardService Service() => new(_db, () => _config, _clock);

    [Fact]
    public void Protect_Upsert_DisableUnprotect_RoundTrips()
    {
        var service = Service();
        var row = service.Protect("user1", "item-1", "Series", "tmdb-9", null);
        Assert.True(row.Enabled);
        Assert.Equal("series", row.Kind);

        // Re-protecting preserves CreatedAt and re-enables.
        _clock.Advance(TimeSpan.FromMinutes(5));
        service.SetEnabled("user1", "item-1", enabled: false);
        Assert.False(service.IsProtected("user1", "item-1", null, null, null, null));
        _clock.Advance(TimeSpan.FromMinutes(5));
        var again = service.Protect("user1", "item-1", "series", "tmdb-9", null);
        Assert.Equal(row.CreatedAt, again.CreatedAt);
        Assert.True(again.Enabled);

        Assert.True(service.Unprotect("user1", "item-1"));
        Assert.Empty(service.List("user1"));
    }

    [Fact]
    public void IsProtected_MatchesSeriesCollectionAndProviderIds()
    {
        var service = Service();
        service.Protect("user1", "series-1", "series", "111", "222");
        service.Protect("user1", "box-1", "collection", null, null);

        Assert.True(service.IsProtected("user1", "ep-1", "series-1", null, null, null));
        Assert.True(service.IsProtected("user1", "movie-1", null, ["box-1"], null, null));
        Assert.True(service.IsProtected("user1", "replacement", null, null, "111", null));
        Assert.True(service.IsProtected("user1", "replacement", null, null, null, "222"));
        Assert.False(service.IsProtected("user1", "other", "other-series", null, "999", null));
        Assert.False(service.IsProtected("user2", "ep-1", "series-1", null, null, null));
    }

    [Fact]
    public void Pending_CapEvictsOldest_AndPromotionConsumes()
    {
        var service = Service();
        _db.AddSpoilerPending(new SpoilerPendingRow("user1", "tmdb:1", "movie", "One", 100), cap: 3);
        _db.AddSpoilerPending(new SpoilerPendingRow("user1", "tmdb:2", "movie", "Two", 200), cap: 3);
        _db.AddSpoilerPending(new SpoilerPendingRow("user1", "tmdb:3", "movie", "Three", 300), cap: 3);
        _db.AddSpoilerPending(new SpoilerPendingRow("user1", "tmdb:4", "movie", "Four", 400), cap: 3);

        var pending = service.ListPending("user1");
        Assert.Equal(3, pending.Count);
        Assert.DoesNotContain(pending, row => row.ProviderKey == "tmdb:1");

        Assert.True(service.AddPending("user1", "series", "tmdb-77", null, "Show"));
        Assert.Contains(service.ListPending("user1"), row => row.ProviderKey == "tmdb:tmdb-77");

        // Arrival promotion protects and consumes the pending rows.
        Assert.True(service.PromotePending("user1", "arrived-1", "series", "tmdb-77", null));
        Assert.DoesNotContain(service.ListPending("user1"), row => row.ProviderKey == "tmdb:tmdb-77");
        Assert.True(service.IsProtected("user1", "arrived-1", null, null, null, null));
        Assert.False(service.PromotePending("user1", "arrived-2", "series", "tmdb-404", null));
    }

    [Fact]
    public void Overrides_AndAdvancedMode_RoundTrip_UnknownCategoryRejected()
    {
        var service = Service();
        Assert.True(service.SetOverride("user1", "episodeTitles", reveal: true));
        Assert.True(service.SetOverride("user1", SpoilerGuardService.AdvancedNextEpisodeCategory, reveal: true));
        Assert.False(service.SetOverride("user1", "bogusCategory", reveal: true));
        Assert.Contains("episodeTitles", service.RevealedCategories("user1"));
        Assert.True(service.AdvancedMode("user1"));

        Assert.True(service.SetOverride("user1", SpoilerGuardService.AdvancedNextEpisodeCategory, reveal: false));
        Assert.False(service.AdvancedMode("user1"));
    }

    [Fact]
    public void AutoEnableFolds_ArePure()
    {
        var config = new SpoilerConfig { AutoProtectOnLibraryAdd = true };
        Assert.True(SpoilerGuardService.ShouldAutoProtectOnPlaybackStart(config, 1, 1, 0));
        Assert.False(SpoilerGuardService.ShouldAutoProtectOnPlaybackStart(config, 1, 2, 0));
        Assert.False(SpoilerGuardService.ShouldAutoProtectOnPlaybackStart(config, 1, 1, 3));
        Assert.False(SpoilerGuardService.ShouldAutoProtectOnPlaybackStart(config, 2, 1, 0));

        Assert.True(SpoilerGuardService.ShouldAutoProtectOnLibraryAdd(config, "movie", "lib-1"));
        config.AutoProtectLibraryIds = ["lib-2"];
        Assert.False(SpoilerGuardService.ShouldAutoProtectOnLibraryAdd(config, "movie", "lib-1"));
        Assert.True(SpoilerGuardService.ShouldAutoProtectOnLibraryAdd(config, "movie", "lib-2"));
        config.AutoProtectMovies = false;
        Assert.False(SpoilerGuardService.ShouldAutoProtectOnLibraryAdd(config, "movie", "lib-2"));
    }

    [Fact]
    public void PayloadTransform_StripsUnplayedEpisode_KeepsPlayedAndSeriesName()
    {
        var payload = JToken.Parse("""
            {
              "Items": [
                {
                  "Id": "ep-1", "Type": "Episode", "Name": "The Twist Ending", "SeriesId": "series-1",
                  "ParentIndexNumber": 2, "IndexNumber": 7, "Overview": "He dies at the end",
                  "CommunityRating": 8.5, "PremiereDate": "2026-01-01T00:00:00Z",
                  "People": [{ "Name": "Guest Star" }],
                  "Chapters": [
                    { "Name": "Opening", "StartPositionTicks": 0 },
                    { "Name": "The Reveal", "StartPositionTicks": 600000000 }
                  ],
                  "MediaStreams": [{ "Type": "Video", "DisplayTitle": "show.s02e07.finale.mkv" }],
                  "UserData": { "Played": false, "PlaybackPositionTicks": 100 }
                },
                {
                  "Id": "ep-2", "Type": "Episode", "Name": "Already Watched", "SeriesId": "series-1",
                  "ParentIndexNumber": 2, "IndexNumber": 8, "Overview": "Fine to show",
                  "UserData": { "Played": true, "PlaybackPositionTicks": 0 }
                },
                {
                  "Id": "series-1", "Type": "Series", "Name": "The Show Itself",
                  "CommunityRating": 9.0, "UserData": { "Played": false }
                }
              ]
            }
            """);

        SpoilerPayloadTransform.Apply(
            payload,
            item => item["Id"]!.Value<string>() is "ep-1" or "ep-2" or "series-1",
            new HashSet<string>(),
            advancedMode: false);

        var items = (JArray)payload["Items"]!;
        var episode = (JObject)items[0]!;
        Assert.Equal("Season 2, Episode 7", episode["Name"]!.Value<string>());
        Assert.Equal("Spoiler Guard activated", episode["Overview"]!.Value<string>());
        Assert.True(episode["CommunityRating"] is null or { Type: JTokenType.Null });
        Assert.True(episode["PremiereDate"] is null or { Type: JTokenType.Null });
        Assert.Empty((JArray)episode["People"]!);
        var chapters = (JArray)episode["Chapters"]!;
        Assert.Equal("Opening", chapters[0]!["Name"]!.Value<string>());
        Assert.Equal("Chapter 2", chapters[1]!["Name"]!.Value<string>());
        Assert.Equal("Video", episode["MediaStreams"]![0]!["DisplayTitle"]!.Value<string>());

        // Played episode: untouched. Series: name kept, rating cleared.
        Assert.Equal("Already Watched", items[1]!["Name"]!.Value<string>());
        Assert.Equal("The Show Itself", items[2]!["Name"]!.Value<string>());
        Assert.True(((JObject)items[2]!)["CommunityRating"] is null or { Type: JTokenType.Null });
    }

    [Fact]
    public void PayloadTransform_RevealedCategoryAndAdvancedNextEpisode_PassThrough()
    {
        var payload = JToken.Parse("""
            {
              "Items": [
                { "Id": "ep-1", "Type": "Episode", "Name": "First Unwatched", "SeriesId": "s1",
                  "ParentIndexNumber": 1, "IndexNumber": 2, "Overview": "t", "UserData": { "Played": false } },
                { "Id": "ep-2", "Type": "Episode", "Name": "Second Unwatched", "SeriesId": "s1",
                  "ParentIndexNumber": 1, "IndexNumber": 3, "Overview": "t", "UserData": { "Played": false } }
              ]
            }
            """);

        SpoilerPayloadTransform.Apply(
            payload,
            _ => true,
            new HashSet<string> { "episodeTitles" },
            advancedMode: true);

        var items = (JArray)payload["Items"]!;
        // episodeTitles revealed for both; descriptions stripped except on the advanced next episode.
        Assert.Equal("First Unwatched", items[0]!["Name"]!.Value<string>());
        Assert.Equal("Second Unwatched", items[1]!["Name"]!.Value<string>());
        Assert.Equal("t", items[0]!["Overview"]!.Value<string>());
        Assert.Equal("Spoiler Guard activated", items[1]!["Overview"]!.Value<string>());
    }

    [Fact]
    public void Blur_ChangesPixels_Caches_AndPassesThroughUndecodable()
    {
        using var bitmap = new SKBitmap(32, 32);
        for (var x = 0; x < 32; x++)
        for (var y = 0; y < 32; y++)
        {
            bitmap.SetPixel(x, y, x % 2 == 0 ? SKColors.White : SKColors.Black);
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var source = image.Encode(SKEncodedImageFormat.Png, 100);
        var sourceBytes = source.ToArray();

        var blur = new ImageBlurService();
        var blurred = blur.Blur(sourceBytes, radius: 40);
        Assert.NotEqual(sourceBytes, blurred);
        Assert.True(blur.CacheBytes > 0);

        // Cached: a second call returns the identical memoized bytes.
        Assert.Same(blurred, blur.Blur(sourceBytes, radius: 40));

        // Radius clamps into the band.
        Assert.Equal(ImageBlurService.MinRadius, ImageBlurService.ClampRadius(0));
        Assert.Equal(ImageBlurService.MaxRadius, ImageBlurService.ClampRadius(10_000));

        // Undecodable input passes through untouched (fail-open).
        var junk = new byte[] { 1, 2, 3 };
        Assert.Same(junk, blur.Blur(junk, radius: 40));

        // Stock card is a decodable JPEG-ish payload.
        var stock = blur.StockCard();
        Assert.NotEmpty(stock);
        Assert.NotNull(SKBitmap.Decode(stock));
    }
}
