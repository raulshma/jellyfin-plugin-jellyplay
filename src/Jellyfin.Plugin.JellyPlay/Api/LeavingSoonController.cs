using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Helpers;
using Jellyfin.Plugin.JellyPlay.Services.LeavingSoon;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyPlay.Api;

/// <summary>
/// Leaving Soon (Wave 4.3): the dated-removal snapshot (soonest first,
/// with the total reclaimable size) and keep/postpone/mark/request-removal
/// actions against the governing provider.
/// </summary>
[ApiController]
[Authorize]
[Route(JellyPlayContract.RoutePrefix)]
public class LeavingSoonController : JellyPlayControllerBase
{
    private readonly LeavingSoonService _leavingSoon;

    public LeavingSoonController(LeavingSoonService leavingSoon)
    {
        _leavingSoon = leavingSoon;
    }

    /// <summary>The snapshot (soonest first) with the total reclaimable bytes.</summary>
    [HttpGet("leaving-soon")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetLeavingSoon()
        => JellyPlayResponses.Camel(new
        {
            entries = _leavingSoon.List(),
            totalReclaimableBytes = _leavingSoon.TotalReclaimableBytes()
        });

    /// <summary>Forces a snapshot refresh from both providers (returns the row count).</summary>
    [HttpPost("leaving-soon/refresh")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> Refresh(CancellationToken cancellationToken)
    {
        var count = await _leavingSoon.RefreshAsync(cancellationToken);
        return JellyPlayResponses.Camel(new { count });
    }

    /// <summary>Keep: removes the item from its removal collection / protects the candidate.</summary>
    [HttpPost("leaving-soon/keep")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Keep(
        [FromBody, Required] LeavingSoonActionRequest request, CancellationToken cancellationToken)
        => await _leavingSoon.KeepAsync(request.JellyfinItemId, cancellationToken) ? NoContent() : NotFound();

    /// <summary>Postpone the removal by days (null resets the Maintainerr timer).</summary>
    [HttpPost("leaving-soon/postpone")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Postpone(
        [FromBody, Required] LeavingSoonActionRequest request, CancellationToken cancellationToken)
    {
        if (request.Days is { } days && (days < 1 || days > 3650))
        {
            return JellyPlayResponses.Error(StatusCodes.Status400BadRequest, "invalid-postpone-days");
        }

        return await _leavingSoon.PostponeAsync(request.JellyfinItemId, request.Days, cancellationToken)
            ? NoContent()
            : NotFound();
    }

    /// <summary>Mark for removal (Maintainerr manual collection).</summary>
    [HttpPost("leaving-soon/mark")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Mark(
        [FromBody, Required] LeavingSoonActionRequest request, CancellationToken cancellationToken)
        => await _leavingSoon.MarkForRemovalAsync(request.JellyfinItemId, cancellationToken) ? NoContent() : NotFound();

    /// <summary>Request removal in Reclaimerr as the current user (trusted-proxy sign-in).</summary>
    [HttpPost("leaving-soon/request-removal")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RequestRemoval(
        [FromBody, Required] LeavingSoonActionRequest request, CancellationToken cancellationToken)
        => await _leavingSoon.RequestRemovalAsync(request.JellyfinItemId, request.Reason, cancellationToken)
            ? NoContent()
            : NotFound();
}
