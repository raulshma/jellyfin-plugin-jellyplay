using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.JellyPlay.Storage;

/// <summary>The Maintenance Mode half of JellyPlayDatabase (schema v15): window row + crash-safe lock journal.</summary>
public sealed partial class JellyPlayDatabase
{
    private const string MaintenanceStateColumns =
        $"select Enabled, Mode, Message, EndsAt, DailyStartMinute, DailyEndMinute, LockMode, UserIdsJson, UpdatedAt from {MaintenanceStateTable}";

    private const string MaintenanceLockColumns =
        $"select UserId, WasDisabled, WasRemoteEnabled, LockedAt from {MaintenanceLockTable}";

    private static MaintenanceStateRow ReadMaintenanceStateRow(SqliteRow row) => new(
        row.GetInt64(0) != 0,
        row.GetString(1),
        row.GetString(2),
        row.GetInt64(3),
        (int)row.GetInt64(4),
        (int)row.GetInt64(5),
        row.GetString(6),
        row.GetString(7),
        row.GetInt64(8));

    private static MaintenanceLockRow ReadMaintenanceLockRow(SqliteRow row) => new(
        row.GetString(0),
        row.GetInt64(1) != 0,
        row.GetInt64(2) != 0,
        row.GetInt64(3));

    /// <summary>The single window row (null = never configured).</summary>
    public MaintenanceStateRow? GetMaintenanceState()
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"{MaintenanceStateColumns}"))
        {
            return statement.Select(ReadMaintenanceStateRow).FirstOrDefault();
        }
    }

    /// <summary>Upserts the single window row.</summary>
    public void UpsertMaintenanceState(MaintenanceStateRow row)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $@"insert into {MaintenanceStateTable}
                        (Id, Enabled, Mode, Message, EndsAt, DailyStartMinute, DailyEndMinute, LockMode, UserIdsJson, UpdatedAt)
                      values (1, @Enabled, @Mode, @Message, @EndsAt, @DailyStartMinute, @DailyEndMinute, @LockMode, @UserIdsJson, @UpdatedAt)
                      on conflict(Id) do update set
                        Enabled = excluded.Enabled, Mode = excluded.Mode, Message = excluded.Message,
                        EndsAt = excluded.EndsAt, DailyStartMinute = excluded.DailyStartMinute,
                        DailyEndMinute = excluded.DailyEndMinute, LockMode = excluded.LockMode,
                        UserIdsJson = excluded.UserIdsJson, UpdatedAt = excluded.UpdatedAt"))
        {
            statement.Bind("@Enabled", row.Enabled ? 1L : 0L);
            statement.Bind("@Mode", row.Mode);
            statement.Bind("@Message", row.Message);
            statement.Bind("@EndsAt", row.EndsAt);
            statement.Bind("@DailyStartMinute", row.DailyStartMinute);
            statement.Bind("@DailyEndMinute", row.DailyEndMinute);
            statement.Bind("@LockMode", row.LockMode);
            statement.Bind("@UserIdsJson", row.UserIdsJson);
            statement.Bind("@UpdatedAt", row.UpdatedAt);
            statement.ExecuteNonQuery();
        }
    }

    /// <summary>Every journal row (the lock set + pre-lock facts).</summary>
    public IReadOnlyList<MaintenanceLockRow> GetMaintenanceLocks()
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"{MaintenanceLockColumns} order by UserId"))
        {
            return statement.Select(ReadMaintenanceLockRow).ToList();
        }
    }

    /// <summary>Journals one target's pre-lock facts (written BEFORE its lock applies).</summary>
    public void AddMaintenanceLock(MaintenanceLockRow row)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $@"insert or ignore into {MaintenanceLockTable} (UserId, WasDisabled, WasRemoteEnabled, LockedAt)
                      values (@UserId, @WasDisabled, @WasRemoteEnabled, @LockedAt)"))
        {
            statement.Bind("@UserId", row.UserId);
            statement.Bind("@WasDisabled", row.WasDisabled ? 1L : 0L);
            statement.Bind("@WasRemoteEnabled", row.WasRemoteEnabled ? 1L : 0L);
            statement.Bind("@LockedAt", row.LockedAt);
            statement.ExecuteNonQuery();
        }
    }

    /// <summary>Deletes one journal row (its restore landed).</summary>
    public bool RemoveMaintenanceLock(string userId)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"delete from {MaintenanceLockTable} where UserId = @UserId"))
        {
            statement.Bind("@UserId", userId);
            return statement.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Empties the journal (bulk restore consumed every row).</summary>
    public int ClearMaintenanceLocks()
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"delete from {MaintenanceLockTable}"))
        {
            return statement.ExecuteNonQuery();
        }
    }
}
