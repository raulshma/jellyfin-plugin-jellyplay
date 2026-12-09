using System.Collections.Generic;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.JellyPlay.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
    public EventsConfig Events { get; set; } = new();

    public SeerrConfig Seerr { get; set; } = new();

    public RatingsConfig Ratings { get; set; } = new();

    public RowsConfig Rows { get; set; } = new();

    public HeroConfig Hero { get; set; } = new();

    public AnimeConfig Anime { get; set; } = new();

    public NewsletterConfig Newsletter { get; set; } = new();

    public SyncConfig Sync { get; set; } = new();

    public CacheConfig Cache { get; set; } = new();

    public PushConfig Push { get; set; } = new();

    public AnalyticsConfig Analytics { get; set; } = new();

    public SpoilerConfig Spoiler { get; set; } = new();

    public HiddenConfig Hidden { get; set; } = new();

    public VideoBookmarksConfig VideoBookmarks { get; set; } = new();

    public SocialConfig Social { get; set; } = new();

    public MaintenanceConfig Maintenance { get; set; } = new();

    public AutomationsConfig Automations { get; set; } = new();

    public MediaTagsConfig MediaTags { get; set; } = new();

    public TagSyncConfig TagSync { get; set; } = new();

    public CatchUpConfig CatchUp { get; set; } = new();

    public DtddConfig Dtdd { get; set; } = new();

    public WikidataConfig Wikidata { get; set; } = new();

    public ReviewsExtraConfig ReviewsExtra { get; set; } = new();

    public LeavingSoonConfig LeavingSoon { get; set; } = new();

    public UsageStatsConfig UsageStats { get; set; } = new();
}

public class EventsConfig
{
    public bool NewMediaEnabled { get; set; } = true;

    /// <summary>Empty = all libraries.</summary>
    public List<Guid> NewMediaEnabledLibraries { get; set; } = new();

    /// <summary>"all" or "admins".</summary>
    public string NewMediaAudience { get; set; } = "all";

    /// <summary>Episodes of one season added within this window collapse into a single event.</summary>
    public int NewMediaGroupingSeconds { get; set; } = 60;

    /// <summary>Suppress duplicate events for the same logical key within this window.</summary>
    public int DedupThresholdSeconds { get; set; } = 5;

    public bool SessionStartedEnabled { get; set; } = true;

    public bool PlaybackStartedEnabled { get; set; } = true;

    public bool UserLockedOutEnabled { get; set; } = true;
}

public class SeerrConfig
{
    /// <summary>Base URL of the Jellyseerr/Overseerr instance, e.g. http://seerr:5055.</summary>
    public string ServerUrl { get; set; } = string.Empty;

    /// <summary>Seerr API key. Server-held so clients never need it.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Jellyfin-side API key used to provision the Seerr webhook (optional).</summary>
    public string JellyfinApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Externally reachable Jellyfin base URL used for the Seerr webhook
    /// receiver (scheme://host[:port][/pathBase]). Empty disables startup
    /// auto-provision; POST jellyplay/seerr/reprovision derives and persists it
    /// from the incoming admin request.
    /// </summary>
    public string JellyfinBaseUrl { get; set; } = string.Empty;

    public bool AutoProvisionWebhook { get; set; } = true;

    /// <summary>Secret required on inbound webhook calls (header X-JellyPlay-Webhook-Secret).</summary>
    public string WebhookSecret { get; set; } = string.Empty;

    /// <summary>
    /// Trust the X-Forwarded-For first hop when keying webhook rate limits.
    /// Only enable behind a reverse proxy that overwrites (not appends to) the
    /// header — otherwise clients can spoof their rate-limit identity.
    /// </summary>
    public bool TrustProxyHeaders { get; set; }

    public int SessionTtlHours { get; set; } = 24 * 30;
}

public class RatingsConfig
{
    public string MdbListApiKey { get; set; } = string.Empty;

    public string TmdbApiKey { get; set; } = string.Empty;

    /// <summary>OMDb API key (the awards enrichment source). Server-held so clients never need it.</summary>
    public string OmdbApiKey { get; set; } = string.Empty;

    public bool EnableImdbCharts { get; set; } = true;

    public int CacheTtlHours { get; set; } = 24;

    /// <summary>Quota floor the daily MDBList fetch task never spends past (requests kept in reserve).</summary>
    public int MdblistFetchReserveRequests { get; set; } = 100;

    /// <summary>Master switch for writing MDBList-sourced ratings into Jellyfin's Community/Critic fields (off by default — it edits library metadata).</summary>
    public bool MdblistSyncEnabled { get; set; }

    /// <summary>When on, sync overwrites existing Community/Critic ratings; when off it only fills empty ones (the overwrite guard).</summary>
    public bool MdblistSyncOverwriteExisting { get; set; }

    /// <summary>MDBList source feeding CommunityRating (normalized to 0–10), e.g. tmdb | imdb.</summary>
    public string MdblistCommunitySource { get; set; } = "tmdb";

    public string MdblistCommunityFallbackSource { get; set; } = "imdb";

    /// <summary>MDBList source feeding CriticRating (normalized to 0–100), e.g. tomatoes | metacritic.</summary>
    public string MdblistCriticSource { get; set; } = "tomatoes";

    public string MdblistCriticFallbackSource { get; set; } = "metacritic";
}

public class RowsConfig
{
    public bool Enabled { get; set; } = true;

    public bool SeasonalEnabled { get; set; } = true;

    public List<CustomRowDefinition> CustomRows { get; set; } = new();
}

public class HeroConfig
{
    public bool Enabled { get; set; } = true;

    /// <summary>Empty = the hero feature reports unconfigured to clients.</summary>
    public List<HeroCandidateDefinition> Candidates { get; set; } = new();
}

/// <summary>
/// One admin-authored hero billboard candidate (the `hero` feature). The item
/// id is the only required field — clients resolve it against their own
/// library (`/Items?Ids=`), so art and metadata are always the client's local
/// read and an id the library no longer knows simply drops.
/// </summary>
public class HeroCandidateDefinition
{
    /// <summary>The Jellyfin item id this candidate features.</summary>
    public string ItemId { get; set; } = string.Empty;

    /// <summary>Optional headline override — replaces the item's own title when present.</summary>
    public string? Headline { get; set; }

    /// <summary>Optional subhead override — the billboard kicker rendered above the headline.</summary>
    public string? Subhead { get; set; }

    /// <summary>Serve-order weight (higher first; config order breaks ties).</summary>
    public int Weight { get; set; }
}

/// <summary>An admin-defined home row resolved from an external list.</summary>
public class CustomRowDefinition
{
    public string Title { get; set; } = string.Empty;

    /// <summary>letterboxd | imdb | mdblist | tmdb.</summary>
    public string Source { get; set; } = "letterboxd";

    /// <summary>Source-specific list identifier (slug, chart name, list id, keyword).</summary>
    public string ListId { get; set; } = string.Empty;

    public int Limit { get; set; } = 20;
}

public class AnimeConfig
{
    public bool Enabled { get; set; } = true;

    public bool EnableFillerList { get; set; } = true;

    public bool EnableTenrai { get; set; } = true;

    public string FribbListUrl { get; set; } =
        "https://raw.githubusercontent.com/Fribb/anime-lists/master/anime-list-full.json";

    public int RefreshIntervalHours { get; set; } = 24;

    /// <summary>
    /// Admin-managed provider-id mappings that override the automatic
    /// derivation for one series (resolution precedence: override &gt;
    /// provider-id auto-derive &gt; name-slug fallback).
    /// </summary>
    public List<AnimeSeriesOverride> SeriesOverrides { get; set; } = new();
}

/// <summary>
/// An admin-defined provider-id pin for one Jellyfin series (matched by item
/// id). At least one provider id must be set; <see cref="Label"/> is an
/// optional admin-facing note and never used in resolution. Modeled after
/// <see cref="CustomRowDefinition"/> so the YAML round-trip and the dashboard
/// editor both work unchanged.
/// </summary>
public class AnimeSeriesOverride
{
    /// <summary>The Jellyfin series item id this override applies to.</summary>
    public string SeriesId { get; set; } = string.Empty;

    public string? AniListId { get; set; }

    public string? MalId { get; set; }

    /// <summary>Optional admin-facing note (not used in resolution).</summary>
    public string? Label { get; set; }
}

public class NewsletterConfig
{
    public string SmtpHost { get; set; } = string.Empty;

    public int SmtpPort { get; set; } = 587;

    public string SmtpUsername { get; set; } = string.Empty;

    public string SmtpPassword { get; set; } = string.Empty;

    public string FromAddress { get; set; } = string.Empty;

    public string FromName { get; set; } = "JellyPlay";

    public bool UseSsl { get; set; } = true;

    public string TestRecipient { get; set; } = string.Empty;

    /// <summary>Semicolon-separated newsletter recipients (10.11 User entities carry no email).</summary>
    public string Recipients { get; set; } = string.Empty;
}

public class SyncConfig
{
    public int MaxKeyBytes { get; set; } = 256 * 1024;

    public int MaxUserBytes { get; set; } = 5 * 1024 * 1024;

    public int MaxKeysPerUser { get; set; } = 2000;

    /// <summary>
    /// Per-namespace byte quotas (schema v7), enforced across the user's
    /// profiles on top of the per-user total — a single runaway namespace can
    /// no longer starve the others. Defaults leave headroom under the 5 MB
    /// user total. Namespaces absent from the map are bounded only by
    /// MaxUserBytes; raising MaxUserBytes above the namespace sums has no
    /// effect on these caps.
    /// </summary>
    /// <remarks>
    /// Jellyfin's XML config serializer cannot reflect <c>IDictionary</c>
    /// members — persist through <see cref="NamespaceQuotaBytesSerialized"/>.
    /// </remarks>
    [System.Xml.Serialization.XmlIgnore]
    public Dictionary<string, int> NamespaceQuotaBytes { get; set; } = new()
    {
        ["prefs"] = 3 * 1024 * 1024,
        ["reader"] = 1536 * 1024,
        ["search"] = 64 * 1024,
        ["cw"] = 64 * 1024,
        ["homelayout"] = 64 * 1024
    };

    /// <summary>XML persistence surrogate for <see cref="NamespaceQuotaBytes"/> — "ns=bytes" comma pairs.</summary>
    public string NamespaceQuotaBytesSerialized
    {
        get => string.Join(",", NamespaceQuotaBytes.Select(kv => kv.Key + "=" + kv.Value));
        set => NamespaceQuotaBytes = (value ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(pair => pair.Split('=', 2))
            .Where(parts => parts.Length == 2 && int.TryParse(parts[1], out _))
            .ToDictionary(p => p[0], p => int.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture));
    }

    public int ChangeLogRetentionDays { get; set; } = 30;

    /// <summary>How long recorded sync operations (push/pull/reset) are kept before the daily prune deletes them.</summary>
    public int HistoryRetentionDays { get; set; } = 30;

    /// <summary>How old restore-point snapshots may get before the daily prune deletes them (a rolling keep-last window also applies at insert time).</summary>
    public int SnapshotRetentionDays { get; set; } = 30;
}

public class CacheConfig
{
    /// <summary>Total size cap (MB) for the plugin's file cache directory; the oldest entries are evicted first when exceeded.</summary>
    public int MaxSizeMegabytes { get; set; } = 256;
}

/// <summary>
/// Plugin-side push notifications: the plugin is the push server, fanning out
/// new-media/broadcast/message notifications to device-registered ntfy and
/// generic UnifiedPush HTTP endpoints, and (when configured) through Google
/// FCM for Play-Store client builds. Fire-and-forget, no delivery guarantee.
/// </summary>
public class PushConfig
{
    /// <summary>Master switch; off (default) removes the "push" capability key and skips every dispatch.</summary>
    public bool Enabled { get; set; }

    /// <summary>Firebase project id; the fcm push kind is only accepted when this AND the service-account key are set.</summary>
    public string FcmProjectId { get; set; } = string.Empty;

    /// <summary>
    /// RAW Firebase service-account key JSON (the full file content, pasted).
    /// Server-held secret: it must never appear in any log or API response —
    /// the admin overview reports only a boolean <c>fcmConfigured</c>.
    /// </summary>
    public string FcmServiceAccountJson { get; set; } = string.Empty;
}

/// <summary>
/// Server-side playback activity recording (from host session events) and the
/// admin reporting surface over it. The `analytics` feature key is only
/// advertised while enabled; disabling stops recording and the daily
/// maintenance pass purges all recorded history (raw + rollups).
/// </summary>
public class AnalyticsConfig
{
    /// <summary>Master switch; off (default) removes the "analytics" capability key and skips every recording pass.</summary>
    public bool Enabled { get; set; }

    /// <summary>Raw playback-session rows older than this are pruned daily; the derived daily rollups are retained forever.</summary>
    public int RawRetentionDays { get; set; } = 90;
}

/// <summary>
/// Server-side Spoiler Guard (Wave 3.1): per-user protections for
/// unwatched series/movies/collections, enforced by the response middleware
/// (metadata stripping + artwork blur/stock-card substitution) and mirrored
/// by clients for surfaces the middleware cannot reach. The `spoiler-guard`
/// feature key is advertised only while enabled.
/// </summary>
public class SpoilerConfig
{
    /// <summary>Master switch; off removes the "spoiler-guard" capability key and the middleware passes responses through untouched.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Artwork treatment for guarded items: "blur" (Gaussian, radius below) or "stock" (series art substituted).</summary>
    public string ImageMode { get; set; } = "blur";

    /// <summary>Gaussian blur radius clamp band (5..100); values outside are clamped at the service seam.</summary>
    public int BlurRadius { get; set; } = 40;

    /// <summary>Auto-protect a series when playback starts on its S1E1 with zero played episodes.</summary>
    public bool AutoProtectOnFirstEpisode { get; set; } = true;

    /// <summary>Auto-protect newly added library titles (movies/series per the toggles below).</summary>
    public bool AutoProtectOnLibraryAdd { get; set; }

    public bool AutoProtectMovies { get; set; } = true;

    public bool AutoProtectSeries { get; set; } = true;

    /// <summary>Library ids the library-add auto-protect scopes to; empty = all libraries.</summary>
    public List<string> AutoProtectLibraryIds { get; set; } = new();

    /// <summary>Keep movie poster/backdrop artwork clear even when guarded (metadata still strips).</summary>
    public bool KeepMovieArtClear { get; set; }

    /// <summary>Keep season poster artwork clear (Season 0 and 1 are always exempt in stock mode).</summary>
    public bool KeepSeasonPosterClear { get; set; }

    /// <summary>Keep episode thumbnails clear in blur mode (stock mode still substitutes series backdrop).</summary>
    public bool KeepEpisodeThumbnailClear { get; set; }
}

/// <summary>
/// Full Hidden Content (Wave 3.2): per-user global + scoped suppressions
/// (continue-watching / next-up / home) enforced by the response middleware
/// and mirrored by clients. The `hidden-content` capability key advertises
/// only while enabled.
/// </summary>
public class HiddenConfig
{
    /// <summary>Master switch; off removes the "hidden-content" key and the middleware passes responses through untouched.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// Video playback bookmarks (Wave 3.2/3.3): timestamped pins per item with
/// provider-id fallback matching after library replacement. The
/// `video-bookmarks` capability key advertises only while enabled.
/// (The book-reader `bookmarks` feature is a separate store — untouched.)
/// </summary>
public class VideoBookmarksConfig
{
    /// <summary>Master switch; off removes the "video-bookmarks" capability key.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// Household social layer (Wave 3.4): shared user reviews + the household
/// activity feed. Each capability key advertises only while its switch is on.
/// </summary>
public class SocialConfig
{
    public bool ReviewsEnabled { get; set; } = true;

    public bool ActivityFeedEnabled { get; set; } = true;

    /// <summary>Mirror movie/series star ratings (×2 onto Jellyfin's 0–10 scale) into the author's Jellyfin rating.</summary>
    public bool AlsoSaveReviewRatingToJellyfin { get; set; }

    /// <summary>Hide reviews authored by disabled (or deleted) accounts from other viewers.</summary>
    public bool HideReviewsFromDisabledUsers { get; set; } = true;

    /// <summary>Hide activity authored by disabled (or deleted) accounts from other viewers.</summary>
    public bool HideActivityFromDisabledUsers { get; set; } = true;

    /// <summary>Non-admin viewers see only their own activity rows.</summary>
    public bool ActivityFeedOwnOnlyForNonAdmins { get; set; }
}

/// <summary>
/// Maintenance Mode (Wave 3.5): manual + daily-scheduled windows during
/// which non-admin accounts (or their remote access) lock, with a
/// crash-safe SQLite lock journal so pre-lock account state always
/// restores. The `maintenance-mode` key advertises only while enabled.
/// </summary>
public class MaintenanceConfig
{
    /// <summary>Master switch; off removes the "maintenance-mode" capability key and the scheduler stands down.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// Server-side Seerr automations (Wave 3.6): auto season/movie requests,
/// auto request removal, bidirectional watchlist sync, debounced
/// recently-added scans, and Jellyfin→Seerr user import + permission
/// audit. OFF by default — automations create requests in the user's
/// name, so an admin opts in deliberately. The `seerr-automations`
/// capability key advertises only while enabled AND Seerr is configured.
/// </summary>
public class AutomationsConfig
{
    public bool Enabled { get; set; }

    /// <summary>Request season N+1 when playback stops within this many episodes of the finale.</summary>
    public bool AutoSeasonEnabled { get; set; } = true;

    public int AutoSeasonLookaheadEpisodes { get; set; } = 2;

    /// <summary>Require every prior episode watched before auto-requesting the next season.</summary>
    public bool AutoSeasonRequireAllPriorWatched { get; set; }

    /// <summary>Request the next collection movie after this many minutes of the current one played.</summary>
    public bool AutoMovieEnabled { get; set; }

    public int AutoMovieAfterMinutes { get; set; } = 10;

    /// <summary>Scheduled removal of Seerr requests whose media is fully watched.</summary>
    public bool AutoRemovalEnabled { get; set; } = true;

    public bool WatchlistSyncEnabled { get; set; }

    /// <summary>Who decides watchlist removals: jellyfin | seerr | both | never.</summary>
    public string WatchlistRemovalPolicy { get; set; } = "both";

    /// <summary>Debounce window (seconds) coalescing library ItemAdded bursts into one scan.</summary>
    public int ScanDebounceSeconds { get; set; } = 60;

    public bool UserImportEnabled { get; set; }

    /// <summary>Jellyfin user ids excluded from auto-import.</summary>
    public List<string> BlockedUserIds { get; set; } = new();
}

/// <summary>
/// Extended media tags (Wave 4.1): the server-side tag cache behind the
/// clients' poster-tag overlays. Every tag group (quality, genre, language,
/// age rating, named ratings, awards, status, logos, custom rules, people)
/// is computed here once from library metadata + media streams, cached in
/// SQLite, and served incrementally. The `tag-cache` capability key
/// advertises only while enabled.
/// </summary>
public class MediaTagsConfig
{
    /// <summary>Master switch; off removes the "tag-cache" capability key and clients fall back to locally computed tags.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Series/season quality aggregation across episodes:
    /// representative | latest | best | shared | mixed (best + Mixed indicator).
    /// </summary>
    public string SeriesAggregation { get; set; } = "best";

    /// <summary>Minimum resolution gate for the quality group: off | 720p | 1080p | 4K (lower resolutions render no resolution chip).</summary>
    public string MinimumResolution { get; set; } = "off";

    /// <summary>Maximum logo tags per card (network/studio/provider), clamped 0..4 at the service seam.</summary>
    public int MaxLogoTags { get; set; } = 2;

    /// <summary>
    /// Admin custom tag rules as a JSON array (surrogate string so the XML
    /// config serializer survives — Dictionary members break it): each rule
    /// { label, icon?, matchGenres[], matchTags[], libraryId? }, at most 20
    /// rules honored. Empty/invalid JSON = no custom rules.
    /// </summary>
    public string CustomRulesJson { get; set; } = "[]";
}

/// <summary>
/// Metadata tag sync (Wave 4.2): scheduled tasks that mirror *arr tags and
/// audio languages into Jellyfin item tags (`JE Arr Tag: …`,
/// `JE Language: …`) so clients render them as clickable synced-tag chips.
/// Both syncs default OFF — they edit library metadata.
/// </summary>
public class TagSyncConfig
{
    public bool ArrTagsEnabled { get; set; }

    /// <summary>Prefix marking arr-synced tags (also the stale-cleanup scope when clearing).</summary>
    public string ArrTagsPrefix { get; set; } = "JE Arr Tag: ";

    /// <summary>Remove previously synced arr tags that no longer exist upstream.</summary>
    public bool ArrTagsClearOld { get; set; } = true;

    public bool AudioLanguageTagsEnabled { get; set; }

    /// <summary>Prefix marking audio-language-synced tags.</summary>
    public string AudioLanguageTagPrefix { get; set; } = "JE Language: ";
}

/// <summary>
/// Catch Up triage log (Wave 4.3): the rotating server-side record of deck
/// actions (watched / dismissed / watchlisted) behind the Admin Feed +
/// Summary. Undos delete the caller's latest row, so summaries always
/// reflect net actions. The `catch-up` key advertises only while enabled.
/// </summary>
public class CatchUpConfig
{
    /// <summary>Master switch; off removes the "catch-up" capability key.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Log rows retained (newest); older rows prune on insert past the cap.</summary>
    public int LogRetentionRows { get; set; } = 5000;
}

/// <summary>
/// DoesTheDogDie content warnings (Wave 4.3): server-cached community
/// trigger votes behind the detail-screen severity chips. The free tier is
/// 5,000 requests/month — the 30d-hit / 14d-miss cache and the monthly
/// budget guard keep lookups inside it.
/// </summary>
public class DtddConfig
{
    /// <summary>Master switch; off removes the "dtdd" capability key.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>DoesTheDogDie API key (X-API-KEY header), server-held.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Requests kept in reserve of the monthly budget (lookups pause below it).</summary>
    public int MonthlyReserve { get; set; } = 100;
}

/// <summary>
/// Wikidata detailed awards (Wave 4.3): cached SPARQL award claims on
/// movies/series/persons. No API key (the public SPARQL endpoint); results
/// cache for 30 days (hits) / 7 days (misses).
/// </summary>
public class WikidataConfig
{
    /// <summary>Master switch; off removes the "wikidata-awards" capability key.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>MDBList list id for the Letterboxd Top 250 ribbon (owner/slug).</summary>
    public string LetterboxdListId { get; set; } = "abdulwahabaa/letterboxd-top-250";
}

/// <summary>
/// AniList reviews + review translation (Wave 4.3): AniList needs no key;
/// translation proxies an admin-configured LibreTranslate instance (no
/// hardcoded endpoint — empty URL disables translation).
/// </summary>
public class ReviewsExtraConfig
{
    /// <summary>Master switch for the AniList reviews leg; off removes the "anilist-reviews" key.</summary>
    public bool AniListEnabled { get; set; } = true;

    /// <summary>Master switch for LibreTranslate-backed review translation; off removes the "translation" key.</summary>
    public bool TranslationEnabled { get; set; } = true;

    /// <summary>LibreTranslate base URL (no trailing slash); empty = translation unconfigured.</summary>
    public string LibreTranslateUrl { get; set; } = string.Empty;

    /// <summary>Optional LibreTranslate API key.</summary>
    public string LibreTranslateApiKey { get; set; } = string.Empty;
}

/// <summary>
/// Leaving Soon (Wave 4.3): Maintainerr + Reclaimerr removal watch. The
/// refresh sweep snapshots dated removals into the plugin database (the
/// `leaving-soon` key advertises only while an endpoint is configured).
/// Keys are server-held config (the Seerr ApiKey precedent) and never
/// echoed to clients.
/// </summary>
public class LeavingSoonConfig
{
    /// <summary>Maintainerr base URL (no trailing slash); empty = Maintainerr off.</summary>
    public string MaintainerrUrl { get; set; } = string.Empty;

    /// <summary>Maintainerr API key (x-api-key header), when the instance requires one.</summary>
    public string MaintainerrApiKey { get; set; } = string.Empty;

    /// <summary>Manual collection id used by Mark-for-removal when &gt; 0; 0 = first active manual deletes-collection.</summary>
    public int MaintainerrMarkCollectionId { get; set; }

    /// <summary>Reclaimerr base URL (no trailing slash); empty = Reclaimerr off.</summary>
    public string ReclaimerrUrl { get; set; } = string.Empty;

    /// <summary>Reclaimerr token-API bearer token.</summary>
    public string ReclaimerrApiKey { get; set; } = string.Empty;

    /// <summary>Trusted-proxy user header name for user-filed deletion requests; empty disables user requests.</summary>
    public string ReclaimerrUserHeader { get; set; } = string.Empty;
}

/// <summary>
/// Opt-in usage statistics (Wave 4.4): daily per-event counters clients
/// increment counter-permitting; the admin preview is always local, and
/// the payload leaves the server ONLY to the admin-configured endpoint
/// (never a hardcoded collector). Off by default.
/// </summary>
public class UsageStatsConfig
{
    /// <summary>Master switch; off removes the "usage-stats" capability key and event posts no-op.</summary>
    public bool Enabled { get; set; }

    /// <summary>Optional custom collector URL the daily send posts the preview payload to; empty = local-only.</summary>
    public string EndpointUrl { get; set; } = string.Empty;
}
