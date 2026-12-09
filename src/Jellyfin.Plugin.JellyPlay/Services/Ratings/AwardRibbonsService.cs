using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Api;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Services.Ratings;

/// <summary>
/// Chart ribbons (Wave 4.3): RT Certified Fresh (MDBList tomatoes entry's
/// certified flag, cache-only like JE's poster reads) and Letterboxd
/// Top 250 rank (ranked MDBList list snapshot). Both degrade to absent
/// ribbons — never wrong ones — when their source is unconfigured/cold.
/// </summary>
public sealed class AwardRibbonsService
{
    private readonly MdbListService? _mdblist;
    private readonly Func<WikidataConfig> _config;
    private readonly Func<string, Task<RatingsResult?>> _ratingsProbe;
    private readonly Func<string, Task<System.Collections.Generic.IReadOnlyDictionary<string, int>?>> _listProbe;

    public AwardRibbonsService(
        Func<WikidataConfig> config,
        MdbListService? mdblist = null,
        Func<string, Task<RatingsResult?>>? ratingsProbe = null,
        Func<string, Task<System.Collections.Generic.IReadOnlyDictionary<string, int>?>>? listProbe = null,
        ILogger<AwardRibbonsService>? logger = null)
    {
        _config = config;
        _mdblist = mdblist;
        _ratingsProbe = ratingsProbe ?? (imdbId => mdblist is null
            ? Task.FromResult<RatingsResult?>(null)
            : mdblist.GetCachedRatings(imdbId));
        _listProbe = listProbe ?? (listId => mdblist is null
            ? Task.FromResult<System.Collections.Generic.IReadOnlyDictionary<string, int>?>(null)
            : mdblist.GetListRanksAsync(listId));
        _ = logger; // kept for the service-shape convention; ribbon reads are silent by design
    }

    /// <summary>Ribbons for one title (mediaType movie|tv, TMDB id, optional IMDb id for the RT leg).</summary>
    public async Task<AwardRibbonsDto> GetRibbonsAsync(
        string mediaType, string tmdbId, string? imdbId, CancellationToken cancellationToken)
    {
        var kind = string.Equals(mediaType, "tv", StringComparison.OrdinalIgnoreCase) ? "tv" : "movie";

        var certifiedFresh = false;
        if (!string.IsNullOrEmpty(imdbId))
        {
            var ratings = await _ratingsProbe(imdbId!);
            if (ratings is not null)
            {
                foreach (var rating in ratings.Ratings)
                {
                    var source = (rating.Source ?? string.Empty).Trim().ToLowerInvariant();
                    if (rating.Certified && source is "tomatoes" or "rottentomatoes" or "rtcritics" or "rt")
                    {
                        certifiedFresh = true;
                        break;
                    }
                }
            }
        }

        int? letterboxdRank = null;
        var config = _config();
        if (!string.IsNullOrEmpty(config.LetterboxdListId) && !string.IsNullOrEmpty(tmdbId))
        {
            var ranks = await _listProbe(config.LetterboxdListId);
            if (ranks is not null && ranks.TryGetValue(kind + ":" + tmdbId, out var rank))
            {
                letterboxdRank = rank;
            }
        }

        return new AwardRibbonsDto(certifiedFresh, letterboxdRank);
    }

    /// <summary>Whether RT Certified Fresh holds for one ratings payload (pure fold).</summary>
    public static bool IsCertifiedFresh(System.Collections.Generic.IReadOnlyList<RatingEntry> ratings)
    {
        foreach (var rating in ratings)
        {
            var source = (rating.Source ?? string.Empty).Trim().ToLowerInvariant();
            if (rating.Certified && source is "tomatoes" or "rottentomatoes" or "rtcritics" or "rt")
            {
                return true;
            }
        }

        return false;
    }
}
