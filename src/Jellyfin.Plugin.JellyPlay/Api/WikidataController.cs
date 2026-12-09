using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Helpers;
using Jellyfin.Plugin.JellyPlay.Services.Ratings;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyPlay.Api;

/// <summary>
/// Wikidata detailed awards + chart ribbons (Wave 4.3): cached SPARQL
/// award claims for titles/persons and the RT Certified Fresh /
/// Letterboxd Top 250 ribbons.
/// </summary>
[ApiController]
[Authorize]
[Route(JellyPlayContract.RoutePrefix)]
public class WikidataController : JellyPlayControllerBase
{
    private readonly WikidataAwardsService _wikidata;
    private readonly AwardRibbonsService _ribbons;

    public WikidataController(WikidataAwardsService wikidata, AwardRibbonsService ribbons)
    {
        _wikidata = wikidata;
        _ribbons = ribbons;
    }

    /// <summary>Detailed awards for one movie/series (mediaType movie|tv + TMDB id).</summary>
    [HttpGet("wikidata/awards")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetTitleAwards(
        [FromQuery, Required] string mediaType, [FromQuery, Required] string tmdbId,
        CancellationToken cancellationToken)
    {
        var awards = await _wikidata.GetTitleAwardsAsync(mediaType, tmdbId, cancellationToken);
        return JellyPlayResponses.Camel(new { awards });
    }

    /// <summary>Detailed awards for one person (TMDB person id).</summary>
    [HttpGet("wikidata/person-awards")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetPersonAwards(
        [FromQuery, Required] string tmdbId, CancellationToken cancellationToken)
    {
        var awards = await _wikidata.GetPersonAwardsAsync(tmdbId, cancellationToken);
        return JellyPlayResponses.Camel(new { awards });
    }

    /// <summary>Chart ribbons for one title (RT Certified Fresh + Letterboxd rank).</summary>
    [HttpGet("wikidata/ribbons")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetRibbons(
        [FromQuery, Required] string mediaType, [FromQuery, Required] string tmdbId,
        [FromQuery] string? imdbId, CancellationToken cancellationToken)
    {
        var ribbons = await _ribbons.GetRibbonsAsync(mediaType, tmdbId, imdbId, cancellationToken);
        return JellyPlayResponses.Camel(new { ribbons });
    }
}
