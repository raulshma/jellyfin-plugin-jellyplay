using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.JellyPlay.Storage;

/// <summary>The extended-media-tags half of JellyPlayDatabase (schema v17): tag cache entries, look overrides, Matroska language cache.</summary>
public sealed partial class JellyPlayDatabase
{
    /// <summary>Admin look overrides retained (service rejects new keys past the cap).</summary>
    public const int TagLookOverrideCap = 500;

    private const string TagCacheColumns =
        $"select ItemId, Type, TmdbId, SeriesId, PayloadJson, Revision, UpdatedAt from {TagCacheTable}";

    private const string TagLookOverrideColumns =
        $"select ItemId, Scope, LookJson, UpdatedAt, UpdatedBy from {TagLookOverridesTable}";

    private const string MatroskaLanguageColumns =
        $"select PathHash, Path, AudioLanguagesJson, SubtitleLanguagesJson, SdhLanguagesJson, FileTicks, UpdatedAt from {MatroskaLanguageCacheTable}";

    private static TagCacheRow ReadTagCacheRow(SqliteRow row) => new(
        row.GetString(0),
        row.GetString(1),
        row.IsDBNull(2) ? null : row.GetString(2),
        row.IsDBNull(3) ? null : row.GetString(3),
        row.GetString(4),
        row.GetInt64(5),
        row.GetInt64(6));

    private static TagLookOverrideRow ReadTagLookOverrideRow(SqliteRow row) => new(
        row.GetString(0),
        row.GetString(1),
        row.GetString(2),
        row.GetInt64(3),
        row.GetString(4));

    private static MatroskaLanguageRow ReadMatroskaLanguageRow(SqliteRow row) => new(
        row.GetString(0),
        row.GetString(1),
        row.GetString(2),
        row.GetString(3),
        row.GetString(4),
        row.GetInt64(5),
        row.GetInt64(6));

    /// <summary>Upserts one computed tag-cache entry (Revision rides the caller's row).</summary>
    public void UpsertTagCache(TagCacheRow row)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $@"insert into {TagCacheTable} (ItemId, Type, TmdbId, SeriesId, PayloadJson, Revision, UpdatedAt)
                      values (@ItemId, @Type, @TmdbId, @SeriesId, @PayloadJson, @Revision, @UpdatedAt)
                      on conflict(ItemId) do update set
                        Type = excluded.Type, TmdbId = excluded.TmdbId, SeriesId = excluded.SeriesId,
                        PayloadJson = excluded.PayloadJson, Revision = excluded.Revision, UpdatedAt = excluded.UpdatedAt"))
        {
            statement.Bind("@ItemId", row.ItemId);
            statement.Bind("@Type", row.Type);
            BindNullable(statement, "@TmdbId", row.TmdbId);
            BindNullable(statement, "@SeriesId", row.SeriesId);
            statement.Bind("@PayloadJson", row.PayloadJson);
            statement.Bind("@Revision", row.Revision);
            statement.Bind("@UpdatedAt", row.UpdatedAt);
            statement.ExecuteNonQuery();
        }
    }

    /// <summary>The cached entry for one item, if built.</summary>
    public TagCacheRow? GetTagCache(string itemId)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"{TagCacheColumns} where ItemId = @ItemId"))
        {
            statement.Bind("@ItemId", itemId);
            return statement.Select(ReadTagCacheRow).FirstOrDefault();
        }
    }

    /// <summary>Entries changed after <paramref name="sinceRevision"/> (0 = full snapshot), oldest revision first.</summary>
    public IReadOnlyList<TagCacheRow> GetTagCacheSince(long sinceRevision, int limit)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"{TagCacheColumns} where Revision > @Since order by Revision asc, ItemId limit @Limit"))
        {
            statement.Bind("@Since", sinceRevision);
            statement.Bind("@Limit", Math.Clamp(limit, 1, 5000));
            return statement.Select(ReadTagCacheRow).ToList();
        }
    }

    /// <summary>The newest revision in the cache (delta cursor head); 0 when empty.</summary>
    public long GetTagCacheMaxRevision()
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"select coalesce(max(Revision), 0) from {TagCacheTable}"))
        {
            return statement.Select(r => r.GetInt64(0)).FirstOrDefault();
        }
    }

    public int GetTagCacheCount()
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"select count(*) from {TagCacheTable}"))
        {
            return (int)statement.Select(r => r.GetInt64(0)).FirstOrDefault();
        }
    }

    /// <summary>Drops one item's entry (library removal); true when a row went.</summary>
    public bool DeleteTagCache(string itemId)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"delete from {TagCacheTable} where ItemId = @ItemId"))
        {
            statement.Bind("@ItemId", itemId);
            return statement.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Every admin look override, item id order (the admin editor's list).</summary>
    public IReadOnlyList<TagLookOverrideRow> GetTagLookOverrides()
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare($"{TagLookOverrideColumns} order by ItemId, Scope"))
        {
            return statement.Select(ReadTagLookOverrideRow).ToList();
        }
    }

    /// <summary>The override for one (item, scope) key, if set.</summary>
    public TagLookOverrideRow? GetTagLookOverride(string itemId, string scope)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"{TagLookOverrideColumns} where ItemId = @ItemId and Scope = @Scope"))
        {
            statement.Bind("@ItemId", itemId);
            statement.Bind("@Scope", scope);
            return statement.Select(ReadTagLookOverrideRow).FirstOrDefault();
        }
    }

    /// <summary>Upserts one (item, scope) look override.</summary>
    public void UpsertTagLookOverride(TagLookOverrideRow row)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $@"insert into {TagLookOverridesTable} (ItemId, Scope, LookJson, UpdatedAt, UpdatedBy)
                      values (@ItemId, @Scope, @LookJson, @UpdatedAt, @UpdatedBy)
                      on conflict(ItemId, Scope) do update set
                        LookJson = excluded.LookJson, UpdatedAt = excluded.UpdatedAt, UpdatedBy = excluded.UpdatedBy"))
        {
            statement.Bind("@ItemId", row.ItemId);
            statement.Bind("@Scope", row.Scope);
            statement.Bind("@LookJson", row.LookJson);
            statement.Bind("@UpdatedAt", row.UpdatedAt);
            statement.Bind("@UpdatedBy", row.UpdatedBy);
            statement.ExecuteNonQuery();
        }
    }

    /// <summary>Deletes one (item, scope) override; true when a row went.</summary>
    public bool DeleteTagLookOverride(string itemId, string scope)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"delete from {TagLookOverridesTable} where ItemId = @ItemId and Scope = @Scope"))
        {
            statement.Bind("@ItemId", itemId);
            statement.Bind("@Scope", scope);
            return statement.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>The cached Matroska language probe for one path hash, if present.</summary>
    public MatroskaLanguageRow? GetMatroskaLanguage(string pathHash)
    {
        using (_lock.Read())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"{MatroskaLanguageColumns} where PathHash = @PathHash"))
        {
            statement.Bind("@PathHash", pathHash);
            return statement.Select(ReadMatroskaLanguageRow).FirstOrDefault();
        }
    }

    /// <summary>Upserts one Matroska language probe result.</summary>
    public void UpsertMatroskaLanguage(MatroskaLanguageRow row)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $@"insert into {MatroskaLanguageCacheTable}
                        (PathHash, Path, AudioLanguagesJson, SubtitleLanguagesJson, SdhLanguagesJson, FileTicks, UpdatedAt)
                      values (@PathHash, @Path, @AudioLanguagesJson, @SubtitleLanguagesJson, @SdhLanguagesJson, @FileTicks, @UpdatedAt)
                      on conflict(PathHash) do update set
                        Path = excluded.Path, AudioLanguagesJson = excluded.AudioLanguagesJson,
                        SubtitleLanguagesJson = excluded.SubtitleLanguagesJson, SdhLanguagesJson = excluded.SdhLanguagesJson,
                        FileTicks = excluded.FileTicks, UpdatedAt = excluded.UpdatedAt"))
        {
            statement.Bind("@PathHash", row.PathHash);
            statement.Bind("@Path", row.Path);
            statement.Bind("@AudioLanguagesJson", row.AudioLanguagesJson);
            statement.Bind("@SubtitleLanguagesJson", row.SubtitleLanguagesJson);
            statement.Bind("@SdhLanguagesJson", row.SdhLanguagesJson);
            statement.Bind("@FileTicks", row.FileTicks);
            statement.Bind("@UpdatedAt", row.UpdatedAt);
            statement.ExecuteNonQuery();
        }
    }

    /// <summary>Drops one Matroska probe row (file replaced/removed); true when a row went.</summary>
    public bool DeleteMatroskaLanguage(string pathHash)
    {
        using (_lock.Write())
        using (var connection = CreateConnection())
        using (var statement = connection.Prepare(
                   $"delete from {MatroskaLanguageCacheTable} where PathHash = @PathHash"))
        {
            statement.Bind("@PathHash", pathHash);
            return statement.ExecuteNonQuery() > 0;
        }
    }
}
