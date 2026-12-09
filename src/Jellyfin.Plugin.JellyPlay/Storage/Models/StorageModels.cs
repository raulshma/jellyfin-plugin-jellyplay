namespace Jellyfin.Plugin.JellyPlay.Storage.Models;

/// <summary>One opaque settings blob. Value is client-owned JSON; server never parses it.</summary>
public sealed record SettingRow(
    string UserId,
    string Profile,
    string Ns,
    string Key,
    int SchemaVersion,
    long UpdatedAt,
    string DeviceId,
    byte[] Value);

/// <summary>
/// Incoming write from a client; <see cref="UpdatedAt"/> drives last-write-wins.
/// <see cref="IsDelete"/> marks a tombstone: applying it removes the stored row
/// and appends a <c>del</c> change-log row instead of writing a value (the
/// payload is ignored).
/// </summary>
public sealed record SettingWrite(
    string Ns,
    string Key,
    int SchemaVersion,
    long UpdatedAt,
    string DeviceId,
    byte[] Value,
    bool IsDelete = false);

public sealed record AppliedSetting(string Ns, string Key, long UpdatedAt, long Seq, bool Deleted = false);

public sealed record RejectedSetting(string Ns, string Key, string Reason);

public sealed record UpsertResult(IReadOnlyList<AppliedSetting> Applied, IReadOnlyList<RejectedSetting> Rejected);

/// <summary>
/// The ONE last-write-wins predicate, shared by the batch write pipeline and
/// the admin dry-run simulator so the two can never disagree: a write applies
/// only when strictly newer than the incumbent; an equal timestamp rejects
/// (deterministic, no oscillation). The same rule judges an absent row against
/// the key's latest change-log entry (put or tombstone) — the anti-resurrection
/// watermark.
/// </summary>
internal static class SettingsLww
{
    /// <summary>Whether a write stamped <paramref name="writeUpdatedAt"/> beats the incumbent stamped <paramref name="incumbentUpdatedAt"/>.</summary>
    public static bool WouldApply(long writeUpdatedAt, long incumbentUpdatedAt) => writeUpdatedAt > incumbentUpdatedAt;
}

/// <summary>A key tombstoned (deleted) at or after a delta cursor; the payload carried no value.</summary>
public sealed record DeletedSettingKey(string Profile, string Ns, string Key);

/// <summary>The delta answer: rows still present plus the keys deleted since the cursor.</summary>
public sealed record ChangedSettings(IReadOnlyList<SettingRow> Rows, IReadOnlyList<DeletedSettingKey> Deleted);

/// <summary>
/// The delta pull's one-connection bundle: the changed-rows page, the deleted
/// keys since the cursor and the change-log head, resolved together by
/// <see cref="JellyPlayDatabase.GetChangedSettingsBundle"/>.
/// </summary>
public sealed record ChangedSettingsBundle(
    IReadOnlyList<SettingRow> Rows,
    IReadOnlyList<DeletedSettingKey> Deleted,
    long Head);

/// <summary>A change-log entry; <see cref="Seq"/> is the global cursor used by `changed?since=`.</summary>
public sealed record ChangeLogEntry(long Seq, string UserId, string Profile, string Ns, string Key, long UpdatedAt);

/// <summary>
/// One registered client device. The optional push registration
/// (<see cref="PushKind"/>: "generic" | "ntfy", <see cref="PushEndpoint"/>:
/// full publish URL — a secret, never echoed for another user) and
/// <see cref="CreatedAt"/> (unix ms; null on rows written before schema v4)
/// were added by the v4 migration. <see cref="Model"/> and
/// <see cref="CapsJson"/> (JSON array of self-reported capability strings,
/// e.g. ["silent-push"]) were added by the v7 migration;
/// <see cref="Revoked"/> marks a device the owner retired: it is excluded from
/// push fan-out and every settings write carrying its device id is rejected.
/// </summary>
public sealed record DeviceRow(
    string DeviceId,
    string UserId,
    string Name,
    string Platform,
    string AppVersion,
    long LastSeen,
    string? PushKind = null,
    string? PushEndpoint = null,
    long? CreatedAt = null,
    string? Model = null,
    string? CapsJson = null,
    bool Revoked = false);

/// <summary>
/// The device registration write input: everything
/// <see cref="JellyPlayDatabase.UpsertDevice"/> applies. Deliberately carries
/// NO revoked field — the upsert never touches the flag (a revoked device
/// cannot un-revoke itself by re-registering); only
/// <see cref="JellyPlayDatabase.SetDeviceRevoked"/> flips it. Read rows come
/// back as <see cref="DeviceRow"/>.
/// </summary>
public sealed record DeviceWrite(
    string DeviceId,
    string UserId,
    string Name,
    string Platform,
    string AppVersion,
    long LastSeen,
    string? PushKind = null,
    string? PushEndpoint = null,
    long? CreatedAt = null,
    string? Model = null,
    string? CapsJson = null);

/// <summary>
/// One stored settings snapshot (restore point): the full settings payload of
/// one user (all profiles) at <see cref="CreatedAt"/> (unix ms), captured by
/// <see cref="Origin"/> ("admin-push" | "profile-copy" | "manual"). Rolling
/// keep-last-N is enforced at insert time; age retention by the daily prune.
/// </summary>
public sealed record SnapshotRow(
    long Id,
    string UserId,
    long CreatedAt,
    string Origin,
    int Keys,
    long Bytes);

public sealed record MessageRow(
    string Id,
    string Title,
    string Body,
    string Color,
    string LinkUrl,
    string LinkLabel,
    string AudienceJson,
    long? StartsAt,
    long? EndsAt,
    int OrderIndex,
    long CreatedAt);

public sealed record BookmarkRow(
    string Id,
    string UserId,
    string ItemId,
    double Position,
    int? ChapterIndex,
    string Label,
    string Notes,
    long CreatedAt,
    long UpdatedAt);

/// <summary>
/// One stored Seerr session. <see cref="CookiesPayload"/> is the raw stored
/// column value: AES-GCM ciphertext with a version prefix (see
/// Services/Seerr/SecretBox) for current rows, or legacy bare UTF-8 JSON for
/// rows written before encryption-at-rest (re-encrypted on next write).
/// </summary>
public sealed record SeerrSessionRow(
    string UserId,
    byte[] CookiesPayload,
    long CreatedAt,
    long LastValidatedAt);

/// <summary>Tri-state admin defaults payload for one scope ("global" or a user id).</summary>
public sealed record AdminDefaultsRow(string Scope, byte[] Payload, long UpdatedAt);

/// <summary>
/// One recorded settings-sync operation (push/pull/reset/wipe) for
/// observability. <see cref="Id"/> doubles as the "seq" the history endpoint
/// reports; Ts is unix ms. RejectsJson is a capped JSON array of
/// <c>{ns,key,reason}</c>. <see cref="FromSeq"/>/ToSeq (schema v6) bracket the
/// change-log range the operation covers — for a push the head before/after
/// the batch, for a pull the requested <c>since</c> cursor through the served
/// head, for a reset/wipe the tombstone batch it appended (non-empty since
/// the change log records deletions too).
/// </summary>
public sealed record SyncHistoryRow(
    long Id,
    string UserId,
    string DeviceId,
    long Ts,
    string Op,
    int KeysApplied,
    int KeysRejected,
    long Bytes,
    string? RejectsJson,
    long? FromSeq = null,
    long? ToSeq = null)
{
    /// <summary>Whether the operation brackets a non-empty change-log range (schema v6+; false on legacy rows and no-op operations).</summary>
    public bool HasRange => FromSeq is not null && ToSeq is not null && FromSeq != ToSeq;
}

/// <summary>Latest sync operation per device, folded from sync_history.</summary>
public sealed record DeviceSyncSummary(string DeviceId, long LastSyncAt, string LastOp);

/// <summary>
/// The sync-status bundle: everything a status poll needs (change-log head,
/// footprint, namespace rollups, per-device fold) resolved in ONE connection
/// by <see cref="JellyPlayDatabase.GetSyncStatusBundle"/>.
/// </summary>
public sealed record SyncStatusBundle(
    long Head,
    int KeyCount,
    long TotalBytes,
    IReadOnlyList<NamespaceFootprint> Namespaces,
    IReadOnlyList<DeviceSyncSummary> PerDevice);

/// <summary>
/// The resolve-profile bundle: everything a resolved snapshot needs (base +
/// overlay rows, both admin-default scopes, change-log head) resolved in ONE
/// connection by <see cref="JellyPlayDatabase.GetResolveBundle"/>.
/// </summary>
public sealed record ResolveBundle(
    IReadOnlyList<SettingRow> BaseRows,
    IReadOnlyList<SettingRow> OverlayRows,
    AdminDefaultsRow? GlobalDefaults,
    AdminDefaultsRow? UserDefaults,
    long Head);

/// <summary>One recorded operation together with its resolved per-key diff (the audit export's fold).</summary>
public sealed record SyncHistoryWithKeys(SyncHistoryRow Row, IReadOnlyList<ChangeLogEntry> Keys);

/// <summary>
/// The admin overview's merged row: one user's settings footprint joined
/// with its sync rollup (null/zero when the user never recorded an
/// operation), resolved in ONE connection by
/// <see cref="JellyPlayDatabase.GetSyncAdminOverviewRows"/>.
/// </summary>
public sealed record UserSyncOverviewRow(string UserId, int Keys, long Bytes, long? LastSyncAt, int DeviceCount);

/// <summary>Key/byte footprint of one settings namespace (all profiles folded).</summary>
public sealed record NamespaceFootprint(string Ns, int Keys, long Bytes);

/// <summary>
/// One finished playback session (analytics v1). <see cref="StartedAt"/> is
/// the minute-bucketed start (unix ms) — the dedup key is (UserId, ItemId,
/// StartedAt), so at most one row per user/item/minute; EndedAt is the real
/// end time (unix ms). PlayMethod is the host enum name ("DirectPlay",
/// "DirectStream", "Transcode"); TranscodeReasonsJson is a JSON array of the
/// named [Flags] bits (see Helpers.TranscodeReasonNames).
/// </summary>
public sealed record PlaybackSessionRow(
    long Id,
    string UserId,
    string ItemId,
    string ItemName,
    string ItemType,
    string? SeriesName,
    string PlayMethod,
    string? VideoCodec,
    string? AudioCodec,
    long? Bitrate,
    string? TranscodeReasonsJson,
    long PositionTicks,
    long? DurationTicks,
    long StartedAt,
    long EndedAt,
    string? ClientName,
    string? DeviceName);

/// <summary>
/// One daily per-user aggregate over playback_sessions, keyed (Day, UserId)
/// with Day a UTC yyyy-MM-dd string. PlaySeconds counts wall time; the
/// counts split direct vs transcode by PlayMethod. Recomputed idempotently
/// for the recent window by the analytics maintenance task; retained forever
/// (raw sessions are pruned, rollups are not).
/// </summary>
public sealed record PlaybackRollupRow(
    string Day,
    string UserId,
    long ItemsPlayed,
    long PlaySeconds,
    long TranscodeSeconds,
    long DirectCount,
    long TranscodeCount);

/// <summary>One aggregated top-item row folded from raw playback sessions.</summary>
public sealed record PlaybackTopItemRow(
    string ItemId,
    string ItemName,
    string ItemType,
    long Plays,
    long PlaySeconds);

/// <summary>
/// One *arr-bridge server row (schema v10): a Sonarr/Radarr/Bazarr/Shoko
/// instance the plugin brokers for clients. <see cref="ApiKeyEnc"/> is the
/// SecretBox AES-GCM payload of the API key (bare UTF-8 only when the key box
/// was inert at save time); it never crosses the wire — public projections
/// carry <c>HasApiKey</c> instead.
/// </summary>
public sealed record ArrServerRow(
    long Id,
    string Kind,
    string Name,
    string BaseUrl,
    byte[]? ApiKeyEnc,
    bool Enabled,
    long CreatedAt,
    long UpdatedAt);

/// <summary>
/// One per-instance path mapping (schema v10): the Jellyfin library path a
/// file lives under ↔ the path the owning *arr instance sees. Clients fold
/// these to distinguish HD vs 4K copies stored under different roots.
/// </summary>
public sealed record ArrPathMappingRow(
    long Id,
    long ServerId,
    string JellyfinPath,
    string ArrPath,
    long CreatedAt,
    long UpdatedAt);

/// <summary>
/// One Spoiler Guard protection row (schema v11): the caller protected one
/// item (a Series, Movie or Collection) from spoilers. TmdbId/TvdbId ride
/// along so a protected item keeps matching after a library replacement
/// re-ids it; <see cref="Enabled"/> is the per-row master switch (a disabled
/// row is the user's "off for this title" without losing the intent).
/// </summary>
public sealed record SpoilerGuardRow(
    string UserId,
    string ItemId,
    string Kind,
    string? TmdbId,
    string? TvdbId,
    bool Enabled,
    long CreatedAt,
    long UpdatedAt);

/// <summary>
/// One Spoiler Guard pending pre-arm (schema v11): a Seerr-side "Enable
/// Spoiler Guard" recorded before the item exists in Jellyfin, keyed by
/// provider id + media type. Auto-promotes into <see cref="SpoilerGuardRow"/>
/// when the item arrives; the store caps rows per user (500, oldest evicted).
/// </summary>
public sealed record SpoilerPendingRow(
    string UserId,
    string ProviderKey,
    string MediaType,
    string? Title,
    long CreatedAt);

/// <summary>
/// One per-user Spoiler Guard category override (schema v11): whether the
/// category is revealed for this user despite admin protection. Categories:
/// descriptions, episodeTitles, seasonTitles, chapterTitles, cast, ratings,
/// airDates, tags, reviews, seekPreviews, seasonPosters — plus the
/// advanced-mode reveal scope ("advancedNextEpisode").
/// </summary>
public sealed record SpoilerOverrideRow(
    string UserId,
    string Category,
    bool Reveal,
    long UpdatedAt);

/// <summary>
/// One hidden-content row (schema v12): an item (or person) the user hid,
/// either globally or for one surface scope. TargetType is descriptive
/// (movie|series|season|episode|person|collection|library|playlist|item);
/// matching is by ItemId (and SeriesId for children) regardless of type.
/// The legacy "item" spelling covers ids migrated from client-local sets
/// whose type was never recorded.
/// </summary>
public sealed record HiddenContentRow(
    string UserId,
    string ItemId,
    string TargetType,
    string Scope,
    string? SeriesId,
    long CreatedAt);

/// <summary>
/// One video bookmark (schema v13): a labelled playback position on one
/// item, with provider-id + season/episode coordinates so it survives a
/// library replacement (the fallback match) until re-linked. TimestampTicks
/// is the Jellyfin tick space (100ns). Label is capped at 100 chars.
/// </summary>
public sealed record VideoBookmarkRow(
    string Id,
    string UserId,
    string ItemId,
    long TimestampTicks,
    string Label,
    string? TmdbId,
    string? TvdbId,
    int? SeasonNumber,
    int? EpisodeNumber,
    long CreatedAt,
    long UpdatedAt);

/// <summary>
/// One household review (schema v14): one per (user, item). Rating is
/// 1.0–5.0 in 0.5 steps (null = text-only); Body ≤ 2,000 chars (may be
/// empty for rating-only rows).
/// </summary>
public sealed record UserReviewRow(
    string Id,
    string UserId,
    string ItemId,
    double? Rating,
    string Body,
    long CreatedAt,
    long UpdatedAt);

/// <summary>
/// One household activity row (schema v14): watched (stop ≥5%), favorited,
/// or reviewed sightings across the household. Detail carries the review
/// rating where relevant.
/// </summary>
public sealed record ActivityFeedRow(
    long Id,
    string UserId,
    string ItemId,
    string ItemName,
    string Kind,
    string? Detail,
    long Ts);

/// <summary>
/// The single maintenance window row (schema v15): Mode manual|daily;
/// manual ends at EndsAt (0 = open-ended), daily runs
/// [DailyStartMinute, DailyEndMinute) local minutes (may cross midnight).
/// LockMode: accounts | remote | both. UserIdsJson empty = all non-admins.
/// </summary>
public sealed record MaintenanceStateRow(
    bool Enabled,
    string Mode,
    string Message,
    long EndsAt,
    int DailyStartMinute,
    int DailyEndMinute,
    string LockMode,
    string UserIdsJson,
    long UpdatedAt);

/// <summary>
/// One crash-recovery journal row (schema v15): the target's pre-lock
/// policy facts. Written before any lock applies; consumed (and deleted)
/// by the matching restore — a restart with rows present and no active
/// window restores from here, so a crash mid-window never strands users.
/// </summary>
public sealed record MaintenanceLockRow(
    string UserId,
    bool WasDisabled,
    bool WasRemoteEnabled,
    long LockedAt);

/// <summary>
/// One watchlist-sync retention row (schema v16): proof a key was synced
/// from <see cref="Source"/> ("seerr"|"jellyfin") for a user, so a policy
/// removal on one side does not flap back as an add from the other.
/// </summary>
public sealed record WatchlistRetentionRow(
    string UserId,
    string ItemKey,
    string Source,
    long Ts);

/// <summary>
/// One precomputed tag-cache entry (schema v17): the serialized
/// <c>TagCacheEntryDto</c> payload for one library item. Revision is the
/// unix-ms build stamp clients use as their incremental-delta cursor.
/// </summary>
public sealed record TagCacheRow(
    string ItemId,
    string Type,
    string? TmdbId,
    string? SeriesId,
    string PayloadJson,
    long Revision,
    long UpdatedAt);

/// <summary>
/// One admin per-item tag-look override (schema v17): Scope "item" pins
/// this item's look; "series" pins the look for the whole series subtree.
/// </summary>
public sealed record TagLookOverrideRow(
    string ItemId,
    string Scope,
    string LookJson,
    long UpdatedAt,
    string UpdatedBy);

/// <summary>
/// One Matroska/container language probe result (schema v17), keyed by the
/// SHA-256 of the file path and validated against the file's last-write
/// ticks so replaced files re-probe.
/// </summary>
/// <summary>
/// One Catch Up deck-action row (schema v18): Action is
/// watched | dismissed | watchlisted; undo deletes the caller's newest row.
/// </summary>
public sealed record CatchUpLogRow(
    long Id,
    string UserId,
    string ItemId,
    string ItemName,
    string Action,
    long Ts);

/// <summary>
/// One DoesTheDogDie cache row (schema v19): Found/Confirmed gate the
/// 30d/14d/1h freshness windows; TopicsJson is [{id,name,yes,no}].
/// </summary>
public sealed record DtddCacheRow(
    string MediaType,
    string TmdbId,
    bool Found,
    bool Confirmed,
    int? ItemId,
    string Name,
    string TopicsJson,
    long FetchedAt);

/// <summary>One cached Wikidata awards payload (schema v20); Found=0 = confirmed miss.</summary>
public sealed record WikidataAwardsCacheRow(
    string CacheKey,
    bool Found,
    string PayloadJson,
    long FetchedAt);

/// <summary>One leaving-soon snapshot row (schema v22).</summary>
public sealed record LeavingSoonEntryRow(
    string ProviderKey,
    string CandidateKey,
    string? ExternalId,
    string ItemKey,
    string? JellyfinItemId,
    string Title,
    long LeavesAt,
    long SizeBytes,
    long UpdatedAt);

/// <summary>The branding singleton row (schema v23).</summary>
public sealed record BrandingStateRow(
    bool Enabled,
    string LogoUrl,
    string SplashUrl,
    string BannerUrl,
    string ServerName,
    long UpdatedAt);

/// <summary>One daily usage counter row (schema v23).</summary>
public sealed record UsageCounterRow(string EventName, string Day, long Count);

public sealed record MatroskaLanguageRow(
    string PathHash,
    string Path,
    string AudioLanguagesJson,
    string SubtitleLanguagesJson,
    string SdhLanguagesJson,
    long FileTicks,
    long UpdatedAt);
