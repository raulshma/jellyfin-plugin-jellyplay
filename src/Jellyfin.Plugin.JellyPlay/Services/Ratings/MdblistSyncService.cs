using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Services.Tags;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Services.Ratings;

/// <summary>
/// MDBList batch fetch + Jellyfin rating sync (Wave 4.2): the fetch pass
/// warms the per-IMDb ratings cache for library titles while respecting a
/// quota reserve (it stops spending once the remaining account quota would
/// drop to the reserve floor); the sync pass copies cached scores into
/// Jellyfin's CommunityRating (0–10) / CriticRating (0–100) fields behind
/// the overwrite guard — existing ratings are only replaced when
/// `MdblistSyncOverwriteExisting` is on.
/// </summary>
public sealed class MdblistSyncService
{
    private readonly Func<RatingsConfig> _config;
    private readonly MdbListService? _mdblist;
    private readonly ILibraryManager? _library;
    private readonly ILogger<MdblistSyncService> _logger;
    private readonly Func<string, Task<RatingsResult?>> _ratingsProbe;
    private readonly Func<string, Task<RatingsResult?>> _ratingsFetch;
    private readonly Func<Task<int?>> _remainingProbe;
    private readonly Func<BaseItem, Task<bool>> _itemWriter;

    public MdblistSyncService(
        Func<RatingsConfig> config,
        MdbListService? mdblist = null,
        ILibraryManager? library = null,
        ILogger<MdblistSyncService>? logger = null,
        Func<string, Task<RatingsResult?>>? ratingsProbe = null,
        Func<string, Task<RatingsResult?>>? ratingsFetch = null,
        Func<Task<int?>>? remainingProbe = null,
        Func<BaseItem, Task<bool>>? itemWriter = null)
    {
        _config = config;
        _mdblist = mdblist;
        _library = library;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<MdblistSyncService>.Instance;
        _ratingsProbe = ratingsProbe ?? (imdbId => mdblist is null
            ? Task.FromResult<RatingsResult?>(null)
            : mdblist.GetCachedRatings(imdbId));
        _ratingsFetch = ratingsFetch ?? (imdbId => mdblist is null
            ? Task.FromResult<RatingsResult?>(null)
            : mdblist.GetRatings(imdbId));
        _remainingProbe = remainingProbe ?? (async () =>
            _mdblist is null ? null : (await _mdblist.GetAccountStatusAsync())?.RateLimitRemaining);
        _itemWriter = itemWriter ?? (async item =>
        {
            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
            return true;
        });
    }

    // ── Fetch pass (quota-reserved) ───────────────────────────────────────

    /// <summary>Warms the cache for every library title missing a fresh entry, stopping at the reserve floor.</summary>
    public async Task<int> FetchMissingAsync(CancellationToken cancellationToken)
    {
        if (_library is null || _mdblist is null || !_mdblist.IsConfigured)
        {
            return 0;
        }

        var config = _config();
        var remaining = await _remainingProbe();
        var imdbIds = LibraryItems()
            .Select(item => ProviderId(item, "Imdb"))
            .Where(id => !string.IsNullOrEmpty(id))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return await FetchMissingAsync(imdbIds, remaining, config.MdblistFetchReserveRequests, cancellationToken);
    }

    /// <summary>
    /// The reserve-bounded loop (seam-driven for tests): cached-fresh ids
    /// cost nothing; each cold fetch spends one request and the loop stops
    /// before the remaining quota would fall to the reserve.
    /// </summary>
    internal async Task<int> FetchMissingAsync(
        IReadOnlyList<string> imdbIds, int? remainingQuota, int reserve, CancellationToken cancellationToken)
    {
        var remaining = remainingQuota ?? int.MaxValue;
        var fetched = 0;
        foreach (var imdbId in imdbIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await _ratingsProbe(imdbId) is not null)
            {
                continue;
            }

            if (remaining <= reserve)
            {
                _logger.LogInformation(
                    "JellyPlay MDBList fetch stopping at reserve: {Remaining} remaining (floor {Reserve}) after {Fetched} fetches",
                    remaining, reserve, fetched);
                break;
            }

            var result = await _ratingsFetch(imdbId);
            remaining--;
            if (result is not null)
            {
                fetched++;
            }
        }

        return fetched;
    }

    // ── Sync pass (cache-only, overwrite-guarded) ─────────────────────────

    /// <summary>Copies cached MDBList scores into Jellyfin rating fields; returns the updated item count.</summary>
    public async Task<int> SyncFromCacheAsync(CancellationToken cancellationToken)
    {
        var config = _config();
        if (!config.MdblistSyncEnabled || _library is null)
        {
            return 0;
        }

        return await SyncItemsAsync(LibraryItems(), config, cancellationToken);
    }

    /// <summary>The guarded write loop over explicit items (seam-driven for tests).</summary>
    internal async Task<int> SyncItemsAsync(
        IReadOnlyList<BaseItem> items, RatingsConfig config, CancellationToken cancellationToken)
    {
        var updated = 0;
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var imdbId = ProviderId(item, "Imdb");
            if (string.IsNullOrEmpty(imdbId))
            {
                continue;
            }

            var ratings = await _ratingsProbe(imdbId!);
            if (ratings is null)
            {
                continue;
            }

            var plan = PlanRatingUpdate(item.CommunityRating, item.CriticRating, ratings.Ratings, config);
            if (!plan.Changed)
            {
                continue;
            }

            item.CommunityRating = plan.Community;
            item.CriticRating = plan.Critic;
            if (await _itemWriter(item))
            {
                updated++;
            }
        }

        return updated;
    }

    /// <summary>One item's guarded rating decision (pure).</summary>
    public sealed record RatingPlan(float? Community, float? Critic, bool Changed);

    /// <summary>
    /// Applies the overwrite guard: a field moves only when empty (or always
    /// when overwrite is on) and the MDBList-sourced value exists and differs.
    /// </summary>
    public static RatingPlan PlanRatingUpdate(
        float? currentCommunity, float? currentCritic, IReadOnlyList<RatingEntry> ratings, RatingsConfig config)
    {
        var community = currentCommunity;
        var critic = currentCritic;
        var changed = false;

        if (config.MdblistSyncOverwriteExisting || currentCommunity is null)
        {
            var next = CommunityOf(ratings, config.MdblistCommunitySource, config.MdblistCommunityFallbackSource);
            if (next is { } value && value != currentCommunity)
            {
                community = value;
                changed = true;
            }
        }

        if (config.MdblistSyncOverwriteExisting || currentCritic is null)
        {
            var next = CriticOf(ratings, config.MdblistCriticSource, config.MdblistCriticFallbackSource);
            if (next is { } value && value != currentCritic)
            {
                critic = value;
                changed = true;
            }
        }

        return new RatingPlan(community, critic, changed);
    }

    /// <summary>CommunityRating (0–10) from the primary source, falling back to the secondary.</summary>
    public static float? CommunityOf(IReadOnlyList<RatingEntry> ratings, string? primary, string? fallback)
    {
        var raw = SourceScore(ratings, primary) ?? SourceScore(ratings, fallback);
        return raw is { } entry && entry.Score is { } score
            ? (float)(score / ScaleMax(entry.Source) * 10.0)
            : null;
    }

    /// <summary>CriticRating (0–100) from the primary source, falling back to the secondary.</summary>
    public static float? CriticOf(IReadOnlyList<RatingEntry> ratings, string? primary, string? fallback)
    {
        var raw = SourceScore(ratings, primary) ?? SourceScore(ratings, fallback);
        return raw is { } entry && entry.Score is { } score
            ? (float)(score / ScaleMax(entry.Source) * 100.0)
            : null;
    }

    /// <summary>First rating whose source matches the wanted name (aliases folded: tomatoes ≡ rottentomatoes ≡ rtcritics).</summary>
    public static RatingEntry? SourceScore(IReadOnlyList<RatingEntry> ratings, string? wanted)
    {
        if (string.IsNullOrWhiteSpace(wanted))
        {
            return null;
        }

        var aliases = SourceAliases(wanted);
        return ratings.FirstOrDefault(rating => aliases.Contains((rating.Source ?? string.Empty).Trim().ToLowerInvariant()))
            ?? ratings.FirstOrDefault(rating =>
                string.Equals(rating.Source, wanted.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private static HashSet<string> SourceAliases(string wanted) => wanted.Trim().ToLowerInvariant() switch
    {
        "tomatoes" or "rottentomatoes" or "rtcritics" or "rt" or "rotten_tomatoes"
            => ["tomatoes", "rottentomatoes", "rtcritics", "rt", "rotten_tomatoes"],
        "rogerebert" or "ebert" => ["rogerebert", "ebert"],
        var other => [other]
    };

    private static int ScaleMax(string? source) => TagCacheService.MdbScaleMax(source);

    // ── Internals ─────────────────────────────────────────────────────────

    private IReadOnlyList<BaseItem> LibraryItems()
    {
        if (_library is null)
        {
            return [];
        }

        return _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
            IsVirtualItem = false,
            Recursive = true
        }).ToList();
    }

    private static string? ProviderId(BaseItem item, string kind)
        => item.ProviderIds.TryGetValue(kind, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;
}
