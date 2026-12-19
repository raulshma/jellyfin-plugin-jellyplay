using System.Linq;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.JellyPlay.Storage;

/// <summary>The Wikidata awards cache half of JellyPlayDatabase (schema v20).</summary>
public sealed partial class JellyPlayDatabase
{
    /// <summary>The cached awards row for one key, if any.</summary>
    public WikidataAwardsCacheRow? GetWikidataAwards(string cacheKey)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"select CacheKey, Found, PayloadJson, FetchedAt from {WikidataAwardsCacheTable} where CacheKey = @CacheKey"))
        {
            statement.Bind("@CacheKey", cacheKey);
            return statement.Select(row => new WikidataAwardsCacheRow(
                row.GetString(0), row.GetInt64(1) != 0, row.GetString(2), row.GetInt64(3))).FirstOrDefault();
        }
    }

    /// <summary>Upserts one awards cache row.</summary>
    public void UpsertWikidataAwards(WikidataAwardsCacheRow row)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $@"insert into {WikidataAwardsCacheTable} (CacheKey, Found, PayloadJson, FetchedAt)
                      values (@CacheKey, @Found, @PayloadJson, @FetchedAt)
                      on conflict(CacheKey) do update set
                        Found = excluded.Found, PayloadJson = excluded.PayloadJson, FetchedAt = excluded.FetchedAt"))
        {
            statement.Bind("@CacheKey", row.CacheKey);
            statement.Bind("@Found", row.Found ? 1 : 0);
            statement.Bind("@PayloadJson", row.PayloadJson);
            statement.Bind("@FetchedAt", row.FetchedAt);
            statement.ExecuteNonQuery();
        }
    }
}
