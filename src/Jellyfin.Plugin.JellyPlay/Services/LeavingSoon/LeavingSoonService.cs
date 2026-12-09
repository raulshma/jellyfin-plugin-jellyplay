using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyPlay.Api;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Services.Tags;
using Jellyfin.Plugin.JellyPlay.Storage;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Services.LeavingSoon;

/// <summary>
/// Leaving Soon (Wave 4.3): Maintainerr + Reclaimerr removal watch. The
/// refresh sweep snapshots dated removals into SQLite (schema v22) and
/// patches the tag-cache Leaving fact per item; keep/postpone/mark/
/// request-removal actions proxy to the governing provider.
/// </summary>
public sealed class LeavingSoonService
{
    private const long DayMs = 86_400_000L;
    private const long MaxDateDistanceMs = 10L * 365 * DayMs;
    private const int ReclaimerrPageSize = 100;
    private const int ReclaimerrMaxPages = 50;

    private readonly JellyPlayDatabase _db;
    private readonly Func<LeavingSoonConfig> _config;
    private readonly TagCacheService? _tags;
    private readonly ILibraryManager? _library;
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? _sender;
    private readonly IHttpClientFactory? _httpFactory;
    private readonly ILogger<LeavingSoonService> _logger;
    private readonly TimeProvider _clock;

    public LeavingSoonService(
        JellyPlayDatabase db,
        Func<LeavingSoonConfig> config,
        TagCacheService? tags = null,
        ILibraryManager? library = null,
        IHttpClientFactory? httpFactory = null,
        ILogger<LeavingSoonService>? logger = null,
        TimeProvider? clock = null,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? sender = null)
    {
        _db = db;
        _config = config;
        _tags = tags;
        _library = library;
        _httpFactory = httpFactory;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<LeavingSoonService>.Instance;
        _clock = clock ?? TimeProvider.System;
        _sender = sender;
    }

    private long NowMs() => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    public bool IsConfigured
    {
        get
        {
            var config = _config();
            return !string.IsNullOrWhiteSpace(config.MaintainerrUrl) || !string.IsNullOrWhiteSpace(config.ReclaimerrUrl);
        }
    }

    /// <summary>The snapshot, soonest first (total reclaimable size rides the rows).</summary>
    public IReadOnlyList<LeavingSoonEntryDto> List()
        => _db.GetLeavingSoonEntries().Select(row => new LeavingSoonEntryDto(
            row.ItemKey, row.JellyfinItemId, row.Title, row.LeavesAt, row.ProviderKey, row.SizeBytes)).ToList();

    /// <summary>Total bytes the snapshot frees (Reclaimerr sizes; Maintainerr reports none).</summary>
    public long TotalReclaimableBytes() => _db.GetLeavingSoonEntries().Sum(row => row.SizeBytes);

    // ── Refresh ───────────────────────────────────────────────────────────

    /// <summary>Re-snapshots both providers and re-patches tag-cache Leaving facts; returns the row count.</summary>
    public async Task<int> RefreshAsync(CancellationToken cancellationToken)
    {
        if (!IsConfigured)
        {
            return 0;
        }

        var before = _db.GetLeavingSoonEntries();
        var config = _config();
        var now = NowMs();
        var resolver = BuildResolver();

        if (!string.IsNullOrWhiteSpace(config.MaintainerrUrl))
        {
            var rows = await FetchMaintainerrAsync(config, resolver, now, cancellationToken);
            if (rows is not null)
            {
                _db.ReplaceLeavingSoonProvider("maintainerr:", rows);
            }
        }

        if (!string.IsNullOrWhiteSpace(config.ReclaimerrUrl))
        {
            var rows = await FetchReclaimerrAsync(config, resolver, now, cancellationToken);
            if (rows is not null)
            {
                _db.ReplaceLeavingSoonProvider("reclaimerr:", rows);
            }
        }

        PatchTags(before, _db.GetLeavingSoonEntries());
        return _db.GetLeavingSoonEntries().Count;
    }

    private void PatchTags(IReadOnlyList<LeavingSoonEntryRow> before, IReadOnlyList<LeavingSoonEntryRow> after)
    {
        if (_tags is null)
        {
            return;
        }

        var afterByItem = after
            .Where(row => row.JellyfinItemId is not null)
            .GroupBy(row => row.JellyfinItemId!)
            .ToDictionary(group => group.Key, group => group.OrderBy(row => row.LeavesAt).First());
        var affected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in before.Concat(after))
        {
            if (row.JellyfinItemId is { } id)
            {
                affected.Add(id);
            }
        }

        foreach (var itemId in affected)
        {
            _tags.PatchLeaving(itemId,
                afterByItem.TryGetValue(itemId, out var row)
                    ? new TagLeavingDto(row.LeavesAt, row.ProviderKey)
                    : null);
        }
    }

    // ── Actions ───────────────────────────────────────────────────────────

    /// <summary>Keep: remove from the governing removal collection (Maintainerr) / protect the candidate (Reclaimerr).</summary>
    public async Task<bool> KeepAsync(string jellyfinItemId, CancellationToken cancellationToken)
    {
        var row = _db.GetLeavingSoonForItem(jellyfinItemId).FirstOrDefault();
        if (row is null)
        {
            return false;
        }

        var config = _config();
        var ok = row.ProviderKey.StartsWith("maintainerr:", StringComparison.Ordinal)
            ? await MaintainerrKeepAsync(config, row, jellyfinItemId, cancellationToken)
            : await ReclaimerrKeepAsync(config, row, cancellationToken);
        if (ok)
        {
            await RefreshAsync(cancellationToken);
        }

        return ok;
    }

    /// <summary>Postpone: push the removal out by [days] (null resets the Maintainerr timer / +30d ask on Reclaimerr).</summary>
    public async Task<bool> PostponeAsync(string jellyfinItemId, int? days, CancellationToken cancellationToken)
    {
        if (days is { } d && (d < 1 || d > 3650))
        {
            return false;
        }

        var row = _db.GetLeavingSoonForItem(jellyfinItemId).FirstOrDefault();
        if (row is null)
        {
            return false;
        }

        var config = _config();
        var ok = row.ProviderKey.StartsWith("maintainerr:", StringComparison.Ordinal)
            ? await MaintainerrPostponeAsync(config, row, jellyfinItemId, days, cancellationToken)
            : await ReclaimerrPostponeAsync(config, row, days, cancellationToken);
        if (ok)
        {
            await RefreshAsync(cancellationToken);
        }

        return ok;
    }

    /// <summary>Mark for removal (Maintainerr manual collection; picks the configured/first fitting collection).</summary>
    public async Task<bool> MarkForRemovalAsync(string jellyfinItemId, CancellationToken cancellationToken)
    {
        var config = _config();
        if (string.IsNullOrWhiteSpace(config.MaintainerrUrl) || _library is null
            || !Guid.TryParse(jellyfinItemId, out var guid))
        {
            return false;
        }

        var item = _library.GetItemById(guid);
        var type = MediaTypeOf(item);
        if (item is null || type is null)
        {
            return false;
        }

        var collectionId = config.MaintainerrMarkCollectionId;
        if (collectionId <= 0)
        {
            var collections = await FetchCollectionsAsync(config, cancellationToken);
            var match = collections.FirstOrDefault(c =>
                c.Manual && c.Deletes && c.IsActive && MediaTypeMatches(c.Type, type));
            if (match is null)
            {
                return false;
            }

            collectionId = match.Id;
        }

        var body = JsonSerializer.Serialize(new
        {
            action = 0,
            mediaId = jellyfinItemId,
            context = new { id = jellyfinItemId, type },
            collectionId
        });
        var ok = await SendJsonAsync(config.MaintainerrUrl, "maintainerr", HttpMethod.Post,
            "/api/collections/media/add", body, cancellationToken);
        if (ok)
        {
            await RefreshAsync(cancellationToken);
        }

        return ok;
    }

    /// <summary>
    /// Request removal in Reclaimerr as the user (trusted-proxy header)
    /// when the instance is configured for user requests and the snapshot
    /// carries the provider media id; otherwise false.
    /// </summary>
    public async Task<bool> RequestRemovalAsync(string jellyfinItemId, string? reason, CancellationToken cancellationToken)
    {
        var config = _config();
        if (string.IsNullOrWhiteSpace(config.ReclaimerrUrl) || string.IsNullOrWhiteSpace(config.ReclaimerrUserHeader)
            || _library is null || !Guid.TryParse(jellyfinItemId, out var guid))
        {
            return false;
        }

        var row = _db.GetLeavingSoonForItem(jellyfinItemId).FirstOrDefault();
        var mediaId = row?.ExternalId;
        if (string.IsNullOrWhiteSpace(mediaId))
        {
            return false;
        }

        var item = _library.GetItemById(guid);
        var mediaType = item switch
        {
            Movie => "movie",
            Series => "tv",
            _ => null
        };
        if (mediaType is null)
        {
            return false;
        }

        var body = JsonSerializer.Serialize(new
        {
            media_type = mediaType,
            media_id = mediaId,
            reason = reason is { Length: > 500 } ? reason[..500] : reason
        });
        return await SendJsonAsync(config.ReclaimerrUrl, "reclaimerr-user", HttpMethod.Post,
            "/api/delete-requests", body, cancellationToken, config.ReclaimerrUserHeader, jellyfinItemId);
    }

    // ── Provider fetches ──────────────────────────────────────────────────

    public sealed record CollectionInfo(int Id, string Title, string Type, bool IsActive, bool Manual, bool Deletes, int? DeleteAfterDays);

    private async Task<List<CollectionInfo>?> FetchCollectionsRawAsync(LeavingSoonConfig config, CancellationToken ct)
    {
        var body = await GetJsonAsync(config.MaintainerrUrl, "maintainerr", "/api/collections", ct);
        if (body is null)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            return ParseCollections(doc.RootElement).Collections.ToList();
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "JellyPlay leaving-soon: Maintainerr collections parse failed open");
            return null;
        }
    }

    private async Task<IReadOnlyList<CollectionInfo>> FetchCollectionsAsync(LeavingSoonConfig config, CancellationToken ct)
        => await FetchCollectionsRawAsync(config, ct) ?? [];

    private async Task<List<LeavingSoonEntryRow>?> FetchMaintainerrAsync(
        LeavingSoonConfig config, ItemResolver resolver, long nowMs, CancellationToken ct)
    {
        var body = await GetJsonAsync(config.MaintainerrUrl, "maintainerr", "/api/collections", ct);
        if (body is null)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var parsed = ParseCollections(doc.RootElement, nowMs);
            var rows = new List<LeavingSoonEntryRow>();
            foreach (var member in parsed.Members)
            {
                var resolved = resolver.Resolve(member.JellyfinId, member.TmdbId);
                rows.Add(new LeavingSoonEntryRow(
                    "maintainerr:" + member.CollectionId,
                    member.JellyfinId ?? member.TmdbId ?? string.Empty,
                    null,
                    member.TmdbId is { } tmdb ? "tmdb:" + tmdb : "jellyfin:" + (member.JellyfinId ?? string.Empty),
                    resolved?.Id.ToString("N"),
                    (resolved?.Name?.Length > 0 ? resolved.Name : null) ?? member.TmdbId ?? string.Empty,
                    member.DeleteAtMs ?? nowMs,
                    0,
                    nowMs));
            }

            return rows;
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "JellyPlay leaving-soon: Maintainerr parse failed open");
            return null;
        }
    }

    private async Task<List<LeavingSoonEntryRow>?> FetchReclaimerrAsync(
        LeavingSoonConfig config, ItemResolver resolver, long nowMs, CancellationToken ct)
    {
        var rows = new List<LeavingSoonEntryRow>();
        try
        {
            for (var page = 1; page <= ReclaimerrMaxPages; page++)
            {
                var body = await GetJsonAsync(config.ReclaimerrUrl, "reclaimerr",
                    $"/api/v1/leaving-soon?per_page={ReclaimerrPageSize}&page={page}", ct);
                if (body is null)
                {
                    return null;
                }

                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var items = root.TryGetProperty("items", out var list) && list.ValueKind == JsonValueKind.Array
                    ? list.EnumerateArray().ToList()
                    : [];
                var totalPages = root.TryGetProperty("total_pages", out var tp) && tp.TryGetInt32(out var pages) ? pages : 1;
                var parsed = ParseReclaimerrLeaving(items, nowMs);
                foreach (var member in parsed)
                {
                    if (member.JellyfinIds.Count == 0)
                    {
                        continue;
                    }

                    var resolved = resolver.Resolve(member.JellyfinIds[0].ToString("N"), null);
                    rows.Add(new LeavingSoonEntryRow(
                        "reclaimerr:" + member.Owner,
                        member.Owner.ToString(CultureInfo.InvariantCulture),
                        member.ExternalId,
                        "jellyfin:" + member.JellyfinIds[0].ToString("N"),
                        resolved?.Id.ToString("N") ?? member.JellyfinIds[0].ToString("N"),
                        resolved?.Name ?? string.Empty,
                        member.DeleteAtMs,
                        member.SizeBytes ?? 0,
                        nowMs));
                }

                if (page >= totalPages)
                {
                    break;
                }
            }

            return rows;
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "JellyPlay leaving-soon: Reclaimerr parse failed open");
            return null;
        }
    }

    // ── Provider actions ──────────────────────────────────────────────────

    private async Task<bool> MaintainerrKeepAsync(LeavingSoonConfig config, LeavingSoonEntryRow row, string jellyfinItemId, CancellationToken ct)
    {
        var type = ItemTypeOf(jellyfinItemId) ?? "movie";
        var body = JsonSerializer.Serialize(new
        {
            action = 1,
            mediaId = jellyfinItemId,
            context = new { id = jellyfinItemId, type },
            collectionId = ParseProviderId(row.ProviderKey)
        });
        return await SendJsonAsync(config.MaintainerrUrl, "maintainerr", HttpMethod.Post,
            "/api/collections/media/add", body, ct);
    }

    private async Task<bool> MaintainerrPostponeAsync(LeavingSoonConfig config, LeavingSoonEntryRow row, string jellyfinItemId, int? days, CancellationToken ct)
    {
        var collectionId = ParseProviderId(row.ProviderKey);
        var body = days is { } d
            ? JsonSerializer.Serialize(new { collectionId, mediaId = jellyfinItemId, days = d })
            : JsonSerializer.Serialize(new { collectionId, mediaId = jellyfinItemId });
        return await SendJsonAsync(config.MaintainerrUrl, "maintainerr", HttpMethod.Post,
            "/api/collections/media/postpone", body, ct);
    }

    private async Task<bool> ReclaimerrKeepAsync(LeavingSoonConfig config, LeavingSoonEntryRow row, CancellationToken ct)
    {
        var owner = ParseProviderId(row.ProviderKey);
        var path = owner > 0
            ? $"/api/v1/candidates/{owner}/protect"
            : $"/api/v1/scheduled-deletions/{-owner}/cancel";
        var body = owner > 0
            ? JsonSerializer.Serialize(new { reason = "Kept from JellyPlay" })
            : "{}";
        return await SendJsonAsync(config.ReclaimerrUrl, "reclaimerr", HttpMethod.Post, path, body, ct);
    }

    private async Task<bool> ReclaimerrPostponeAsync(LeavingSoonConfig config, LeavingSoonEntryRow row, int? days, CancellationToken ct)
    {
        var owner = ParseProviderId(row.ProviderKey);
        string path;
        string body;
        if (owner > 0)
        {
            if (days is { } d)
            {
                var until = DateTimeOffset.FromUnixTimeMilliseconds(NowMs() + d * DayMs).ToString("o");
                path = $"/api/v1/candidates/{owner}/postpone";
                body = JsonSerializer.Serialize(new { until, reason = "Postponed from JellyPlay" });
            }
            else
            {
                path = $"/api/v1/candidates/{owner}/reset-timer";
                body = JsonSerializer.Serialize(new { reason = "Reset from JellyPlay" });
            }
        }
        else
        {
            var to = DateTimeOffset.FromUnixTimeMilliseconds(NowMs() + (days ?? 30) * DayMs).ToString("o");
            path = $"/api/v1/scheduled-deletions/{-owner}/reschedule";
            body = JsonSerializer.Serialize(new { scheduled_at = to });
        }

        return await SendJsonAsync(config.ReclaimerrUrl, "reclaimerr", HttpMethod.Post, path, body, ct);
    }

    private static int ParseProviderId(string providerKey)
    {
        var suffix = providerKey[(providerKey.IndexOf(':') + 1)..];
        return int.TryParse(suffix, out var id) ? id : 0;
    }

    private string? ItemTypeOf(string jellyfinItemId)
    {
        if (_library is null || !Guid.TryParse(jellyfinItemId, out var guid))
        {
            return null;
        }

        return MediaTypeOf(_library.GetItemById(guid));
    }

    private static string? MediaTypeOf(BaseItem? item) => item switch
    {
        Movie => "movie",
        Series => "show",
        Season => "season",
        _ => null
    };

    private static bool MediaTypeMatches(string collectionType, string mediaType)
        => collectionType == "unknown" || string.Equals(collectionType, mediaType, StringComparison.OrdinalIgnoreCase)
            || (collectionType == "show" && mediaType == "show");

    // ── Resolution ────────────────────────────────────────────────────────

    private sealed record ResolvedItem(Guid Id, string Name);

    private sealed class ItemResolver
    {
        private readonly Dictionary<string, ResolvedItem> _byProvider = new(StringComparer.OrdinalIgnoreCase);
        private readonly ILibraryManager? _library;

        public ItemResolver(ILibraryManager? library, IEnumerable<BaseItem> items)
        {
            _library = library;
            foreach (var item in items)
            {
                var resolved = new ResolvedItem(item.Id, item.Name ?? string.Empty);
                if (item.ProviderIds.TryGetValue("Tmdb", out var tmdb) && !string.IsNullOrWhiteSpace(tmdb))
                {
                    _byProvider["tmdb:" + tmdb.Trim()] = resolved;
                }

                if (item.ProviderIds.TryGetValue("Tvdb", out var tvdb) && !string.IsNullOrWhiteSpace(tvdb))
                {
                    _byProvider["tvdb:" + tvdb.Trim()] = resolved;
                }
            }
        }

        public ResolvedItem? Resolve(string? jellyfinId, string? tmdbId)
        {
            if (!string.IsNullOrWhiteSpace(jellyfinId) && Guid.TryParse(jellyfinId, out var guid))
            {
                var item = _library?.GetItemById(guid);
                // The provider's Jellyfin id is authoritative even when the
                // library seam is unwired (host-free tests): keep the id,
                // name resolves from the library when available.
                return new ResolvedItem(item?.Id ?? guid, item?.Name ?? string.Empty);
            }

            if (!string.IsNullOrWhiteSpace(tmdbId) && _byProvider.TryGetValue("tmdb:" + tmdbId.Trim(), out var byTmdb))
            {
                return byTmdb;
            }

            return null;
        }
    }

    private ItemResolver BuildResolver()
    {
        if (_library is null)
        {
            return new ItemResolver(null, []);
        }

        var items = _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Season],
            IsVirtualItem = false,
            Recursive = true
        });
        return new ItemResolver(_library, items);
    }

    // ── Transport ─────────────────────────────────────────────────────────

    private async Task<string?> GetJsonAsync(string baseUrl, string provider, string path, CancellationToken ct)
    {
        try
        {
            using var request = BuildRequest(baseUrl, provider, HttpMethod.Get, path, null, null, null);
            var response = await SendAsync(request, ct);
            if (response is null)
            {
                return null;
            }

            using (response)
            {
                return response.IsSuccessStatusCode
                    ? await response.Content.ReadAsStringAsync(ct)
                    : null;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "JellyPlay leaving-soon {Provider} GET failed open", provider);
            return null;
        }
    }

    private async Task<bool> SendJsonAsync(
        string baseUrl, string provider, HttpMethod method, string path, string json,
        CancellationToken ct, string? userHeaderName = null, string? userHeaderValue = null)
    {
        try
        {
            using var request = BuildRequest(baseUrl, provider, method, path, json, userHeaderName, userHeaderValue);
            var response = await SendAsync(request, ct);
            if (response is null)
            {
                return false;
            }

            using (response)
            {
                return response.IsSuccessStatusCode;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "JellyPlay leaving-soon {Provider} action failed open", provider);
            return false;
        }
    }

    private HttpRequestMessage BuildRequest(
        string baseUrl, string provider, HttpMethod method, string path, string? json,
        string? userHeaderName, string? userHeaderValue)
    {
        var config = _config();
        var request = new HttpRequestMessage(method, baseUrl.TrimEnd('/') + path);
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        if (provider == "maintainerr" && !string.IsNullOrWhiteSpace(config.MaintainerrApiKey))
        {
            request.Headers.TryAddWithoutValidation("x-api-key", config.MaintainerrApiKey.Trim());
        }
        else if (provider == "reclaimerr" && !string.IsNullOrWhiteSpace(config.ReclaimerrApiKey))
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", config.ReclaimerrApiKey.Trim());
        }
        else if (provider == "reclaimerr-user" && !string.IsNullOrWhiteSpace(userHeaderName) && userHeaderValue is not null)
        {
            request.Headers.TryAddWithoutValidation(userHeaderName, userHeaderValue);
            if (!string.IsNullOrWhiteSpace(config.ReclaimerrApiKey))
            {
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                    "Bearer", config.ReclaimerrApiKey.Trim());
            }
        }

        return request;
    }

    private async Task<HttpResponseMessage?> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (_sender is not null)
        {
            return await _sender(request, ct);
        }

        if (_httpFactory is not null)
        {
            var client = _httpFactory.CreateClient("JellyPlayHttpClient");
            client.Timeout = TimeSpan.FromSeconds(20);
            return await client.SendAsync(request, ct);
        }

        return null;
    }

    // ── Pure folds ────────────────────────────────────────────────────────

    public sealed record MaintainerrMember(
        int CollectionId,
        string Type,
        string? JellyfinId,
        string? TmdbId,
        long? DeleteAtMs);

    public sealed record ParsedCollections(
        IReadOnlyList<CollectionInfo> Collections,
        IReadOnlyList<MaintainerrMember> Members);

    /// <summary>Reads GET /api/collections into collection facts + dated members (pure).</summary>
    public static ParsedCollections ParseCollections(JsonElement root, long nowMs = 0)
    {
        var list = UnwrapList(root, ["data", "items", "collections", "results"]);
        var collections = new List<CollectionInfo>();
        var members = new List<MaintainerrMember>();
        if (list.ValueKind != JsonValueKind.Array)
        {
            return new ParsedCollections(collections, members);
        }

        foreach (var collection in list.EnumerateArray())
        {
            if (collection.ValueKind != JsonValueKind.Object
                || !collection.TryGetProperty("id", out var idProp) || !idProp.TryGetInt32(out var id))
            {
                continue;
            }

            var type = CollectionTypeOf(collection);
            var isActive = !(collection.TryGetProperty("isActive", out var active) && active.ValueKind == JsonValueKind.False);
            var manual = collection.TryGetProperty("manualCollection", out var manualEl) && manualEl.ValueKind == JsonValueKind.True;
            var days = collection.TryGetProperty("deleteAfterDays", out var d) && d.TryGetInt32(out var dd) && dd is >= 0 and <= 36500
                ? dd : (int?)null;
            var deletes = Deletes(collection);
            collections.Add(new CollectionInfo(id, TitleOf(collection, id), type, isActive, manual, deletes, days));
            if (!isActive || !deletes)
            {
                continue;
            }

            JsonElement media = default;
            foreach (var name in new[] { "media", "collectionMedia" })
            {
                if (collection.TryGetProperty(name, out var m) && m.ValueKind == JsonValueKind.Array)
                {
                    media = m;
                    break;
                }
            }

            if (media.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var item in media.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string? jellyfinId = null;
                foreach (var name in new[] { "mediaServerId", "jellyfinId", "plexId" })
                {
                    if (item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                        && Guid.TryParse(v.GetString(), out var g) && g != Guid.Empty)
                    {
                        jellyfinId = g.ToString("N");
                        break;
                    }
                }

                string? tmdb = null;
                if (item.TryGetProperty("tmdbId", out var t)
                    && t.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                {
                    var text = t.ToString();
                    if (text.Length is > 0 and < 20 && text.All(char.IsAsciiDigit) && text != "0")
                    {
                        tmdb = text;
                    }
                }

                if (jellyfinId is null && tmdb is null)
                {
                    continue;
                }

                long? deleteAt = null;
                if (days is { } graceDays
                    && item.TryGetProperty("addDate", out var added)
                    && TryReadDateMs(added, out var addedMs))
                {
                    var at = addedMs + graceDays * DayMs;
                    if (nowMs == 0 || Math.Abs(at - nowMs) <= MaxDateDistanceMs)
                    {
                        deleteAt = at;
                    }
                }

                members.Add(new MaintainerrMember(id, type, jellyfinId, tmdb, deleteAt));
            }
        }

        return new ParsedCollections(collections, members);
    }

    public sealed record ReclaimerrMember(
        int Owner,
        string Scope,
        string? ExternalId,
        IReadOnlyList<Guid> JellyfinIds,
        long DeleteAtMs,
        long? SizeBytes);

    /// <summary>Reads one /api/v1/leaving-soon page into members (pure; JE field parity).</summary>
    public static IReadOnlyList<ReclaimerrMember> ParseReclaimerrLeaving(
        IReadOnlyList<JsonElement> entries, long nowMs)
    {
        var members = new List<ReclaimerrMember>();
        foreach (var entry in entries)
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string? Str(string name) => entry.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            int? Num(string name) => entry.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) && n > 0 ? n : null;

            var scope = Str("scope");
            if (scope is not ("movie" or "version" or "series" or "season"))
            {
                continue;
            }

            var source = Str("source");
            var state = Str("state");
            int owner;
            if (source == "candidate" && Num("candidate_id") is { } candidate)
            {
                if (state is not ("scheduled" or "eligible" or "postponed")) continue;
                owner = candidate;
            }
            else if (source is "manual" or "delete_request" && Num("scheduled_deletion_id") is { } schedule)
            {
                if (state is not ("scheduled" or "running")) continue;
                owner = -schedule;
            }
            else
            {
                continue;
            }

            if (!entry.TryGetProperty("delete_at", out var when) || !TryReadDateMs(when, out var deleteAt))
            {
                continue;
            }

            if (nowMs != 0 && Math.Abs(deleteAt - nowMs) > MaxDateDistanceMs)
            {
                continue;
            }

            long? size = entry.TryGetProperty("size_bytes", out var bytes) && bytes.ValueKind == JsonValueKind.Number
                && bytes.TryGetInt64(out var b) && b >= 0 ? b : null;

            var ids = new List<Guid>();
            string? externalId = null;
            if (entry.TryGetProperty("media_server_items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (item.TryGetProperty("source_item_id", out var raw) && Guid.TryParse(raw.ToString(), out var g) && g != Guid.Empty
                        && !ids.Contains(g))
                    {
                        ids.Add(g);
                    }

                    if (externalId is null && item.TryGetProperty("source_media_id", out var mediaId))
                    {
                        externalId = mediaId.ValueKind == JsonValueKind.Number ? mediaId.GetInt64().ToString(CultureInfo.InvariantCulture) : mediaId.ToString();
                    }
                }
            }

            if (ids.Count == 0)
            {
                continue;
            }

            members.Add(new ReclaimerrMember(owner, scope!, externalId, ids, deleteAt, size));
        }

        return members;
    }

    /// <summary>Whether a Maintainerr collection's action removes files (arrAction 0/1/2/5 or absent).</summary>
    public static bool Deletes(JsonElement collection)
        => !collection.TryGetProperty("arrAction", out var action) || action.ValueKind != JsonValueKind.Number
            || (action.TryGetInt32(out var n) && n is 0 or 1 or 2 or 5);

    private static string TitleOf(JsonElement collection, int id)
        => collection.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String
            ? title.GetString() ?? ("Collection " + id)
            : "Collection " + id.ToString(CultureInfo.InvariantCulture);

    private static string CollectionTypeOf(JsonElement collection)
    {
        if (!collection.TryGetProperty("type", out var t))
        {
            return "unknown";
        }

        if (t.ValueKind == JsonValueKind.String)
        {
            return (t.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        }

        return t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var n)
            ? n switch { 1 => "movie", 2 => "show", 3 => "season", 4 => "episode", _ => "unknown" }
            : "unknown";
    }

    private static JsonElement UnwrapList(JsonElement root, string[] names)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            return root;
        }

        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in names)
            {
                if (root.TryGetProperty(name, out var inner) && inner.ValueKind == JsonValueKind.Array)
                {
                    return inner;
                }
            }
        }

        return default;
    }

    /// <summary>Reads an ISO-8601 (or unix-seconds) date element into unix-ms (pure).</summary>
    public static bool TryReadDateMs(JsonElement value, out long unixMs)
    {
        unixMs = 0;
        if (value.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(value.GetString(), out var parsed))
        {
            unixMs = parsed.ToUnixTimeMilliseconds();
            return true;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var raw))
        {
            unixMs = raw > 10_000_000_000L ? raw : raw * 1000L;
            return true;
        }

        return false;
    }
}
