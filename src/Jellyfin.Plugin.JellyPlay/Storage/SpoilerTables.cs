using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.JellyPlay.Storage;

/// <summary>The Spoiler Guard half of JellyPlayDatabase (schema v11): per-user protections, pending pre-arms, and category overrides.</summary>
public sealed partial class JellyPlayDatabase
{
    private const string SpoilerGuardColumns =
        $"select UserId, ItemId, Kind, TmdbId, TvdbId, Enabled, CreatedAt, UpdatedAt from {SpoilerGuardTable}";

    private const string SpoilerPendingColumns =
        $"select UserId, ProviderKey, MediaType, Title, CreatedAt from {SpoilerPendingTable}";

    private const string SpoilerOverrideColumns =
        $"select UserId, Category, Reveal, UpdatedAt from {SpoilerOverridesTable}";

    private static SpoilerGuardRow ReadSpoilerGuardRow(SqliteRow row) => new(
        row.GetString(0),
        row.GetString(1),
        row.GetString(2),
        row.IsDBNull(3) ? null : row.GetString(3),
        row.IsDBNull(4) ? null : row.GetString(4),
        row.GetInt64(5) != 0,
        row.GetInt64(6),
        row.GetInt64(7));

    private static SpoilerPendingRow ReadSpoilerPendingRow(SqliteRow row) => new(
        row.GetString(0),
        row.GetString(1),
        row.GetString(2),
        row.IsDBNull(3) ? null : row.GetString(3),
        row.GetInt64(4));

    private static SpoilerOverrideRow ReadSpoilerOverrideRow(SqliteRow row) => new(
        row.GetString(0),
        row.GetString(1),
        row.GetInt64(2) != 0,
        row.GetInt64(3));

    /// <summary>Every protection row for one user (enabled and disabled — the client needs disabled rows to render "off for this title").</summary>
    public IReadOnlyList<SpoilerGuardRow> GetSpoilerGuard(string userId)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"{SpoilerGuardColumns} where UserId = @UserId order by ItemId"))
        {
            statement.Bind("@UserId", userId);
            return statement.Select(ReadSpoilerGuardRow).ToList();
        }
    }

    /// <summary>Enabled protections only, optionally narrowed to one kind (case-insensitive).</summary>
    public IReadOnlyList<SpoilerGuardRow> GetEnabledSpoilerGuard(string userId, string? kind = null)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        {
            var sql = kind is null
                ? $"{SpoilerGuardColumns} where UserId = @UserId and Enabled != 0 order by ItemId"
                : $"{SpoilerGuardColumns} where UserId = @UserId and Enabled != 0 and Kind = @Kind order by ItemId";
            using var statement = connection.Prepare(sql);
            statement.Bind("@UserId", userId);
            if (kind is not null)
            {
                statement.Bind("@Kind", kind.ToLowerInvariant());
            }

            return statement.Select(ReadSpoilerGuardRow).ToList();
        }
    }

    /// <summary>The protection row for one exact item id, any state.</summary>
    public SpoilerGuardRow? GetSpoilerGuardItem(string userId, string itemId)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"{SpoilerGuardColumns} where UserId = @UserId and ItemId = @ItemId"))
        {
            statement.Bind("@UserId", userId);
            statement.Bind("@ItemId", itemId);
            return statement.Select(ReadSpoilerGuardRow).FirstOrDefault();
        }
    }

    /// <summary>Whether any enabled protection matches the item, its series, any of its collections, or its provider ids (the middleware's hot predicate).</summary>
    public bool IsSpoilerProtected(
        string userId, string itemId, string? seriesId, IReadOnlyList<string>? collectionIds, string? tmdbId, string? tvdbId)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        {
            var candidates = new List<string> { itemId };
            if (!string.IsNullOrEmpty(seriesId))
            {
                candidates.Add(seriesId!);
            }

            if (collectionIds is not null)
            {
                candidates.AddRange(collectionIds);
            }

            foreach (var candidate in candidates)
            {
                using var statement = connection.Prepare(
                    $"select 1 from {SpoilerGuardTable} where UserId = @UserId and Enabled != 0 and ItemId = @ItemId limit 1");
                statement.Bind("@UserId", userId);
                statement.Bind("@ItemId", candidate);
                if (statement.Select(row => row.GetInt64(0)).FirstOrDefault() == 1)
                {
                    return true;
                }
            }

            if (!string.IsNullOrEmpty(tmdbId) || !string.IsNullOrEmpty(tvdbId))
            {
                using var statement = connection.Prepare(
                    $@"select 1 from {SpoilerGuardTable}
                       where UserId = @UserId and Enabled != 0 and ((@TmdbId != '' and TmdbId = @TmdbId) or (@TvdbId != '' and TvdbId = @TvdbId)) limit 1");
                statement.Bind("@UserId", userId);
                statement.Bind("@TmdbId", tmdbId ?? string.Empty);
                statement.Bind("@TvdbId", tvdbId ?? string.Empty);
                return statement.Select(row => row.GetInt64(0)).FirstOrDefault() == 1;
            }

            return false;
        }
    }

    /// <summary>Inserts or updates one protection row (CreatedAt preserved on update).</summary>
    public void UpsertSpoilerGuard(SpoilerGuardRow row)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $@"insert into {SpoilerGuardTable} (UserId, ItemId, Kind, TmdbId, TvdbId, Enabled, CreatedAt, UpdatedAt)
                      values (@UserId, @ItemId, @Kind, @TmdbId, @TvdbId, @Enabled, @CreatedAt, @UpdatedAt)
                      on conflict(UserId, ItemId) do update set
                        Kind = excluded.Kind, TmdbId = excluded.TmdbId, TvdbId = excluded.TvdbId,
                        Enabled = excluded.Enabled, UpdatedAt = excluded.UpdatedAt"))
        {
            BindSpoilerGuard(statement, row);
            statement.ExecuteNonQuery();
        }
    }

    /// <summary>Flips one protection's enabled state (the per-title off switch — the row and its intent survive).</summary>
    public bool SetSpoilerGuardEnabled(string userId, string itemId, bool enabled, long nowMs)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"update {SpoilerGuardTable} set Enabled = @Enabled, UpdatedAt = @UpdatedAt where UserId = @UserId and ItemId = @ItemId"))
        {
            statement.Bind("@Enabled", enabled ? 1L : 0L);
            statement.Bind("@UpdatedAt", nowMs);
            statement.Bind("@UserId", userId);
            statement.Bind("@ItemId", itemId);
            return statement.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Deletes one protection row outright (un-protect).</summary>
    public bool DeleteSpoilerGuard(string userId, string itemId)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"delete from {SpoilerGuardTable} where UserId = @UserId and ItemId = @ItemId"))
        {
            statement.Bind("@UserId", userId);
            statement.Bind("@ItemId", itemId);
            return statement.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Every pending pre-arm for one user, oldest first.</summary>
    public IReadOnlyList<SpoilerPendingRow> GetSpoilerPending(string userId)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"{SpoilerPendingColumns} where UserId = @UserId order by CreatedAt, ProviderKey"))
        {
            statement.Bind("@UserId", userId);
            return statement.Select(ReadSpoilerPendingRow).ToList();
        }
    }

    /// <summary>
    /// Records one pending pre-arm, enforcing the per-user cap: inserting past
    /// <paramref name="cap"/> evicts the oldest rows until the user is back at
    /// the cap. Returns false when the row was not recorded (empty key).
    /// </summary>
    public bool AddSpoilerPending(SpoilerPendingRow row, int cap = 500)
    {
        if (string.IsNullOrWhiteSpace(row.ProviderKey))
        {
            return false;
        }

        using (_lock.Write())
        using (var connection = CreateConnection())
        {
            using (var statement = connection.Prepare(
                       $@"insert into {SpoilerPendingTable} (UserId, ProviderKey, MediaType, Title, CreatedAt)
                          values (@UserId, @ProviderKey, @MediaType, @Title, @CreatedAt)
                          on conflict(UserId, ProviderKey) do update set
                            MediaType = excluded.MediaType, Title = excluded.Title"))
            {
                statement.Bind("@UserId", row.UserId);
                statement.Bind("@ProviderKey", row.ProviderKey);
                statement.Bind("@MediaType", row.MediaType);
                BindNullable(statement, "@Title", row.Title);
                statement.Bind("@CreatedAt", row.CreatedAt);
                statement.ExecuteNonQuery();
            }

            using (var evict = connection.Prepare(
                       $@"delete from {SpoilerPendingTable}
                          where UserId = @UserId and ProviderKey in (
                            select ProviderKey from {SpoilerPendingTable} where UserId = @UserId
                            order by CreatedAt desc, ProviderKey desc limit -1 offset @Cap)"))
            {
                evict.Bind("@UserId", row.UserId);
                evict.Bind("@Cap", cap);
                evict.ExecuteNonQuery();
            }

            return true;
        }
    }

    /// <summary>Pending pre-arms matching one provider id (either provider), for the arrival promotion.</summary>
    public IReadOnlyList<SpoilerPendingRow> GetSpoilerPendingForProvider(string userId, string providerKey)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"{SpoilerPendingColumns} where UserId = @UserId and ProviderKey = @ProviderKey"))
        {
            statement.Bind("@UserId", userId);
            statement.Bind("@ProviderKey", providerKey);
            return statement.Select(ReadSpoilerPendingRow).ToList();
        }
    }

    /// <summary>Deletes one pending pre-arm (promoted, cancelled, or evicted by hand).</summary>
    public bool DeleteSpoilerPending(string userId, string providerKey)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"delete from {SpoilerPendingTable} where UserId = @UserId and ProviderKey = @ProviderKey"))
        {
            statement.Bind("@UserId", userId);
            statement.Bind("@ProviderKey", providerKey);
            return statement.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Every category override for one user.</summary>
    public IReadOnlyList<SpoilerOverrideRow> GetSpoilerOverrides(string userId)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"{SpoilerOverrideColumns} where UserId = @UserId order by Category"))
        {
            statement.Bind("@UserId", userId);
            return statement.Select(ReadSpoilerOverrideRow).ToList();
        }
    }

    /// <summary>Records one category override (reveal true/false) for one user.</summary>
    public void UpsertSpoilerOverride(SpoilerOverrideRow row)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $@"insert into {SpoilerOverridesTable} (UserId, Category, Reveal, UpdatedAt)
                      values (@UserId, @Category, @Reveal, @UpdatedAt)
                      on conflict(UserId, Category) do update set Reveal = excluded.Reveal, UpdatedAt = excluded.UpdatedAt"))
        {
            statement.Bind("@UserId", row.UserId);
            statement.Bind("@Category", row.Category);
            statement.Bind("@Reveal", row.Reveal ? 1L : 0L);
            statement.Bind("@UpdatedAt", row.UpdatedAt);
            statement.ExecuteNonQuery();
        }
    }

    private static void BindSpoilerGuard(SqliteCommand statement, SpoilerGuardRow row)
    {
        statement.Bind("@UserId", row.UserId);
        statement.Bind("@ItemId", row.ItemId);
        statement.Bind("@Kind", row.Kind.ToLowerInvariant());
        BindNullable(statement, "@TmdbId", string.IsNullOrWhiteSpace(row.TmdbId) ? null : row.TmdbId);
        BindNullable(statement, "@TvdbId", string.IsNullOrWhiteSpace(row.TvdbId) ? null : row.TvdbId);
        statement.Bind("@Enabled", row.Enabled ? 1L : 0L);
        statement.Bind("@CreatedAt", row.CreatedAt);
        statement.Bind("@UpdatedAt", row.UpdatedAt);
    }
}
