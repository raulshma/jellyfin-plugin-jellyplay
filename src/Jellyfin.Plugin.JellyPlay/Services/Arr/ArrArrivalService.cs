using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Realtime;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Jellyfin.Plugin.JellyPlay.Services.Arr;

/// <summary>
/// Import pickup (Wave 3.6): polls *arr history for fresh
/// downloadFolderImported events, resolves each to its Jellyfin successor
/// by provider id, triggers a library refresh, and broadcasts
/// `arr-arrival` so clients refresh/redirect open detail screens in place
/// instead of waiting for a scan to notice. Seen history ids are kept in
/// memory (a restart re-reports the newest page once — clients dedupe by
/// item id).
/// </summary>
public sealed class ArrArrivalService : IHostedService, IDisposable
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(15);

    private readonly ArrBridgeService _bridge;
    private readonly ArrSender _sender;
    private readonly ArrProgressService _progress;
    private readonly SseHub _hub;
    private readonly ILibraryManager? _library;
    private readonly ILogger<ArrArrivalService> _logger;
    private readonly HashSet<long> _seenHistoryIds = new();
    private readonly object _seenGate = new();
    private Timer? _timer;

    public ArrArrivalService(
        ArrBridgeService bridge,
        ArrSender sender,
        ArrProgressService progress,
        SseHub hub,
        ILibraryManager? library = null,
        ILogger<ArrArrivalService>? logger = null)
    {
        _bridge = bridge;
        _sender = sender;
        _progress = progress;
        _hub = hub;
        _library = library;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<ArrArrivalService>.Instance;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _timer = new Timer(_ => _ = PollOnceAsync(CancellationToken.None), null, TimeSpan.FromSeconds(5), TickInterval);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _timer?.Dispose();
        _timer = null;
        return Task.CompletedTask;
    }

    public void Dispose() => _timer?.Dispose();

    /// <summary>One poll pass over every enabled Sonarr/Radarr server (test seam + tick body).</summary>
    public async Task PollOnceAsync(CancellationToken cancellationToken)
    {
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

            try
            {
                await PollServerAsync(resolved, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "JellyPlay arr arrival: poll for {Server} failed open", server.Name);
            }
        }
    }

    private async Task PollServerAsync(ArrServerResolved server, CancellationToken cancellationToken)
    {
        var url = server.BaseUrl.TrimEnd('/')
            + ArrKinds.ApiRoot(server.Kind)
            + "/history?page=1&pageSize=20&eventType=downloadFolderImported&includeMovie=true&includeSeries=true";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrEmpty(server.ApiKey))
        {
            request.Headers.TryAddWithoutValidation(ArrKinds.AuthHeader(server.Kind), server.ApiKey);
        }

        using var response = await _sender(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return;
        }

        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        var records = JObject.Parse(text)["records"] as JArray ?? [];
        var fresh = new List<JObject>();
        lock (_seenGate)
        {
            foreach (var record in records.OfType<JObject>())
            {
                var id = record["id"]?.Value<long>() ?? 0;
                if (id > 0 && _seenHistoryIds.Add(id))
                {
                    fresh.Add(record);
                }
            }

            // Bound the seen set (ids are monotonic per server; keep the newest window by trimming periodically).
            if (_seenHistoryIds.Count > 4096)
            {
                _seenHistoryIds.Clear();
                foreach (var record in records.OfType<JObject>())
                {
                    var id = record["id"]?.Value<long>() ?? 0;
                    if (id > 0)
                    {
                        _seenHistoryIds.Add(id);
                    }
                }
            }
        }

        foreach (var record in fresh)
        {
            await ReportArrivalAsync(server, record, cancellationToken);
        }
    }

    private async Task ReportArrivalAsync(ArrServerResolved server, JObject record, CancellationToken cancellationToken)
    {
        var (key, kind) = ParseArrivalKey(server.Kind, record);
        if (key is null)
        {
            return;
        }

        // Instant admission: ask the host to rescan before resolving the
        // successor, so an about-to-land item resolves immediately.
        TryValidateLibrary();
        var jellyfinItemId = ResolveJellyfinItemId(key);

        var payload = new JObject
        {
            ["type"] = "arr-arrival",
            ["key"] = key,
            ["kind"] = kind,
            ["jellyfinItemId"] = jellyfinItemId,
            ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
        _hub.PublishAll(SseHub.EventsStream, "arr-arrival", payload.ToString(Formatting.None));
        _ = _progress;
        await Task.CompletedTask;
    }

    /// <summary>Pure fold: one history record → its provider key + media kind.</summary>
    public static (string? Key, string Kind) ParseArrivalKey(string serverKind, JObject record)
    {
        if (serverKind == ArrKinds.Radarr)
        {
            var tmdb = record["movie"]?["tmdbId"]?.Value<int?>();
            return tmdb is > 0 ? ("tmdb:" + tmdb.Value.ToString(CultureInfo.InvariantCulture), "movie") : (null, "movie");
        }

        var tvdb = record["series"]?["tvdbId"]?.Value<int?>();
        return tvdb is > 0 ? ("tvdb:" + tvdb.Value.ToString(CultureInfo.InvariantCulture), "series") : (null, "series");
    }

    private string? ResolveJellyfinItemId(string key)
    {
        if (_library is null)
        {
            return null;
        }

        var parts = key.Split(':', 2);
        if (parts.Length != 2)
        {
            return null;
        }

        var kind = parts[0] == "tmdb"
            ? Jellyfin.Data.Enums.BaseItemKind.Movie
            : Jellyfin.Data.Enums.BaseItemKind.Series;
        var items = _library.GetItemList(new MediaBrowser.Controller.Entities.InternalItemsQuery
        {
            IncludeItemTypes = [kind],
            Recursive = true,
            Limit = 5000
        });
        var match = items.FirstOrDefault(item =>
            item.ProviderIds.TryGetValue(parts[0] == "tmdb" ? "Tmdb" : "Tvdb", out var value)
            && string.Equals(value, parts[1], StringComparison.Ordinal));
        return match?.Id.ToString();
    }

    private void TryValidateLibrary()
    {
        try
        {
            _library?.ValidateMediaLibrary(new Progress<double>(), CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "JellyPlay arr arrival: library validation failed open");
        }
    }
}
