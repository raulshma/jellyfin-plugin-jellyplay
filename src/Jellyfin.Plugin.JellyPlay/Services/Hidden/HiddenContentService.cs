using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Storage;
using Jellyfin.Plugin.JellyPlay.Storage.Models;

namespace Jellyfin.Plugin.JellyPlay.Services.Hidden;

/// <summary>
/// Hidden Content domain service (Wave 3.2): per-user global/scoped
/// suppressions (global / continuewatching / nextup / home), the
/// surface-scope path fold the middleware consumes, and the CW-on-resume
/// clear the playback hook drives. Response shaping lives in
/// <see cref="HiddenPayloadTransform"/>; this type owns only state.
/// </summary>
public sealed class HiddenContentService
{
    /// <summary>Target-type spellings (contract) — anything else rejects at the controller.</summary>
    public static readonly IReadOnlyList<string> TargetTypes =
        ["movie", "series", "season", "episode", "person", "collection", "library", "playlist", "item"];

    private readonly JellyPlayDatabase _db;
    private readonly Func<HiddenConfig> _config;
    private readonly TimeProvider _clock;

    public HiddenContentService(JellyPlayDatabase db, Func<HiddenConfig> config, TimeProvider? clock = null)
    {
        _db = db;
        _config = config;
        _clock = clock ?? TimeProvider.System;
    }

    public bool Enabled => _config().Enabled;

    /// <summary>Every hidden row for the user, optionally narrowed to one scope.</summary>
    public IReadOnlyList<HiddenContentRow> List(string userId, string? scope = null)
        => _db.GetHiddenContent(userId, scope);

    /// <summary>The middleware's suppression sets for one surface scope.</summary>
    public (IReadOnlySet<string> ItemIds, IReadOnlySet<string> SeriesIds, IReadOnlySet<string> PersonIds) Sets(
        string userId, string? scope)
        => _db.GetHiddenSets(userId, scope);

    /// <summary>Records one suppression. Returns null when scope/target type is not contract.</summary>
    public HiddenContentRow? Hide(string userId, string itemId, string targetType, string? scope, string? seriesId)
    {
        var normalizedScope = (scope ?? JellyPlayDatabase.HiddenScopes.Global).ToLowerInvariant();
        var normalizedType = targetType.ToLowerInvariant();
        if (!JellyPlayDatabase.HiddenScopes.IsKnown(normalizedScope)
            || !TargetTypes.Contains(normalizedType, StringComparer.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(itemId))
        {
            return null;
        }

        var row = new HiddenContentRow(
            userId,
            itemId,
            normalizedType,
            normalizedScope,
            string.IsNullOrWhiteSpace(seriesId) ? null : seriesId!.Trim(),
            _clock.GetUtcNow().ToUnixTimeMilliseconds());
        _db.AddHiddenContent(row);
        return row;
    }

    /// <summary>Lifts one suppression (null scope = every scope for the item).</summary>
    public int Unhide(string userId, string itemId, string? scope = null)
        => _db.RemoveHiddenContent(userId, itemId, scope);

    /// <summary>Clears one scope for the user (null scope = everything).</summary>
    public int Clear(string userId, string? scope = null) => _db.ClearHiddenContent(userId, scope);

    /// <summary>Resuming playback clears the item's CW-only suppression (Next Up suppression survives).</summary>
    public int ClearContinueWatchingOnResume(string userId, string itemId)
        => _db.ClearHiddenContinueWatching(userId, itemId);

    /// <summary>
    /// Surface scope for a request path (the middleware's one fold):
    /// Resume → continuewatching, NextUp → nextup, Upcoming/Latest/
    /// Suggestions → home, everything else global.
    /// </summary>
    public static string ScopeForPath(string path)
    {
        if (path.Contains("/Resume", StringComparison.OrdinalIgnoreCase))
        {
            return JellyPlayDatabase.HiddenScopes.ContinueWatching;
        }

        if (path.Contains("/NextUp", StringComparison.OrdinalIgnoreCase))
        {
            return JellyPlayDatabase.HiddenScopes.NextUp;
        }

        if (path.Contains("/Upcoming", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/Latest", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/Suggestions", StringComparison.OrdinalIgnoreCase))
        {
            return JellyPlayDatabase.HiddenScopes.Home;
        }

        return JellyPlayDatabase.HiddenScopes.Global;
    }
}
