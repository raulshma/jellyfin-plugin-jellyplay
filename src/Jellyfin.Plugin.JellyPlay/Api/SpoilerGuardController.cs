using System;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Helpers;
using Jellyfin.Plugin.JellyPlay.Services.Spoiler;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyPlay.Api;

/// <summary>
/// Spoiler Guard state (Wave 3.1): the caller's protections, pending Seerr
/// pre-arms, and category overrides. The response-shaping middleware reads
/// the same store server-side; clients mirror it for surfaces the
/// middleware cannot reach (Seerr cards, offline rows).
/// </summary>
[ApiController]
[Authorize]
[Route(JellyPlayContract.RoutePrefix + "/spoiler")]
public class SpoilerGuardController : JellyPlayControllerBase
{
    private readonly SpoilerGuardService _guard;

    public SpoilerGuardController(SpoilerGuardService guard)
    {
        _guard = guard;
    }

    /// <summary>Every protection row for the caller (enabled and disabled).</summary>
    [HttpGet("guard")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetGuard()
        => JellyPlayResponses.Camel(new { guard = _guard.List(User.GetUserIdString()).Select(ToDto) });

    /// <summary>Protects one item (or re-enables it), consuming any matching pending pre-arm.</summary>
    [HttpPost("guard")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public IActionResult Protect([FromBody, Required] SpoilerGuardRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ItemId)
            || SpoilerGuardService.KindForItemType(request.Kind) is null)
        {
            return JellyPlayResponses.Error(StatusCodes.Status400BadRequest, "invalid-protection");
        }

        var row = _guard.Protect(
            User.GetUserIdString(),
            request.ItemId,
            request.Kind,
            request.TmdbId,
            request.TvdbId);
        if (request.Enabled == false)
        {
            _guard.SetEnabled(User.GetUserIdString(), request.ItemId, enabled: false);
            row = _guard.List(User.GetUserIdString()).First(candidate => candidate.ItemId == request.ItemId);
        }

        return JellyPlayResponses.Camel(new { entry = ToDto(row) });
    }

    /// <summary>Removes one protection outright.</summary>
    [HttpDelete("guard/{itemId}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public IActionResult Unprotect([FromRoute, Required] string itemId)
        => _guard.Unprotect(User.GetUserIdString(), itemId) ? NoContent() : NotFound();

    /// <summary>Every pending pre-arm for the caller, oldest first.</summary>
    [HttpGet("pending")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetPending()
        => JellyPlayResponses.Camel(new { pending = _guard.ListPending(User.GetUserIdString()).Select(ToPendingDto) });

    /// <summary>Records one Seerr-side pre-arm (500-per-user cap, oldest evicted).</summary>
    [HttpPost("pending")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public IActionResult AddPending([FromBody, Required] SpoilerPendingRequest request)
    {
        var recorded = _guard.AddPending(
            User.GetUserIdString(),
            request.MediaType,
            request.TmdbId,
            request.TvdbId,
            request.Title);
        return recorded
            ? JellyPlayResponses.Camel(new { pending = _guard.ListPending(User.GetUserIdString()).Select(ToPendingDto) })
            : JellyPlayResponses.Error(StatusCodes.Status400BadRequest, "missing-provider-id");
    }

    /// <summary>Drops one pending pre-arm by provider key ("tmdb:123").</summary>
    [HttpDelete("pending/{providerKey}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public IActionResult RemovePending([FromRoute, Required] string providerKey)
        => _guard.RemovePending(User.GetUserIdString(), providerKey) ? NoContent() : NotFound();

    /// <summary>The caller's category overrides (revealed and concealed) + advanced-mode flag.</summary>
    [HttpGet("overrides")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetOverrides()
        => JellyPlayResponses.Camel(new
        {
            overrides = _guard.ListOverrides(User.GetUserIdString()).Select(ToOverrideDto),
            advancedMode = _guard.AdvancedMode(User.GetUserIdString())
        });

    /// <summary>Reveals or conceals one category for the caller; unknown categories reject 400.</summary>
    [HttpPost("overrides")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public IActionResult SetOverride([FromBody, Required] SpoilerOverrideRequest request)
    {
        var userId = User.GetUserIdString();
        return _guard.SetOverride(userId, request.Category, request.Reveal)
            ? JellyPlayResponses.Camel(new
            {
                overrides = _guard.ListOverrides(userId).Select(ToOverrideDto),
                advancedMode = _guard.AdvancedMode(userId)
            })
            : JellyPlayResponses.Error(StatusCodes.Status400BadRequest, "unknown-category");
    }

    private static SpoilerGuardDto ToDto(SpoilerGuardRow row) => new(
        row.ItemId, row.Kind, row.TmdbId, row.TvdbId, row.Enabled, row.CreatedAt, row.UpdatedAt);

    private static SpoilerPendingDto ToPendingDto(SpoilerPendingRow row) => new(
        row.ProviderKey, row.MediaType, row.Title, row.CreatedAt);

    private static SpoilerOverrideDto ToOverrideDto(SpoilerOverrideRow row) => new(
        row.Category, row.Reveal, row.UpdatedAt);
}
