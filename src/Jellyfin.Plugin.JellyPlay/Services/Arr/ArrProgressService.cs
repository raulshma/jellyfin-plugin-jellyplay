using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Services.Fetching;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace Jellyfin.Plugin.JellyPlay.Services.Arr;

/// <summary>One *arr queue progress projection for a tmdb/tvdb key.</summary>
public sealed record ArrItemProgress(string Key, double Fraction, string State, string Kind);

/// <summary>
/// Live *arr download progress by provider key (Wave 3.6): polls the
/// Sonarr/Radarr queues through the bridge sender seam (server-held keys),
/// folds sizeleft/size into a fraction, and memoizes 10s so poster rings
/// across every client share one upstream read per window.
/// </summary>
public sealed class ArrProgressService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(10);

    private readonly ArrBridgeService _bridge;
    private readonly ArrSender _sender;
    private readonly ILogger<ArrProgressService> _logger;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, IReadOnlyList<ArrItemProgress> Rows)> _cache = new();

    public ArrProgressService(
        ArrBridgeService bridge,
        ArrSender sender,
        ILogger<ArrProgressService> logger,
        TimeProvider? clock = null)
    {
        _bridge = bridge;
        _sender = sender;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Progress rows for the requested keys ("tmdb:{id}" / "tvdb:{id}"); unknown keys simply absent.</summary>
    public async Task<IReadOnlyList<ArrItemProgress>> GetProgressAsync(
        IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
    {
        if (keys.Count == 0)
        {
            return [];
        }

        var wanted = keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = new List<ArrItemProgress>();
        foreach (var server in _bridge.ListPublicServers())
        {
            if (server.Kind is not (ArrKinds.Sonarr or ArrKinds.Radarr) || !server.Enabled)
            {
                continue;
            }

            var resolved = _bridge.ResolveServer(server.Id, server.Kind);
            if (resolved is null)
            {
                continue;
            }

            var queueRows = await FetchQueueAsync(resolved, cancellationToken);
            rows.AddRange(queueRows.Where(row => wanted.Contains(row.Key)));
        }

        return rows;
    }

    /// <summary>One server's queue folded to progress rows (10s memo per server id).</summary>
    public async Task<IReadOnlyList<ArrItemProgress>> FetchQueueAsync(ArrServerResolved server, CancellationToken cancellationToken)
    {
        var cacheKey = "queue:" + server.Id;
        var now = _clock.GetUtcNow();
        if (_cache.TryGetValue(cacheKey, out var cached) && now - cached.At < CacheTtl)
        {
            return cached.Rows;
        }

        var rows = await FetchQueueUncachedAsync(server, cancellationToken);
        _cache[cacheKey] = (now, rows);
        return rows;
    }

    private async Task<IReadOnlyList<ArrItemProgress>> FetchQueueUncachedAsync(
        ArrServerResolved server, CancellationToken cancellationToken)
    {
        try
        {
            var url = server.BaseUrl.TrimEnd('/')
                + ArrKinds.ApiRoot(server.Kind)
                + "/queue?page=1&pageSize=100&includeMovie=true&includeSeries=true&includeRemoteFiles=false";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(server.ApiKey))
            {
                request.Headers.TryAddWithoutValidation(ArrKinds.AuthHeader(server.Kind), server.ApiKey);
            }

            using var response = await _sender(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return [];
            }

            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            var root = JObject.Parse(text);
            var records = root["records"] as JArray ?? [];
            return ParseQueueRecords(server.Kind, records);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "JellyPlay arr progress: queue fetch for {Server} failed open", server.Name);
            return [];
        }
    }

    /// <summary>Pure fold: queue records → progress rows (sizeleft/size; zero-size reads as importing).</summary>
    public static IReadOnlyList<ArrItemProgress> ParseQueueRecords(string kind, JArray records)
    {
        var rows = new List<ArrItemProgress>();
        foreach (var record in records.OfType<JObject>())
        {
            var size = record["size"]?.Value<double>() ?? 0;
            var sizeLeft = record["sizeleft"]?.Value<double>() ?? 0;
            var fraction = size > 0 ? Math.Clamp(1.0 - sizeLeft / size, 0, 1) : 0;
            var state = record["status"]?.Value<string>() ?? (size <= 0 ? "importing" : "downloading");
            string? key = null;
            if (kind == ArrKinds.Radarr)
            {
                var tmdb = record["movie"]?["tmdbId"]?.Value<int?>();
                if (tmdb is > 0)
                {
                    key = "tmdb:" + tmdb.Value.ToString(CultureInfo.InvariantCulture);
                }
            }
            else
            {
                var tvdb = record["series"]?["tvdbId"]?.Value<int?>();
                if (tvdb is > 0)
                {
                    key = "tvdb:" + tvdb.Value.ToString(CultureInfo.InvariantCulture);
                }
            }

            if (!string.IsNullOrEmpty(key))
            {
                rows.Add(new ArrItemProgress(key, fraction, state, kind));
            }
        }

        return rows;
    }
}
