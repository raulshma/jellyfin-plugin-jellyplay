using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.JellyPlay.Storage;

/// <summary>The DoesTheDogDie cache half of JellyPlayDatabase (schema v19).</summary>
public sealed partial class JellyPlayDatabase
{
    private const string DtddCacheColumns =
        $"select MediaType, TmdbId, Found, Confirmed, ItemId, Name, TopicsJson, FetchedAt from {DtddCacheTable}";

    private static DtddCacheRow ReadDtddCacheRow(SqliteRow row) => new(
        row.GetString(0),
        row.GetString(1),
        row.GetInt64(2) != 0,
        row.GetInt64(3) != 0,
        row.IsDBNull(4) ? null : (int)row.GetInt64(4),
        row.GetString(5),
        row.GetString(6),
        row.GetInt64(7));

    /// <summary>The cached warnings row for one (mediaType, tmdbId), if any.</summary>
    public DtddCacheRow? GetDtddCache(string mediaType, string tmdbId)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"{DtddCacheColumns} where MediaType = @MediaType and TmdbId = @TmdbId"))
        {
            statement.Bind("@MediaType", mediaType);
            statement.Bind("@TmdbId", tmdbId);
            return statement.Select(ReadDtddCacheRow).FirstOrDefault();
        }
    }

    /// <summary>Upserts one warnings row (freshness is the service's call).</summary>
    public void UpsertDtddCache(DtddCacheRow row)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $@"insert into {DtddCacheTable} (MediaType, TmdbId, Found, Confirmed, ItemId, Name, TopicsJson, FetchedAt)
                      values (@MediaType, @TmdbId, @Found, @Confirmed, @ItemId, @Name, @TopicsJson, @FetchedAt)
                      on conflict(MediaType, TmdbId) do update set
                        Found = excluded.Found, Confirmed = excluded.Confirmed, ItemId = excluded.ItemId,
                        Name = excluded.Name, TopicsJson = excluded.TopicsJson, FetchedAt = excluded.FetchedAt"))
        {
            statement.Bind("@MediaType", row.MediaType);
            statement.Bind("@TmdbId", row.TmdbId);
            statement.Bind("@Found", row.Found ? 1 : 0);
            statement.Bind("@Confirmed", row.Confirmed ? 1 : 0);
            if (row.ItemId is { } itemId)
            {
                statement.Bind("@ItemId", itemId);
            }
            else
            {
                BindNullable(statement, "@ItemId", (string?)null);
            }

            statement.Bind("@Name", row.Name);
            statement.Bind("@TopicsJson", row.TopicsJson);
            statement.Bind("@FetchedAt", row.FetchedAt);
            statement.ExecuteNonQuery();
        }
    }

    /// <summary>The cached catalog payload + fetch stamp, if any.</summary>
    public (string PayloadJson, long FetchedAt)? GetDtddCatalog()
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"select PayloadJson, FetchedAt from {DtddCatalogTable} where Id = 1"))
        {
            return statement.Select(row => (row.GetString(0), row.GetInt64(1))).FirstOrDefault();
        }
    }

    /// <summary>Stores the catalog payload (singleton row).</summary>
    public void UpsertDtddCatalog(string payloadJson, long fetchedAt)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $@"insert into {DtddCatalogTable} (Id, PayloadJson, FetchedAt)
                      values (1, @PayloadJson, @FetchedAt)
                      on conflict(Id) do update set PayloadJson = excluded.PayloadJson, FetchedAt = excluded.FetchedAt"))
        {
            statement.Bind("@PayloadJson", payloadJson);
            statement.Bind("@FetchedAt", fetchedAt);
            statement.ExecuteNonQuery();
        }
    }
}
