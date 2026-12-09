using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Jellyfin.Plugin.JellyPlay.Api;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Services.Tags;
using Jellyfin.Plugin.JellyPlay.Storage;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Jellyfin.Plugin.JellyPlay.Tests;

/// <summary>Wave 4.1 extended media tags: compute folds, delta/facets/strip reads, look-override cap, Matroska cache, v17 migration.</summary>
public sealed class TagCacheTests : TempDatabaseFixture
{
    private readonly FakeTimeProvider _clock = new();
    private readonly MediaTagsConfig _config = new();

    public TagCacheTests() : base("tag-cache")
    {
    }

    private TagCacheService Service() => new(_db, () => _config, clock: _clock);

    private string DbPath => Path.Combine(_tempDir, "plugins", "JellyPlay", "jellyplay_plugin.db");

    private static TagCacheEntryDto Entry(string itemId, long revision, string? resolution = "1080p", string? status = "Returning")
        => new(
            itemId, "Movie", "42", null, null, null, null, "lib1",
            ["Drama"], 7.5, 83, "PG-13",
            [new TagNamedRatingDto("community", 7.5, 10, null)],
            [], [], ["en"], [], ["en"], [],
            new TagStreamFactsDto(resolution, false, "WEB", null, 1, ["HEVC"], ["HDR10+"], ["DD+"], 3600_0000000L, "16:9", 24, 8_000_000, false, false),
            status, 1000, 2000, null, null, null, null, null, null,
            [], null, null, null, revision);

    private void Seed(params TagCacheEntryDto[] entries)
    {
        foreach (var entry in entries)
        {
            _db.UpsertTagCache(new TagCacheRow(
                entry.ItemId, entry.Type, entry.TmdbId, entry.SeriesId,
                JsonSerializer.Serialize(entry), entry.Revision, entry.Revision));
        }
    }

    // ── Pure compute folds ────────────────────────────────────────────────

    [Fact]
    public void Resolution_LabelsRanksAndMinimumGate()
    {
        Assert.Equal("8K", TagCompute.ResolutionLabel(7680, 4320, false));
        Assert.Equal("4K", TagCompute.ResolutionLabel(3840, 2160, false));
        Assert.Equal("1440p", TagCompute.ResolutionLabel(2560, 1440, false));
        Assert.Equal("1080p", TagCompute.ResolutionLabel(1920, 1080, false));
        Assert.Equal("1080i", TagCompute.ResolutionLabel(1920, 1080, true));
        Assert.Equal("720p", TagCompute.ResolutionLabel(1280, 720, false));
        Assert.Equal("576i", TagCompute.ResolutionLabel(720, 576, true));
        Assert.Equal("480p", TagCompute.ResolutionLabel(854, 480, false));
        Assert.Equal("LOW-RES", TagCompute.ResolutionLabel(640, 360, false));
        Assert.Null(TagCompute.ResolutionLabel(null, null, false));

        Assert.True(TagCompute.ResolutionRank("4K") > TagCompute.ResolutionRank("1080p"));
        Assert.True(TagCompute.MeetsMinimumResolution("1080p", "off"));
        Assert.True(TagCompute.MeetsMinimumResolution("1080p", "1080p"));
        Assert.False(TagCompute.MeetsMinimumResolution("720p", "1080p"));
        Assert.False(TagCompute.MeetsMinimumResolution(null, "off"));
    }

    [Fact]
    public void Source_DiscStructuresTokensAndTitleGuard()
    {
        Assert.Equal("REMUX", TagCompute.DetectSource("/movies/Some Film 2024 REMUX.mkv", null));
        Assert.Equal("WEB", TagCompute.DetectSource("/movies/Some Film 2024 WEBDL.mkv", null));
        Assert.Equal("BluRay", TagCompute.DetectSource("/movies/Some Film 2024/VIDEO_TS/movie.mkv", null));
        Assert.Equal("BluRay", TagCompute.DetectSource("/movies/Film.disc", null));
        Assert.Equal("DVD", TagCompute.DetectSource("/movies/Some Film 2024 DVDRIP.avi", null));
        // Title word "Web" before the year anchor must not read as WEB source.
        Assert.Null(TagCompute.DetectSource("/movies/Web of Lies 2024.mkv", null));
        Assert.Equal("WEB", TagCompute.DetectSource("/movies/Web of Lies 2024 WEBRIP.mkv", null));
    }

    [Fact]
    public void Edition_RecognizedPhrasesOnly()
    {
        Assert.Equal("Director's Cut", TagCompute.DetectEdition("/movies/Film 2024 Director's.Cut.mkv", null));
        Assert.Equal("Extended", TagCompute.DetectEdition("/movies/Film 2024 Extended.mkv", null));
        Assert.Null(TagCompute.DetectEdition("/movies/Film 2024.mkv", null));
    }

    [Fact]
    public void Codecs_HdrAudioRankAndSecondary()
    {
        Assert.Equal("HEVC", TagCompute.VideoCodecLabel("hevc"));
        Assert.Equal("AV1", TagCompute.VideoCodecLabel("av1"));
        Assert.Equal("ProRes", TagCompute.VideoCodecLabel("apch"));
        Assert.Equal("TRUEHD ATMOS", TagCompute.AudioCodecLabel("truehd", "Dolby Atmos", null, 8, "7.1"));
        Assert.Equal("ATMOS", TagCompute.AudioCodecLabel("eac3", "Dolby Atmos", null, 6, "5.1"));
        Assert.Equal("DTS-X", TagCompute.AudioCodecLabel("dts", "DTS:X", null, 8, "7.1"));
        Assert.Equal("DTS-HD MA", TagCompute.AudioCodecLabel("dtshd", "DTS-HD MA", null, 8, "7.1"));
        Assert.Equal("DD+", TagCompute.AudioCodecLabel("eac3", null, null, 6, "5.1"));
        Assert.True(TagCompute.AudioRank("TRUEHD ATMOS") > TagCompute.AudioRank("DD+"));

        Assert.Contains("DV", TagCompute.HdrFormats("DolbyVision", null, "dvhe1"));
        Assert.Contains("HDR10+", TagCompute.HdrFormats("HDR10Plus", null, null));
        Assert.Contains("HLG", TagCompute.HdrFormats("HLG", null, null));
        Assert.Contains("SDR", TagCompute.HdrFormats("SDR", null, null));

        Assert.True(TagCompute.IsSecondaryAudio("Commentary by the director"));
        Assert.True(TagCompute.IsSecondaryAudio("English descriptive audio"));
        Assert.False(TagCompute.IsSecondaryAudio("English"));
        Assert.False(TagCompute.IsSecondaryAudio(null));
    }

    [Fact]
    public void Languages_IdentityAndPartialCoverage()
    {
        Assert.Equal("en", TagCompute.NormalizeLanguage("eng"));
        Assert.Equal("en", TagCompute.NormalizeLanguage("EN"));
        Assert.Equal("fr", TagCompute.NormalizeLanguage("fre"));
        Assert.Equal("es-es", TagCompute.NormalizeLanguage("es-ES"));
        Assert.Equal("es-419", TagCompute.NormalizeLanguage("es-419"));
        Assert.Null(TagCompute.NormalizeLanguage("und"));
        Assert.Null(TagCompute.NormalizeLanguage(null));

        var (all, partial) = TagCompute.LanguageCoverage(
        [
            ["en", "es"],
            ["eng", "fr"],
            ["en", "es", "fr"]
        ]);
        Assert.Equal(["en", "es", "fr"], all);
        Assert.Equal(["es", "fr"], partial); // en is on every episode; es/fr miss one each
    }

    [Fact]
    public void StatusLabels_PriorityTiers()
    {
        var now = _clock.NowMs;
        TagCompute.StatusFacts Facts(string kind, string? seriesStatus, long? premiere, bool last = false, bool finale = false)
            => new(kind, seriesStatus, premiere, null, null, null, null, last, finale);

        Assert.Equal("Coming Soon", TagCompute.StatusLabel(Facts("Movie", null, now + 86400000L), now));
        Assert.Equal("New Movie", TagCompute.StatusLabel(Facts("Movie", null, now - 10L * 86400000L), now));
        Assert.Equal("Returning", TagCompute.StatusLabel(Facts("Series", "Continuing", now - 400L * 86400000L), now));
        Assert.Equal("Ended", TagCompute.StatusLabel(Facts("Series", "Ended", now - 400L * 86400000L), now));
        Assert.Equal("Series Finale", TagCompute.StatusLabel(Facts("Episode", "Ended", now - 400L * 86400000L, last: true, finale: true), now));
        Assert.Equal("Season Finale", TagCompute.StatusLabel(Facts("Episode", "Continuing", now - 400L * 86400000L, last: true), now));
    }

    [Fact]
    public void PeopleTags_AgeDeathAndAgeAtRelease()
    {
        var birth = new DateTimeOffset(1980, 3, 5, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var release = new DateTimeOffset(2010, 9, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var living = TagCompute.PeopleTags(birth, null, "London, UK", release, now);
        Assert.Equal(45, living.Age);
        Assert.Null(living.DeathDate);
        Assert.Equal(30, living.AgeAtRelease);

        var death = new DateTimeOffset(2020, 6, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var deceased = TagCompute.PeopleTags(birth, death, "Paris, FR", release, now);
        Assert.Equal(40, deceased.Age);
        Assert.Equal(death, deceased.DeathDate);
    }

    [Fact]
    public void CustomRules_ParseCapAndMatch()
    {
        var many = JsonSerializer.Serialize(Enumerable.Range(0, 25).Select(i => new Dictionary<string, object?>
        {
            ["label"] = $"Rule {i}",
            ["matchGenres"] = new[] { "Drama" }
        }));
        var parsed = TagCompute.ParseCustomRules(many);
        Assert.Equal(TagCompute.MaxCustomRules, parsed.Count);
        Assert.Empty(TagCompute.ParseCustomRules("{not json"));
        Assert.Empty(TagCompute.ParseCustomRules(null));

        var rule = TagCompute.ParseCustomRules(
            """[{"label":"Cry ones","matchGenres":["Drama"],"libraryId":"lib1"}]""").Single();
        Assert.True(TagCompute.RuleMatches(rule, ["Drama"], [], "lib1"));
        Assert.False(TagCompute.RuleMatches(rule, ["Comedy"], [], "lib1"));
        Assert.False(TagCompute.RuleMatches(rule, ["Drama"], [], "lib2"));
    }

    [Fact]
    public void Aggregation_BestSharedMixedRepresentativeLatest()
    {
        TagStreamFactsDto Facts(string res, string codec, string audio)
            => new(res, false, "WEB", null, 1, [codec], [], [audio], null, null, null, null, false, false);
        var episodes = new List<TagCompute.EpisodeQuality>
        {
            new(Facts("720p", "H264", "DD"), 100, 1, 1),
            new(Facts("4K", "HEVC", "TRUEHD ATMOS"), 200, 1, 2),
            new(Facts("1080p", "HEVC", "DD+"), 300, 1, 3)
        };

        Assert.Equal("4K", TagCompute.AggregateQuality(episodes, "best")!.Resolution);
        Assert.Equal("720p", TagCompute.AggregateQuality(episodes, "representative")!.Resolution);
        Assert.Equal("1080p", TagCompute.AggregateQuality(episodes, "latest")!.Resolution);
        var shared = TagCompute.AggregateQuality(episodes, "shared")!;
        Assert.Null(shared.Resolution);
        Assert.Empty(shared.VideoCodecs);
        var mixed = TagCompute.AggregateQuality(episodes, "mixed")!;
        Assert.Equal("4K", mixed.Resolution);
        Assert.True(mixed.MixedQuality);
        Assert.Null(TagCompute.AggregateQuality([], "best"));
    }

    // ── Service reads ─────────────────────────────────────────────────────

    [Fact]
    public void Delta_FullThenCursorThenFilterMismatchForcesFull()
    {
        var service = Service();
        Seed(Entry("a", 100), Entry("b", 200));

        var (fullEntries, revision, _, full, head) = service.GetForViewer("user1", since: 0, filterRevision: null, limit: 5000);
        Assert.True(full);
        Assert.Equal(2, fullEntries.Count);
        Assert.Equal(200, head);
        Assert.Equal(service.FilterRevision(), revision);

        var (delta, _, _, deltaFull, _) = service.GetForViewer("user1", since: 150, filterRevision: revision, limit: 5000);
        Assert.False(deltaFull);
        Assert.Single(delta);
        Assert.Equal("b", delta[0].ItemId);

        var (forced, _, _, forcedFull, _) = service.GetForViewer("user1", since: 150, filterRevision: "stale-revision", limit: 5000);
        Assert.True(forcedFull);
        Assert.Equal(2, forced.Count);
    }

    [Fact]
    public void Facets_CountResolutionSourceStatus()
    {
        var service = Service();
        Seed(Entry("a", 100), Entry("b", 200, resolution: "4K", status: "Ended"));
        var facets = service.Facets();
        Assert.Equal(1, facets["resolution"]["1080p"]);
        Assert.Equal(1, facets["resolution"]["4K"]);
        Assert.Equal(2, facets["source"]["WEB"]);
        Assert.Equal(1, facets["status"]["Ended"]);
    }

    [Fact]
    public void SpoilerStrip_DropsRatingsAndNamingUnlessRevealed()
    {
        var entry = Entry("a", 100);
        var stripped = SpoilerTagStripper.Strip(entry, ratingsRevealed: false, tagsRevealed: false);
        Assert.Null(stripped.CommunityRating);
        Assert.Empty(stripped.NamedRatings);
        Assert.Empty(stripped.AudioLanguages);
        Assert.Null(stripped.Stream!.Source);
        Assert.Equal("1080p", stripped.Stream.Resolution);

        var revealed = SpoilerTagStripper.Strip(entry, ratingsRevealed: true, tagsRevealed: true);
        Assert.Equal(entry.CommunityRating, revealed.CommunityRating);
        Assert.Equal("WEB", revealed.Stream!.Source);

        Assert.NotEqual(
            SpoilerTagStripper.Digest(false, false, true),
            SpoilerTagStripper.Digest(true, true, true));
        Assert.Equal("none", SpoilerTagStripper.Digest(false, false, false));
    }

    [Fact]
    public void LookOverrides_Cap500AndScopeValidation()
    {
        var service = Service();
        for (var i = 0; i < JellyPlayDatabase.TagLookOverrideCap; i++)
        {
            Assert.NotNull(service.UpsertLookOverride($"item-{i}", "item", "{}", "admin"));
        }

        // 501st new key rejected; updating an existing key at the cap still works.
        Assert.Null(service.UpsertLookOverride("item-new", "item", "{}", "admin"));
        Assert.NotNull(service.UpsertLookOverride("item-0", "item", """{"layout":"bands"}""", "admin"));
        Assert.Equal("""{"layout":"bands"}""", service.EffectiveLook(Entry("item-0", 1)));

        Assert.Null(service.UpsertLookOverride("x", "bogus-scope", "{}", "admin"));
        Assert.Null(service.UpsertLookOverride("x", "item", new string('x', TagCacheService.MaxLookJsonLength + 1), "admin"));
        Assert.True(service.DeleteLookOverride("item-0", "item"));
        Assert.False(service.DeleteLookOverride("item-0", "item"));
    }

    [Fact]
    public void MatroskaCache_ProbeOncePerFileTicks()
    {
        var service = Service();
        var probes = 0;
        (IReadOnlyList<string> Audio, IReadOnlyList<string> Subtitles, IReadOnlyList<string> Sdh) Probe()
        {
            probes++;
            return (["en"], ["en"], []);
        }

        var first = service.ResolveMatroskaLanguages("/media/film.mkv", 100, Probe);
        var second = service.ResolveMatroskaLanguages("/media/film.mkv", 100, Probe);
        var replaced = service.ResolveMatroskaLanguages("/media/film.mkv", 200, Probe);
        Assert.Equal(2, probes);
        Assert.Equal(first.Audio, second.Audio);
        Assert.Equal(first.Audio, replaced.Audio);
    }

    [Fact]
    public void MdbScaleMax_KnownSources()
    {
        Assert.Equal(4, TagCacheService.MdbScaleMax("rogerebert"));
        Assert.Equal(100, TagCacheService.MdbScaleMax("rtcritics"));
        Assert.Equal(10, TagCacheService.MdbScaleMax("imdb"));
        Assert.Equal(10, TagCacheService.MdbScaleMax("somethingelse"));
    }

    // ── Migration ─────────────────────────────────────────────────────────

    [Fact]
    public void V16Database_MigratesToV17_TagTablesUsable()
    {
        using (var first = new JellyPlayDatabase(_tempDir))
        {
            first.UpsertTagCache(new TagCacheRow("keep", "Movie", null, null, "{}", 1, 1));
        }

        using (var raw = new SqliteConnection($"Filename={DbPath}"))
        {
            raw.Open();
            using var downgrade = raw.CreateCommand();
            downgrade.CommandText =
                "drop table if exists tag_cache; drop table if exists tag_look_overrides; " +
                "drop table if exists matroska_language_cache; pragma user_version = 16;";
            downgrade.ExecuteNonQuery();
        }

        using (var second = new JellyPlayDatabase(_tempDir))
        {
            Assert.Equal(JellyPlayDatabase.CurrentSchemaVersion, second.UserVersion);
            second.UpsertTagCache(new TagCacheRow("a", "Movie", "1", null, "{}", 5, 5));
            Assert.Equal(1, second.GetTagCacheCount());
            Assert.NotNull(second.GetTagCacheSince(0, 10).Single());
        }

        using (var third = new JellyPlayDatabase(_tempDir))
        {
            Assert.Equal(JellyPlayDatabase.CurrentSchemaVersion, third.UserVersion);
            Assert.True(third.CheckIntegrity().IntegrityOk);
        }
    }
}
