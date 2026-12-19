using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.JellyPlay.Configuration;

public static class ConfigurationExtensions
{
    /// <summary>Ratings module is on when any rating source is configured.</summary>
    public static bool Enabled(this RatingsConfig config)
        => !string.IsNullOrEmpty(config.MdbListApiKey)
            || !string.IsNullOrEmpty(config.TmdbApiKey)
            || !string.IsNullOrEmpty(config.OmdbApiKey);
}

/// <summary>
/// Capability gating in one place: the conditional feature keys reported by
/// GET jellyplay/capabilities appear only when their configuration is present
/// — one map instead of a removal cascade per toggle.
/// </summary>
public static class FeatureAvailability
{
    /// <summary>Feature key → is-this-module-configured (keys absent from the map are unconditionally available).</summary>
    public static readonly IReadOnlyDictionary<string, Func<PluginConfiguration, bool>> ConditionalFeatures =
        new Dictionary<string, Func<PluginConfiguration, bool>>
        {
            [JellyPlayContract.Features.SeerrBridge] = c =>
                !string.IsNullOrEmpty(c.Seerr.ServerUrl) && !string.IsNullOrEmpty(c.Seerr.ApiKey),
            [JellyPlayContract.Features.Ratings] = c => c.Ratings.Enabled(),
            [JellyPlayContract.Features.OmdbAwards] = c => !string.IsNullOrEmpty(c.Ratings.OmdbApiKey),
            [JellyPlayContract.Features.CustomRows] = c => c.Rows.Enabled,
            [JellyPlayContract.Features.SeasonalRows] = c => c.Rows.SeasonalEnabled,
            [JellyPlayContract.Features.Hero] = c => c.Hero.Enabled,
            [JellyPlayContract.Features.AnimeMarkers] = c => c.Anime.Enabled,
            [JellyPlayContract.Features.Newsletter] = c => !string.IsNullOrEmpty(c.Newsletter.SmtpHost),
            [JellyPlayContract.Features.Push] = c => c.Push.Enabled,
            [JellyPlayContract.Features.Analytics] = c => c.Analytics.Enabled,
            [JellyPlayContract.Features.SpoilerGuard] = c => c.Spoiler.Enabled,
            [JellyPlayContract.Features.HiddenContent] = c => c.Hidden.Enabled,
            [JellyPlayContract.Features.VideoBookmarks] = c => c.VideoBookmarks.Enabled,
            [JellyPlayContract.Features.UserReviews] = c => c.Social.ReviewsEnabled,
            [JellyPlayContract.Features.ActivityFeed] = c => c.Social.ActivityFeedEnabled,
            [JellyPlayContract.Features.MaintenanceMode] = c => c.Maintenance.Enabled,
            [JellyPlayContract.Features.SeerrAutomations] = c =>
                c.Automations.Enabled && !string.IsNullOrEmpty(c.Seerr.ServerUrl),
            [JellyPlayContract.Features.TagCache] = c => c.MediaTags.Enabled,
            [JellyPlayContract.Features.CatchUp] = c => c.CatchUp.Enabled,
            [JellyPlayContract.Features.Dtdd] = c => c.Dtdd.Enabled && !string.IsNullOrEmpty(c.Dtdd.ApiKey),
            [JellyPlayContract.Features.WikidataAwards] = c => c.Wikidata.Enabled,
            [JellyPlayContract.Features.AniListReviews] = c => c.ReviewsExtra.AniListEnabled,
            [JellyPlayContract.Features.Translation] = c =>
                c.ReviewsExtra.TranslationEnabled && !string.IsNullOrEmpty(c.ReviewsExtra.LibreTranslateUrl),
            [JellyPlayContract.Features.LeavingSoon] = c =>
                !string.IsNullOrEmpty(c.LeavingSoon.MaintainerrUrl) || !string.IsNullOrEmpty(c.LeavingSoon.ReclaimerrUrl),
            [JellyPlayContract.Features.UsageStats] = c => c.UsageStats.Enabled
        };

    /// <summary>A null configuration removes every conditional feature.</summary>
    public static bool IsAvailable(string feature, PluginConfiguration? config)
        => config is not null
            && (!ConditionalFeatures.TryGetValue(feature, out var isAvailable) || isAvailable(config));
}
