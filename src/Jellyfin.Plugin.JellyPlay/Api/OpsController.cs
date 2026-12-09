using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Helpers;
using Jellyfin.Plugin.JellyPlay.Services.Ops;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyPlay.Api;

/// <summary>
/// Server ops (Wave 4.4): branding read/write, active-streams widget data,
/// cache-invalidation epoch, Admin What's New, and usage counters.
/// </summary>
[ApiController]
[Authorize]
[Route(JellyPlayContract.RoutePrefix)]
public class OpsController : JellyPlayControllerBase
{
    private readonly BrandingService _branding;
    private readonly CacheInvalidationService _cacheInvalidation;
    private readonly ActiveSessionsService _sessions;
    private readonly UsageEventCounterService _usage;

    public OpsController(
        BrandingService branding,
        CacheInvalidationService cacheInvalidation,
        ActiveSessionsService sessions,
        UsageEventCounterService usage)
    {
        _branding = branding;
        _cacheInvalidation = cacheInvalidation;
        _sessions = sessions;
        _usage = usage;
    }

    /// <summary>Branding as clients see it (authenticated).</summary>
    [HttpGet("branding")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetBranding()
        => JellyPlayResponses.Camel(new { branding = _branding.Get() });

    /// <summary>Branding for the pre-session login screen (anonymous, like maintenance public).</summary>
    [HttpGet("branding/public")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetPublicBranding()
        => JellyPlayResponses.Camel(new { branding = _branding.Get() });

    /// <summary>Saves the branding singleton (admin).</summary>
    [HttpPut("branding")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult SetBranding([FromBody, Required] BrandingRequest request)
    {
        var saved = _branding.Set(
            request.Enabled, request.LogoUrl, request.SplashUrl, request.BannerUrl, request.ServerName);
        return JellyPlayResponses.Camel(new { branding = saved });
    }

    /// <summary>Live sessions for the header widget (non-admins get redacted endpoints).</summary>
    [HttpGet("sessions/active")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetActiveSessions()
        => JellyPlayResponses.Camel(new { sessions = _sessions.GetActive(User.IsAdmin()) });

    /// <summary>The current cache-invalidation epoch (clients compare at connect).</summary>
    [HttpGet("cache/epoch")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetCacheEpoch()
        => JellyPlayResponses.Camel(new { epoch = _cacheInvalidation.CurrentEpoch() });

    /// <summary>Bumps the epoch and broadcasts `cache-invalidated` to every client (admin).</summary>
    [HttpPost("admin/cache/invalidate")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult InvalidateCache()
        => JellyPlayResponses.Camel(new { epoch = _cacheInvalidation.Invalidate() });

    /// <summary>Admin What's New: per-setting jump entries (admin).</summary>
    [HttpGet("admin/whatsnew")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetWhatsNew()
        => JellyPlayResponses.Camel(new { entries = WhatsNewService.Entries });

    /// <summary>Usage-statistics preview: counters + the exact payload that would be sent (admin).</summary>
    [HttpGet("admin/usage/preview")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetUsagePreview()
        => JellyPlayResponses.Camel(new { preview = _usage.Preview() });

    /// <summary>Sends the preview payload to the configured endpoint now (admin; false when unconfigured).</summary>
    [HttpPost("admin/usage/send")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> SendUsage(CancellationToken cancellationToken)
    {
        var sent = await _usage.SendAsync(cancellationToken);
        return JellyPlayResponses.Camel(new { sent });
    }

    /// <summary>Records one opt-in usage event (no-op while usage stats are disabled).</summary>
    [HttpPost("usage/event")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public IActionResult RecordUsage([FromBody, Required] UsageEventRequest request)
    {
        _usage.Record(request.Name);
        return NoContent();
    }
}
