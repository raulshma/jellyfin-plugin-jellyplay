using System.ComponentModel.DataAnnotations;
using Jellyfin.Plugin.JellyPlay.Helpers;
using Jellyfin.Plugin.JellyPlay.Services.CatchUp;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyPlay.Api;

/// <summary>
/// Catch Up triage deck (Wave 4.3): per-user deck-action recording + undo,
/// the caller's dismissed set for the sampler, and the admin Feed/Summary.
/// </summary>
[ApiController]
[Authorize]
[Route(JellyPlayContract.RoutePrefix)]
public class CatchUpController : JellyPlayControllerBase
{
    private readonly CatchUpService _catchUp;

    public CatchUpController(CatchUpService catchUp)
    {
        _catchUp = catchUp;
    }

    /// <summary>Records one deck action for the caller (watched | dismissed | watchlisted).</summary>
    [HttpPost("catchup")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public IActionResult Record([FromBody, Required] CatchUpRequest request)
        => _catchUp.Record(User.GetUserIdString(), request.ItemId, request.Action, request.ItemName)
            ? NoContent()
            : JellyPlayResponses.Error(StatusCodes.Status400BadRequest, "invalid-catchup-action");

    /// <summary>Undo: deletes the caller's newest deck action.</summary>
    [HttpPost("catchup/undo")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public IActionResult Undo()
        => _catchUp.Undo(User.GetUserIdString()) ? NoContent() : NotFound();

    /// <summary>The caller's dismissed item ids (deck exclusion set).</summary>
    [HttpGet("catchup/dismissed")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetDismissed()
        => JellyPlayResponses.Camel(new { itemIds = _catchUp.GetDismissedItemIds(User.GetUserIdString()) });

    /// <summary>The feed as this viewer may see it (admins: every user + filters; others: own rows).</summary>
    [HttpGet("catchup/feed")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetFeed(
        [FromQuery] string? userId, [FromQuery] string? action, [FromQuery] string? search,
        [FromQuery] long? since, [FromQuery] int limit = 50)
        => JellyPlayResponses.Camel(new
        {
            entries = _catchUp.GetFeed(User.GetUserIdString(), User.IsAdmin(), userId, action, search, since, limit)
        });

    /// <summary>Admin summary: per-user net totals + top-15 titles per action.</summary>
    [HttpGet("catchup/summary")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetSummary()
        => JellyPlayResponses.Camel(new { summary = _catchUp.GetSummary() });
}
