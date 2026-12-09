using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.JellyPlay.Storage;

/// <summary>The *arr-bridge half of JellyPlayDatabase (schema v10): encrypted server configs + per-instance path mappings.</summary>
public sealed partial class JellyPlayDatabase
{
    private const string ArrServerColumns =
        $"select Id, Kind, Name, BaseUrl, ApiKeyEnc, Enabled, CreatedAt, UpdatedAt from {ArrServersTable}";

    private const string ArrPathMappingColumns =
        $"select Id, ServerId, JellyfinPath, ArrPath, CreatedAt, UpdatedAt from {ArrPathMappingsTable}";

    private static ArrServerRow ReadArrServerRow(SqliteRow row) => new(
        row.GetInt64(0),
        row.GetString(1),
        row.GetString(2),
        row.GetString(3),
        (byte[]?)row.GetValue(4),
        row.GetInt64(5) != 0,
        row.GetInt64(6),
        row.GetInt64(7));

    private static ArrPathMappingRow ReadArrPathMappingRow(SqliteRow row) => new(
        row.GetInt64(0),
        row.GetInt64(1),
        row.GetString(2),
        row.GetString(3),
        row.GetInt64(4),
        row.GetInt64(5));

    /// <summary>All arr-bridge servers, optionally narrowed to one kind (case-insensitive).</summary>
    public IReadOnlyList<ArrServerRow> GetArrServers(string? kind = null)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        {
            var sql = kind is null
                ? $"{ArrServerColumns} order by Kind, Name, Id"
                : $"{ArrServerColumns} where Kind = @Kind order by Name, Id";
            using var statement = connection.Prepare(sql);
            if (kind is not null)
            {
                statement.Bind("@Kind", kind.ToLowerInvariant());
            }

            return statement.Select(ReadArrServerRow).ToList();
        }
    }

    /// <summary>One arr-bridge server by id, any state.</summary>
    public ArrServerRow? GetArrServer(long id)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"{ArrServerColumns} where Id = @Id"))
        {
            statement.Bind("@Id", id);
            return statement.Select(ReadArrServerRow).FirstOrDefault();
        }
    }

    /// <summary>Whether any enabled server exists for one of the bridge kinds (the capabilities gate's DB half).</summary>
    public bool HasEnabledArrServer(params string[] kinds)
    {
        if (kinds.Length == 0)
        {
            return false;
        }

        foreach (var kind in kinds)
        {
            using (_lock.Read())
            using (var connection = CreateConnection())
            using (var statement = connection.Prepare(
                       $"select 1 from {ArrServersTable} where Kind = @Kind and Enabled != 0 limit 1"))
            {
                statement.Bind("@Kind", kind.ToLowerInvariant());
                if (statement.Select(row => row.GetInt64(0)).FirstOrDefault() == 1)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Inserts (<paramref name="id"/> 0) or updates one server row and returns
    /// its id. A null <paramref name="apiKeyEnc"/> on update keeps the stored
    /// key (the dashboard's blank-key-means-unchanged convention).
    /// </summary>
    public long UpsertArrServer(
        long id, string kind, string name, string baseUrl, byte[]? apiKeyEnc, bool enabled, long nowMs)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        {
            if (id == 0)
            {
                using var statement = connection.Prepare(
                    $@"insert into {ArrServersTable} (Kind, Name, BaseUrl, ApiKeyEnc, Enabled, CreatedAt, UpdatedAt)
                       values (@Kind, @Name, @BaseUrl, @ApiKeyEnc, @Enabled, @CreatedAt, @UpdatedAt);
                       select last_insert_rowid()");
                BindArrServer(statement, kind, name, baseUrl, apiKeyEnc, enabled, nowMs, nowMs);
                return statement.Select(row => row.GetInt64(0)).First();
            }

            using (var statement = connection.Prepare(
                       $@"update {ArrServersTable} set Kind = @Kind, Name = @Name, BaseUrl = @BaseUrl,
                          ApiKeyEnc = coalesce(@ApiKeyEnc, ApiKeyEnc), Enabled = @Enabled, UpdatedAt = @UpdatedAt
                          where Id = @Id"))
            {
                BindArrServer(statement, kind, name, baseUrl, apiKeyEnc, enabled, nowMs, nowMs);
                statement.Bind("@Id", id);
                statement.ExecuteNonQuery();
            }

            return id;
        }
    }

    /// <summary>Deletes one server and (service-side cascade — no FK enforcement on pooled connections) its path mappings.</summary>
    public bool DeleteArrServer(long id)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        {
            using (var mappings = connection.Prepare($"delete from {ArrPathMappingsTable} where ServerId = @Id"))
            {
                mappings.Bind("@Id", id);
                mappings.ExecuteNonQuery();
            }

            using var statement = connection.Prepare($"delete from {ArrServersTable} where Id = @Id");
            statement.Bind("@Id", id);
            return statement.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>All path mappings, optionally narrowed to one server.</summary>
    public IReadOnlyList<ArrPathMappingRow> GetArrPathMappings(long? serverId = null)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        {
            var sql = serverId is null
                ? $"{ArrPathMappingColumns} order by ServerId, JellyfinPath, Id"
                : $"{ArrPathMappingColumns} where ServerId = @ServerId order by JellyfinPath, Id";
            using var statement = connection.Prepare(sql);
            if (serverId is not null)
            {
                statement.Bind("@ServerId", serverId.Value);
            }

            return statement.Select(ReadArrPathMappingRow).ToList();
        }
    }

    /// <summary>Inserts (id 0) or updates one path mapping and returns its id.</summary>
    public long UpsertArrPathMapping(
        long id, long serverId, string jellyfinPath, string arrPath, long nowMs)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        {
            if (id == 0)
            {
                using var statement = connection.Prepare(
                    $@"insert into {ArrPathMappingsTable} (ServerId, JellyfinPath, ArrPath, CreatedAt, UpdatedAt)
                       values (@ServerId, @JellyfinPath, @ArrPath, @CreatedAt, @UpdatedAt);
                       select last_insert_rowid()");
                BindArrPathMapping(statement, serverId, jellyfinPath, arrPath, nowMs, nowMs);
                return statement.Select(row => row.GetInt64(0)).First();
            }

            using (var statement = connection.Prepare(
                       $@"update {ArrPathMappingsTable} set ServerId = @ServerId, JellyfinPath = @JellyfinPath,
                          ArrPath = @ArrPath, UpdatedAt = @UpdatedAt where Id = @Id"))
            {
                BindArrPathMapping(statement, serverId, jellyfinPath, arrPath, nowMs, nowMs);
                statement.Bind("@Id", id);
                statement.ExecuteNonQuery();
            }

            return id;
        }
    }

    /// <summary>Deletes one path mapping by id.</summary>
    public bool DeleteArrPathMapping(long id)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"delete from {ArrPathMappingsTable} where Id = @Id"))
        {
            statement.Bind("@Id", id);
            return statement.ExecuteNonQuery() > 0;
        }
    }

    private static void BindArrServer(
        SqliteCommand statement, string kind, string name, string baseUrl, byte[]? apiKeyEnc, bool enabled, long createdAt, long updatedAt)
    {
        statement.Bind("@Kind", kind.ToLowerInvariant());
        statement.Bind("@Name", name);
        statement.Bind("@BaseUrl", baseUrl);
        BindNullable(statement, "@ApiKeyEnc", apiKeyEnc);
        statement.Bind("@Enabled", enabled ? 1L : 0L);
        statement.Bind("@CreatedAt", createdAt);
        statement.Bind("@UpdatedAt", updatedAt);
    }

    private static void BindArrPathMapping(
        SqliteCommand statement, long serverId, string jellyfinPath, string arrPath, long createdAt, long updatedAt)
    {
        statement.Bind("@ServerId", serverId);
        statement.Bind("@JellyfinPath", jellyfinPath);
        statement.Bind("@ArrPath", arrPath);
        statement.Bind("@CreatedAt", createdAt);
        statement.Bind("@UpdatedAt", updatedAt);
    }
}
