using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Helpers;
using Jellyfin.Plugin.JellyPlay.Services.Reviews;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyPlay.Api;

/// <summary>
/// AniList reviews + review translation (Wave 4.3): sanitized AniList
/// review payloads and LibreTranslate-backed English→target translation
/// (SQLite-cached, admin-configured endpoint).
/// </summary>
[ApiController]
[Authorize]
[Route(JellyPlayContract.RoutePrefix)]
public class ReviewsExtraController : JellyPlayControllerBase
{
    private readonly AniListReviewsService _aniList;
    private readonly TranslationService _translation;

    public ReviewsExtraController(AniListReviewsService aniList, TranslationService translation)
    {
        _aniList = aniList;
        _translation = translation;
    }

    /// <summary>Top-10 AniList reviews for one anime (AniList media id).</summary>
    [HttpGet("anilist/reviews")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAniListReviews(
        [FromQuery, Required] int anilistId, CancellationToken cancellationToken)
    {
        var reviews = await _aniList.GetReviewsAsync(anilistId, cancellationToken);
        return JellyPlayResponses.Camel(new { reviews });
    }

    /// <summary>Translates one review body (English → target) through the configured instance.</summary>
    [HttpPost("translation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Translate(
        [FromBody, Required] TranslationRequest request, CancellationToken cancellationToken)
    {
        if (!_translation.IsConfigured)
        {
            return JellyPlayResponses.Error(StatusCodes.Status400BadRequest, "translation-unconfigured");
        }

        var translated = await _translation.TranslateAsync(request.Text, request.Target, cancellationToken);
        return translated is null
            ? JellyPlayResponses.Error(StatusCodes.Status400BadRequest, "translation-failed")
            : JellyPlayResponses.Camel(new { result = new TranslationResultDto(translated, request.Target) });
    }

    /// <summary>Target language codes the configured instance accepts from English.</summary>
    [HttpGet("translation/languages")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetLanguages(CancellationToken cancellationToken)
    {
        var languages = await _translation.GetTargetsAsync(cancellationToken);
        return JellyPlayResponses.Camel(new { languages });
    }
}
