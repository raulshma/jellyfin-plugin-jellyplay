using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Storage;
using Jellyfin.Plugin.JellyPlay.Storage.Models;

namespace Jellyfin.Plugin.JellyPlay.Services.Spoiler;

/// <summary>
/// Spoiler Guard domain service (Wave 3.1): per-user protections, pending
/// Seerr pre-arms, category overrides, and the pure auto-enable folds the
/// playback/library hooks consume. Image treatment lives in
/// <see cref="ImageBlurService"/>; response shaping lives in the middleware's
/// <see cref="SpoilerPayloadTransform"/> — this service owns only state.
/// </summary>
public sealed class SpoilerGuardService
{
    public const string KindSeries = "series";
    public const string KindMovie = "movie";
    public const string KindCollection = "collection";

    /// <summary>Pending pre-arm cap per user (oldest evicted past it).</summary>
    public const int PendingCapPerUser = 500;

    /// <summary>Category keys a user may individually reveal despite protection.</summary>
    public static readonly IReadOnlyList<string> Categories =
    [
        "descriptions", "episodeTitles", "seasonTitles", "chapterTitles", "cast",
        "ratings", "airDates", "tags", "reviews", "seekPreviews", "seasonPosters"
    ];

    /// <summary>Advanced-mode reveal scope key (reveal just the next unwatched episode).</summary>
    public const string AdvancedNextEpisodeCategory = "advancedNextEpisode";

    private readonly JellyPlayDatabase _db;
    private readonly Func<SpoilerConfig> _config;
    private readonly TimeProvider _clock;

    public SpoilerGuardService(JellyPlayDatabase db, Func<SpoilerConfig> config, TimeProvider? clock = null)
    {
        _db = db;
        _config = config;
        _clock = clock ?? TimeProvider.System;
    }

    public bool Enabled => _config().Enabled;

    /// <summary>Provider-key spelling shared by pending rows and promotion matching ("tmdb:123" / "tvdb:456").</summary>
    public static string ProviderKey(string provider, string id)
        => provider.Trim().ToLowerInvariant() + ":" + id.Trim();

    /// <summary>The provider keys an item's ids produce (tmdb first, tvdb second; blanks skipped).</summary>
    public static IReadOnlyList<string> ProviderKeys(string? tmdbId, string? tvdbId)
    {
        var keys = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(tmdbId))
        {
            keys.Add(ProviderKey("tmdb", tmdbId!));
        }

        if (!string.IsNullOrWhiteSpace(tvdbId))
        {
            keys.Add(ProviderKey("tvdb", tvdbId!));
        }

        return keys;
    }

    /// <summary>Kind spelling for a Jellyfin item type name ("Series"→series, "Movie"→movie, "BoxSet"→collection; anything else null = not protectable).</summary>
    public static string? KindForItemType(string? itemType) => itemType?.ToLowerInvariant() switch
    {
        "series" => KindSeries,
        "movie" => KindMovie,
        "boxset" => KindCollection,
        _ => null
    };

    /// <summary>Every protection row for the user (enabled + disabled).</summary>
    public IReadOnlyList<SpoilerGuardRow> List(string userId) => _db.GetSpoilerGuard(userId);

    /// <summary>Protects one item (promoting any matching pending pre-arm for the same provider ids).</summary>
    public SpoilerGuardRow Protect(string userId, string itemId, string kind, string? tmdbId, string? tvdbId)
    {
        var now = NowMs();
        var existing = _db.GetSpoilerGuardItem(userId, itemId);
        var row = new SpoilerGuardRow(
            userId,
            itemId,
            kind.ToLowerInvariant(),
            NullIfBlank(tmdbId),
            NullIfBlank(tvdbId),
            Enabled: true,
            existing?.CreatedAt ?? now,
            now);
        _db.UpsertSpoilerGuard(row);
        foreach (var key in ProviderKeys(tmdbId, tvdbId))
        {
            _db.DeleteSpoilerPending(userId, key);
        }

        return row;
    }

    /// <summary>Re-enables/disables one protection without deleting its intent.</summary>
    public bool SetEnabled(string userId, string itemId, bool enabled)
        => _db.SetSpoilerGuardEnabled(userId, itemId, enabled, NowMs());

    /// <summary>Removes one protection outright.</summary>
    public bool Unprotect(string userId, string itemId) => _db.DeleteSpoilerGuard(userId, itemId);

    /// <summary>The middleware predicate over plain ids (item / series / collections / providers).</summary>
    public bool IsProtected(
        string userId, string itemId, string? seriesId, IReadOnlyList<string>? collectionIds, string? tmdbId, string? tvdbId)
        => Enabled && _db.IsSpoilerProtected(userId, itemId, seriesId, collectionIds, tmdbId, tvdbId);

    /// <summary>Every pending pre-arm for the user, oldest first.</summary>
    public IReadOnlyList<SpoilerPendingRow> ListPending(string userId) => _db.GetSpoilerPending(userId);

    /// <summary>Records (or refreshes) one pending pre-arm; the 500-per-user cap evicts oldest-first.</summary>
    public bool AddPending(string userId, string mediaType, string? tmdbId, string? tvdbId, string? title)
    {
        foreach (var key in ProviderKeys(tmdbId, tvdbId))
        {
            _db.AddSpoilerPending(
                new SpoilerPendingRow(userId, key, mediaType.ToLowerInvariant(), NullIfBlank(title), NowMs()),
                PendingCapPerUser);
        }

        return ProviderKeys(tmdbId, tvdbId).Count > 0;
    }

    /// <summary>Drops one pending pre-arm by provider key.</summary>
    public bool RemovePending(string userId, string providerKey) => _db.DeleteSpoilerPending(userId, providerKey);

    /// <summary>
    /// Arrival promotion: if a pending pre-arm matches this item's provider
    /// ids, protect it and consume the pending rows. Returns true when a
    /// promotion happened (the library-add hook's signal).
    /// </summary>
    public bool PromotePending(string userId, string itemId, string kind, string? tmdbId, string? tvdbId)
    {
        var keys = ProviderKeys(tmdbId, tvdbId);
        if (keys.Count == 0)
        {
            return false;
        }

        var matched = keys.Any(key => _db.GetSpoilerPendingForProvider(userId, key).Count > 0);
        if (!matched)
        {
            return false;
        }

        Protect(userId, itemId, kind, tmdbId, tvdbId);
        return true;
    }

    /// <summary>The user's revealed-category set (override rows with Reveal=true).</summary>
    public IReadOnlySet<string> RevealedCategories(string userId)
        => _db.GetSpoilerOverrides(userId)
            .Where(row => row.Reveal)
            .Select(row => row.Category)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every override row for the user (revealed and concealed).</summary>
    public IReadOnlyList<SpoilerOverrideRow> ListOverrides(string userId) => _db.GetSpoilerOverrides(userId);

    /// <summary>Records one category override; unknown categories are rejected (the category list is contract).</summary>
    public bool SetOverride(string userId, string category, bool reveal)
    {
        if (!Categories.Contains(category, StringComparer.OrdinalIgnoreCase)
            && !string.Equals(category, AdvancedNextEpisodeCategory, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        _db.UpsertSpoilerOverride(new SpoilerOverrideRow(userId, category.ToLowerInvariant(), reveal, NowMs()));
        return true;
    }

    /// <summary>Advanced mode is on when the scope override reveals (see <see cref="AdvancedNextEpisodeCategory"/>).</summary>
    public bool AdvancedMode(string userId)
        => _db.GetSpoilerOverrides(userId).Any(row =>
            row.Reveal && string.Equals(row.Category, AdvancedNextEpisodeCategory, StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------------
    // Pure auto-enable folds (config + facts in, verdict out — the hooks in
    // Api/SpoilerResponseMiddleware.cs and Services/Events consume these).
    // ------------------------------------------------------------------

    /// <summary>S1E1-started auto-protect: episode 1 of season 1 with zero played episodes in the series.</summary>
    public static bool ShouldAutoProtectOnPlaybackStart(
        SpoilerConfig config, int? seasonNumber, int? episodeNumber, int playedEpisodeCount)
        => config.Enabled
            && config.AutoProtectOnFirstEpisode
            && seasonNumber == 1
            && episodeNumber == 1
            && playedEpisodeCount == 0;

    /// <summary>Library-add auto-protect: module on, kind toggle on, library scope admits the item's library.</summary>
    public static bool ShouldAutoProtectOnLibraryAdd(
        SpoilerConfig config, string kind, string? libraryId)
    {
        if (!config.Enabled || !config.AutoProtectOnLibraryAdd)
        {
            return false;
        }

        var kindAllowed = kind switch
        {
            KindMovie => config.AutoProtectMovies,
            KindSeries => config.AutoProtectSeries,
            _ => false
        };
        if (!kindAllowed)
        {
            return false;
        }

        return config.AutoProtectLibraryIds.Count == 0
            || (libraryId is not null && config.AutoProtectLibraryIds.Contains(libraryId, StringComparer.OrdinalIgnoreCase));
    }

    private long NowMs() => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
}
