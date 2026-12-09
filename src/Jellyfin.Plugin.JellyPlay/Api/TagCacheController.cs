using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Helpers;
using Jellyfin.Plugin.JellyPlay.Services.Tags;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyPlay.Api;

/// <summary>
/// Extended media tags (Wave 4.1): the incremental tag-cache feed
/// (<c>GET tag-cache/{userId}?since=&amp;filterRevision=&amp;knownStrip=&amp;facets=1</c>),
/// on-demand single-item entries (person items included), and the admin
/// per-item look overrides (≤500 server-wide keys).
/// </summary>
[ApiController]
[Authorize]
[Route(JellyPlayContract.RoutePrefix)]
public class TagCacheController : JellyPlayControllerBase
{
    private readonly TagCacheService _tags;

    public TagCacheController(TagCacheService tags)
    {
        _tags = tags;
    }

    /// <summary>This viewer's delta page (full snapshot when since=0 or the filter revision moved).</summary>
    [HttpGet("tag-cache/{userId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public IActionResult GetTagCache(
        [FromRoute, Required] string userId,
        [FromQuery] long since = 0,
        [FromQuery] string? filterRevision = null,
        [FromQuery] string? knownStrip = null,
        [FromQuery] bool facets = false,
        [FromQuery] int limit = 5000)
    {
        var callerId = User.GetUserIdString();
        if (!string.Equals(userId, callerId, System.StringComparison.OrdinalIgnoreCase) && !User.IsAdmin())
        {
            return JellyPlayResponses.Error(StatusCodes.Status403Forbidden, "tag-cache-user-mismatch");
        }

        var viewerId = User.IsAdmin() && !string.Equals(userId, callerId, System.StringComparison.OrdinalIgnoreCase)
            ? userId
            : callerId;
        var (entries, revision, stripDigest, full, head) = _tags.GetForViewer(viewerId, since, filterRevision, limit);
        return JellyPlayResponses.Camel(new
        {
            entries,
            filterRevision = revision,
            stripDigest,
            knownStripMatches = knownStrip is not null && string.Equals(knownStrip, stripDigest, System.StringComparison.Ordinal),
            full,
            headRevision = head,
            facets = facets ? _tags.Facets() : null
        });
    }

    /// <summary>One item's entry, built on demand when uncached (404 when the item is unknown).</summary>
    [HttpGet("tag-cache/item/{itemId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetTagCacheItem(
        [FromRoute, Required] string itemId, CancellationToken cancellationToken)
    {
        var entry = await _tags.GetOrBuildAsync(itemId, cancellationToken);
        return entry is null ? NotFound() : JellyPlayResponses.Camel(new { entry });
    }

    /// <summary>Every admin look override (admin only).</summary>
    [HttpGet("tag-cache/look-overrides")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetLookOverrides()
        => JellyPlayResponses.Camel(new { overrides = _tags.ListLookOverrides() });

    /// <summary>Sets one admin look override (item|series scope, ≤500 keys server-wide).</summary>
    [HttpPut("tag-cache/look-overrides")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public IActionResult PutLookOverride([FromBody, Required] TagLookOverrideRequest request)
    {
        var row = _tags.UpsertLookOverride(request.ItemId, request.Scope, request.LookJson, User.GetUserIdString());
        return row is null
            ? JellyPlayResponses.Error(StatusCodes.Status400BadRequest, "invalid-look-override")
            : JellyPlayResponses.Camel(new { entry = row });
    }

    /// <summary>Deletes one admin look override (?scope=item|series).</summary>
    [HttpDelete("tag-cache/look-overrides/{itemId}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public IActionResult DeleteLookOverride(
        [FromRoute, Required] string itemId, [FromQuery] string scope = "item")
        => _tags.DeleteLookOverride(itemId, scope) ? NoContent() : NotFound();

    /// <summary>On-demand full rebuild (admin only); answers with the built entry count.</summary>
    [HttpPost("tag-cache/rebuild")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> Rebuild(CancellationToken cancellationToken)
    {
        var built = await _tags.BuildAllAsync(cancellationToken);
        return JellyPlayResponses.Camel(new { built });
    }
}
