using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Api;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Realtime;
using Jellyfin.Plugin.JellyPlay.Storage;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Jellyfin.Plugin.JellyPlay.Services.Ops;

/// <summary>
/// Server branding (Wave 4.4): the admin-set logo/splash/banner URLs +
/// server-name override, served to clients (login pre-auth included) and
/// proxied same-origin by the branding asset middleware.
/// </summary>
public sealed class BrandingService
{
    private readonly JellyPlayDatabase _db;
    private readonly TimeProvider _clock;

    public BrandingService(JellyPlayDatabase db, TimeProvider? clock = null)
    {
        _db = db;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>True once branding is enabled with at least one override set (capability predicate).</summary>
    public bool HasBranding
    {
        get
        {
            var row = _db.GetBrandingState();
            return row is { Enabled: true }
                && (!string.IsNullOrWhiteSpace(row.LogoUrl) || !string.IsNullOrWhiteSpace(row.SplashUrl)
                    || !string.IsNullOrWhiteSpace(row.BannerUrl) || !string.IsNullOrWhiteSpace(row.ServerName));
        }
    }

    /// <summary>The current branding face (disabled → all nulls).</summary>
    public BrandingDto Get()
    {
        var row = _db.GetBrandingState();
        if (row is null || !row.Enabled)
        {
            return new BrandingDto(false, null, null, null, null);
        }

        return new BrandingDto(
            true,
            NullIfBlank(row.LogoUrl),
            NullIfBlank(row.SplashUrl),
            NullIfBlank(row.BannerUrl),
            NullIfBlank(row.ServerName));
    }

    /// <summary>Saves the branding singleton (URL slots trimmed; blank disables that slot).</summary>
    public BrandingDto Set(bool enabled, string? logoUrl, string? splashUrl, string? bannerUrl, string? serverName)
    {
        _db.UpsertBrandingState(new BrandingStateRow(
            enabled,
            (logoUrl ?? string.Empty).Trim(),
            (splashUrl ?? string.Empty).Trim(),
            (bannerUrl ?? string.Empty).Trim(),
            (serverName ?? string.Empty).Trim(),
            _clock.GetUtcNow().ToUnixTimeMilliseconds()));
        return Get();
    }

    /// <summary>The configured upstream URL for one asset slot ("logo"|"splash"|"banner"), or null.</summary>
    public string? AssetUrl(string slot)
    {
        var dto = Get();
        return slot switch
        {
            "logo" => dto.LogoUrl,
            "splash" => dto.SplashUrl,
            "banner" => dto.BannerUrl,
            _ => null
        };
    }

    private static string? NullIfBlank(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

/// <summary>
/// Client cache invalidation (Wave 4.4): a monotonic epoch persisted in
/// SQLite; bumping broadcasts `cache-invalidated` over the events stream
/// so connected clients wipe their caches immediately, and late joiners
/// compare `GET cache/epoch` at connect.
 /// </summary>
public sealed class CacheInvalidationService
{
    private readonly JellyPlayDatabase _db;
    private readonly SseHub? _hub;
    private readonly TimeProvider _clock;

    public CacheInvalidationService(JellyPlayDatabase db, SseHub? hub = null, TimeProvider? clock = null)
    {
        _db = db;
        _hub = hub;
        _clock = clock ?? TimeProvider.System;
    }

    public long CurrentEpoch() => _db.GetCacheEpoch();

    /// <summary>Bumps the epoch and broadcasts it; returns the new epoch.</summary>
    public long Invalidate()
    {
        var now = _clock.GetUtcNow();
        var epoch = _db.BumpCacheEpoch(now.ToUnixTimeMilliseconds());
        var payload = new JObject
        {
            ["type"] = "cache-invalidated",
            ["epoch"] = epoch,
            ["ts"] = now.ToUnixTimeMilliseconds()
        };
        _hub?.PublishAll(SseHub.EventsStream, "cache-invalidated", payload.ToString(Formatting.None));
        return epoch;
    }
}

/// <summary>
/// Opt-in usage event counters (Wave 4.4): daily per-event counts with a
/// local admin preview; the payload leaves only to the admin-configured
/// endpoint (daily send task) — never a hardcoded collector.
/// </summary>
public sealed class UsageEventCounterService
{
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(15);

    private readonly JellyPlayDatabase _db;
    private readonly Func<UsageStatsConfig> _config;
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? _sender;
    private readonly IHttpClientFactory? _httpFactory;
    private readonly ILogger<UsageEventCounterService> _logger;
    private readonly TimeProvider _clock;

    public UsageEventCounterService(
        JellyPlayDatabase db,
        Func<UsageStatsConfig> config,
        IHttpClientFactory? httpFactory = null,
        ILogger<UsageEventCounterService>? logger = null,
        TimeProvider? clock = null,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? sender = null)
    {
        _db = db;
        _config = config;
        _httpFactory = httpFactory;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<UsageEventCounterService>.Instance;
        _clock = clock ?? TimeProvider.System;
        _sender = sender;
    }

    /// <summary>Records one opt-in event for today (no-op while disabled).</summary>
    public void Record(string eventName)
    {
        if (!_config().Enabled || string.IsNullOrWhiteSpace(eventName))
        {
            return;
        }

        var name = eventName.Trim().ToLowerInvariant();
        if (name.Length > 64)
        {
            name = name[..64];
        }

        _db.IncrementUsageCounter(name, DayBucket(_clock.GetUtcNow()));
    }

    /// <summary>The local preview: counters + the exact JSON payload that would be sent.</summary>
    public UsagePreviewDto Preview()
    {
        var now = _clock.GetUtcNow();
        var events = _db.GetUsageCounters()
            .Select(row => new UsageCounterDto(row.EventName, row.Day, row.Count))
            .ToList();
        var payload = BuildPayload(events, now);
        return new UsagePreviewDto(events, now.ToUnixTimeMilliseconds(), payload);
    }

    /// <summary>POSTs the preview payload to the configured endpoint; false when unconfigured/failed.</summary>
    public async Task<bool> SendAsync(CancellationToken cancellationToken)
    {
        var config = _config();
        if (!config.Enabled || string.IsNullOrWhiteSpace(config.EndpointUrl))
        {
            return false;
        }

        var payload = Preview().PayloadJson;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, config.EndpointUrl.Trim())
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            HttpResponseMessage response;
            if (_sender is not null)
            {
                response = await _sender(request, cancellationToken);
            }
            else if (_httpFactory is not null)
            {
                var client = _httpFactory.CreateClient("JellyPlayHttpClient");
                client.Timeout = SendTimeout;
                response = await client.SendAsync(request, cancellationToken);
            }
            else
            {
                return false;
            }

            using (response)
            {
                return response.IsSuccessStatusCode;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "JellyPlay usage-stats send failed open");
            return false;
        }
    }

    /// <summary>The wire payload shape (pure): schema, generated-at, and per-event daily counts.</summary>
    public static string BuildPayload(IReadOnlyList<UsageCounterDto> events, DateTimeOffset generatedAt)
    {
        var byEvent = events
            .GroupBy(e => e.EventName, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.ToDictionary(e => e.Day, e => e.Count),
                StringComparer.Ordinal);
        return System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["schema"] = 1,
            ["generatedAt"] = generatedAt.ToUnixTimeMilliseconds(),
            ["events"] = byEvent
        });
    }

    public static string DayBucket(DateTimeOffset at) => at.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// Admin What's New (Wave 4.4): the compiled-in per-setting jump list —
/// each entry names the settings key it landed with and the client route
/// kind that opens its leaf, so admins can jump straight to new knobs.
/// </summary>
public static class WhatsNewService
{
    public static IReadOnlyList<WhatsNewEntryDto> Entries { get; } =
    [
        new("media-tags", "Poster & Media Tags studio", "media_tag_config", "media_tag_settings", "0.12.0"),
        new("dtdd-tracked", "Content-warning tracked triggers", "dtdd_tracked_triggers", "media_tag_settings", "0.12.0"),
        new("leaving-soon-row", "Leaving Soon home row", "leaving_soon", "home", "0.12.0"),
        new("catch-up", "Catch Up triage deck", "catchup_log", "catchup", "0.12.0"),
    ];
}

/// <summary>
/// Live sessions fold (Wave 4.4): every actively playing session for the
/// header widget. Non-admin viewers get the remote endpoint redacted;
/// admins keep the full value (their existing sessions surface parity).
/// </summary>
public sealed class ActiveSessionsService
{
    /// <summary>One host session fact the fold consumes (host-free test shape).</summary>
    public sealed record SessionFact(
        string? UserId,
        string? UserName,
        string? DeviceName,
        string? ClientName,
        string? ItemId,
        string? ItemName,
        string? MediaType,
        string? PlayMethod,
        IReadOnlyList<string> TranscodeReasons,
        long PositionTicks,
        long? RuntimeTicks,
        bool IsPaused,
        string? RemoteEndPoint);

    private readonly ISessionManager? _sessions;

    public ActiveSessionsService(ISessionManager? sessions = null)
    {
        _sessions = sessions;
    }

    /// <summary>Live sessions as this viewer may see them (admins keep IPs).</summary>
    public IReadOnlyList<ActiveSessionDto> GetActive(bool viewerIsAdmin)
    {
        if (_sessions is null)
        {
            return [];
        }

        var facts = _sessions.Sessions.Select(FactOf).Where(fact => fact is not null).Cast<SessionFact>().ToList();
        return Fold(facts, viewerIsAdmin);
    }

    /// <summary>The redaction fold (pure): non-admins lose the remote endpoint.</summary>
    public static IReadOnlyList<ActiveSessionDto> Fold(IReadOnlyList<SessionFact> facts, bool viewerIsAdmin)
        => facts.Select(fact => new ActiveSessionDto(
            fact.UserId,
            fact.UserName,
            fact.DeviceName,
            fact.ClientName,
            fact.ItemId,
            fact.ItemName,
            fact.MediaType,
            fact.PlayMethod,
            fact.TranscodeReasons,
            fact.RuntimeTicks is { } runtime && runtime > 0
                ? (int)Math.Clamp(fact.PositionTicks * 100 / runtime, 0, 100)
                : null,
            fact.IsPaused,
            viewerIsAdmin ? fact.RemoteEndPoint : null)).ToList();

    private static SessionFact? FactOf(SessionInfo session)
    {
        var item = session.NowPlayingItem;
        if (item is null)
        {
            return null;
        }

        var detail = Analytics.TranscodeFold.Fold(session.TranscodingInfo);
        return new SessionFact(
            session.UserId.ToString("N"),
            session.UserName,
            session.DeviceName,
            null,
            item.Id.ToString("N"),
            item.Name,
            item.GetType().Name,
            session.PlayState?.PlayMethod?.ToString(),
            detail.Reasons ?? [],
            session.PlayState?.PositionTicks ?? 0,
            item.RunTimeTicks,
            session.PlayState?.IsPaused ?? false,
            session.RemoteEndPoint);
    }
}
