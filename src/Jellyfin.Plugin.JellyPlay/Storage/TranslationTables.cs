using System.Linq;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.JellyPlay.Storage;

/// <summary>The review-translation cache half of JellyPlayDatabase (schema v21).</summary>
public sealed partial class JellyPlayDatabase
{
    /// <summary>The cached translation for one key, if present.</summary>
    public string? GetTranslation(string cacheKey)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"select Translated from {TranslationCacheTable} where CacheKey = @CacheKey"))
        {
            statement.Bind("@CacheKey", cacheKey);
            return statement.Select(row => row.GetString(0)).FirstOrDefault();
        }
    }

    /// <summary>Stores one translation.</summary>
    public void UpsertTranslation(string cacheKey, string target, string translated, long fetchedAt)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $@"insert into {TranslationCacheTable} (CacheKey, Target, Translated, FetchedAt)
                      values (@CacheKey, @Target, @Translated, @FetchedAt)
                      on conflict(CacheKey) do update set
                        Target = excluded.Target, Translated = excluded.Translated, FetchedAt = excluded.FetchedAt"))
        {
            statement.Bind("@CacheKey", cacheKey);
            statement.Bind("@Target", target);
            statement.Bind("@Translated", translated);
            statement.Bind("@FetchedAt", fetchedAt);
            statement.ExecuteNonQuery();
        }
    }

    /// <summary>Deletes translations fetched before the cutoff (the weekly clear task); returns the count.</summary>
    public int DeleteTranslationsOlderThan(long cutoffMs)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"delete from {TranslationCacheTable} where FetchedAt < @Cutoff"))
        {
            statement.Bind("@Cutoff", cutoffMs);
            return statement.ExecuteNonQuery();
        }
    }

    /// <summary>Deletes every cached translation (admin clear).</summary>
    public int ClearTranslations()
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"delete from {TranslationCacheTable}"))
        {
            return statement.ExecuteNonQuery();
        }
    }
}
