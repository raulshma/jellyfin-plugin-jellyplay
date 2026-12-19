using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.JellyPlay.Storage;

/// <summary>The watchlist-sync retention half of JellyPlayDatabase (schema v16).</summary>
public sealed partial class JellyPlayDatabase
{
    private const string WatchlistRetentionColumns =
        $"select UserId, ItemKey, Source, Ts from {WatchlistRetentionTable}";

    private static WatchlistRetentionRow ReadWatchlistRetentionRow(SqliteRow row) => new(
        row.GetString(0),
        row.GetString(1),
        row.GetString(2),
        row.GetInt64(3));

    /// <summary>Every retention row for one user.</summary>
    public IReadOnlyList<WatchlistRetentionRow> GetWatchlistRetention(string userId)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"{WatchlistRetentionColumns} where UserId = @UserId order by ItemKey, Source"))
        {
            statement.Bind("@UserId", userId);
            return statement.Select(ReadWatchlistRetentionRow).ToList();
        }
    }

    /// <summary>Records (or refreshes) one retention proof.</summary>
    public void UpsertWatchlistRetention(WatchlistRetentionRow row)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $@"insert into {WatchlistRetentionTable} (UserId, ItemKey, Source, Ts)
                      values (@UserId, @ItemKey, @Source, @Ts)
                      on conflict(UserId, ItemKey, Source) do update set Ts = excluded.Ts"))
        {
            statement.Bind("@UserId", row.UserId);
            statement.Bind("@ItemKey", row.ItemKey);
            statement.Bind("@Source", row.Source.ToLowerInvariant());
            statement.Bind("@Ts", row.Ts);
            statement.ExecuteNonQuery();
        }
    }

    /// <summary>Forgets one retention proof (a deliberate un-watchlist clears both directions).</summary>
    public bool RemoveWatchlistRetention(string userId, string itemKey, string source)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"delete from {WatchlistRetentionTable} where UserId = @UserId and ItemKey = @ItemKey and Source = @Source"))
        {
            statement.Bind("@UserId", userId);
            statement.Bind("@ItemKey", itemKey);
            statement.Bind("@Source", source.ToLowerInvariant());
            return statement.ExecuteNonQuery() > 0;
        }
    }
}
