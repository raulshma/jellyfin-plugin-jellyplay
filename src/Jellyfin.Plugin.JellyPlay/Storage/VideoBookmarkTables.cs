using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.JellyPlay.Storage;

/// <summary>The Video Bookmarks half of JellyPlayDatabase (schema v13): timestamped pins with provider fallback coordinates.</summary>
public sealed partial class JellyPlayDatabase
{
    private const string VideoBookmarkColumns =
        $"select Id, UserId, ItemId, TimestampTicks, Label, TmdbId, TvdbId, SeasonNumber, EpisodeNumber, CreatedAt, UpdatedAt from {VideoBookmarksTable}";

    private static VideoBookmarkRow ReadVideoBookmarkRow(SqliteRow row) => new(
        row.GetString(0),
        row.GetString(1),
        row.GetString(2),
        row.GetInt64(3),
        row.GetString(4),
        row.IsDBNull(5) ? null : row.GetString(5),
        row.IsDBNull(6) ? null : row.GetString(6),
        row.IsDBNull(7) ? null : (int)row.GetInt64(7),
        row.IsDBNull(8) ? null : (int)row.GetInt64(8),
        row.GetInt64(9),
        row.GetInt64(10));

    /// <summary>Every video bookmark for one user, position-ordered per item then by created time.</summary>
    public IReadOnlyList<VideoBookmarkRow> GetVideoBookmarks(string userId)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"{VideoBookmarkColumns} where UserId = @UserId order by ItemId, TimestampTicks, CreatedAt"))
        {
            statement.Bind("@UserId", userId);
            return statement.Select(ReadVideoBookmarkRow).ToList();
        }
    }

    /// <summary>Bookmarks recorded against one exact item id.</summary>
    public IReadOnlyList<VideoBookmarkRow> GetVideoBookmarksForItem(string userId, string itemId)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"{VideoBookmarkColumns} where UserId = @UserId and ItemId = @ItemId order by TimestampTicks, CreatedAt"))
        {
            statement.Bind("@UserId", userId);
            statement.Bind("@ItemId", itemId);
            return statement.Select(ReadVideoBookmarkRow).ToList();
        }
    }

    /// <summary>
    /// Fallback candidates for a replacing item: rows whose provider ids
    /// match (tmdb or tvdb) — the service narrows by season/episode when
    /// both sides carry them.
    /// </summary>
    public IReadOnlyList<VideoBookmarkRow> GetVideoBookmarksForProvider(string userId, string? tmdbId, string? tvdbId)
    {
        if (string.IsNullOrWhiteSpace(tmdbId) && string.IsNullOrWhiteSpace(tvdbId))
        {
            return [];
        }

        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $@"{VideoBookmarkColumns}
                      where UserId = @UserId and ((@TmdbId != '' and TmdbId = @TmdbId) or (@TvdbId != '' and TvdbId = @TvdbId))
                      order by TimestampTicks, CreatedAt"))
        {
            statement.Bind("@UserId", userId);
            statement.Bind("@TmdbId", tmdbId ?? string.Empty);
            statement.Bind("@TvdbId", tvdbId ?? string.Empty);
            return statement.Select(ReadVideoBookmarkRow).ToList();
        }
    }

    /// <summary>One bookmark by id (owner-scoped).</summary>
    public VideoBookmarkRow? GetVideoBookmark(string userId, string id)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"{VideoBookmarkColumns} where UserId = @UserId and Id = @Id"))
        {
            statement.Bind("@UserId", userId);
            statement.Bind("@Id", id);
            return statement.Select(ReadVideoBookmarkRow).FirstOrDefault();
        }
    }

    /// <summary>Inserts or updates one bookmark row (CreatedAt preserved on update via the service's row).</summary>
    public void UpsertVideoBookmark(VideoBookmarkRow row)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $@"insert into {VideoBookmarksTable}
                        (Id, UserId, ItemId, TimestampTicks, Label, TmdbId, TvdbId, SeasonNumber, EpisodeNumber, CreatedAt, UpdatedAt)
                      values (@Id, @UserId, @ItemId, @TimestampTicks, @Label, @TmdbId, @TvdbId, @SeasonNumber, @EpisodeNumber, @CreatedAt, @UpdatedAt)
                      on conflict(Id) do update set
                        ItemId = excluded.ItemId, TimestampTicks = excluded.TimestampTicks, Label = excluded.Label,
                        TmdbId = excluded.TmdbId, TvdbId = excluded.TvdbId,
                        SeasonNumber = excluded.SeasonNumber, EpisodeNumber = excluded.EpisodeNumber,
                        UpdatedAt = excluded.UpdatedAt"))
        {
            BindVideoBookmark(statement, row);
            statement.ExecuteNonQuery();
        }
    }

    /// <summary>Deletes one bookmark (owner-scoped).</summary>
    public bool DeleteVideoBookmark(string userId, string id)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"delete from {VideoBookmarksTable} where UserId = @UserId and Id = @Id"))
        {
            statement.Bind("@UserId", userId);
            statement.Bind("@Id", id);
            return statement.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>
    /// Batch time shift: moves the given bookmarks (or every bookmark of one
    /// item when <paramref name="ids"/> is empty) by <paramref name="deltaTicks"/>
    /// (clamped at zero), returning the shifted rows in position order.
    /// </summary>
    public IReadOnlyList<VideoBookmarkRow> ShiftVideoBookmarks(
        string userId, IReadOnlyList<string> ids, string? itemId, long deltaTicks, long nowMs)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        {
            var targets = new List<VideoBookmarkRow>();
            if (ids.Count > 0)
            {
                foreach (var id in ids)
                {
                    var row = GetVideoBookmarkOnConnection(connection, userId, id);
                    if (row is not null)
                    {
                        targets.Add(row);
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(itemId))
            {
                using var statement = connection.Prepare(
                    $"{VideoBookmarkColumns} where UserId = @UserId and ItemId = @ItemId order by TimestampTicks");
                statement.Bind("@UserId", userId);
                statement.Bind("@ItemId", itemId!);
                targets.AddRange(statement.Select(ReadVideoBookmarkRow).ToList());
            }

            var shifted = new List<VideoBookmarkRow>();
            foreach (var row in targets)
            {
                var moved = row with
                {
                    TimestampTicks = Math.Max(0, row.TimestampTicks + deltaTicks),
                    UpdatedAt = nowMs
                };
                using var update = connection.Prepare(
                    $"update {VideoBookmarksTable} set TimestampTicks = @Ticks, UpdatedAt = @UpdatedAt where UserId = @UserId and Id = @Id");
                update.Bind("@Ticks", moved.TimestampTicks);
                update.Bind("@UpdatedAt", nowMs);
                update.Bind("@UserId", userId);
                update.Bind("@Id", row.Id);
                update.ExecuteNonQuery();
                shifted.Add(moved);
            }

            return shifted.OrderBy(row => row.TimestampTicks).ToList();
        }
    }

    /// <summary>Re-links one bookmark to a (replacement) item id + provider coordinates.</summary>
    public VideoBookmarkRow? RelinkVideoBookmark(string userId, string id, string newItemId, string? tmdbId, string? tvdbId, long nowMs)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        {
            var existing = GetVideoBookmarkOnConnection(connection, userId, id);
            if (existing is null)
            {
                return null;
            }

            var moved = existing with
            {
                ItemId = newItemId,
                TmdbId = string.IsNullOrWhiteSpace(tmdbId) ? existing.TmdbId : tmdbId,
                TvdbId = string.IsNullOrWhiteSpace(tvdbId) ? existing.TvdbId : tvdbId,
                UpdatedAt = nowMs
            };
            using var statement = connection.Prepare(
                $@"update {VideoBookmarksTable}
                   set ItemId = @ItemId, TmdbId = @TmdbId, TvdbId = @TvdbId, UpdatedAt = @UpdatedAt
                   where UserId = @UserId and Id = @Id");
            statement.Bind("@ItemId", moved.ItemId);
            BindNullable(statement, "@TmdbId", moved.TmdbId);
            BindNullable(statement, "@TvdbId", moved.TvdbId);
            statement.Bind("@UpdatedAt", nowMs);
            statement.Bind("@UserId", userId);
            statement.Bind("@Id", id);
            statement.ExecuteNonQuery();
            return moved;
        }
    }

    private VideoBookmarkRow? GetVideoBookmarkOnConnection(SqliteConnection connection, string userId, string id)
    {
        using var statement = connection.Prepare($"{VideoBookmarkColumns} where UserId = @UserId and Id = @Id");
        statement.Bind("@UserId", userId);
        statement.Bind("@Id", id);
        return statement.Select(ReadVideoBookmarkRow).FirstOrDefault();
    }

    private static void BindVideoBookmark(SqliteCommand statement, VideoBookmarkRow row)
    {
        statement.Bind("@Id", row.Id);
        statement.Bind("@UserId", row.UserId);
        statement.Bind("@ItemId", row.ItemId);
        statement.Bind("@TimestampTicks", row.TimestampTicks);
        statement.Bind("@Label", row.Label);
        BindNullable(statement, "@TmdbId", string.IsNullOrWhiteSpace(row.TmdbId) ? null : row.TmdbId);
        BindNullable(statement, "@TvdbId", string.IsNullOrWhiteSpace(row.TvdbId) ? null : row.TvdbId);
        BindNullable(statement, "@SeasonNumber", row.SeasonNumber);
        BindNullable(statement, "@EpisodeNumber", row.EpisodeNumber);
        statement.Bind("@CreatedAt", row.CreatedAt);
        statement.Bind("@UpdatedAt", row.UpdatedAt);
    }
}
