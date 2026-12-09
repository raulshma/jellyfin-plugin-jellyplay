using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Helpers;
using Jellyfin.Plugin.JellyPlay.Services.Dtdd;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyPlay.Api;

/// <summary>
/// DoesTheDogDie content warnings (Wave 4.3): cached per-title verdicts,
/// the topic catalog for the tracked-triggers picker, and the budget
/// snapshot (admin).
/// </summary>
[ApiController]
[Authorize]
[Route(JellyPlayContract.RoutePrefix)]
public class DtddController : JellyPlayControllerBase
{
    private readonly DtddService _dtdd;

    public DtddController(DtddService dtdd)
    {
        _dtdd = dtdd;
    }

    /// <summary>Warnings for one title (mediaType movie|tv, tmdbId).</summary>
    [HttpGet("dtdd/warnings")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetWarnings(
        [FromQuery, Required] string mediaType, [FromQuery, Required] string tmdbId,
        CancellationToken cancellationToken)
    {
        var warnings = await _dtdd.GetWarningsAsync(mediaType, tmdbId, cancellationToken);
        return JellyPlayResponses.Camel(new { warnings });
    }

    /// <summary>The topic catalog (picker topics with category/group).</summary>
    [HttpGet("dtdd/catalog")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetCatalog(CancellationToken cancellationToken)
    {
        var topics = await _dtdd.GetCatalogAsync(cancellationToken);
        return JellyPlayResponses.Camel(new { topics });
    }

    /// <summary>Monthly budget snapshot (admin only).</summary>
    [HttpGet("dtdd/usage")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetUsage()
        => JellyPlayResponses.Camel(new { usage = _dtdd.GetUsage() });
}
