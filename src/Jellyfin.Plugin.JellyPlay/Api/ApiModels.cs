using System.Collections.Generic;
using System.Text.Json;

namespace Jellyfin.Plugin.JellyPlay.Api;

/// <summary>Create/update body for one *arr-bridge server. Id 0/absent creates; a blank ApiKey on update keeps the stored key.</summary>
public sealed class ArrServerRequest
{
    public long Id { get; set; }

    public string Kind { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string BaseUrl { get; set; } = string.Empty;

    public string? ApiKey { get; set; }

    public bool Enabled { get; set; } = true;
}

/// <summary>Create/update body for one per-instance path mapping (Jellyfin path ↔ *arr path).</summary>
public sealed class ArrPathMappingRequest
{
    public long Id { get; set; }

    public long ServerId { get; set; }

    public string JellyfinPath { get; set; } = string.Empty;

    public string ArrPath { get; set; } = string.Empty;
}

public sealed record CapabilitiesResponse(
    int ContractVersion,
    string PluginVersion,
    IReadOnlyList<string> Features,
    long ServerNow,
    IReadOnlyList<string> DeviceProfiles,
    bool ServerSimilarPipeline = false);

public sealed class SettingsWriteDto
{
    public string Ns { get; set; } = string.Empty;

    public string Key { get; set; } = string.Empty;

    public int SchemaVersion { get; set; } = 1;

    public long UpdatedAt { get; set; }

    public JsonElement Value { get; set; }

    /// <summary>
    /// ADDITIVE (tombstones): true marks a delete — the key is removed, a
    /// 'del' change-log row is appended, and the deletion roams to peers via
    /// the delta's deleted[] list. The value is ignored; LWW still applies
    /// (a delete loses to a strictly newer put and vice versa).
    /// </summary>
    public bool Deleted { get; set; }
}

public sealed class SettingsBatchRequest
{
    /// <summary>Device profile: "", "desktop", "phone", "tv" (client-defined classes).</summary>
    public string? Profile { get; set; }

    public string? DeviceId { get; set; }

    public List<SettingsWriteDto> Writes { get; set; } = new();
}

public sealed class SettingsEntryDto
{
    public string Ns { get; set; } = string.Empty;

    public string Key { get; set; } = string.Empty;

    public int SchemaVersion { get; set; }

    public long UpdatedAt { get; set; }

    public string DeviceId { get; set; } = string.Empty;

    public string Profile { get; set; } = string.Empty;

    /// <summary>
    /// The setting's JSON value as pre-encoded text: snapshot/delta/resolve
    /// reads wrap the stored bytes without parsing, and the gate writes them
    /// through verbatim (<see cref="RawJson"/>). Import binding accepts any
    /// JSON token shape via the same type.
    /// </summary>
    public RawJson Value { get; set; }
}

/// <summary>A key deleted since a delta cursor (the delta's deleted[] half).</summary>
public sealed record DeletedKeyDto(string Ns, string Key);

public sealed class SettingsSnapshotResponse
{
    public long Head { get; set; }

    public string Profile { get; set; } = string.Empty;

    public List<SettingsEntryDto> Settings { get; set; } = new();

    /// <summary>
    /// ADDITIVE (tombstones), populated only by the delta endpoint: keys
    /// deleted since the requested cursor. Old clients ignore it.
    /// </summary>
    public List<DeletedKeyDto>? Deleted { get; set; }

    /// <summary>
    /// ADDITIVE (pagination), populated only when more rows follow: the opaque
    /// cursor to pass as ?cursor= for the next page. Absent on the last page
    /// (and on unpaginated responses) — old clients ignore it.
    /// </summary>
    public long? NextCursor { get; set; }

    /// <summary>
    /// ADDITIVE, populated only by the resolved-profile endpoint: the
    /// tri-state mode per key ("ns/key") for this user after the user-scope
    /// merge — "forced" (the resolved value came from a forced default),
    /// "suggested" (filled by a suggested default), "unset" (user-owned:
    /// base or profile overlay, including a suggested default that lost to an
    /// existing user value). Enables client-side forced-lock UI. Omitted
    /// (null) on plain snapshots.
    /// </summary>
    public Dictionary<string, string>? Modes { get; set; }
}

public sealed class SettingsBatchResponse
{
    public long Head { get; set; }

    public List<AppliedSettingDto> Applied { get; set; } = new();

    public List<RejectedSettingDto> Rejected { get; set; } = new();
}

public sealed record AppliedSettingDto(string Ns, string Key, long UpdatedAt, long Seq, bool Deleted = false);

public sealed record RejectedSettingDto(string Ns, string Key, string Reason);

// ---------------------------------------------------------------------------
// Sync observability (GET jellyplay/sync/*, GET jellyplay/admin/sync/overview)
// ---------------------------------------------------------------------------

public sealed record SyncStatusResponse(
    long Head,
    int Keys,
    long Bytes,
    int QuotaBytes,
    int QuotaKeys,
    int HistoryRetentionDays,
    IReadOnlyList<SyncNamespaceInfo> Namespaces,
    IReadOnlyList<SyncDeviceSummary> PerDevice);

public sealed record SyncNamespaceInfo(string Ns, int Keys, long Bytes);

public sealed record SyncDeviceSummary(string DeviceId, long LastSyncAt, string LastOp);

public sealed record SyncHistoryResponse(IReadOnlyList<SyncHistoryEntryDto> Entries);

public sealed record SyncHistoryEntryDto(
    long Seq,
    long Ts,
    string DeviceId,
    string Op,
    int KeysApplied,
    int KeysRejected,
    IReadOnlyList<SyncRejectDto>? Rejects,
    long? FromSeq = null,
    long? ToSeq = null);

public sealed record SyncRejectDto(string Ns, string Key, string Reason);

/// <summary>
/// GET jellyplay/sync/history/{seq}/keys — the per-key diff of one of the
/// caller's recorded operations: the change-log rows in (fromSeq, toSeq],
/// newest-first. Since tombstones (schema v7) a reset/wipe range lists the
/// keys it removed; only rows without a usable range (zero-width or pre-v7)
/// carry an empty key list.
/// </summary>
public sealed record SyncHistoryKeysResponse(long Seq, string Op, IReadOnlyList<SyncHistoryKeyDto> Keys);

public sealed record SyncHistoryKeyDto(string Ns, string Key, long UpdatedAt);

public sealed record AdminSyncOverviewResponse(IReadOnlyList<AdminSyncUserRow> Users);

public sealed record AdminSyncUserRow(
    string UserId,
    string UserName,
    int Keys,
    long Bytes,
    long? LastSyncAt,
    int DeviceCount);

// ---------------------------------------------------------------------------
// Admin drill-down / live monitor / preview / audit (Phase 4, additive)
// ---------------------------------------------------------------------------

/// <summary>One host user reference for the admin pickers (dashboard user + profile selectors).</summary>
public sealed record AdminUserRef(string UserId, string UserName);

public sealed record AdminUserListResponse(IReadOnlyList<AdminUserRef> Users);

/// <summary>
/// One device row as the ADMIN drill-down sees it: identity and liveness
/// only — the push endpoint URL (a secret) is structurally absent, unlike the
/// owner-scoped <see cref="DeviceDto"/>.
/// </summary>
public sealed record AdminDeviceRow(
    string DeviceId,
    string Name,
    string Platform,
    string AppVersion,
    long LastSeen,
    string? Model = null,
    IReadOnlyList<string>? Caps = null,
    bool Revoked = false);

/// <summary>Per-user admin drill-down: quota status plus the device list (no push secrets).</summary>
public sealed record AdminUserDrilldownResponse(
    string UserId,
    string UserName,
    SyncStatusResponse Status,
    IReadOnlyList<AdminDeviceRow> Devices);

/// <summary>One audit-exported operation with its per-key diff folded in.</summary>
public sealed record AuditEntryDto(
    long Seq,
    long Ts,
    string DeviceId,
    string Op,
    int KeysApplied,
    int KeysRejected,
    IReadOnlyList<SyncRejectDto>? Rejects,
    long? FromSeq,
    long? ToSeq,
    IReadOnlyList<SyncHistoryKeyDto> Keys);

/// <summary>The admin sync audit export (JSON shape): newest-first history, each entry carrying its key diff.</summary>
public sealed record AuditExportResponse(
    string UserId,
    long ExportedAt,
    IReadOnlyList<AuditEntryDto> History);

public sealed class BroadcastRequest
{
    public string Title { get; set; } = string.Empty;

    public string Body { get; set; } = string.Empty;

    public string? Url { get; set; }
}

public sealed class DeviceRegistrationRequest
{
    public string DeviceId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Platform { get; set; } = string.Empty;

    public string AppVersion { get; set; } = string.Empty;

    /// <summary>ADDITIVE (registry v7): self-reported hardware model (informational).</summary>
    public string? Model { get; set; }

    /// <summary>
    /// ADDITIVE (registry v7): self-reported capability strings, e.g.
    /// ["silent-push"] — the sync-nudge push is delivered only to devices
    /// whose caps include it. Overwritten on each registration.
    /// </summary>
    public List<string>? Caps { get; set; }

    /// <summary>
    /// Optional push registration, bound raw so the three wire shapes stay
    /// distinguishable: object = validate and overwrite; absent = preserve any
    /// existing one; explicit JSON null = detach (clear the registration, keep
    /// the device row).
    /// </summary>
    public JsonElement? Push { get; set; }
}

/// <summary>Body of POST jellyplay/devices/{id} (registry v7 rename); null fields keep their stored value.</summary>
public sealed class DeviceRenameRequest
{
    public string? Name { get; set; }

    public string? Model { get; set; }
}

/// <summary>Inbound push registration block of <see cref="DeviceRegistrationRequest"/>.</summary>
public sealed class DevicePushRegistration
{
    /// <summary>"generic" (raw JSON POST) | "ntfy" (ntfy publish URL) | "fcm".</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Full publish endpoint URL (secret; only ever echoed to its owner).</summary>
    public string Endpoint { get; set; } = string.Empty;
}

/// <summary>The push block of a device row, only ever serialized to its owning user.</summary>
public sealed record DevicePushDto(string Kind, string Endpoint);

/// <summary>
/// Device row as returned by GET jellyplay/devices (push omitted when
/// unregistered). Model/caps/revoked are additive (registry v7): caps is the
/// parsed self-reported capability list, revoked marks a device whose
/// settings writes are rejected (the DELETE route revokes + wipes instead of
/// removing the row).
/// </summary>
public sealed record DeviceDto(
    string DeviceId,
    string UserId,
    string Name,
    string Platform,
    string AppVersion,
    long LastSeen,
    DevicePushDto? Push,
    string? Model = null,
    IReadOnlyList<string>? Caps = null,
    bool Revoked = false);

/// <summary>Admin push-overview row: endpoint URLs are secrets — only the host is ever surfaced.</summary>
public sealed record AdminPushDeviceDto(
    string DeviceId,
    string UserName,
    string DeviceName,
    string Kind,
    string EndpointHost,
    long RegisteredAt);

/// <summary>Response shape for GET jellyplay/admin/push/overview. FCM readiness is reported as a boolean only — the service-account key is never surfaced.</summary>
public sealed record AdminPushOverviewResponse(bool Enabled, bool FcmConfigured, IReadOnlyList<AdminPushDeviceDto> Devices);

// ---------------------------------------------------------------------------
// Restore points (GET/POST jellyplay/settings/snapshots, POST …/{id}/restore)
// ---------------------------------------------------------------------------

/// <summary>One restore point (metadata; payloads ride the restore action).</summary>
public sealed record SnapshotDto(long Id, long CreatedAt, string Origin, int Keys, long Bytes);

public sealed record SnapshotCreateResponse(long Id);

/// <summary>
/// One restore point's full row content: the stored rows grouped per profile
/// exactly like the export bundle's <c>profiles</c> half, values verbatim
/// (no modes map — a snapshot stores rows only). Served by
/// GET jellyplay/settings/snapshots/{id}.
/// </summary>
public sealed record SnapshotContentDto(long Id, long CreatedAt, string Origin, IReadOnlyList<SettingsExportProfile> Profiles);

// ---------------------------------------------------------------------------
// Settings export / import (GET jellyplay/settings/export, POST …/import)
// ---------------------------------------------------------------------------

/// <summary>
/// The portable settings bundle: every stored profile's rows plus the
/// tri-state modes maps (per profile) and the settings-catalog stamp the
/// export was produced against. The import route takes the same shape back.
/// </summary>
public sealed class SettingsExportBundle
{
    public long ExportedAt { get; set; }

    public string PluginVersion { get; set; } = string.Empty;

    public int CatalogSchema { get; set; }

    public int CatalogSettings { get; set; }

    public List<SettingsExportProfile> Profiles { get; set; } = new();

    /// <summary>Per-profile modes map ("ns/key" → "forced"|"suggested"|"unset") from the resolve merge.</summary>
    public Dictionary<string, Dictionary<string, string>> Modes { get; set; } = new();
}

public sealed class SettingsExportProfile
{
    public string Profile { get; set; } = string.Empty;

    public List<SettingsEntryDto> Settings { get; set; } = new();
}

public sealed record MessageDto(
    string Id,
    string Title,
    string Body,
    string Color,
    string LinkUrl,
    string LinkLabel,
    long? StartsAt,
    long? EndsAt,
    int OrderIndex,
    long CreatedAt,
    bool Read);

/// <summary>
/// Message row as the admin registry (GET jellyplay/admin/messages) returns
/// it: the storage record's fields verbatim — audienceJson is the stored
/// audience payload text and startsAt/endsAt are omitted from the wire when
/// null. Byte-identical to the pre-projection raw-row shape, by design: this
/// record exists only so the row→wire projection lives in the service (the
/// inbox's <see cref="MessageDto"/> is the user-facing projection).
/// </summary>
public sealed record AdminMessageDto(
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

public sealed class MessageAdminRequest
{
    public string? Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public string Body { get; set; } = string.Empty;

    public string Color { get; set; } = string.Empty;

    public string? LinkUrl { get; set; }

    public string? LinkLabel { get; set; }

    /// <summary>{"type":"all"|"admins"|"users","userIds":[..]}</summary>
    public AudiencePayload Audience { get; set; } = new();

    public long? StartsAt { get; set; }

    public long? EndsAt { get; set; }

    public int OrderIndex { get; set; }
}

public sealed class AudiencePayload
{
    public string Type { get; set; } = "all";

    public List<string> UserIds { get; set; } = new();
}

public sealed record NewMediaEventPayload(
    string Type,
    string ItemId,
    string? SeriesId,
    int? SeasonIndex,
    string Title,
    int EpisodeCount,
    string? LibraryId,
    long Ts);

public sealed record BroadcastEventPayload(string Type, string Title, string Body, string? Url, long Ts);

public sealed record SimpleEventPayload(string Type, string Username, long Ts);

public sealed record BookmarkDto(
    string Id,
    string ItemId,
    double Position,
    int? ChapterIndex,
    string Label,
    string Notes,
    long CreatedAt,
    long UpdatedAt);

public sealed class BookmarkRequest
{
    public string? Id { get; set; }

    public double Position { get; set; }

    public int? ChapterIndex { get; set; }

    public string Label { get; set; } = string.Empty;

    public string Notes { get; set; } = string.Empty;
}

// ---------------------------------------------------------------------------
// Analytics (admin-only reporting surface, v1)
// ---------------------------------------------------------------------------

public sealed record AnalyticsOverviewResponse(
    int Days,
    AnalyticsTotals Totals,
    IReadOnlyList<AnalyticsPerDayRow> PerDay,
    IReadOnlyList<AnalyticsPerUserRow> PerUser,
    IReadOnlyList<AnalyticsTopItemRow> TopItems);

public sealed record AnalyticsTotals(
    long Plays,
    long PlaySeconds,
    long TranscodeSeconds,
    long UniqueUsers,
    long UniqueItems);

public sealed record AnalyticsPerDayRow(string Day, long Plays, long PlaySeconds, long TranscodeSeconds);

public sealed record AnalyticsPerUserRow(string UserId, string UserName, long Plays, long PlaySeconds, long TranscodeSeconds);

public sealed record AnalyticsTopItemRow(string ItemId, string ItemName, string ItemType, long Plays, long PlaySeconds);

public sealed record AnalyticsSessionsResponse(IReadOnlyList<AnalyticsSessionDto> Sessions);

public sealed record AnalyticsSessionDto(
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
    string[]? TranscodeReasons,
    long PositionTicks,
    long? DurationTicks,
    long StartedAt,
    long EndedAt,
    string? ClientName,
    string? DeviceName);

// ---------------------------------------------------------------------------
// Analytics: per-user surface ("Your watching", GET jellyplay/analytics/me)
// ---------------------------------------------------------------------------

/// <summary>
/// The caller's own playback activity — the admin overview's shape minus
/// perUser, scoped strictly to the caller's rows. Totals drop uniqueUsers
/// (it is always the caller).
/// </summary>
public sealed record AnalyticsMeResponse(
    int Days,
    AnalyticsMeTotals Totals,
    IReadOnlyList<AnalyticsPerDayRow> PerDay,
    IReadOnlyList<AnalyticsTopItemRow> TopItems);

public sealed record AnalyticsMeTotals(
    long Plays,
    long PlaySeconds,
    long TranscodeSeconds,
    long UniqueItems);

// ---------------------------------------------------------------------------
// Spoiler Guard (GET/POST jellyplay/spoiler/*, Wave 3.1)
// ---------------------------------------------------------------------------

/// <summary>One protection row as clients see it (kind: series|movie|collection).</summary>
public sealed record SpoilerGuardDto(
    string ItemId,
    string Kind,
    string? TmdbId,
    string? TvdbId,
    bool Enabled,
    long CreatedAt,
    long UpdatedAt);

/// <summary>Create/update body for one protection. ItemId is required; provider ids ride along for replacement matching.</summary>
public sealed class SpoilerGuardRequest
{
    public string ItemId { get; set; } = string.Empty;

    public string Kind { get; set; } = string.Empty;

    public string? TmdbId { get; set; }

    public string? TvdbId { get; set; }

    /// <summary>Absent = enabled (protecting is the route's verb).</summary>
    public bool? Enabled { get; set; }
}

/// <summary>One pending Seerr pre-arm as clients see it.</summary>
public sealed record SpoilerPendingDto(
    string ProviderKey,
    string MediaType,
    string? Title,
    long CreatedAt);

/// <summary>Seerr-side pre-arm body: provider ids + media type key the pending row.</summary>
public sealed class SpoilerPendingRequest
{
    public string MediaType { get; set; } = string.Empty;

    public string? TmdbId { get; set; }

    public string? TvdbId { get; set; }

    public string? Title { get; set; }
}

/// <summary>One per-user category override as clients see it.</summary>
public sealed record SpoilerOverrideDto(string Category, bool Reveal, long UpdatedAt);

/// <summary>Category reveal/conceal body (category is contract — unknown keys reject 400).</summary>
public sealed class SpoilerOverrideRequest
{
    public string Category { get; set; } = string.Empty;

    public bool Reveal { get; set; }
}

// ---------------------------------------------------------------------------
// Hidden Content (GET/POST/DELETE jellyplay/hidden*, Wave 3.2)
// ---------------------------------------------------------------------------

/// <summary>One hidden-content row as clients see it.</summary>
public sealed record HiddenContentDto(
    string ItemId,
    string TargetType,
    string Scope,
    string? SeriesId,
    long CreatedAt);

/// <summary>Hide body: item + descriptive target type + optional scope (default global) + parent series for children.</summary>
public sealed class HiddenContentRequest
{
    public string ItemId { get; set; } = string.Empty;

    public string TargetType { get; set; } = string.Empty;

    public string? Scope { get; set; }

    public string? SeriesId { get; set; }
}

/// <summary>Clear body: optional scope (absent = every scope).</summary>
public sealed class HiddenClearRequest
{
    public string? Scope { get; set; }
}

// ---------------------------------------------------------------------------
// Video bookmarks (GET/POST/DELETE jellyplay/video-bookmarks*, Wave 3.3)
// ---------------------------------------------------------------------------

/// <summary>One video bookmark as clients see it (matchKind: exact | provider).</summary>
public sealed record VideoBookmarkDto(
    string Id,
    string ItemId,
    long TimestampTicks,
    string Label,
    string? TmdbId,
    string? TvdbId,
    int? SeasonNumber,
    int? EpisodeNumber,
    string MatchKind,
    long CreatedAt,
    long UpdatedAt);

/// <summary>Create/update body for one video bookmark (Id absent creates).</summary>
public sealed class VideoBookmarkRequest
{
    public string? Id { get; set; }

    public string ItemId { get; set; } = string.Empty;

    public long TimestampTicks { get; set; }

    public string Label { get; set; } = string.Empty;

    public string? TmdbId { get; set; }

    public string? TvdbId { get; set; }

    public int? SeasonNumber { get; set; }

    public int? EpisodeNumber { get; set; }
}

/// <summary>Merge-duplicates body: the duplicate ids (earliest-created survives).</summary>
public sealed class VideoBookmarkMergeRequest
{
    public List<string> Ids { get; set; } = new();
}

/// <summary>Batch-offset body: explicit ids, or every bookmark of one item, shifted by deltaTicks.</summary>
public sealed class VideoBookmarkOffsetRequest
{
    public List<string> Ids { get; set; } = new();

    public string? ItemId { get; set; }

    public long DeltaTicks { get; set; }
}

/// <summary>Orphan-recovery body: the replacement item the bookmark re-links to.</summary>
public sealed class VideoBookmarkRelinkRequest
{
    public string ItemId { get; set; } = string.Empty;

    public string? TmdbId { get; set; }

    public string? TvdbId { get; set; }
}

// ---------------------------------------------------------------------------
// Household reviews & activity feed (jellyplay/reviews*, jellyplay/activity, Wave 3.4)
// ---------------------------------------------------------------------------

/// <summary>One household review as clients see it (rating 1.0–5.0 by 0.5, null = text-only).</summary>
public sealed record UserReviewDto(
    string Id,
    string UserId,
    string UserName,
    string ItemId,
    double? Rating,
    string Body,
    long CreatedAt,
    long UpdatedAt,
    bool Mine = false);

/// <summary>Review write body: rating and/or body (both absent rejects 400).</summary>
public sealed class UserReviewRequest
{
    public string ItemId { get; set; } = string.Empty;

    public double? Rating { get; set; }

    public string? Body { get; set; }
}

/// <summary>One activity-feed sighting as clients see it.</summary>
public sealed record ActivityEntryDto(
    long Id,
    string UserId,
    string UserName,
    string ItemId,
    string ItemName,
    string Kind,
    string? Detail,
    long Ts);

// ---------------------------------------------------------------------------
// Maintenance Mode (jellyplay/maintenance*, Wave 3.5)
// ---------------------------------------------------------------------------

/// <summary>The evaluated maintenance state as clients see it (message already rendered).</summary>
public sealed record MaintenanceStateDto(
    bool Active,
    string Mode,
    string Message,
    long? EndsAt,
    int? DailyStartMinute,
    int? DailyEndMinute,
    string? LockMode,
    int LockedCount);

/// <summary>One permission-audit row (Wave 3.6): Jellyfin admin-ness vs the linked Seerr account.</summary>
public sealed record SeerrPermissionAuditEntry(
    string JellyfinUserId,
    string JellyfinUsername,
    bool JellyfinIsAdmin,
    bool HasSeerrAccount,
    string? SeerrUsername,
    int? SeerrPermissions,
    bool Mismatch);

/// <summary>Admin window write body. EndsAt 0/absent = open-ended (manual); daily fields are local minutes-of-day.</summary>
public sealed class MaintenanceRequest
{
    public bool Enabled { get; set; }

    public string Mode { get; set; } = "manual";

    public string? Message { get; set; }

    public long? EndsAt { get; set; }

    public int? DailyStartMinute { get; set; }

    public int? DailyEndMinute { get; set; }

    public string? LockMode { get; set; }

    public List<string>? UserIds { get; set; }
}

// ---------------------------------------------------------------------------
// Extended media tags (jellyplay/tag-cache*, Wave 4.1)
// ---------------------------------------------------------------------------

/// <summary>One named-rating chip fact (community/critic/MDBList sources + household average) in its native scale.</summary>
public sealed record TagNamedRatingDto(string Source, double Value, int ScaleMax, int? Votes);

/// <summary>One logo-tag fact: a network, studio or streaming-provider display name.</summary>
public sealed record TagLogoDto(string Label, string Kind);

/// <summary>Quality-group stream facts for one item (selected or aggregated version).</summary>
public sealed record TagStreamFactsDto(
    string? Resolution,
    bool Interlaced,
    string? Source,
    string? Edition,
    int Versions,
    IReadOnlyList<string> VideoCodecs,
    IReadOnlyList<string> HdrFormats,
    IReadOnlyList<string> AudioCodecs,
    long? RuntimeTicks,
    string? AspectRatio,
    double? FrameRate,
    long? BitrateBps,
    bool Is3D,
    bool MixedQuality);

/// <summary>People-tag facts for a Person item (age/death/birthplace); null for media items.</summary>
public sealed record TagPeopleDto(
    int? Age,
    long? DeathDate,
    string? BirthPlace,
    int? AgeAtRelease);

/// <summary>Leaving-soon fact (status tier 1), populated by the leaving-soon refresh (Wave 4.3).</summary>
public sealed record TagLeavingDto(long LeavesAt, string ProviderKey);

/// <summary>
/// One precomputed tag-cache entry: every tag group for one item in one
/// payload, so clients render poster overlays with zero per-card queries.
/// </summary>
public sealed record TagCacheEntryDto(
    string ItemId,
    string Type,
    string? TmdbId,
    string? SeriesTmdbId,
    int? SeasonNumber,
    int? EpisodeNumber,
    string? SeriesId,
    string? LibraryId,
    IReadOnlyList<string> Genres,
    double? CommunityRating,
    double? CriticRating,
    string? OfficialRating,
    IReadOnlyList<TagNamedRatingDto> NamedRatings,
    IReadOnlyList<string> Awards,
    IReadOnlyList<TagLogoDto> Logos,
    IReadOnlyList<string> AudioLanguages,
    IReadOnlyList<string> PartialAudioLanguages,
    IReadOnlyList<string> SubtitleLanguages,
    IReadOnlyList<string> SdhSubtitleLanguages,
    TagStreamFactsDto? Stream,
    string? Status,
    long? DateCreated,
    long? PremiereDate,
    long? LatestEpisodeAdded,
    long? LatestEpisodeAired,
    long? NextEpisodePremiere,
    int? SeasonPremiereSeason,
    long? SeasonPremiereAired,
    bool? EpisodeIsLast,
    IReadOnlyList<string> CustomTags,
    TagPeopleDto? People,
    TagLeavingDto? Leaving,
    string? LookJson,
    long Revision);

/// <summary>One admin look override as clients/admins see it (scope "item" | "series").</summary>
public sealed record TagLookOverrideDto(string ItemId, string Scope, string LookJson, long UpdatedAt, string UpdatedBy);

/// <summary>One Catch Up deck-action sighting as clients see it.</summary>
public sealed record CatchUpEntryDto(
    long Id,
    string UserId,
    string UserName,
    string ItemId,
    string ItemName,
    string Action,
    long Ts);

/// <summary>One per-user Catch Up summary row (net actions after undos).</summary>
public sealed record CatchUpUserSummaryDto(
    string UserId,
    string UserName,
    int Watched,
    int Dismissed,
    int Watchlisted);

/// <summary>One title-frequency row in a Catch Up top list.</summary>
public sealed record CatchUpTopTitleDto(string ItemId, string Title, int Count);

/// <summary>Admin Catch Up summary: per-user totals + top-15 titles per action.</summary>
public sealed record CatchUpSummaryDto(
    IReadOnlyList<CatchUpUserSummaryDto> Users,
    IReadOnlyList<CatchUpTopTitleDto> TopWatched,
    IReadOnlyList<CatchUpTopTitleDto> TopDismissed,
    IReadOnlyList<CatchUpTopTitleDto> TopWatchlisted);

/// <summary>Catch Up action write body (action: watched | dismissed | watchlisted).</summary>
public sealed class CatchUpRequest
{
    public string ItemId { get; set; } = string.Empty;

    public string Action { get; set; } = string.Empty;

    public string? ItemName { get; set; }
}

/// <summary>One DoesTheDogDie topic verdict (yes/no community votes).</summary>
public sealed record DtddTopicDto(int Id, string Name, int Yes, int No)
{
    /// <summary>Yes percentage 0–100 (0 when no votes — such topics never reach the wire).</summary>
    public int YesPercent => Yes + No == 0 ? 0 : (int)Math.Round(Yes * 100.0 / (Yes + No));
}

/// <summary>Content warnings for one title (found=false with confirmed=true = checked, nothing reported).</summary>
public sealed record DtddWarningsDto(
    string MediaType,
    string TmdbId,
    bool Found,
    bool Confirmed,
    string? Name,
    IReadOnlyList<DtddTopicDto> Topics);

/// <summary>One catalog topic for the tracked-triggers picker.</summary>
public sealed record DtddCatalogTopicDto(int Id, string Name, string Category, string Group);

/// <summary>DoesTheDogDie monthly-budget snapshot as last reported by the API headers.</summary>
public sealed record DtddUsageDto(int? RemainingMonth, int? LimitMonth, long? PausedUntilUnixMs);

/// <summary>One Wikidata award claim (won/nominated, year, recipients or works by lookup kind).</summary>
public sealed record WikidataAwardDto(
    string Award,
    string Result,
    int? Year,
    IReadOnlyList<string> Recipients,
    IReadOnlyList<string> Works);

/// <summary>Awards payload for one title or person (found=false = checked, nothing recorded).</summary>
public sealed record WikidataAwardsDto(
    string CacheKey,
    bool Found,
    IReadOnlyList<WikidataAwardDto> Awards);

/// <summary>Chart ribbons for one title (RT Certified Fresh + Letterboxd Top 250 rank).</summary>
public sealed record AwardRibbonsDto(bool CertifiedFresh, int? LetterboxdRank);

/// <summary>One AniList review (body already sanitized server-side).</summary>
public sealed record AniListReviewDto(
    string? Author,
    string? AuthorUrl,
    string? Summary,
    string Body,
    int? Score,
    int Rating,
    int RatingAmount,
    string? CreatedAt,
    string? Url);

/// <summary>AniList reviews payload for one anime (top 10 by rating).</summary>
public sealed record AniListReviewsDto(string? SiteUrl, IReadOnlyList<AniListReviewDto> Reviews);

/// <summary>Review translation write body (English source → target language code).</summary>
public sealed class TranslationRequest
{
    public string Text { get; set; } = string.Empty;

    public string Target { get; set; } = string.Empty;
}

/// <summary>Translation result.</summary>
public sealed record TranslationResultDto(string Translated, string Target);

/// <summary>One dated removal from the leaving-soon snapshot (soonest first).</summary>
public sealed record LeavingSoonEntryDto(
    string ItemKey,
    string? JellyfinItemId,
    string Title,
    long LeavesAt,
    string ProviderKey,
    long SizeBytes);

/// <summary>Leaving-soon action body (keep / postpone / request removal by Jellyfin item id).</summary>
public sealed class LeavingSoonActionRequest
{
    public string JellyfinItemId { get; set; } = string.Empty;

    /// <summary>Postpone length in days; null/0 = reset the timer (Maintainerr) / +30d (Reclaimerr ask).</summary>
    public int? Days { get; set; }

    public string? Reason { get; set; }
}

/// <summary>Server branding as clients see it (custom logo/splash/name overrides).</summary>
public sealed record BrandingDto(
    bool Enabled,
    string? LogoUrl,
    string? SplashUrl,
    string? BannerUrl,
    string? ServerName);

/// <summary>Branding write body (admin).</summary>
public sealed class BrandingRequest
{
    public bool Enabled { get; set; }

    public string? LogoUrl { get; set; }

    public string? SplashUrl { get; set; }

    public string? BannerUrl { get; set; }

    public string? ServerName { get; set; }
}

/// <summary>One live session row (non-admin viewers get the remote endpoint redacted).</summary>
public sealed record ActiveSessionDto(
    string? UserId,
    string? UserName,
    string? DeviceName,
    string? ClientName,
    string? ItemId,
    string? ItemName,
    string? MediaType,
    string? PlayMethod,
    IReadOnlyList<string> TranscodeReasons,
    int? ProgressPercent,
    bool IsPaused,
    string? RemoteEndPoint);

/// <summary>One Admin What's New entry (per-setting jump link).</summary>
public sealed record WhatsNewEntryDto(string Id, string Title, string? SettingKey, string RouteKind, string Version);

/// <summary>One usage-counter row in the admin preview.</summary>
public sealed record UsageCounterDto(string EventName, string Day, long Count);

/// <summary>Local usage-statistics payload preview (what would be sent, verbatim).</summary>
public sealed record UsagePreviewDto(
    IReadOnlyList<UsageCounterDto> Events,
    long GeneratedAt,
    string PayloadJson);

/// <summary>Usage event write body (opt-in counters).</summary>
public sealed class UsageEventRequest
{
    public string Name { get; set; } = string.Empty;
}

/// <summary>Admin look-override write body.</summary>
public sealed class TagLookOverrideRequest
{
    public string ItemId { get; set; } = string.Empty;

    /// <summary>"item" (this item only) or "series" (the whole series subtree).</summary>
    public string Scope { get; set; } = "item";

    /// <summary>Opaque client look payload (layout/density/scale JSON the client interprets).</summary>
    public string LookJson { get; set; } = string.Empty;
}
