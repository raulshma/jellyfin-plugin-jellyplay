using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.JellyPlay.Storage;

/// <summary>The Hidden Content half of JellyPlayDatabase (schema v12): per-user global/scoped suppressions.</summary>
public sealed partial class JellyPlayDatabase
{
    private const string HiddenContentColumns =
        $"select UserId, ItemId, TargetType, Scope, SeriesId, CreatedAt from {HiddenContentTable}";

    private static HiddenContentRow ReadHiddenContentRow(SqliteRow row) => new(
        row.GetString(0),
        row.GetString(1),
        row.GetString(2),
        row.GetString(3),
        row.IsDBNull(4) ? null : row.GetString(4),
        row.GetInt64(5));

    /// <summary>Every hidden row for one user, optionally narrowed to one scope.</summary>
    public IReadOnlyList<HiddenContentRow> GetHiddenContent(string userId, string? scope = null)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        {
            var sql = scope is null
                ? $"{HiddenContentColumns} where UserId = @UserId order by CreatedAt, ItemId"
                : $"{HiddenContentColumns} where UserId = @UserId and Scope = @Scope order by CreatedAt, ItemId";
            using var statement = connection.Prepare(sql);
            statement.Bind("@UserId", userId);
            if (scope is not null)
            {
                statement.Bind("@Scope", scope.ToLowerInvariant());
            }

            return statement.Select(ReadHiddenContentRow).ToList();
        }
    }

    /// <summary>
    /// The middleware's hot read: hidden item ids for one user across the
    /// global scope plus one surface scope (null scope = global only), and
    /// hidden series ids (children inherit). One connection, both sets.
    /// </summary>
    public (IReadOnlySet<string> ItemIds, IReadOnlySet<string> SeriesIds, IReadOnlySet<string> PersonIds) GetHiddenSets(
        string userId, string? scope)
    {
        var items = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var series = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var people = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in GetHiddenContent(userId))
        {
            var inScope = string.Equals(row.Scope, HiddenScopes.Global, StringComparison.OrdinalIgnoreCase)
                || (scope is not null && string.Equals(row.Scope, scope, StringComparison.OrdinalIgnoreCase));
            if (!inScope)
            {
                continue;
            }

            if (string.Equals(row.TargetType, "person", StringComparison.OrdinalIgnoreCase))
            {
                people.Add(row.ItemId);
            }
            else
            {
                items.Add(row.ItemId);
            }

            if (!string.IsNullOrEmpty(row.SeriesId))
            {
                series.Add(row.SeriesId!);
            }

            if (string.Equals(row.TargetType, "series", StringComparison.OrdinalIgnoreCase))
            {
                series.Add(row.ItemId);
            }
        }

        return (items, series, people);
    }

    /// <summary>Records one suppression (idempotent on the (user, item, scope) key).</summary>
    public void AddHiddenContent(HiddenContentRow row)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $@"insert or ignore into {HiddenContentTable} (UserId, ItemId, TargetType, Scope, SeriesId, CreatedAt)
                      values (@UserId, @ItemId, @TargetType, @Scope, @SeriesId, @CreatedAt)"))
        {
            BindHiddenContent(statement, row);
            statement.ExecuteNonQuery();
        }
    }

    /// <summary>Lifts one suppression; a null scope lifts every scope for the item.</summary>
    public int RemoveHiddenContent(string userId, string itemId, string? scope = null)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        {
            var sql = scope is null
                ? $"delete from {HiddenContentTable} where UserId = @UserId and ItemId = @ItemId"
                : $"delete from {HiddenContentTable} where UserId = @UserId and ItemId = @ItemId and Scope = @Scope";
            using var statement = connection.Prepare(sql);
            statement.Bind("@UserId", userId);
            statement.Bind("@ItemId", itemId);
            if (scope is not null)
            {
                statement.Bind("@Scope", scope.ToLowerInvariant());
            }

            return statement.ExecuteNonQuery();
        }
    }

    /// <summary>Clears one scope for one user (null scope = everything).</summary>
    public int ClearHiddenContent(string userId, string? scope = null)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        {
            var sql = scope is null
                ? $"delete from {HiddenContentTable} where UserId = @UserId"
                : $"delete from {HiddenContentTable} where UserId = @UserId and Scope = @Scope";
            using var statement = connection.Prepare(sql);
            statement.Bind("@UserId", userId);
            if (scope is not null)
            {
                statement.Bind("@Scope", scope.ToLowerInvariant());
            }

            return statement.ExecuteNonQuery();
        }
    }

    /// <summary>CW-on-resume clear: scoped continue-watching rows for one item die when playback resumes it.</summary>
    public int ClearHiddenContinueWatching(string userId, string itemId)
        => RemoveHiddenContent(userId, itemId, HiddenScopes.ContinueWatching);

    private static void BindHiddenContent(SqliteCommand statement, HiddenContentRow row)
    {
        statement.Bind("@UserId", row.UserId);
        statement.Bind("@ItemId", row.ItemId);
        statement.Bind("@TargetType", row.TargetType.ToLowerInvariant());
        statement.Bind("@Scope", row.Scope.ToLowerInvariant());
        BindNullable(statement, "@SeriesId", string.IsNullOrWhiteSpace(row.SeriesId) ? null : row.SeriesId);
        statement.Bind("@CreatedAt", row.CreatedAt);
    }

    /// <summary>Scope spellings (the wire contract's — one home).</summary>
    public static class HiddenScopes
    {
        public const string Global = "global";
        public const string ContinueWatching = "continuewatching";
        public const string NextUp = "nextup";
        public const string Home = "home";

        public static readonly IReadOnlyList<string> All = [Global, ContinueWatching, NextUp, Home];

        public static bool IsKnown(string? scope)
            => scope is not null && All.Contains(scope.ToLowerInvariant());
    }
}
