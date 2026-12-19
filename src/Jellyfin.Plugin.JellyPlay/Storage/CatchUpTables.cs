using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.JellyPlay.Storage;

/// <summary>The Catch Up triage-log half of JellyPlayDatabase (schema v18).</summary>
public sealed partial class JellyPlayDatabase
{
    private const string CatchUpLogColumns =
        $"select Id, UserId, ItemId, ItemName, Action, Ts from {CatchUpLogTable}";

    private static CatchUpLogRow ReadCatchUpLogRow(SqliteRow row) => new(
        row.GetInt64(0),
        row.GetString(1),
        row.GetString(2),
        row.GetString(3),
        row.GetString(4),
        row.GetInt64(5));

    /// <summary>Appends one deck action; prunes past the retention cap every 50th row.</summary>
    public long RecordCatchUp(CatchUpLogRow row, int retentionRows)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        {
            long id;
            using (var statement = connection.Prepare(
                       $@"insert into {CatchUpLogTable} (UserId, ItemId, ItemName, Action, Ts)
                          values (@UserId, @ItemId, @ItemName, @Action, @Ts);
                          select last_insert_rowid()"))
            {
                statement.Bind("@UserId", row.UserId);
                statement.Bind("@ItemId", row.ItemId);
                statement.Bind("@ItemName", row.ItemName);
                statement.Bind("@Action", row.Action.ToLowerInvariant());
                statement.Bind("@Ts", row.Ts);
                id = statement.Select(r => r.GetInt64(0)).First();
            }

            if (id % 50 == 0 && retentionRows > 0)
            {
                using var prune = connection.Prepare(
                    $@"delete from {CatchUpLogTable} where Id in (
                        select Id from {CatchUpLogTable} order by Id asc limit -1 offset {retentionRows})");
                prune.ExecuteNonQuery();
            }

            return id;
        }
    }

    /// <summary>Deletes the caller's newest log row (the deck's Undo); true when a row went.</summary>
    public bool DeleteLatestCatchUp(string userId)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $@"delete from {CatchUpLogTable} where Id = (
                        select Id from {CatchUpLogTable} where UserId = @UserId order by Id desc limit 1)"))
        {
            statement.Bind("@UserId", userId);
            return statement.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>
    /// Newest log rows, optionally one user / one action / a name search /
    /// a timestamp floor (admin feed filters; nulls unfiltered).
    /// </summary>
    public IReadOnlyList<CatchUpLogRow> GetCatchUpLog(
        string? onlyUserId, string? action, string? search, long? sinceTs, int limit)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        {
            var clauses = new List<string>();
            if (onlyUserId is not null) clauses.Add("UserId = @UserId");
            if (action is not null) clauses.Add("Action = @Action");
            if (search is not null) clauses.Add("ItemName like @Search");
            if (sinceTs is not null) clauses.Add("Ts >= @Since");
            var where = clauses.Count == 0 ? string.Empty : " where " + string.Join(" and ", clauses);
            using var statement = connection.Prepare(
                $"{CatchUpLogColumns}{where} order by Ts desc, Id desc limit @Limit");
            if (onlyUserId is not null) statement.Bind("@UserId", onlyUserId);
            if (action is not null) statement.Bind("@Action", action.ToLowerInvariant());
            if (search is not null) statement.Bind("@Search", "%" + search + "%");
            if (sinceTs is not null) statement.Bind("@Since", sinceTs.Value);
            statement.Bind("@Limit", Math.Clamp(limit, 1, 500));
            return statement.Select(ReadCatchUpLogRow).ToList();
        }
    }

    /// <summary>Every log row for one user (dismissed-id derivation + summaries), newest first.</summary>
    public IReadOnlyList<CatchUpLogRow> GetCatchUpLogForUser(string userId, int limit = 5000)
        => GetCatchUpLog(userId, null, null, null, limit);

    /// <summary>Every log row in the retained window (admin summary input), newest first.</summary>
    public IReadOnlyList<CatchUpLogRow> GetAllCatchUpLog(int limit = 5000)
        => GetCatchUpLog(null, null, null, null, limit);
}
