using System;

namespace Jellyfin.Plugin.JellyPlay;

/// <summary>
/// Versioning + feature contract between the plugin and JellyPlay clients.
/// Bump <see cref="ContractVersion"/> on any wire-format change; clients must
/// refuse contracts they do not understand and feature-gate on <c>features[]</c>.
/// </summary>
public static class JellyPlayContract
{
    public const int ContractVersion = 1;

    public const string PluginId = "d3f1a6c8-5b2e-4d7f-9a0c-6e8b1f4d2a7c";

    /// <summary>Route prefix for every plugin route except the root-level newsletter stubs.</summary>
    public const string RoutePrefix = "jellyplay";

    /// <summary>Stable feature keys reported by <c>GET jellyplay/capabilities</c>.</summary>
    public static class Features
    {
        public const string SettingsSync = "settings-sync";
        public const string DeviceProfiles = "device-profiles";
        public const string AdminDefaults = "admin-defaults";
        public const string ConfigBackup = "config-backup";
        public const string Events = "events";
        public const string Messages = "messages";
        public const string SeerrBridge = "seerr-bridge";
        public const string Newsletter = "newsletter";
        public const string Ratings = "ratings";
        public const string OmdbAwards = "omdb-awards";
        public const string CustomRows = "custom-rows";
        public const string SeasonalRows = "seasonal-rows";
        public const string Hero = "hero";
        public const string AnimeMarkers = "anime-markers";
        public const string Recommendations = "recommendations";
        public const string UserRatings = "user-ratings";
        public const string Bookmarks = "bookmarks";
        public const string Transcodes = "transcodes";
        public const string Push = "push";
        public const string Analytics = "analytics";
        public const string ArrBridge = "arr-bridge";
        public const string Shoko = "shoko";
        public const string SpoilerGuard = "spoiler-guard";
        public const string HiddenContent = "hidden-content";
        public const string VideoBookmarks = "video-bookmarks";
        public const string UserReviews = "user-reviews";
        public const string ActivityFeed = "activity-feed";
        public const string MaintenanceMode = "maintenance-mode";
        public const string SeerrAutomations = "seerr-automations";
        public const string TagCache = "tag-cache";
        public const string CatchUp = "catch-up";
        public const string Dtdd = "dtdd";
        public const string WikidataAwards = "wikidata-awards";
        public const string AniListReviews = "anilist-reviews";
        public const string Translation = "translation";
        public const string LeavingSoon = "leaving-soon";
        public const string Branding = "branding";
        public const string UsageStats = "usage-stats";
    }
}
