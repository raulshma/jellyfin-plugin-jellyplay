using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.JellyPlay.Storage;

/// <summary>The server-ops state half of JellyPlayDatabase (schema v23): branding, cache epoch, usage counters.</summary>
public sealed partial class JellyPlayDatabase
{
    // ── Branding singleton ────────────────────────────────────────────────

    /// <summary>The branding row, if one was ever saved.</summary>
    public BrandingStateRow? GetBrandingState()
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"select Enabled, LogoUrl, SplashUrl, BannerUrl, ServerName, UpdatedAt from {BrandingStateTable} where Id = 1"))
        {
            return statement.Select(row => new BrandingStateRow(
                row.GetInt64(0) != 0, row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4), row.GetInt64(5)))
                .FirstOrDefault();
        }
    }

    /// <summary>Upserts the branding singleton.</summary>
    public void UpsertBrandingState(BrandingStateRow row)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $@"insert into {BrandingStateTable} (Id, Enabled, LogoUrl, SplashUrl, BannerUrl, ServerName, UpdatedAt)
                      values (1, @Enabled, @LogoUrl, @SplashUrl, @BannerUrl, @ServerName, @UpdatedAt)
                      on conflict(Id) do update set
                        Enabled = excluded.Enabled, LogoUrl = excluded.LogoUrl, SplashUrl = excluded.SplashUrl,
                        BannerUrl = excluded.BannerUrl, ServerName = excluded.ServerName, UpdatedAt = excluded.UpdatedAt"))
        {
            statement.Bind("@Enabled", row.Enabled ? 1 : 0);
            statement.Bind("@LogoUrl", row.LogoUrl);
            statement.Bind("@SplashUrl", row.SplashUrl);
            statement.Bind("@BannerUrl", row.BannerUrl);
            statement.Bind("@ServerName", row.ServerName);
            statement.Bind("@UpdatedAt", row.UpdatedAt);
            statement.ExecuteNonQuery();
        }
    }

    // ── Cache invalidation epoch ──────────────────────────────────────────

    /// <summary>The current cache epoch (0 before the first invalidation).</summary>
    public long GetCacheEpoch()
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"select Epoch from {CacheInvalidationStateTable} where Id = 1"))
        {
            return statement.Select(row => row.GetInt64(0)).FirstOrDefault();
        }
    }

    /// <summary>Bumps the epoch atomically and returns the new value.</summary>
    public long BumpCacheEpoch(long nowMs)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        {
            using (var upsert = connection.Prepare(
                       $@"insert into {CacheInvalidationStateTable} (Id, Epoch, UpdatedAt)
                          values (1, 1, @UpdatedAt)
                          on conflict(Id) do update set Epoch = Epoch + 1, UpdatedAt = excluded.UpdatedAt"))
            {
                upsert.Bind("@UpdatedAt", nowMs);
                upsert.ExecuteNonQuery();
            }

            using var read = connection.Prepare($"select Epoch from {CacheInvalidationStateTable} where Id = 1");
            return read.Select(row => row.GetInt64(0)).First();
        }
    }

    // ── Usage counters ────────────────────────────────────────────────────

    /// <summary>Increments one (event, day) counter by one.</summary>
    public void IncrementUsageCounter(string eventName, string day)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $@"insert into {UsageCountersTable} (EventName, Day, Count)
                      values (@EventName, @Day, 1)
                      on conflict(EventName, Day) do update set Count = Count + 1"))
        {
            statement.Bind("@EventName", eventName);
            statement.Bind("@Day", day);
            statement.ExecuteNonQuery();
        }
    }

    /// <summary>All counters with non-zero counts, name order.</summary>
    public IReadOnlyList<UsageCounterRow> GetUsageCounters()
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"select EventName, Day, Count from {UsageCountersTable} where Count > 0 order by EventName, Day"))
        {
            return statement.Select(row => new UsageCounterRow(row.GetString(0), row.GetString(1), row.GetInt64(2))).ToList();
        }
    }
}
