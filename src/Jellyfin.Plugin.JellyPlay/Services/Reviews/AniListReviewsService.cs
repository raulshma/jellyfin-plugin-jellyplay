using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Api;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Services.Reviews;

/// <summary>
/// AniList reviews (Wave 4.3): top-10 helpful reviews for an anime via the
/// public GraphQL endpoint, sanitized server-side (HTML/markdown stripped,
/// spoiler blocks masked) and cached in memory (7d found / 1d miss).
/// </summary>
public sealed class AniListReviewsService
{
    private const string Endpoint = "https://graphql.anilist.co";
    private const int MaxReviews = 10;
    private static readonly TimeSpan FoundTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan MissTtl = TimeSpan.FromDays(1);

    private static readonly Regex MarkdownImage = new(@"!\[[^\]]*\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex MarkdownLink = new(@"\[([^\]]+)\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex HtmlTag = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex SpoilerBlock = new(@"~!.*?!~", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex WhitespaceRun = new(@"\s+", RegexOptions.Compiled);

    private readonly Func<ReviewsExtraConfig> _config;
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? _sender;
    private readonly IHttpClientFactory? _httpFactory;
    private readonly ILogger<AniListReviewsService> _logger;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<int, (DateTimeOffset Expires, AniListReviewsDto Result)> _cache = new();

    public AniListReviewsService(
        Func<ReviewsExtraConfig> config,
        IHttpClientFactory? httpFactory = null,
        ILogger<AniListReviewsService>? logger = null,
        TimeProvider? clock = null,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? sender = null)
    {
        _config = config;
        _httpFactory = httpFactory;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<AniListReviewsService>.Instance;
        _clock = clock ?? TimeProvider.System;
        _sender = sender;
    }

    /// <summary>Top reviews for one AniList media id (empty result on any failure — silent absence).</summary>
    public async Task<AniListReviewsDto> GetReviewsAsync(int anilistId, CancellationToken cancellationToken)
    {
        if (anilistId <= 0 || !_config().AniListEnabled)
        {
            return Empty;
        }

        if (_cache.TryGetValue(anilistId, out var cached) && cached.Expires > _clock.GetUtcNow())
        {
            return cached.Result;
        }

        var query = "query($v:Int){Media(id:$v,type:ANIME){siteUrl " +
            $"reviews(sort:RATING_DESC,perPage:{MaxReviews}){{nodes{{id summary score rating ratingAmount createdAt siteUrl user{{name siteUrl}} body(asHtml:false)}}}}}}}}";
        var payload = JsonSerializer.Serialize(new { query, variables = new { v = anilistId } });
        var result = await PostGraphQlAsync(payload, cancellationToken);
        if (result is null)
        {
            return Empty;
        }

        var ttl = result.Reviews.Count > 0 ? FoundTtl : MissTtl;
        _cache[anilistId] = (_clock.GetUtcNow() + ttl, result);
        return result;
    }

    private static readonly AniListReviewsDto Empty = new(null, []);

    private async Task<AniListReviewsDto?> PostGraphQlAsync(string payload, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json")
            };
            HttpResponseMessage response;
            if (_sender is not null)
            {
                response = await _sender(request, cancellationToken);
            }
            else if (_httpFactory is not null)
            {
                var client = _httpFactory.CreateClient("JellyPlayHttpClient");
                client.Timeout = TimeSpan.FromSeconds(15);
                response = await client.SendAsync(request, cancellationToken);
            }
            else
            {
                return null;
            }

            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(body);
                return Parse(doc.RootElement);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "JellyPlay AniList reviews fetch failed open");
            return null;
        }
    }

    /// <summary>Parses one GraphQL response into the sanitized DTO (pure).</summary>
    public static AniListReviewsDto Parse(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data) || !data.TryGetProperty("Media", out var media)
            || media.ValueKind != JsonValueKind.Object)
        {
            return Empty;
        }

        var siteUrl = Str(media, "siteUrl");
        if (!media.TryGetProperty("reviews", out var reviews)
            || !reviews.TryGetProperty("nodes", out var nodes)
            || nodes.ValueKind != JsonValueKind.Array)
        {
            return new AniListReviewsDto(siteUrl, []);
        }

        var list = new List<AniListReviewDto>();
        foreach (var node in nodes.EnumerateArray())
        {
            var userName = null as string;
            var userUrl = null as string;
            if (node.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object)
            {
                userName = Str(user, "name");
                userUrl = Str(user, "siteUrl");
            }

            list.Add(new AniListReviewDto(
                userName,
                userUrl,
                Str(node, "summary"),
                SanitizeBody(Str(node, "body") ?? string.Empty),
                node.TryGetProperty("score", out var score) && score.TryGetInt32(out var scoreValue) ? scoreValue : null,
                node.TryGetProperty("rating", out var rating) && rating.TryGetInt32(out var ratingValue) ? ratingValue : 0,
                node.TryGetProperty("ratingAmount", out var amount) && amount.TryGetInt32(out var amountValue) ? amountValue : 0,
                Str(node, "createdAt"),
                Str(node, "siteUrl")));
        }

        return new AniListReviewsDto(siteUrl, list);
    }

    /// <summary>
    /// Review-body sanitizer (pure): spoiler blocks masked first, markdown
    /// images dropped, links reduced to their text, HTML tags stripped,
    /// whitespace collapsed.
    /// </summary>
    public static string SanitizeBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return string.Empty;
        }

        var text = SpoilerBlock.Replace(body, "[spoiler hidden]");
        text = MarkdownImage.Replace(text, string.Empty);
        text = MarkdownLink.Replace(text, "$1");
        text = HtmlTag.Replace(text, " ");
        return WhitespaceRun.Replace(text, " ").Trim();
    }

    private static string? Str(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
