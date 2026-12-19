using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.JellyPlay.Storage;

/// <summary>The Leaving Soon snapshot half of JellyPlayDatabase (schema v22).</summary>
public sealed partial class JellyPlayDatabase
{
    private const string LeavingSoonColumns =
        $"select ProviderKey, CandidateKey, ExternalId, ItemKey, JellyfinItemId, Title, LeavesAt, SizeBytes, UpdatedAt from {LeavingSoonEntriesTable}";

    private static LeavingSoonEntryRow ReadLeavingSoonRow(SqliteRow row) => new(
        row.GetString(0),
        row.GetString(1),
        row.IsDBNull(2) ? null : row.GetString(2),
        row.GetString(3),
        row.IsDBNull(4) ? null : row.GetString(4),
        row.GetString(5),
        row.GetInt64(6),
        row.GetInt64(7),
        row.GetInt64(8));

    /// <summary>Every snapshot row, soonest first.</summary>
    public IReadOnlyList<LeavingSoonEntryRow> GetLeavingSoonEntries()
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"{LeavingSoonColumns} order by LeavesAt asc, Title"))
        {
            return statement.Select(ReadLeavingSoonRow).ToList();
        }
    }

    /// <summary>Snapshot rows naming one Jellyfin item (badge/action resolution).</summary>
    public IReadOnlyList<LeavingSoonEntryRow> GetLeavingSoonForItem(string jellyfinItemId)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"{LeavingSoonColumns} where JellyfinItemId = @ItemId order by LeavesAt asc"))
        {
            statement.Bind("@ItemId", jellyfinItemId);
            return statement.Select(ReadLeavingSoonRow).ToList();
        }
    }

    /// <summary>Replaces one provider's snapshot rows atomically (delete + inserts in one write lock).</summary>
    public void ReplaceLeavingSoonProvider(string providerPrefix, IReadOnlyList<LeavingSoonEntryRow> rows)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var delete = connection.Prepare(
                   $"delete from {LeavingSoonEntriesTable} where ProviderKey like @Prefix"))
        {
            delete.Bind("@Prefix", providerPrefix + "%");
            delete.ExecuteNonQuery();
        }

        foreach (var row in rows)
        {
            using var connection = CreateConnection();
            using var statement = connection.Prepare(
                $@"insert into {LeavingSoonEntriesTable}
                     (ProviderKey, CandidateKey, ExternalId, ItemKey, JellyfinItemId, Title, LeavesAt, SizeBytes, UpdatedAt)
                   values (@ProviderKey, @CandidateKey, @ExternalId, @ItemKey, @JellyfinItemId, @Title, @LeavesAt, @SizeBytes, @UpdatedAt)
                   on conflict(ProviderKey, ItemKey, CandidateKey) do update set
                     ExternalId = excluded.ExternalId, JellyfinItemId = excluded.JellyfinItemId,
                     Title = excluded.Title, LeavesAt = excluded.LeavesAt, SizeBytes = excluded.SizeBytes, UpdatedAt = excluded.UpdatedAt");
            statement.Bind("@ProviderKey", row.ProviderKey);
            statement.Bind("@CandidateKey", row.CandidateKey);
            BindNullable(statement, "@ExternalId", row.ExternalId);
            statement.Bind("@ItemKey", row.ItemKey);
            BindNullable(statement, "@JellyfinItemId", row.JellyfinItemId);
            statement.Bind("@Title", row.Title);
            statement.Bind("@LeavesAt", row.LeavesAt);
            statement.Bind("@SizeBytes", row.SizeBytes);
            statement.Bind("@UpdatedAt", row.UpdatedAt);
            statement.ExecuteNonQuery();
        }
    }
}
