using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyPlay.Api;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Services.Ratings;
using Jellyfin.Plugin.JellyPlay.Services.Spoiler;
using Jellyfin.Plugin.JellyPlay.Storage;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Services.Tags;

/// <summary>
/// Extended media-tags engine (Wave 4.1): computes all ten tag groups per
/// library item (quality, genre, language, age rating, named ratings,
/// awards, status, logos, custom rules, people) from host metadata + media
/// streams, caches one payload per item in SQLite, and serves incremental
/// deltas (<c>?since=</c> revision cursor, <c>filterRevision</c> invalidation,
/// <c>knownStrip</c> spoiler-strip digest, <c>facets=1</c> counts) so clients
/// render poster overlays with zero per-card queries. Series/season quality
/// aggregates its episodes under the configured policy; the Matroska
/// language cache memoizes probed container languages by path + file ticks.
/// </summary>
public sealed class TagCacheService
{
    private static readonly JsonSerializerOptions PayloadOptions = new();

    private readonly JellyPlayDatabase _db;
    private readonly Func<MediaTagsConfig> _config;
    private readonly ILibraryManager? _library;
    private readonly MdbListService? _mdblist;
    private readonly ImdbChartsService? _charts;
    private readonly SpoilerGuardService? _spoiler;
    private readonly AwardRibbonsService? _ribbons;
    private readonly ILogger<TagCacheService> _logger;
    private readonly TimeProvider _clock;

    public TagCacheService(
        JellyPlayDatabase db,
        Func<MediaTagsConfig> config,
        ILibraryManager? library = null,
        MdbListService? mdblist = null,
        ImdbChartsService? charts = null,
        SpoilerGuardService? spoiler = null,
        AwardRibbonsService? ribbons = null,
        ILogger<TagCacheService>? logger = null,
        TimeProvider? clock = null)
    {
        _db = db;
        _config = config;
        _library = library;
        _mdblist = mdblist;
        _charts = charts;
        _spoiler = spoiler;
        _ribbons = ribbons;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<TagCacheService>.Instance;
        _clock = clock ?? TimeProvider.System;
    }

    private long NowMs() => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>Digest of every config input that changes computed entries; a mismatch forces a full client snapshot.</summary>
    public string FilterRevision()
    {
        var config = _config();
        var material = string.Join("|", config.SeriesAggregation, config.MinimumResolution, config.MaxLogoTags, config.CustomRulesJson);
        return Digest(material);
    }

    internal static string Digest(string material)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    // ── Build ─────────────────────────────────────────────────────────────

    /// <summary>Rebuilds every entry from the library (scheduled task + admin on-demand); returns the entry count.</summary>
    public async Task<int> BuildAllAsync(CancellationToken cancellationToken)
    {
        if (_library is null || !_config().Enabled)
        {
            return 0;
        }

        var items = _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes =
            [
                BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode, BaseItemKind.BoxSet
            ],
            Recursive = true
        });
        var built = 0;
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item is Episode { IsVirtualItem: true })
            {
                continue;
            }

            try
            {
                var entry = await BuildEntryAsync(item, cancellationToken);
                if (entry is not null)
                {
                    built++;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "JellyPlay tag-cache build failed open for {ItemId}", item.Id);
            }
        }

        return built;
    }

    /// <summary>Builds (and caches) one item's entry; null when the item type carries no tags.</summary>
    public async Task<TagCacheEntryDto?> BuildEntryAsync(BaseItem item, CancellationToken cancellationToken)
    {
        var entry = await ComputeEntryAsync(item, cancellationToken);
        if (entry is null)
        {
            return null;
        }

        Store(entry);
        return entry;
    }

    private void Store(TagCacheEntryDto entry)
    {
        _db.UpsertTagCache(new TagCacheRow(
            entry.ItemId,
            entry.Type,
            entry.TmdbId,
            entry.SeriesId,
            JsonSerializer.Serialize(entry, PayloadOptions),
            entry.Revision,
            entry.Revision));
    }

    /// <summary>The cached entry for one item, building on demand when absent (person items included).</summary>
    public async Task<TagCacheEntryDto?> GetOrBuildAsync(string itemId, CancellationToken cancellationToken)
    {
        var cached = _db.GetTagCache(itemId);
        if (cached is not null)
        {
            return Deserialize(cached.PayloadJson);
        }

        if (_library is null || !Guid.TryParse(itemId, out var guid))
        {
            return null;
        }

        var item = _library.GetItemById(guid);
        return item is null ? null : await BuildEntryAsync(item, cancellationToken);
    }

    /// <summary>
    /// Patches the Leaving fact (status tier 1) on one cached entry without
    /// a rebuild (Wave 4.3): the leaving-soon sweep owns this facet.
    /// </summary>
    public void PatchLeaving(string itemId, TagLeavingDto? leaving)
    {
        var row = _db.GetTagCache(itemId);
        if (row is null)
        {
            return;
        }

        var entry = Deserialize(row.PayloadJson) with { Leaving = leaving };
        _db.UpsertTagCache(new TagCacheRow(
            entry.ItemId, entry.Type, entry.TmdbId, entry.SeriesId,
            JsonSerializer.Serialize(entry, PayloadOptions), entry.Revision, entry.Revision));
    }

    /// <summary>Drops one item's cached entry (library removal hook).</summary>
    public bool Invalidate(string itemId) => _db.DeleteTagCache(itemId);

    // ── Incremental read ──────────────────────────────────────────────────

    /// <summary>One delta page: entries after the cursor (full snapshot on cursor 0 or filter-revision mismatch), spoiler-stripped per viewer.</summary>
    public (IReadOnlyList<TagCacheEntryDto> Entries, string FilterRevision, string StripDigest, bool Full, long HeadRevision)
        GetForViewer(string viewerId, long since, string? filterRevision, int limit)
    {
        var currentRevision = FilterRevision();
        var full = since <= 0 || (filterRevision is not null && filterRevision.Length > 0
            && !string.Equals(filterRevision, currentRevision, StringComparison.Ordinal));
        var rows = _db.GetTagCacheSince(full ? 0 : since, Math.Clamp(limit, 1, 5000));
        var revealed = _spoiler?.RevealedCategories(viewerId) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var revealedRatings = revealed.Contains("ratings");
        var revealedTags = revealed.Contains("tags");
        var entries = rows.Select(row => Deserialize(row.PayloadJson)).Select(entry =>
        {
            var projected = entry;
            if (_spoiler is not null && _spoiler.IsProtected(
                    viewerId, projected.ItemId, projected.SeriesId, null, projected.TmdbId, null))
            {
                projected = SpoilerTagStripper.Strip(projected, revealedRatings, revealedTags);
            }

            return projected with { LookJson = EffectiveLook(projected) };
        }).ToList();
        return (entries, currentRevision, SpoilerTagStripper.Digest(revealedRatings, revealedTags, _spoiler is not null),
            full, _db.GetTagCacheMaxRevision());
    }

    /// <summary>Facet counts over the whole cache (resolution / source / status-label buckets) for client filter chips.</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> Facets()
    {
        var entries = _db.GetTagCacheSince(0, 5000).Select(row => Deserialize(row.PayloadJson)).ToList();
        IReadOnlyDictionary<string, int> Count(Func<TagCacheEntryDto, string?> pick)
            => entries.Select(pick).Where(value => !string.IsNullOrWhiteSpace(value)).Cast<string>()
                .GroupBy(value => value, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        return new Dictionary<string, IReadOnlyDictionary<string, int>>
        {
            ["resolution"] = Count(entry => entry.Stream?.Resolution),
            ["source"] = Count(entry => entry.Stream?.Source),
            ["status"] = Count(entry => entry.Status)
        };
    }

    /// <summary>The admin look override applying to an entry (item scope wins, then its series).</summary>
    public string? EffectiveLook(TagCacheEntryDto entry)
    {
        var direct = _db.GetTagLookOverride(entry.ItemId, "item");
        if (direct is not null)
        {
            return direct.LookJson;
        }

        return entry.SeriesId is { } seriesId ? _db.GetTagLookOverride(seriesId, "series")?.LookJson : null;
    }

    // ── Look overrides (admin) ────────────────────────────────────────────

    public const int MaxLookJsonLength = 8192;

    /// <summary>Upserts one admin look override; null when invalid (scope/shape) or the 500-key cap is reached.</summary>
    public TagLookOverrideRow? UpsertLookOverride(string itemId, string scope, string? lookJson, string updatedBy)
    {
        var normalizedScope = (scope ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(itemId) || normalizedScope is not ("item" or "series")
            || string.IsNullOrWhiteSpace(lookJson) || lookJson.Length > MaxLookJsonLength)
        {
            return null;
        }

        var existing = _db.GetTagLookOverride(itemId, normalizedScope);
        if (existing is null && _db.GetTagLookOverrides().Count >= JellyPlayDatabase.TagLookOverrideCap)
        {
            return null;
        }

        var row = new TagLookOverrideRow(itemId, normalizedScope, lookJson, NowMs(), updatedBy);
        _db.UpsertTagLookOverride(row);
        return row;
    }

    public IReadOnlyList<TagLookOverrideRow> ListLookOverrides() => _db.GetTagLookOverrides();

    public bool DeleteLookOverride(string itemId, string scope)
        => _db.DeleteTagLookOverride(itemId, (scope ?? string.Empty).Trim().ToLowerInvariant());

    // ── Matroska language cache ───────────────────────────────────────────

    /// <summary>Path-hash key for the Matroska cache (SHA-256 hex of the normalized path).</summary>
    public static string PathHash(string path)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.Trim().ToLowerInvariant()))).ToLowerInvariant();

    /// <summary>
    /// Cached container languages for a file when the recorded file ticks
    /// still match; otherwise stores the caller's freshly probed sets.
    /// </summary>
    public (IReadOnlyList<string> Audio, IReadOnlyList<string> Subtitles, IReadOnlyList<string> Sdh) ResolveMatroskaLanguages(
        string path, long fileTicks, Func<(IReadOnlyList<string> Audio, IReadOnlyList<string> Subtitles, IReadOnlyList<string> Sdh)> probe)
    {
        var hash = PathHash(path);
        var cached = _db.GetMatroskaLanguage(hash);
        if (cached is not null && cached.FileTicks == fileTicks)
        {
            return (ParseJsonArray(cached.AudioLanguagesJson), ParseJsonArray(cached.SubtitleLanguagesJson),
                ParseJsonArray(cached.SdhLanguagesJson));
        }

        var probed = probe();
        _db.UpsertMatroskaLanguage(new MatroskaLanguageRow(
            hash, path,
            JsonSerializer.Serialize(probed.Audio),
            JsonSerializer.Serialize(probed.Subtitles),
            JsonSerializer.Serialize(probed.Sdh),
            fileTicks, NowMs()));
        return probed;
    }

    private static IReadOnlyList<string> ParseJsonArray(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // ── Entry computation ─────────────────────────────────────────────────

    private async Task<TagCacheEntryDto?> ComputeEntryAsync(BaseItem item, CancellationToken cancellationToken)
    {
        var config = _config();
        var now = NowMs();
        var type = item.GetType().Name;
        var itemId = item.Id.ToString("N");
        var tmdbId = ProviderId(item, "Tmdb");
        var seriesId = SeriesIdOf(item);
        var series = seriesId is null ? null : _library?.GetItemById(Guid.Parse(seriesId));
        var libraryId = item.GetTopParent()?.Id.ToString("N");
        var genres = (item.Genres?.Length > 0 ? item.Genres : series?.Genres) ?? Array.Empty<string>();

        TagStreamFactsDto? stream = null;
        var audioLanguages = new List<string>();
        var partialAudio = new List<string>();
        var subtitleLanguages = new List<string>();
        var sdhLanguages = new List<string>();
        long? latestEpisodeAdded = null;
        long? latestEpisodeAired = null;
        long? nextEpisodePremiere = null;
        int? seasonPremiereSeason = null;
        long? seasonPremiereAired = null;
        bool? episodeIsLast = null;

        if (item is Person person)
        {
            var people = TagCompute.PeopleTags(
                ToMs(person.PremiereDate), ToMs(person.EndDate),
                person.ProductionLocations?.FirstOrDefault(),
                null, now);
            return Finish(null, item, type, tmdbId, null, seriesId, libraryId, genres,
                audioLanguages, partialAudio, subtitleLanguages, sdhLanguages, stream,
                latestEpisodeAdded, latestEpisodeAired, nextEpisodePremiere,
                seasonPremiereSeason, seasonPremiereAired, episodeIsLast,
                new TagPeopleDto(people.Age, people.DeathDate, people.BirthPlace, people.AgeAtRelease),
                now);
        }

        if (item is Series or Season)
        {
            var scan = ScanEpisodes(item);
            stream = TagCompute.AggregateQuality(scan.Quality, config.SeriesAggregation);
            audioLanguages = scan.AudioLanguages.ToList();
            partialAudio = scan.PartialAudio.ToList();
            subtitleLanguages = scan.Subtitles.ToList();
            sdhLanguages = scan.SdhSubtitles.ToList();
            latestEpisodeAdded = scan.LatestAdded;
            latestEpisodeAired = scan.LatestAired;
            nextEpisodePremiere = scan.NextPremiere;
            seasonPremiereSeason = scan.SeasonPremiereSeason;
            seasonPremiereAired = scan.SeasonPremiereAired;
            if (item is Series seriesItem && seriesItem.Genres?.Length == 0 && scan.FirstGenres.Count > 0)
            {
                genres = scan.FirstGenres.ToArray();
            }
        }
        else if (item is BoxSet)
        {
            var members = ((Folder)item).GetLinkedChildren().Where(member => member is not null).Cast<BaseItem>().ToList();
            var memberQuality = new List<TagCompute.EpisodeQuality>();
            var perMemberAudio = new List<IEnumerable<string?>>();
            foreach (var member in members)
            {
                var facts = StreamFactsFor(member, out var langs);
                memberQuality.Add(new TagCompute.EpisodeQuality(facts, ToMs(member.PremiereDate), 0, 0));
                perMemberAudio.Add(langs.Audio);
                latestEpisodeAdded = Max(latestEpisodeAdded, ToMs(member.DateCreated));
                if (facts is not null)
                {
                    subtitleLanguages.AddRange(langs.Subtitles);
                    sdhLanguages.AddRange(langs.Sdh);
                }
            }

            stream = TagCompute.AggregateQuality(memberQuality, "best");
            var (all, partial) = TagCompute.LanguageCoverage(perMemberAudio);
            audioLanguages = all.ToList();
            partialAudio = partial.ToList();
            subtitleLanguages = subtitleLanguages.Distinct(StringComparer.Ordinal).ToList();
            sdhLanguages = sdhLanguages.Distinct(StringComparer.Ordinal).ToList();
        }
        else
        {
            stream = StreamFactsFor(item, out var langs);
            audioLanguages = langs.Audio.ToList();
            subtitleLanguages = langs.Subtitles.ToList();
            sdhLanguages = langs.Sdh.ToList();
            if (item is Episode episode)
            {
                episodeIsLast = await ResolveEpisodeIsLastAsync(episode, cancellationToken);
            }
        }

        var named = new List<TagNamedRatingDto>();
        if (item.CommunityRating is { } community)
        {
            named.Add(new TagNamedRatingDto("community", community, 10, null));
        }

        if (item.CriticRating is { } critic)
        {
            named.Add(new TagNamedRatingDto("critic", critic, 10, null));
        }

        var awards = new List<string>();
        var imdbId = ProviderId(item, "Imdb");
        if (!string.IsNullOrEmpty(imdbId))
        {
            if (_mdblist is not null)
            {
                try
                {
                    var ratings = await _mdblist.GetRatings(imdbId!);
                    if (ratings is not null)
                    {
                        foreach (var rating in ratings.Ratings)
                        {
                            if (rating.Score is { } score)
                            {
                                named.Add(new TagNamedRatingDto(
                                    rating.Source, score, MdbScaleMax(rating.Source), rating.Votes));
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "JellyPlay tag-cache MDBList enrichment failed open");
                }
            }

            if (_charts is not null)
            {
                try
                {
                    var chart = await _charts.GetTop250();
                    var hit = chart?.Entries.FirstOrDefault(entry =>
                        string.Equals(entry.ImdbId, imdbId, StringComparison.OrdinalIgnoreCase));
                    if (hit is not null)
                    {
                        awards.Add($"IMDb Top 250 #{hit.Rank}");
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "JellyPlay tag-cache chart enrichment failed open");
                }
            }

            // Chart ribbons (Wave 4.3): RT Certified Fresh + Letterboxd Top 250.
            if (_ribbons is not null)
            {
                try
                {
                    var kind = type == "Series" ? "tv" : "movie";
                    var ribbons = await _ribbons.GetRibbonsAsync(kind, tmdbId ?? string.Empty, imdbId, cancellationToken);
                    if (ribbons.CertifiedFresh)
                    {
                        awards.Add("RT Certified Fresh");
                    }

                    if (ribbons.LetterboxdRank is { } rank)
                    {
                        awards.Add($"Letterboxd Top 250 #{rank}");
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "JellyPlay tag-cache ribbon enrichment failed open");
                }
            }
        }

        var logos = LogoFacts(item, series, config);
        var rules = TagCompute.ParseCustomRules(config.CustomRulesJson);
        var itemTags = item.Tags ?? [];
        var custom = rules
            .Where(rule => TagCompute.RuleMatches(rule, genres, itemTags, libraryId))
            .Select(rule => rule.Label)
            .ToList();

        return Finish(null, item, type, tmdbId, series, seriesId, libraryId, genres,
            audioLanguages, partialAudio, subtitleLanguages, sdhLanguages, stream,
            latestEpisodeAdded, latestEpisodeAired, nextEpisodePremiere,
            seasonPremiereSeason, seasonPremiereAired, episodeIsLast,
            people: null, now, named, awards, logos, custom);
    }

    private TagCacheEntryDto Finish(
        TagCacheEntryDto? entry, BaseItem item, string type, string? tmdbId, BaseItem? series,
        string? seriesId, string? libraryId, IEnumerable<string> genres,
        IReadOnlyList<string> audioLanguages, IReadOnlyList<string> partialAudio,
        IReadOnlyList<string> subtitleLanguages, IReadOnlyList<string> sdhLanguages,
        TagStreamFactsDto? stream,
        long? latestEpisodeAdded, long? latestEpisodeAired, long? nextEpisodePremiere,
        int? seasonPremiereSeason, long? seasonPremiereAired, bool? episodeIsLast,
        TagPeopleDto? people, long now,
        IReadOnlyList<TagNamedRatingDto>? named = null,
        IReadOnlyList<string>? awards = null,
        IReadOnlyList<TagLogoDto>? logos = null,
        IReadOnlyList<string>? custom = null)
    {
        var config = _config();
        var effectiveStream = stream;
        if (effectiveStream is not null && !TagCompute.MeetsMinimumResolution(effectiveStream.Resolution, config.MinimumResolution))
        {
            effectiveStream = effectiveStream with { Resolution = null };
        }

        var statusFacts = new TagCompute.StatusFacts(
            Kind: type,
            SeriesStatus: (item as Series)?.Status.ToString() ?? (series as Series)?.Status.ToString(),
            PremiereDate: ToMs(item.PremiereDate),
            DateCreated: ToMs(item.DateCreated),
            LatestEpisodeAdded: latestEpisodeAdded,
            LatestEpisodeAired: latestEpisodeAired,
            NextEpisodePremiere: nextEpisodePremiere,
            EpisodeIsLast: episodeIsLast == true,
            IsSeriesFinale: episodeIsLast == true && (series as Series)?.Status.ToString() == "Ended");
        var status = TagCompute.StatusLabel(statusFacts, now);

        return entry ?? new TagCacheEntryDto(
            ItemId: item.Id.ToString("N"),
            Type: type,
            TmdbId: tmdbId,
            SeriesTmdbId: series is null ? null : ProviderId(series, "Tmdb"),
            SeasonNumber: (item as Episode)?.ParentIndexNumber ?? (item as Season)?.IndexNumber,
            EpisodeNumber: (item as Episode)?.IndexNumber,
            SeriesId: seriesId,
            LibraryId: libraryId,
            Genres: genres.ToList(),
            CommunityRating: ToRatingDouble(item.CommunityRating),
            CriticRating: ToRatingDouble(item.CriticRating),
            OfficialRating: string.IsNullOrWhiteSpace(item.OfficialRating) ? null : item.OfficialRating,
            NamedRatings: named ?? [.. NamedFromItem(item)],
            Awards: awards ?? [],
            Logos: logos ?? [],
            AudioLanguages: audioLanguages,
            PartialAudioLanguages: partialAudio,
            SubtitleLanguages: subtitleLanguages,
            SdhSubtitleLanguages: sdhLanguages,
            Stream: effectiveStream,
            Status: status,
            DateCreated: ToMs(item.DateCreated),
            PremiereDate: ToMs(item.PremiereDate),
            LatestEpisodeAdded: latestEpisodeAdded,
            LatestEpisodeAired: latestEpisodeAired,
            NextEpisodePremiere: nextEpisodePremiere,
            SeasonPremiereSeason: seasonPremiereSeason,
            SeasonPremiereAired: seasonPremiereAired,
            EpisodeIsLast: episodeIsLast,
            CustomTags: custom ?? [],
            People: people,
            Leaving: null,
            LookJson: null,
            Revision: now);
    }

    private static IEnumerable<TagNamedRatingDto> NamedFromItem(BaseItem item)
    {
        if (item.CommunityRating is { } community)
        {
            yield return new TagNamedRatingDto("community", community, 10, null);
        }

        if (item.CriticRating is { } critic)
        {
            yield return new TagNamedRatingDto("critic", critic, 10, null);
        }
    }

    /// <summary>MDBList native scale per source (Roger Ebert is out of 4; RT/Metacritic out of 100).</summary>
    internal static int MdbScaleMax(string? source) => (source ?? string.Empty).ToLowerInvariant() switch
    {
        "rogerebert" or "ebert" => 4,
        "rottentomatoes" or "rtcritics" or "rtaudience" or "metacritic" => 100,
        _ => 10
    };

    private IReadOnlyList<TagLogoDto> LogoFacts(BaseItem item, BaseItem? series, MediaTagsConfig config)
    {
        var max = Math.Clamp(config.MaxLogoTags, 0, 4);
        if (max == 0)
        {
            return [];
        }

        var names = (item.Studios?.Length > 0 ? item.Studios : series?.Studios) ?? Array.Empty<string>();
        return names.Where(name => !string.IsNullOrWhiteSpace(name)).Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(max)
            .Select(name => new TagLogoDto(name, "studio"))
            .ToList();
    }

    private sealed record EpisodeScan(
        List<TagCompute.EpisodeQuality> Quality,
        IReadOnlyList<string> AudioLanguages,
        IReadOnlyList<string> PartialAudio,
        IReadOnlyList<string> Subtitles,
        IReadOnlyList<string> SdhSubtitles,
        IReadOnlyList<string> FirstGenres,
        long? LatestAdded,
        long? LatestAired,
        long? NextPremiere,
        int? SeasonPremiereSeason,
        long? SeasonPremiereAired);

    private EpisodeScan ScanEpisodes(BaseItem container)
    {
        var episodes = _library is null
            ? []
            : _library.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = [BaseItemKind.Episode],
                    ParentId = container.Id,
                    Recursive = true
                })
                .OfType<Episode>()
                .Where(episode => !episode.IsVirtualItem)
                .OrderBy(episode => episode.ParentIndexNumber ?? 0)
                .ThenBy(episode => episode.IndexNumber ?? 0)
                .ToList();

        var quality = new List<TagCompute.EpisodeQuality>();
        var perEpisodeAudio = new List<IEnumerable<string?>>();
        var subtitles = new HashSet<string>(StringComparer.Ordinal);
        var sdh = new HashSet<string>(StringComparer.Ordinal);
        long? latestAdded = null;
        long? latestAired = null;
        long? nextPremiere = null;
        var now = NowMs();
        foreach (var episode in episodes)
        {
            var facts = StreamFactsFor(episode, out var langs);
            quality.Add(new TagCompute.EpisodeQuality(facts, ToMs(episode.PremiereDate),
                episode.ParentIndexNumber ?? 0, episode.IndexNumber ?? 0));
            perEpisodeAudio.Add(langs.Audio);
            foreach (var lang in langs.Subtitles)
            {
                subtitles.Add(lang);
            }

            foreach (var lang in langs.Sdh)
            {
                sdh.Add(lang);
            }

            latestAdded = Max(latestAdded, ToMs(episode.DateCreated));
            var aired = ToMs(episode.PremiereDate);
            if (aired is { } airedMs && airedMs <= now)
            {
                latestAired = Max(latestAired, airedMs);
            }
            else if (aired is { } futureMs && futureMs > now)
            {
                nextPremiere = nextPremiere is null ? futureMs : Math.Min(nextPremiere.Value, futureMs);
            }
        }

        var (all, partial) = TagCompute.LanguageCoverage(perEpisodeAudio);

        // Season premiere: first aired episode of the newest season (Series) or of this season.
        int? premiereSeason = null;
        long? premiereAired = null;
        if (container is Season season)
        {
            var firstAired = episodes
                .Where(episode => ToMs(episode.PremiereDate) is { } at && at <= now)
                .OrderBy(episode => episode.IndexNumber ?? int.MaxValue)
                .Select(episode => ToMs(episode.PremiereDate))
                .FirstOrDefault();
            premiereSeason = season.IndexNumber;
            premiereAired = firstAired;
        }
        else if (container is Series)
        {
            var newestSeason = episodes
                .Where(episode => ToMs(episode.PremiereDate) is { } at && at <= now)
                .GroupBy(episode => episode.ParentIndexNumber ?? 0)
                .OrderByDescending(group => group.Key)
                .FirstOrDefault();
            if (newestSeason is not null)
            {
                premiereSeason = newestSeason.Key;
                premiereAired = newestSeason
                    .OrderBy(episode => episode.IndexNumber ?? int.MaxValue)
                    .Select(episode => ToMs(episode.PremiereDate))
                    .FirstOrDefault();
            }
        }

        return new EpisodeScan(
            quality, all, partial,
            subtitles.OrderBy(lang => lang, StringComparer.Ordinal).ToList(),
            sdh.OrderBy(lang => lang, StringComparer.Ordinal).ToList(),
            episodes.FirstOrDefault()?.Genres ?? [],
            latestAdded, latestAired, nextPremiere, premiereSeason, premiereAired);
    }

    private sealed record StreamLanguages(
        IReadOnlyList<string> Audio,
        IReadOnlyList<string> Subtitles,
        IReadOnlyList<string> Sdh);

    /// <summary>Primary-version stream facts + language sets for one media item (0 sources = all-null facts).</summary>
    private TagStreamFactsDto? StreamFactsFor(BaseItem item, out StreamLanguages languages)
    {
        var empty = new StreamLanguages([], [], []);
        languages = empty;
        IReadOnlyList<MediaSourceInfo> sources;
        try
        {
            sources = item.GetMediaSources(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "JellyPlay tag-cache media-source read failed open for {ItemId}", item.Id);
            return null;
        }

        if (sources.Count == 0)
        {
            return null;
        }

        var primary = sources.FirstOrDefault(source => source.MediaStreams.Any(stream => stream.Type == MediaStreamType.Video))
            ?? sources[0];
        var videoStreams = primary.MediaStreams.Where(stream => stream.Type == MediaStreamType.Video).ToList();
        var video = videoStreams.FirstOrDefault();
        var audioStreams = primary.MediaStreams.Where(stream => stream.Type == MediaStreamType.Audio).ToList();
        var subtitleStreams = primary.MediaStreams.Where(stream => stream.Type == MediaStreamType.Subtitle).ToList();

        var primaryAudio = audioStreams.Where(stream => !TagCompute.IsSecondaryAudio(stream.Title)).ToList();
        var audioPool = primaryAudio.Count > 0 ? primaryAudio : audioStreams;
        var audioLanguages = audioPool
            .Select(stream => TagCompute.NormalizeLanguage(stream.Language))
            .Where(lang => lang is not null).Cast<string>()
            .Distinct(StringComparer.Ordinal).OrderBy(lang => lang, StringComparer.Ordinal).ToList();
        var subtitleLanguages = subtitleStreams
            .Where(stream => !stream.IsForced)
            .Select(stream => TagCompute.NormalizeLanguage(stream.Language))
            .Where(lang => lang is not null).Cast<string>()
            .Distinct(StringComparer.Ordinal).OrderBy(lang => lang, StringComparer.Ordinal).ToList();
        var sdhLanguages = subtitleStreams
            .Where(stream => !stream.IsForced && stream.IsHearingImpaired)
            .Select(stream => TagCompute.NormalizeLanguage(stream.Language))
            .Where(lang => lang is not null).Cast<string>()
            .Distinct(StringComparer.Ordinal).OrderBy(lang => lang, StringComparer.Ordinal).ToList();

        // Matroska language cache: memoize probed container languages by path
        // + file ticks; a replaced file re-probes on the next build.
        if (!string.IsNullOrWhiteSpace(primary.Path) && primary.Path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var fileTicks = new FileInfo(primary.Path).Exists ? File.GetLastWriteTimeUtc(primary.Path).Ticks : 0;
                var resolved = ResolveMatroskaLanguages(primary.Path, fileTicks, () => (audioLanguages, subtitleLanguages, sdhLanguages));
                audioLanguages = resolved.Audio.ToList();
                subtitleLanguages = resolved.Subtitles.ToList();
                sdhLanguages = resolved.Sdh.ToList();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "JellyPlay tag-cache Matroska lookup failed open");
            }
        }

        languages = new StreamLanguages(audioLanguages, subtitleLanguages, sdhLanguages);

        var effectivePath = EffectivePath(primary.Path);
        var resolution = video is null
            ? null
            : TagCompute.ResolutionLabel(video.Width, video.Height, video.IsInterlaced);
        var hdr = video is null ? [] : TagCompute.HdrFormats(
            video.VideoRangeType.ToString(), video.Profile, video.CodecTag);
        var audioLabels = audioPool
            .Select(stream => TagCompute.AudioCodecLabel(
                stream.Codec, stream.Profile, stream.Title, stream.Channels, stream.ChannelLayout))
            .Where(label => label is not null).Cast<string>()
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(TagCompute.AudioRank)
            .ToList();

        return new TagStreamFactsDto(
            Resolution: resolution,
            Interlaced: video?.IsInterlaced ?? false,
            Source: TagCompute.DetectSource(effectivePath, primary.Name),
            Edition: TagCompute.DetectEdition(effectivePath, primary.Name),
            Versions: sources.Count,
            VideoCodecs: videoStreams.Select(stream => TagCompute.VideoCodecLabel(stream.Codec))
                .Where(label => label is not null).Cast<string>().Distinct(StringComparer.Ordinal).ToList(),
            HdrFormats: hdr,
            AudioCodecs: audioLabels,
            RuntimeTicks: primary.RunTimeTicks ?? item.RunTimeTicks,
            AspectRatio: video?.AspectRatio,
            FrameRate: video?.RealFrameRate ?? video?.AverageFrameRate,
            BitrateBps: primary.Bitrate,
            Is3D: primary.Video3DFormat is not null,
            MixedQuality: false);
    }

    /// <summary>.strm sidecar files name the real media path (first line) for source/edition detection.</summary>
    private static string? EffectivePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }

        try
        {
            if (File.Exists(path))
            {
                var firstLine = File.ReadLines(path).FirstOrDefault()?.Trim();
                if (!string.IsNullOrWhiteSpace(firstLine))
                {
                    return firstLine;
                }
            }
        }
        catch (IOException)
        {
            // Unreadable sidecar: fall back to the .strm path itself.
        }

        return path;
    }

    private Task<bool?> ResolveEpisodeIsLastAsync(Episode episode, CancellationToken cancellationToken)
    {
        if (_library is null)
        {
            return Task.FromResult<bool?>(null);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var siblings = _library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Episode],
                ParentId = episode.SeasonId,
                Recursive = false
            })
            .OfType<Episode>()
            .Where(candidate => !candidate.IsVirtualItem && candidate.IndexNumber is not null)
            .ToList();
        if (siblings.Count == 0 || episode.IndexNumber is null)
        {
            return Task.FromResult<bool?>(null);
        }

        var max = siblings.Max(candidate => candidate.IndexNumberEnd ?? candidate.IndexNumber!.Value);
        return Task.FromResult<bool?>((episode.IndexNumberEnd ?? episode.IndexNumber.Value) >= max);
    }

    // ── Small helpers ─────────────────────────────────────────────────────

    private static string? ProviderId(BaseItem item, string kind)
        => item.ProviderIds.TryGetValue(kind, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static string? SeriesIdOf(BaseItem item) => item switch
    {
        Episode episode when episode.SeriesId != Guid.Empty => episode.SeriesId.ToString("N"),
        Season season when season.SeriesId != Guid.Empty => season.SeriesId.ToString("N"),
        Series => item.Id.ToString("N"),
        _ => null
    };

    private static long? ToMs(DateTime? value)
        => value is { } date && date != default ? new DateTimeOffset(DateTime.SpecifyKind(date, DateTimeKind.Utc)).ToUnixTimeMilliseconds() : null;

    private static double? ToRatingDouble(float? value) => value is { } rating ? rating : null;

    private static long? Max(long? a, long? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);

    private static TagCacheEntryDto Deserialize(string payload)
        => JsonSerializer.Deserialize<TagCacheEntryDto>(payload, PayloadOptions)
            ?? throw new InvalidOperationException("corrupt tag-cache payload");
}

/// <summary>
/// Per-user spoiler projection of tag entries (pure): a protected item loses
/// ratings (unless the "ratings" category is revealed), languages and
/// source/edition naming (unless "tags" is revealed). The digest names the
/// strip configuration so clients can cache the verdict (`knownStrip`).
/// </summary>
public static class SpoilerTagStripper
{
    public static TagCacheEntryDto Strip(TagCacheEntryDto entry, bool ratingsRevealed, bool tagsRevealed)
    {
        var result = entry;
        if (!ratingsRevealed)
        {
            result = result with
            {
                CommunityRating = null,
                CriticRating = null,
                NamedRatings = [],
                Awards = []
            };
        }

        if (!tagsRevealed)
        {
            result = result with
            {
                AudioLanguages = [],
                PartialAudioLanguages = [],
                SubtitleLanguages = [],
                SdhSubtitleLanguages = [],
                Stream = result.Stream is { } stream
                    ? stream with { Source = null, Edition = null }
                    : null
            };
        }

        return result;
    }

    /// <summary>Digest of the strip configuration for one viewer class (0x when the guard seam is unwired).</summary>
    public static string Digest(bool ratingsRevealed, bool tagsRevealed, bool guardWired)
    {
        if (!guardWired)
        {
            return "none";
        }

        var fields = new List<string>();
        if (!ratingsRevealed)
        {
            fields.AddRange(["awards", "communityRating", "criticRating", "namedRatings"]);
        }

        if (!tagsRevealed)
        {
            fields.AddRange(["audioLanguages", "partialAudioLanguages", "sdhSubtitleLanguages", "sourceEdition", "subtitleLanguages"]);
        }

        fields.Sort(StringComparer.Ordinal);
        return TagCacheService.Digest(string.Join(",", fields));
    }
}
