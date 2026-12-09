using System.ComponentModel.DataAnnotations;
using Jellyfin.Plugin.JellyPlay.Helpers;
using Jellyfin.Plugin.JellyPlay.Services.Social;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyPlay.Api;

/// <summary>
/// Household reviews + activity feed (Wave 3.4): per-item reviews with the
/// visible household average, the caller's review write/delete, admin
/// delete, and the viewer-filtered activity feed.
/// </summary>
[ApiController]
[Authorize]
[Route(JellyPlayContract.RoutePrefix)]
public class SocialController : JellyPlayControllerBase
{
    private readonly SocialService _social;

    public SocialController(SocialService social)
    {
        _social = social;
    }

    /// <summary>Visible reviews for one item + the household average (/10 scale, null when unrated).</summary>
    [HttpGet("reviews")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetReviews([FromQuery, Required] string itemId)
    {
        var (reviews, average) = _social.GetReviewsForItem(itemId, User.GetUserIdString(), User.IsAdmin());
        return JellyPlayResponses.Camel(new { reviews, householdAverage = average });
    }

    /// <summary>Upserts the caller's review for one item (rating 1.0–5.0 by 0.5 and/or body ≤ 2,000 chars).</summary>
    [HttpPost("reviews")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public IActionResult UpsertReview([FromBody, Required] UserReviewRequest request)
    {
        var row = _social.UpsertReview(User.GetUserIdString(), request.ItemId, request.Rating, request.Body);
        return row is null
            ? JellyPlayResponses.Error(StatusCodes.Status400BadRequest, "invalid-review")
            : JellyPlayResponses.Camel(new { entry = _social.ToDto(row, User.GetUserIdString()) });
    }

    /// <summary>Deletes the caller's own review.</summary>
    [HttpDelete("reviews/{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public IActionResult DeleteReview([FromRoute, Required] string id)
        => _social.DeleteReview(User.GetUserIdString(), id) ? NoContent() : NotFound();

    /// <summary>Admin delete: removes any author's review.</summary>
    [HttpDelete("reviews/admin/{id}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public IActionResult AdminDeleteReview([FromRoute, Required] string id)
        => _social.AdminDeleteReview(id) ? NoContent() : NotFound();

    /// <summary>The household activity feed as this viewer may see it (?limit= capped 200, ?since= unix-ms floor).</summary>
    [HttpGet("activity")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetActivity([FromQuery] long? since, [FromQuery] int limit = 50)
    {
        var entries = _social.GetActivityForViewer(User.GetUserIdString(), User.IsAdmin(), since, limit);
        return JellyPlayResponses.Camel(new { activity = entries });
    }
}
