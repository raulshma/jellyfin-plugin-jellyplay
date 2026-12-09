using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Api;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Services.Admin;
using Jellyfin.Plugin.JellyPlay.Storage;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Services.CatchUp;

/// <summary>
/// Catch Up triage log (Wave 4.3): records deck actions (watched /
/// dismissed / watchlisted) per user, serves the caller's dismissed-id set
/// to the deck sampler, and backs the Admin Feed + Summary. Undos delete
/// the caller's newest row so summaries always reflect net actions.
/// </summary>
public sealed class CatchUpService
{
    public static class Actions
    {
        public const string Watched = "watched";
        public const string Dismissed = "dismissed";
        public const string Watchlisted = "watchlisted";

        public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Watched, Dismissed, Watchlisted
        };
    }

    private readonly JellyPlayDatabase _db;
    private readonly Func<CatchUpConfig> _config;
    private readonly AdminUsers? _adminUsers;
    private readonly ILibraryManager? _library;
    private readonly ILogger<CatchUpService> _logger;
    private readonly TimeProvider _clock;

    public CatchUpService(
        JellyPlayDatabase db,
        Func<CatchUpConfig> config,
        AdminUsers? adminUsers = null,
        ILibraryManager? library = null,
        ILogger<CatchUpService>? logger = null,
        TimeProvider? clock = null)
    {
        _db = db;
        _config = config;
        _adminUsers = adminUsers;
        _library = library;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<CatchUpService>.Instance;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Validates + records one deck action; false on unknown action / blank item.</summary>
    public bool Record(string userId, string? itemId, string? action, string? itemName)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(itemId)
            || string.IsNullOrWhiteSpace(action) || !Actions.All.Contains(action.Trim()))
        {
            return false;
        }

        var name = !string.IsNullOrWhiteSpace(itemName) ? itemName!.Trim() : ResolveItemName(itemId!.Trim());
        _db.RecordCatchUp(new CatchUpLogRow(
            0, userId, itemId!.Trim(), name, action.Trim().ToLowerInvariant(),
            _clock.GetUtcNow().ToUnixTimeMilliseconds()), _config().LogRetentionRows);
        return true;
    }

    /// <summary>Undo: deletes the caller's newest row (the deck's Backspace).</summary>
    public bool Undo(string userId) => _db.DeleteLatestCatchUp(userId);

    /// <summary>
    /// The feed as this viewer may see it: admins see every user's rows
    /// (with optional user/action/search filters); non-admins only their own.
    /// </summary>
    public IReadOnlyList<CatchUpEntryDto> GetFeed(
        string viewerId, bool viewerIsAdmin, string? filterUserId, string? action, string? search, long? sinceTs, int limit)
    {
        var onlyUser = viewerIsAdmin ? filterUserId : viewerId;
        var rows = _db.GetCatchUpLog(onlyUser, action, search, sinceTs, Math.Clamp(limit, 1, 200));
        return rows.Select(ToDto).ToList();
    }

    /// <summary>The caller's dismissed item ids (the deck's exclusion set).</summary>
    public IReadOnlyList<string> GetDismissedItemIds(string userId)
        => _db.GetCatchUpLogForUser(userId)
            .Where(row => row.Action == Actions.Dismissed)
            .Select(row => row.ItemId)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>Admin summary: per-user net totals + top-15 titles per action.</summary>
    public CatchUpSummaryDto GetSummary()
    {
        var rows = _db.GetAllCatchUpLog();
        var users = rows
            .GroupBy(row => row.UserId)
            .Select(group => new CatchUpUserSummaryDto(
                group.Key,
                ResolveUserName(group.Key),
                group.Count(row => row.Action == Actions.Watched),
                group.Count(row => row.Action == Actions.Dismissed),
                group.Count(row => row.Action == Actions.Watchlisted)))
            .OrderByDescending(summary => summary.Watched + summary.Dismissed + summary.Watchlisted)
            .ToList();

        IReadOnlyList<CatchUpTopTitleDto> Top(string action) => rows
            .Where(row => row.Action == action)
            .GroupBy(row => row.ItemId)
            .Select(group => new CatchUpTopTitleDto(
                group.Key,
                group.OrderByDescending(row => row.Ts).First().ItemName,
                group.Count()))
            .OrderByDescending(title => title.Count)
            .ThenBy(title => title.Title, StringComparer.OrdinalIgnoreCase)
            .Take(15)
            .ToList();

        return new CatchUpSummaryDto(users, Top(Actions.Watched), Top(Actions.Dismissed), Top(Actions.Watchlisted));
    }

    private CatchUpEntryDto ToDto(CatchUpLogRow row) => new(
        row.Id, row.UserId, ResolveUserName(row.UserId), row.ItemId, row.ItemName, row.Action, row.Ts);

    private string ResolveUserName(string userId)
    {
        if (_adminUsers is not null && Guid.TryParse(userId, out var guid))
        {
            return _adminUsers.ResolveName(guid);
        }

        return userId;
    }

    private string ResolveItemName(string itemId)
    {
        if (_library is not null && Guid.TryParse(itemId, out var guid))
        {
            var name = _library.GetItemById(guid)?.Name;
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name!;
            }
        }

        return itemId;
    }
}
