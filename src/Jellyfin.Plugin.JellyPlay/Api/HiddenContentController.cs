using System.ComponentModel.DataAnnotations;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Helpers;
using Jellyfin.Plugin.JellyPlay.Services.Hidden;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyPlay.Api;

/// <summary>
/// Hidden Content state (Wave 3.2): the caller's global/scoped suppressions,
/// plus the admin cross-user faces (list/hide/unhide/clear for another
/// account). The response middleware reads the same store server-side.
/// </summary>
[ApiController]
[Authorize]
[Route(JellyPlayContract.RoutePrefix + "/hidden")]
public class HiddenContentController : JellyPlayControllerBase
{
    private readonly HiddenContentService _hidden;

    public HiddenContentController(HiddenContentService hidden)
    {
        _hidden = hidden;
    }

    /// <summary>Every hidden row for the caller, optionally narrowed with ?scope=.</summary>
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetMine([FromQuery] string? scope)
        => JellyPlayResponses.Camel(new { hidden = _hidden.List(User.GetUserIdString(), scope).Select(ToDto) });

    /// <summary>Records one suppression for the caller.</summary>
    [HttpPost]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public IActionResult Hide([FromBody, Required] HiddenContentRequest request)
        => HideFor(User.GetUserIdString(), request);

    /// <summary>Lifts one suppression for the caller (all scopes, or ?scope= one).</summary>
    [HttpDelete("{itemId}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public IActionResult Unhide([FromRoute, Required] string itemId, [FromQuery] string? scope)
        => _hidden.Unhide(User.GetUserIdString(), itemId, scope) > 0 ? NoContent() : NotFound();

    /// <summary>Clears the caller's suppressions (one scope, or everything when scope is absent).</summary>
    [HttpPost("clear")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult Clear([FromBody] HiddenClearRequest request)
        => JellyPlayResponses.Camel(new { cleared = _hidden.Clear(User.GetUserIdString(), request?.Scope) });

    /// <summary>Admin cross-user list: another account's hidden rows (read).</summary>
    [HttpGet("admin/{userId}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetAdminList([FromRoute, Required] string userId, [FromQuery] string? scope)
        => JellyPlayResponses.Camel(new { hidden = _hidden.List(userId, scope).Select(ToDto) });

    /// <summary>Admin cross-user hide: records a suppression for another account.</summary>
    [HttpPost("admin/{userId}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public IActionResult HideAdmin([FromRoute, Required] string userId, [FromBody, Required] HiddenContentRequest request)
        => HideFor(userId, request);

    /// <summary>Admin cross-user unhide: lifts one suppression for another account.</summary>
    [HttpDelete("admin/{userId}/{itemId}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public IActionResult UnhideAdmin(
        [FromRoute, Required] string userId,
        [FromRoute, Required] string itemId,
        [FromQuery] string? scope)
        => _hidden.Unhide(userId, itemId, scope) > 0 ? NoContent() : NotFound();

    /// <summary>Admin cross-user clear: empties another account's list (optionally one scope).</summary>
    [HttpPost("admin/{userId}/clear")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult ClearAdmin([FromRoute, Required] string userId, [FromBody] HiddenClearRequest request)
        => JellyPlayResponses.Camel(new { cleared = _hidden.Clear(userId, request?.Scope) });

    private IActionResult HideFor(string userId, HiddenContentRequest request)
    {
        var row = _hidden.Hide(userId, request.ItemId, request.TargetType, request.Scope, request.SeriesId);
        return row is null
            ? JellyPlayResponses.Error(StatusCodes.Status400BadRequest, "invalid-hidden-entry")
            : JellyPlayResponses.Camel(new { entry = ToDto(row) });
    }

    private static HiddenContentDto ToDto(HiddenContentRow row) => new(
        row.ItemId, row.TargetType, row.Scope, row.SeriesId, row.CreatedAt);
}
