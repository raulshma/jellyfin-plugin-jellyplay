using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Services.Admin;
using Jellyfin.Plugin.JellyPlay.Storage;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Services.Social;

/// <summary>
/// Household social domain (Wave 3.4): shared user reviews (1.0–5.0 by 0.5,
/// ≤2,000 chars, optional ×2 Jellyfin rating mirror) and the activity feed
/// (watched ≥5%, favorited, reviewed sightings), with author-visibility
/// folds (disabled/deleted authors, own-only feed for non-admins).
/// </summary>
public sealed class SocialService
{
    public const int MaxReviewBodyLength = 2000;
    public const double MinRating = 1.0;
    public const double MaxRating = 5.0;
    public const double WatchedRatioThreshold = 0.05;

    public static class ActivityKinds
    {
        public const string Watched = "watched";
        public const string Favorited = "favorited";
        public const string Reviewed = "reviewed";
    }

    private readonly JellyPlayDatabase _db;
    private readonly Func<SocialConfig> _config;
    private readonly AdminUsers? _adminUsers;
    private readonly IUserManager? _users;
    private readonly ILibraryManager? _library;
    private readonly IUserDataManager? _userData;
    private readonly ILogger<SocialService> _logger;
    private readonly TimeProvider _clock;

    public SocialService(
        JellyPlayDatabase db,
        Func<SocialConfig> config,
        AdminUsers? adminUsers = null,
        IUserManager? users = null,
        ILibraryManager? library = null,
        IUserDataManager? userData = null,
        ILogger<SocialService>? logger = null,
        TimeProvider? clock = null)
    {
        _db = db;
        _config = config;
        _adminUsers = adminUsers;
        _users = users;
        _library = library;
        _userData = userData;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<SocialService>.Instance;
        _clock = clock ?? TimeProvider.System;
    }

    // ── Reviews ───────────────────────────────────────────────────────────

    /// <summary>Visible reviews for one item (author filters applied for this viewer) + household average on the /10 scale.</summary>
    public (IReadOnlyList<Api.UserReviewDto> Reviews, double? HouseholdAverage) GetReviewsForItem(
        string itemId, string viewerId, bool viewerIsAdmin)
    {
        var config = _config();
        var visible = _db.GetReviewsForItem(itemId)
            .Where(row => IsAuthorVisible(row.UserId, viewerId, AuthorDisabled(row.UserId), config.HideReviewsFromDisabledUsers))
            .ToList();
        return (visible.Select(row => ToDto(row, viewerId)).ToList(), HouseholdAverageOf(visible));
    }

    /// <summary>Validates + upserts the caller's review; records the reviewed activity sighting and mirrors the rating when configured.</summary>
    public UserReviewRow? UpsertReview(string userId, string itemId, double? rating, string? body)
    {
        if (string.IsNullOrWhiteSpace(itemId) || !IsValidRatingInput(rating, body))
        {
            return null;
        }

        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var existing = _db.GetUserReview(userId, itemId);
        var row = new UserReviewRow(
            existing?.Id ?? Guid.NewGuid().ToString("N"),
            userId,
            itemId,
            rating,
            body ?? string.Empty,
            existing?.CreatedAt ?? now,
            now);
        _db.UpsertUserReview(row);

        if (_config().ActivityFeedEnabled)
        {
            RecordActivityInternal(userId, itemId, ResolveItemName(itemId), ActivityKinds.Reviewed, rating, now);
        }

        if (rating is not null && _config().AlsoSaveReviewRatingToJellyfin)
        {
            TryMirrorRating(userId, itemId, rating.Value);
        }

        return row;
    }

    public bool DeleteReview(string userId, string id) => _db.DeleteUserReview(userId, id);

    public bool AdminDeleteReview(string id) => _db.DeleteUserReviewById(id);

    // ── Activity feed ─────────────────────────────────────────────────────

    /// <summary>The feed as this viewer may see it (own-only + disabled-author filters applied).</summary>
    public IReadOnlyList<Api.ActivityEntryDto> GetActivityForViewer(string viewerId, bool viewerIsAdmin, long? sinceTs, int limit)
    {
        var config = _config();
        var ownOnly = config.ActivityFeedOwnOnlyForNonAdmins && !viewerIsAdmin;
        var rows = _db.GetActivity(ownOnly ? viewerId : null, sinceTs, Math.Clamp(limit, 1, 200));
        return rows
            .Where(row => IsAuthorVisible(row.UserId, viewerId, AuthorDisabled(row.UserId), config.HideActivityFromDisabledUsers))
            .Select(ToDto)
            .ToList();
    }

    /// <summary>Records a watched sighting when the stop cleared the 5% bar (pure fold: <see cref="ShouldRecordWatched"/>).</summary>
    public void RecordWatched(string userId, string itemId, string itemName, long positionTicks, long? durationTicks)
    {
        if (!_config().ActivityFeedEnabled || !ShouldRecordWatched(positionTicks, durationTicks))
        {
            return;
        }

        RecordActivityInternal(userId, itemId, itemName, ActivityKinds.Watched, null, _clock.GetUtcNow().ToUnixTimeMilliseconds());
    }

    /// <summary>Records a favorite sighting (de-duped within the hour per user+item).</summary>
    public void RecordFavorited(string userId, string itemId, string itemName)
    {
        if (!_config().ActivityFeedEnabled)
        {
            return;
        }

        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var recent = _db.GetActivity(userId, now - TimeSpan.FromHours(1).Ticks / TimeSpan.TicksPerMillisecond, limit: 50);
        if (recent.Any(row => row.ItemId == itemId && row.Kind == ActivityKinds.Favorited))
        {
            return;
        }

        RecordActivityInternal(userId, itemId, itemName, ActivityKinds.Favorited, null, now);
    }

    // ── Pure folds ────────────────────────────────────────────────────────

    /// <summary>Rating input validity: rating null or 1.0–5.0 in 0.5 steps; body ≤2,000; at least one of rating/body present.</summary>
    public static bool IsValidRatingInput(double? rating, string? body)
    {
        var hasBody = !string.IsNullOrWhiteSpace(body);
        if ((body?.Length ?? 0) > MaxReviewBodyLength)
        {
            return false;
        }

        if (rating is null)
        {
            return hasBody;
        }

        var value = rating.Value;
        return value >= MinRating && value <= MaxRating && Math.Abs(value * 2 - Math.Round(value * 2)) < 0.0001;
    }

    /// <summary>The ≥5% watched bar (unknown duration never records).</summary>
    public static bool ShouldRecordWatched(long positionTicks, long? durationTicks)
        => durationTicks is > 0 && positionTicks >= durationTicks.Value * WatchedRatioThreshold;

    /// <summary>Visible household average on the /10 display scale (stars ×2), null when no visible rating exists.</summary>
    public static double? HouseholdAverageOf(IEnumerable<UserReviewRow> visibleReviews)
    {
        var ratings = visibleReviews.Where(row => row.Rating is not null).Select(row => row.Rating!.Value).ToList();
        return ratings.Count == 0 ? null : Math.Round(ratings.Average() * 2, 1);
    }

    /// <summary>
    /// Author visibility: the viewer always sees their own rows; with the
    /// hide switch off everything shows; with it on, disabled/deleted
    /// authors (null = unknown/deleted) hide from everyone else.
    /// </summary>
    public static bool IsAuthorVisible(string authorId, string viewerId, bool? authorDisabled, bool hideDisabledAuthors)
    {
        if (string.Equals(authorId, viewerId, StringComparison.Ordinal))
        {
            return true;
        }

        if (!hideDisabledAuthors)
        {
            return true;
        }

        return authorDisabled == false;
    }

    // ── Internals ─────────────────────────────────────────────────────────

    private void RecordActivityInternal(string userId, string itemId, string itemName, string kind, double? rating, long nowMs)
    {
        _db.RecordActivity(new ActivityFeedRow(
            0,
            userId,
            itemId,
            string.IsNullOrWhiteSpace(itemName) ? itemId : itemName,
            kind,
            rating?.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
            nowMs));
    }

    /// <summary>true = disabled, false = enabled, null = unknown/deleted (or host seam unwired in tests).</summary>
    private bool? AuthorDisabled(string userId)
    {
        if (_users is null || !Guid.TryParse(userId, out var guid))
        {
            return false; // unwired seam (tests): treat as enabled rather than hiding everything
        }

        var user = _users.GetUserById(guid);
        if (user is null)
        {
            return null; // deleted author — hides under the disabled switch
        }

        return user.HasPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled)
            || user.HasPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsHidden);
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

    private string ResolveUserName(string userId)
    {
        if (_adminUsers is not null && Guid.TryParse(userId, out var guid))
        {
            return _adminUsers.ResolveName(guid);
        }

        return userId;
    }

    private void TryMirrorRating(string userId, string itemId, double rating)
    {
        try
        {
            if (_users is null || _library is null || _userData is null
                || !Guid.TryParse(userId, out var userGuid) || !Guid.TryParse(itemId, out var itemGuid))
            {
                return;
            }

            var user = _users.GetUserById(userGuid);
            var item = _library.GetItemById(itemGuid);
            if (user is null || item is null)
            {
                return;
            }

            _userData.SaveUserData(
                user,
                item,
                new MediaBrowser.Model.Dto.UpdateUserItemDataDto { Rating = rating * 2 },
                MediaBrowser.Model.Entities.UserDataSaveReason.UpdateUserRating);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "JellyPlay: review rating mirror to Jellyfin failed open");
        }
    }

    /// <summary>Wire projection with the author's display name resolved (mine = authored by the viewer).</summary>
    public Api.UserReviewDto ToDto(UserReviewRow row, string? viewerId = null) => new(
        row.Id,
        row.UserId,
        ResolveUserName(row.UserId),
        row.ItemId,
        row.Rating,
        row.Body,
        row.CreatedAt,
        row.UpdatedAt,
        Mine: viewerId is not null && string.Equals(row.UserId, viewerId, StringComparison.Ordinal));

    private Api.ActivityEntryDto ToDto(ActivityFeedRow row) => new(
        row.Id,
        row.UserId,
        ResolveUserName(row.UserId),
        row.ItemId,
        row.ItemName,
        row.Kind,
        row.Detail,
        row.Ts);
}
