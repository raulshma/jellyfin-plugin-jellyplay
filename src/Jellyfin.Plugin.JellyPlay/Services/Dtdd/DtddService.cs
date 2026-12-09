using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Api;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Storage;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Services.Dtdd;

/// <summary>
/// DoesTheDogDie proxy + cache (Wave 4.3): per-title warning lookups cached
/// in SQLite (30d found / 14d confirmed-miss / 1h unconfirmed-retry) behind
/// the monthly-budget guard (rate-limit headers tracked; the configured
/// reserve stops new lookups). The 30-day topic catalog backs the client's
/// tracked-triggers picker.
/// </summary>
public sealed class DtddService
{
    private const string ApiBase = "https://www.doesthedogdie.com/api/v3";

    /// <summary>Freshness windows (unix-ms spans).</summary>
    public static readonly TimeSpan PositiveTtl = TimeSpan.FromDays(30);
    public static readonly TimeSpan NegativeTtl = TimeSpan.FromDays(14);
    public static readonly TimeSpan RetryTtl = TimeSpan.FromHours(1);
    public static readonly TimeSpan CatalogTtl = TimeSpan.FromDays(30);

    private readonly JellyPlayDatabase _db;
    private readonly Func<DtddConfig> _config;
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? _sender;
    private readonly IHttpClientFactory? _httpFactory;
    private readonly ILogger<DtddService> _logger;
    private readonly TimeProvider _clock;
    private readonly object _budgetLock = new();
    private int _remainingMonth = int.MaxValue;
    private int? _limitMonth;
    private long _pausedUntilMs;

    public DtddService(
        JellyPlayDatabase db,
        Func<DtddConfig> config,
        IHttpClientFactory? httpFactory = null,
        ILogger<DtddService>? logger = null,
        TimeProvider? clock = null,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? sender = null)
    {
        _db = db;
        _config = config;
        _httpFactory = httpFactory;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<DtddService>.Instance;
        _clock = clock ?? TimeProvider.System;
        _sender = sender;
    }

    private long NowMs() => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>Warnings for one title (cache-first; fetch only when stale and budget allows).</summary>
    public async Task<DtddWarningsDto> GetWarningsAsync(string mediaType, string tmdbId, CancellationToken cancellationToken)
    {
        var kind = NormalizeMediaType(mediaType);
        var cached = _db.GetDtddCache(kind, tmdbId);
        if (cached is not null && IsFresh(cached, NowMs()))
        {
            return ToDto(cached);
        }

        var fetched = await FetchTitleAsync(kind, tmdbId, cancellationToken);
        if (fetched is not null)
        {
            _db.UpsertDtddCache(fetched);
            return ToDto(fetched);
        }

        // Fetch failed / budget paused: serve the stale row when we have one,
        // else an unconfirmed empty (retry in an hour without caching poison).
        return cached is not null
            ? ToDto(cached)
            : new DtddWarningsDto(kind, tmdbId, false, false, null, []);
    }

    /// <summary>Topic catalog for the picker (30d cache; stale catalog served when refresh fails).</summary>
    public async Task<IReadOnlyList<DtddCatalogTopicDto>> GetCatalogAsync(CancellationToken cancellationToken)
    {
        var cached = _db.GetDtddCatalog();
        if (cached is { } row && NowMs() - row.FetchedAt < CatalogTtl.TotalMilliseconds)
        {
            return ParseCatalog(row.PayloadJson);
        }

        var fresh = await FetchCatalogAsync(cancellationToken);
        if (fresh is not null)
        {
            _db.UpsertDtddCatalog(JsonSerializer.Serialize(fresh), NowMs());
            return fresh;
        }

        return cached is { } stale ? ParseCatalog(stale.PayloadJson) : [];
    }

    /// <summary>Monthly budget snapshot (nulls until a response reported it).</summary>
    public DtddUsageDto GetUsage()
    {
        lock (_budgetLock)
        {
            return new DtddUsageDto(
                _remainingMonth == int.MaxValue ? null : _remainingMonth,
                _limitMonth,
                _pausedUntilMs > NowMs() ? _pausedUntilMs : null);
        }
    }

    // ── Pure folds ────────────────────────────────────────────────────────

    /// <summary>mediaType spelling: "tv" stays tv, everything else is a movie lookup.</summary>
    public static string NormalizeMediaType(string? mediaType)
        => string.Equals(mediaType, "tv", StringComparison.OrdinalIgnoreCase) ? "tv" : "movie";

    /// <summary>Freshness windows: unconfirmed retries hourly; confirmed hits live 30d, misses 14d.</summary>
    public static bool IsFresh(DtddCacheRow row, long nowMs)
        => IsFresh(row.Found, row.Confirmed, row.FetchedAt, nowMs);

    public static bool IsFresh(bool found, bool confirmed, long fetchedAtMs, long nowMs)
    {
        var ageMs = nowMs - fetchedAtMs;
        if (!confirmed)
        {
            return ageMs < RetryTtl.TotalMilliseconds;
        }

        return ageMs < (found ? PositiveTtl : NegativeTtl).TotalMilliseconds;
    }

    /// <summary>Finds the wanted-type item id in a /items?tmdb= search body (one TMDB id can be both kinds).</summary>
    public static int? ParseSearchMatch(string json, string mediaType)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var wanted = NormalizeMediaType(mediaType);
        foreach (var entry in doc.RootElement.EnumerateArray())
        {
            if (entry.TryGetProperty("itemTypeName", out var type)
                && string.Equals(type.GetString(), wanted, StringComparison.OrdinalIgnoreCase)
                && entry.TryGetProperty("id", out var id)
                && id.TryGetInt32(out var itemId))
            {
                return itemId;
            }
        }

        return null;
    }

    /// <summary>Topic verdicts from a /items/{id} detail body (zero-vote topics dropped).</summary>
    public static IReadOnlyList<DtddTopicDto> ParseTopicStats(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var topics = new List<DtddTopicDto>();
        if (!root.TryGetProperty("topicItemStats", out var stats) || stats.ValueKind != JsonValueKind.Array)
        {
            return topics;
        }

        foreach (var entry in stats.EnumerateArray())
        {
            var yes = entry.TryGetProperty("yesSum", out var y) && y.TryGetInt32(out var yv) ? yv : 0;
            var no = entry.TryGetProperty("noSum", out var n) && n.TryGetInt32(out var nv) ? nv : 0;
            if (yes + no == 0 || !entry.TryGetProperty("topicId", out var tid) || !tid.TryGetInt32(out var topicId))
            {
                continue;
            }

            var name = entry.TryGetProperty("topicName", out var tn) ? tn.GetString() ?? string.Empty : string.Empty;
            topics.Add(new DtddTopicDto(topicId, name, yes, no));
        }

        return topics.OrderByDescending(topic => topic.YesPercent).ToList();
    }

    /// <summary>Detail title name from a /items/{id} body.</summary>
    public static string? ParseDetailName(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("name", out var name) ? name.GetString() : null;
    }

    /// <summary>Folds the three catalog payloads into picker topics (category + super-group names resolved).</summary>
    public static IReadOnlyList<DtddCatalogTopicDto> FoldCatalog(string topicsJson, string categoriesJson, string supersJson)
    {
        var superNames = ParseSuperNames(supersJson);
        var categories = ParseCategories(categoriesJson, superNames);
        using var topicsDoc = JsonDocument.Parse(topicsJson);
        var result = new List<DtddCatalogTopicDto>();
        if (topicsDoc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var topic in topicsDoc.RootElement.EnumerateArray())
        {
            if (!topic.TryGetProperty("id", out var id) || !id.TryGetInt32(out var topicId))
            {
                continue;
            }

            var name = topic.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
            var catId = topic.TryGetProperty("topicCategoryId", out var c) && c.TryGetInt32(out var cv) ? cv : -1;
            categories.TryGetValue(catId, out var cat);
            result.Add(new DtddCatalogTopicDto(topicId, name, cat.Name, cat.Group));
        }

        return result.OrderBy(topic => topic.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static Dictionary<int, string> ParseSuperNames(string json)
    {
        var names = new Dictionary<int, string>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return names;
        }

        foreach (var entry in doc.RootElement.EnumerateArray())
        {
            if (entry.TryGetProperty("id", out var id) && id.TryGetInt32(out var superId))
            {
                names[superId] = entry.TryGetProperty("shortName", out var n) ? n.GetString() ?? string.Empty : string.Empty;
            }
        }

        return names;
    }

    private static Dictionary<int, (string Name, string Group)> ParseCategories(
        string json, IReadOnlyDictionary<int, string> superNames)
    {
        var categories = new Dictionary<int, (string, string)>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return categories;
        }

        foreach (var entry in doc.RootElement.EnumerateArray())
        {
            if (!entry.TryGetProperty("id", out var id) || !id.TryGetInt32(out var catId))
            {
                continue;
            }

            var name = entry.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
            var group = entry.TryGetProperty("topicSuperCategoryId", out var g) && g.TryGetInt32(out var gid)
                && superNames.TryGetValue(gid, out var groupName) ? groupName : string.Empty;
            categories[catId] = (name, group);
        }

        return categories;
    }

    private static IReadOnlyList<DtddCatalogTopicDto> ParseCatalog(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<DtddCatalogTopicDto>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // ── Fetch internals ───────────────────────────────────────────────────

    private bool CanCall()
    {
        var config = _config();
        lock (_budgetLock)
        {
            if (_pausedUntilMs > NowMs())
            {
                return false;
            }

            if (_remainingMonth != int.MaxValue && _remainingMonth <= config.MonthlyReserve)
            {
                _logger.LogDebug("JellyPlay DTDD: monthly budget at reserve ({Remaining} left), skipping lookup", _remainingMonth);
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// One budgeted GET. <paramref name="force"/> marks continuation legs of
    /// an already-started lookup (the detail fetch after a successful
    /// search, catalog sub-fetches): the reserve guard stops starting new
    /// lookups, never strands one half-finished.
    /// </summary>
    private async Task<(HttpStatusCode Status, string Body)?> GetAsync(
        string path, CancellationToken cancellationToken, bool force = false)
    {
        var apiKey = _config().ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey) || (!force && !CanCall()))
        {
            return null;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ApiBase + path);
            request.Headers.Add("X-API-KEY", apiKey);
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
                TrackBudget(response);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                return (response.StatusCode, body);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "JellyPlay DTDD lookup failed open for {Path}", path);
            return null;
        }
    }

    private void TrackBudget(HttpResponseMessage response)
    {
        lock (_budgetLock)
        {
            if (response.Headers.TryGetValues("x-ratelimit-remaining-month", out var month)
                && int.TryParse(month.FirstOrDefault(), out var remaining))
            {
                _remainingMonth = remaining;
            }

            if (response.Headers.TryGetValues("x-ratelimit-limit-month", out var limit)
                && int.TryParse(limit.FirstOrDefault(), out var limitMonth))
            {
                _limitMonth = limitMonth;
            }

            if (response.Headers.TryGetValues("x-ratelimit-remaining-minute", out var minute)
                && int.TryParse(minute.FirstOrDefault(), out var n) && n <= 1)
            {
                _pausedUntilMs = NowMs() + 30_000;
            }
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var waitMs = (long)(response.Headers.RetryAfter?.Delta?.TotalMilliseconds ?? 60_000);
            lock (_budgetLock)
            {
                _pausedUntilMs = NowMs() + waitMs;
            }

            _logger.LogDebug("JellyPlay DTDD rate limited; pausing {WaitMs}ms", waitMs);
        }
    }

    private async Task<DtddCacheRow?> FetchTitleAsync(string mediaType, string tmdbId, CancellationToken cancellationToken)
    {
        var now = NowMs();
        var search = await GetAsync($"/items?tmdb={Uri.EscapeDataString(tmdbId)}", cancellationToken);
        if (search is null || search.Value.Status != HttpStatusCode.OK)
        {
            return null;
        }

        var itemId = ParseSearchMatch(search.Value.Body, mediaType);
        if (itemId is null)
        {
            return new DtddCacheRow(mediaType, tmdbId, false, true, null, string.Empty, "[]", now);
        }

        var detail = await GetAsync($"/items/{itemId.Value}", cancellationToken, force: true);
        if (detail is null || detail.Value.Status != HttpStatusCode.OK)
        {
            return null;
        }

        var topics = ParseTopicStats(detail.Value.Body);
        return new DtddCacheRow(
            mediaType, tmdbId, true, true, itemId.Value,
            ParseDetailName(detail.Value.Body) ?? string.Empty,
            JsonSerializer.Serialize(topics), now);
    }

    private async Task<IReadOnlyList<DtddCatalogTopicDto>?> FetchCatalogAsync(CancellationToken cancellationToken)
    {
        var topics = await GetAsync("/topics", cancellationToken);
        if (topics is null || topics.Value.Status != HttpStatusCode.OK)
        {
            return null;
        }

        var categories = await GetAsync("/topiccategories", cancellationToken, force: true);
        var supers = await GetAsync("/topicsupercategories", cancellationToken, force: true);
        if (categories is null || categories.Value.Status != HttpStatusCode.OK) return null;
        if (supers is null || supers.Value.Status != HttpStatusCode.OK) return null;

        try
        {
            return FoldCatalog(topics.Value.Body, categories.Value.Body, supers.Value.Body);
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "JellyPlay DTDD catalog parse failed open");
            return null;
        }
    }

    private static DtddWarningsDto ToDto(DtddCacheRow row)
    {
        var topics = ParseTopics(row.TopicsJson);
        return new DtddWarningsDto(row.MediaType, row.TmdbId, row.Found, row.Confirmed,
            string.IsNullOrWhiteSpace(row.Name) ? null : row.Name, topics);
    }

    private static IReadOnlyList<DtddTopicDto> ParseTopics(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<DtddTopicDto>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
