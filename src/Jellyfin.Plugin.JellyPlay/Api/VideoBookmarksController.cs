using System.ComponentModel.DataAnnotations;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Helpers;
using Jellyfin.Plugin.JellyPlay.Services.UserData;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyPlay.Api;

/// <summary>
/// Video playback bookmarks (Wave 3.3) — timestamped pins distinct from the
/// book-reader bookmarks (`jellyplay/bookmarks`, untouched). Reads resolve
/// exact item matches plus provider-id fallbacks; writes are owner-scoped.
/// </summary>
[ApiController]
[Authorize]
[Route(JellyPlayContract.RoutePrefix + "/video-bookmarks")]
public class VideoBookmarksController : JellyPlayControllerBase
{
    private readonly VideoBookmarkService _bookmarks;

    public VideoBookmarksController(VideoBookmarkService bookmarks)
    {
        _bookmarks = bookmarks;
    }

    /// <summary>
    /// With ?itemId= (plus optional provider/season/episode coordinates):
    /// the item's resolved bookmarks (exact + provider fallback). Without
    /// parameters: every bookmark the caller owns (management screen).
    /// </summary>
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetBookmarks(
        [FromQuery] string? itemId,
        [FromQuery] string? tmdbId,
        [FromQuery] string? tvdbId,
        [FromQuery] int? season,
        [FromQuery] int? episode)
    {
        var userId = User.GetUserIdString();
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return JellyPlayResponses.Camel(new
            {
                bookmarks = _bookmarks.ListAll(userId).Select(row => VideoBookmarkService.ToDto(row))
            });
        }

        var resolved = _bookmarks.ForItem(userId, itemId!, tmdbId, tvdbId, season, episode);
        return JellyPlayResponses.Camel(new { bookmarks = resolved.Select(VideoBookmarkService.ToDto) });
    }

    /// <summary>Creates or updates one bookmark (label ≤ 100 chars).</summary>
    [HttpPost]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public IActionResult Upsert([FromBody, Required] VideoBookmarkRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ItemId)
            || (request.Label?.Length ?? 0) > VideoBookmarkService.MaxLabelLength)
        {
            return JellyPlayResponses.Error(StatusCodes.Status400BadRequest, "invalid-video-bookmark");
        }

        var row = _bookmarks.Upsert(User.GetUserIdString(), request);
        return JellyPlayResponses.Camel(new { entry = VideoBookmarkService.ToDto(row) });
    }

    /// <summary>Deletes one bookmark.</summary>
    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public IActionResult Delete([FromRoute, Required] string id)
        => _bookmarks.Delete(User.GetUserIdString(), id) ? NoContent() : NotFound();

    /// <summary>Merges duplicates to the earliest-created primary.</summary>
    [HttpPost("merge")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult Merge([FromBody, Required] VideoBookmarkMergeRequest request)
    {
        var primary = _bookmarks.MergeDuplicates(User.GetUserIdString(), request.Ids);
        return primary is null
            ? NotFound()
            : JellyPlayResponses.Camel(new { entry = VideoBookmarkService.ToDto(primary) });
    }

    /// <summary>Batch time offset for selected bookmarks (or every bookmark of one item).</summary>
    [HttpPost("offset")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult Offset([FromBody, Required] VideoBookmarkOffsetRequest request)
    {
        var shifted = _bookmarks.Shift(User.GetUserIdString(), request.Ids, request.ItemId, request.DeltaTicks);
        return JellyPlayResponses.Camel(new { bookmarks = shifted.Select(row => VideoBookmarkService.ToDto(row)) });
    }

    /// <summary>Re-links one orphaned bookmark to its replacement item.</summary>
    [HttpPost("{id}/relink")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult Relink(
        [FromRoute, Required] string id,
        [FromBody, Required] VideoBookmarkRelinkRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ItemId))
        {
            return JellyPlayResponses.Error(StatusCodes.Status400BadRequest, "invalid-video-bookmark");
        }

        var row = _bookmarks.Relink(User.GetUserIdString(), id, request.ItemId, request.TmdbId, request.TvdbId);
        return row is null
            ? NotFound()
            : JellyPlayResponses.Camel(new { entry = VideoBookmarkService.ToDto(row) });
    }
}
