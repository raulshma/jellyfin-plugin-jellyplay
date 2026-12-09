using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Api;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Storage;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Services.Ratings;

/// <summary>
/// Wikidata detailed awards (Wave 4.3): SPARQL won/nominated claims for a
/// title (direct awards UNION person awards qualified "for work") or a
/// person (own claims with their works), cached in SQLite (30d hits /
/// 7d confirmed misses). The public SPARQL endpoint needs no key.
/// </summary>
public sealed class WikidataAwardsService
{
    private const string SparqlEndpoint = "https://query.wikidata.org/sparql";
    public static readonly TimeSpan HitTtl = TimeSpan.FromDays(30);
    public static readonly TimeSpan MissTtl = TimeSpan.FromDays(7);

    private readonly JellyPlayDatabase _db;
    private readonly Func<WikidataConfig> _config;
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? _sender;
    private readonly IHttpClientFactory? _httpFactory;
    private readonly ILogger<WikidataAwardsService> _logger;
    private readonly TimeProvider _clock;

    public WikidataAwardsService(
        JellyPlayDatabase db,
        Func<WikidataConfig> config,
        IHttpClientFactory? httpFactory = null,
        ILogger<WikidataAwardsService>? logger = null,
        TimeProvider? clock = null,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? sender = null)
    {
        _db = db;
        _config = config;
        _httpFactory = httpFactory;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<WikidataAwardsService>.Instance;
        _clock = clock ?? TimeProvider.System;
        _sender = sender;
    }

    private long NowMs() => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>Title awards (mediaType "movie"|"tv" + TMDB id).</summary>
    public Task<WikidataAwardsDto> GetTitleAwardsAsync(string mediaType, string tmdbId, CancellationToken cancellationToken)
    {
        var kind = string.Equals(mediaType, "tv", StringComparison.OrdinalIgnoreCase) ? "tv" : "movie";
        return GetCachedAsync(kind + ":" + tmdbId, isPerson: false,
            () => BuildTitleQuery(kind, tmdbId), cancellationToken);
    }

    /// <summary>Person awards (TMDB person id).</summary>
    public Task<WikidataAwardsDto> GetPersonAwardsAsync(string tmdbId, CancellationToken cancellationToken)
        => GetCachedAsync("person:" + tmdbId, isPerson: true,
            () => BuildPersonQuery(tmdbId), cancellationToken);

    private async Task<WikidataAwardsDto> GetCachedAsync(
        string cacheKey, bool isPerson, Func<string> buildQuery, CancellationToken cancellationToken)
    {
        var cached = _db.GetWikidataAwards(cacheKey);
        if (cached is not null && IsFresh(cached, NowMs()))
        {
            return new WikidataAwardsDto(cacheKey, cached.Found, ParsePayload(cached.PayloadJson));
        }

        var awards = await FetchAsync(buildQuery(), isPerson, cancellationToken);
        if (awards is null)
        {
            return cached is not null
                ? new WikidataAwardsDto(cacheKey, cached.Found, ParsePayload(cached.PayloadJson))
                : new WikidataAwardsDto(cacheKey, false, []);
        }

        _db.UpsertWikidataAwards(new WikidataAwardsCacheRow(
            cacheKey, awards.Count > 0, JsonSerializer.Serialize(awards), NowMs()));
        return new WikidataAwardsDto(cacheKey, awards.Count > 0, awards);
    }

    public static bool IsFresh(WikidataAwardsCacheRow row, long nowMs)
    {
        var ageMs = nowMs - row.FetchedAt;
        return ageMs < (row.Found ? HitTtl : MissTtl).TotalMilliseconds;
    }

    private async Task<IReadOnlyList<WikidataAwardDto>?> FetchAsync(
        string query, bool isPerson, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get, SparqlEndpoint + "?query=" + Uri.EscapeDataString(query) + "&format=json");
            request.Headers.TryAddWithoutValidation("Accept", "application/sparql-results+json");
            request.Headers.TryAddWithoutValidation("User-Agent", "JellyPlay/1.0 (Jellyfin companion plugin)");
            HttpResponseMessage response;
            if (_sender is not null)
            {
                response = await _sender(request, cancellationToken);
            }
            else if (_httpFactory is not null)
            {
                var client = _httpFactory.CreateClient("JellyPlayHttpClient");
                client.Timeout = TimeSpan.FromSeconds(20);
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
                return ParseResults(doc, isPerson);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "JellyPlay Wikidata awards fetch failed open");
            return null;
        }
    }

    // ── SPARQL builders (JE-parity shapes) ────────────────────────────────

    internal static string BuildTitleQuery(string mediaType, string tmdbId)
    {
        var prop = mediaType == "tv" ? "P4983" : "P4947";
        var escaped = EscapeSparqlString(tmdbId);
        return $@"
SELECT ?award ?awardLabel ?result ?year ?personLabel WHERE {{
  {{
    ?film wdt:{prop} ""{escaped}"" .
    ?film p:P166 ?st1 . ?st1 ps:P166 ?award .
    OPTIONAL {{ ?st1 pq:P585 ?d1 . BIND(YEAR(?d1) AS ?year) }}
    BIND(""Won"" AS ?result)
  }}
  UNION
  {{
    ?film wdt:{prop} ""{escaped}"" .
    ?film p:P1411 ?st2 . ?st2 ps:P1411 ?award .
    OPTIONAL {{ ?st2 pq:P585 ?d2 . BIND(YEAR(?d2) AS ?year) }}
    BIND(""Nominated"" AS ?result)
  }}
  UNION
  {{
    ?film wdt:{prop} ""{escaped}"" .
    ?person p:P166 ?st3 . ?st3 ps:P166 ?award ; pq:P1686 ?film .
    OPTIONAL {{ ?st3 pq:P585 ?d3 . BIND(YEAR(?d3) AS ?year) }}
    BIND(""Won"" AS ?result)
  }}
  UNION
  {{
    ?film wdt:{prop} ""{escaped}"" .
    ?person p:P1411 ?st4 . ?st4 ps:P1411 ?award ; pq:P1686 ?film .
    OPTIONAL {{ ?st4 pq:P585 ?d4 . BIND(YEAR(?d4) AS ?year) }}
    BIND(""Nominated"" AS ?result)
  }}
  SERVICE wikibase:label {{ bd:serviceParam wikibase:language ""en,mul"". }}
}}";
    }

    internal static string BuildPersonQuery(string tmdbId)
    {
        var escaped = EscapeSparqlString(tmdbId);
        return $@"
SELECT ?award ?awardLabel ?result ?year ?workLabel WHERE {{
  {{
    ?person wdt:P4985 ""{escaped}"" .
    ?person p:P166 ?st1 . ?st1 ps:P166 ?award .
    OPTIONAL {{ ?st1 pq:P585 ?d1 . BIND(YEAR(?d1) AS ?year) }}
    OPTIONAL {{ ?st1 pq:P1686 ?work . }}
    BIND(""Won"" AS ?result)
  }}
  UNION
  {{
    ?person wdt:P4985 ""{escaped}"" .
    ?person p:P1411 ?st2 . ?st2 ps:P1411 ?award .
    OPTIONAL {{ ?st2 pq:P585 ?d2 . BIND(YEAR(?d2) AS ?year) }}
    OPTIONAL {{ ?st2 pq:P1686 ?work . }}
    BIND(""Nominated"" AS ?result)
  }}
  SERVICE wikibase:label {{ bd:serviceParam wikibase:language ""en,mul"". }}
}}";
    }

    internal static string EscapeSparqlString(string value)
        => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    // ── Parsing ───────────────────────────────────────────────────────────

    /// <summary>
    /// Groups SPARQL bindings into one entry per (award, result, year):
    /// title lookups collect personLabel recipients; person lookups collect
    /// workLabel works.
    /// </summary>
    public static IReadOnlyList<WikidataAwardDto> ParseResults(JsonDocument doc, bool isPerson)
    {
        var groups = new Dictionary<(string Name, string Result, int? Year), (HashSet<string> People, HashSet<string> Works)>();
        if (!doc.RootElement.TryGetProperty("results", out var results)
            || !results.TryGetProperty("bindings", out var bindings)
            || bindings.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        string? Label(JsonElement row, string name)
            => row.TryGetProperty(name, out var el) && el.TryGetProperty("value", out var v) ? v.GetString() : null;

        foreach (var row in bindings.EnumerateArray())
        {
            var award = Label(row, "awardLabel");
            if (string.IsNullOrWhiteSpace(award))
            {
                continue;
            }

            var result = Label(row, "result") ?? "Won";
            var yearText = Label(row, "year");
            int? year = int.TryParse(yearText, out var parsedYear) ? parsedYear : null;
            var key = (award!, result, year);
            if (!groups.TryGetValue(key, out var bucket))
            {
                bucket = (new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
                groups[key] = bucket;
            }

            var detail = Label(row, isPerson ? "workLabel" : "personLabel");
            if (!string.IsNullOrWhiteSpace(detail))
            {
                (isPerson ? bucket.Works : bucket.People).Add(detail!);
            }
        }

        return groups
            .Select(pair => new WikidataAwardDto(
                pair.Key.Name,
                pair.Key.Result,
                pair.Key.Year,
                pair.Value.People.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList(),
                pair.Value.Works.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList()))
            .OrderByDescending(award => award.Year ?? int.MinValue)
            .ThenBy(award => award.Award, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static IReadOnlyList<WikidataAwardDto> ParsePayload(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<WikidataAwardDto>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
