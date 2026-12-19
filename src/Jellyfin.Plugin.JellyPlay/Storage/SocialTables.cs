using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.JellyPlay.Storage;

/// <summary>The household social half of JellyPlayDatabase (schema v14): user reviews + activity feed.</summary>
public sealed partial class JellyPlayDatabase
{
    /// <summary>Activity rows retained (newest); older rows prune on insert past the cap.</summary>
    public const int ActivityFeedRetainRows = 5000;

    private const string UserReviewColumns =
        $"select Id, UserId, ItemId, Rating, Body, CreatedAt, UpdatedAt from {UserReviewsTable}";

    private const string ActivityFeedColumns =
        $"select Id, UserId, ItemId, ItemName, Kind, Detail, Ts from {ActivityFeedTable}";

    private static UserReviewRow ReadUserReviewRow(SqliteRow row) => new(
        row.GetString(0),
        row.GetString(1),
        row.GetString(2),
        row.IsDBNull(3) ? null : row.GetDouble(3),
        row.GetString(4),
        row.GetInt64(5),
        row.GetInt64(6));

    private static ActivityFeedRow ReadActivityFeedRow(SqliteRow row) => new(
        row.GetInt64(0),
        row.GetString(1),
        row.GetString(2),
        row.GetString(3),
        row.GetString(4),
        row.IsDBNull(5) ? null : row.GetString(5),
        row.GetInt64(6));

    /// <summary>Every review for one item, newest first.</summary>
    public IReadOnlyList<UserReviewRow> GetReviewsForItem(string itemId)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"{UserReviewColumns} where ItemId = @ItemId order by CreatedAt desc, UserId"))
        {
            statement.Bind("@ItemId", itemId);
            return statement.Select(ReadUserReviewRow).ToList();
        }
    }

    /// <summary>The author's own review for one item (upsert key).</summary>
    public UserReviewRow? GetUserReview(string userId, string itemId)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"{UserReviewColumns} where UserId = @UserId and ItemId = @ItemId"))
        {
            statement.Bind("@UserId", userId);
            statement.Bind("@ItemId", itemId);
            return statement.Select(ReadUserReviewRow).FirstOrDefault();
        }
    }

    /// <summary>Inserts or updates the (user, item) review row (CreatedAt rides the caller's row).</summary>
    public void UpsertUserReview(UserReviewRow row)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $@"insert into {UserReviewsTable} (Id, UserId, ItemId, Rating, Body, CreatedAt, UpdatedAt)
                      values (@Id, @UserId, @ItemId, @Rating, @Body, @CreatedAt, @UpdatedAt)
                      on conflict(UserId, ItemId) do update set
                        Rating = excluded.Rating, Body = excluded.Body, UpdatedAt = excluded.UpdatedAt"))
        {
            statement.Bind("@Id", row.Id);
            statement.Bind("@UserId", row.UserId);
            statement.Bind("@ItemId", row.ItemId);
            BindNullable(statement, "@Rating", row.Rating);
            statement.Bind("@Body", row.Body);
            statement.Bind("@CreatedAt", row.CreatedAt);
            statement.Bind("@UpdatedAt", row.UpdatedAt);
            statement.ExecuteNonQuery();
        }
    }

    /// <summary>Deletes one review by id (owner check is the service's, here: exact owner).</summary>
    public bool DeleteUserReview(string userId, string id)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"delete from {UserReviewsTable} where UserId = @UserId and Id = @Id"))
        {
            statement.Bind("@UserId", userId);
            statement.Bind("@Id", id);
            return statement.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Admin delete: removes one review regardless of author.</summary>
    public bool DeleteUserReviewById(string id)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"delete from {UserReviewsTable} where Id = @Id"))
        {
            statement.Bind("@Id", id);
            return statement.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Appends one activity sighting; prunes past the retention cap every 50th row.</summary>
    public long RecordActivity(ActivityFeedRow row)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        {
            long id;
            using (var statement = connection.Prepare(
                       $@"insert into {ActivityFeedTable} (UserId, ItemId, ItemName, Kind, Detail, Ts)
                          values (@UserId, @ItemId, @ItemName, @Kind, @Detail, @Ts);
                          select last_insert_rowid()"))
            {
                statement.Bind("@UserId", row.UserId);
                statement.Bind("@ItemId", row.ItemId);
                statement.Bind("@ItemName", row.ItemName);
                statement.Bind("@Kind", row.Kind.ToLowerInvariant());
                BindNullable(statement, "@Detail", row.Detail);
                statement.Bind("@Ts", row.Ts);
                id = statement.Select(r => r.GetInt64(0)).First();
            }

            if (id % 50 == 0)
            {
                using var prune = connection.Prepare(
                    $@"delete from {ActivityFeedTable} where Id in (
                        select Id from {ActivityFeedTable} order by Id asc limit -1 offset {ActivityFeedRetainRows})");
                prune.ExecuteNonQuery();
            }

            return id;
        }
    }

    /// <summary>
    /// Newest activity rows (optionally one viewer only, optionally at/after
    /// a cursor timestamp), newest first, capped at <paramref name="limit"/>.
    /// </summary>
    public IReadOnlyList<ActivityFeedRow> GetActivity(string? onlyUserId, long? sinceTs, int limit)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        {
            var sql = onlyUserId is null
                ? (sinceTs is null
                    ? $"{ActivityFeedColumns} order by Ts desc, Id desc limit @Limit"
                    : $"{ActivityFeedColumns} where Ts >= @Since order by Ts desc, Id desc limit @Limit")
                : (sinceTs is null
                    ? $"{ActivityFeedColumns} where UserId = @UserId order by Ts desc, Id desc limit @Limit"
                    : $"{ActivityFeedColumns} where UserId = @UserId and Ts >= @Since order by Ts desc, Id desc limit @Limit");
            using var statement = connection.Prepare(sql);
            if (onlyUserId is not null)
            {
                statement.Bind("@UserId", onlyUserId);
            }

            if (sinceTs is not null)
            {
                statement.Bind("@Since", sinceTs.Value);
            }

            statement.Bind("@Limit", limit);
            return statement.Select(ReadActivityFeedRow).ToList();
        }
    }
}
