using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Storage;
using Jellyfin.Plugin.JellyPlay.Storage.Models;

namespace Jellyfin.Plugin.JellyPlay.Services.UserData;

/// <summary>
/// Video bookmark domain (Wave 3.3): timestamped pins with provider
/// fallback resolution, duplicate merge, batch offset, and orphan
/// re-linking. Deliberately separate from the book-reader
/// <see cref="BookmarkService"/> (different table, different semantics).
/// </summary>
public sealed class VideoBookmarkService
{
    /// <summary>Label cap (contract) — longer labels reject at the controller.</summary>
    public const int MaxLabelLength = 100;

    /// <summary>Match verdicts a client renders with distinct pin colors.</summary>
    public static class MatchKinds
    {
        public const string Exact = "exact";
        public const string ProviderFallback = "provider";
    }

    private readonly JellyPlayDatabase _db;
    private readonly TimeProvider _clock;

    public VideoBookmarkService(JellyPlayDatabase db, TimeProvider? clock = null)
    {
        _db = db;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>One resolved bookmark for an item read (row + how it matched).</summary>
    public sealed record ResolvedBookmark(VideoBookmarkRow Row, string MatchKind);

    /// <summary>Every bookmark for the user (the management screen's full list).</summary>
    public IReadOnlyList<VideoBookmarkRow> ListAll(string userId) => _db.GetVideoBookmarks(userId);

    /// <summary>
    /// Bookmarks for one playback item: exact item-id matches first, then
    /// provider-fallback rows (tmdb/tvdb match, narrowed by season/episode
    /// when both sides carry them) for items the library replaced.
    /// </summary>
    public IReadOnlyList<ResolvedBookmark> ForItem(
        string userId, string itemId, string? tmdbId, string? tvdbId, int? seasonNumber, int? episodeNumber)
    {
        var exact = _db.GetVideoBookmarksForItem(userId, itemId)
            .Select(row => new ResolvedBookmark(row, MatchKinds.Exact))
            .ToList();
        var exactIds = exact.Select(resolved => resolved.Row.Id).ToHashSet();
        var fallback = _db.GetVideoBookmarksForProvider(userId, tmdbId, tvdbId)
            .Where(row => !exactIds.Contains(row.Id) && !string.Equals(row.ItemId, itemId, StringComparison.Ordinal))
            .Where(row => MatchesCoordinates(row, seasonNumber, episodeNumber))
            .Select(row => new ResolvedBookmark(row, MatchKinds.ProviderFallback));
        return exact.Concat(fallback).OrderBy(resolved => resolved.Row.TimestampTicks).ToList();
    }

    /// <summary>Creates or updates one bookmark. Label &gt; 100 chars is the caller's validation (controller 400s).</summary>
    public VideoBookmarkRow Upsert(string userId, Api.VideoBookmarkRequest request)
    {
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var id = string.IsNullOrWhiteSpace(request.Id) ? Guid.NewGuid().ToString("N") : request.Id!;
        var existing = _db.GetVideoBookmark(userId, id);
        var row = new VideoBookmarkRow(
            id,
            userId,
            request.ItemId,
            Math.Max(0, request.TimestampTicks),
            request.Label ?? string.Empty,
            NullIfBlank(request.TmdbId),
            NullIfBlank(request.TvdbId),
            request.SeasonNumber,
            request.EpisodeNumber,
            existing?.CreatedAt ?? now,
            now);
        _db.UpsertVideoBookmark(row);
        return row;
    }

    public bool Delete(string userId, string id) => _db.DeleteVideoBookmark(userId, id);

    /// <summary>
    /// Merge duplicates to the primary: the earliest-created row of
    /// <paramref name="ids"/> survives (keeping its label), the rest are
    /// deleted. Returns the primary (null when none of the ids resolve).
    /// </summary>
    public VideoBookmarkRow? MergeDuplicates(string userId, IReadOnlyList<string> ids)
    {
        var rows = ids
            .Select(id => _db.GetVideoBookmark(userId, id))
            .Where(row => row is not null)
            .Select(row => row!)
            .OrderBy(row => row.CreatedAt)
            .ToList();
        if (rows.Count == 0)
        {
            return null;
        }

        var primary = rows[0];
        foreach (var duplicate in rows.Skip(1))
        {
            _db.DeleteVideoBookmark(userId, duplicate.Id);
        }

        return primary;
    }

    /// <summary>Batch time shift (re-encoded/re-timed files): by ids, or every bookmark of one item.</summary>
    public IReadOnlyList<VideoBookmarkRow> Shift(
        string userId, IReadOnlyList<string> ids, string? itemId, long deltaTicks)
        => _db.ShiftVideoBookmarks(userId, ids, itemId, deltaTicks, _clock.GetUtcNow().ToUnixTimeMilliseconds());

    /// <summary>Re-links an orphaned bookmark to its replacement item.</summary>
    public VideoBookmarkRow? Relink(string userId, string id, string newItemId, string? tmdbId, string? tvdbId)
    {
        if (string.IsNullOrWhiteSpace(newItemId))
        {
            return null;
        }

        return _db.RelinkVideoBookmark(userId, id, newItemId, tmdbId, tvdbId, _clock.GetUtcNow().ToUnixTimeMilliseconds());
    }

    /// <summary>Season/episode narrowing: a coordinate present on both sides must agree.</summary>
    public static bool MatchesCoordinates(VideoBookmarkRow row, int? seasonNumber, int? episodeNumber)
    {
        if (seasonNumber is not null && row.SeasonNumber is not null && row.SeasonNumber != seasonNumber)
        {
            return false;
        }

        if (episodeNumber is not null && row.EpisodeNumber is not null && row.EpisodeNumber != episodeNumber)
        {
            return false;
        }

        return true;
    }

    public static Api.VideoBookmarkDto ToDto(ResolvedBookmark resolved) => ToDto(resolved.Row, resolved.MatchKind);

    public static Api.VideoBookmarkDto ToDto(VideoBookmarkRow row, string? matchKind = null) => new(
        row.Id,
        row.ItemId,
        row.TimestampTicks,
        row.Label,
        row.TmdbId,
        row.TvdbId,
        row.SeasonNumber,
        row.EpisodeNumber,
        matchKind ?? MatchKinds.Exact,
        row.CreatedAt,
        row.UpdatedAt);

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
}
