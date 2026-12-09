using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyPlay.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace Jellyfin.Plugin.JellyPlay.Services.Arr;

/// <summary>
/// *arr tag sync (Wave 4.2): mirrors Sonarr/Radarr tag labels into Jellyfin
/// item tags as `{prefix}{label}` (default `JE Arr Tag: `), matched by
/// tvdb (series) / tmdb (movie) provider id. Previously synced tags are
/// cleaned up when they disappear upstream (configurable). Items render
/// the synced tags as clickable tag chips on detail screens.
/// </summary>
public sealed class ArrTagsSyncService
{
    private readonly ArrBridgeService _bridge;
    private readonly ArrSender _sender;
    private readonly Func<TagSyncConfig> _config;
    private readonly ILibraryManager? _library;
    private readonly ILogger<ArrTagsSyncService> _logger;
    private readonly Func<BaseItem, Task<bool>> _itemWriter;

    public ArrTagsSyncService(
        ArrBridgeService bridge,
        ArrSender sender,
        Func<TagSyncConfig> config,
        ILibraryManager? library = null,
        ILogger<ArrTagsSyncService>? logger = null,
        Func<BaseItem, Task<bool>>? itemWriter = null)
    {
        _bridge = bridge;
        _sender = sender;
        _config = config;
        _library = library;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<ArrTagsSyncService>.Instance;
        _itemWriter = itemWriter ?? (async item =>
        {
            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
            return true;
        });
    }

    /// <summary>Fetches every enabled Sonarr/Radarr server's tags and syncs them onto library items.</summary>
    public async Task<int> SyncAsync(CancellationToken cancellationToken)
    {
        var config = _config();
        if (!config.ArrTagsEnabled || _library is null)
        {
            return 0;
        }

        var wanted = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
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
                var serverTags = await FetchServerTagsAsync(resolved, cancellationToken);
                foreach (var (key, labels) in serverTags)
                {
                    if (!wanted.TryGetValue(key, out var set))
                    {
                        wanted[key] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    }

                    set.UnionWith(labels);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "JellyPlay arr tag sync: server {Server} failed open", server.Name);
            }
        }

        var items = _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
            IsVirtualItem = false,
            Recursive = true
        }).ToList();
        return await SyncItemsAsync(items, wanted, config, cancellationToken);
    }

    /// <summary>Applies the wanted tag sets to explicit items (seam-driven for tests).</summary>
    internal async Task<int> SyncItemsAsync(
        IReadOnlyList<BaseItem> items,
        IReadOnlyDictionary<string, HashSet<string>> wantedByProviderKey,
        TagSyncConfig config,
        CancellationToken cancellationToken)
    {
        var updated = 0;
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = ProviderKeyOf(item);
            if (key is null)
            {
                continue;
            }

            var labels = wantedByProviderKey.TryGetValue(key, out var set) ? set : null;
            var next = BuildUpdatedTags(item.Tags, labels, config);
            if (next is null)
            {
                continue;
            }

            item.Tags = next;
            if (await _itemWriter(item))
            {
                updated++;
            }
        }

        return updated;
    }

    /// <summary>
    /// The tag merge fold (pure): previously synced (prefixed) tags drop out
    /// when clearing is on and their label is gone upstream; the wanted
    /// labels append prefixed, de-duplicated; null when nothing changed.
    /// </summary>
    public static string[]? BuildUpdatedTags(IEnumerable<string>? existing, IEnumerable<string>? wantedLabels, TagSyncConfig config)
    {
        var prefix = string.IsNullOrEmpty(config.ArrTagsPrefix) ? "JE Arr Tag: " : config.ArrTagsPrefix;
        var current = (existing ?? []).ToList();
        var wanted = (wantedLabels ?? [])
            .Select(label => prefix + label.Trim())
            .Where(label => label.Length > prefix.Length)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var kept = current.Where(tag =>
            !(config.ArrTagsClearOld
                && tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && !wanted.Contains(tag))).ToList();
        foreach (var tag in wanted.OrderBy(tag => tag, StringComparer.OrdinalIgnoreCase))
        {
            if (!kept.Any(existingTag => string.Equals(existingTag, tag, StringComparison.OrdinalIgnoreCase)))
            {
                kept.Add(tag);
            }
        }

        return kept.SequenceEqual(current, StringComparer.OrdinalIgnoreCase) ? null : [.. kept];
    }

    /// <summary>Provider key for one library item ("tvdb:{id}" series / "tmdb:{id}" movie), null when unmapped.</summary>
    public static string? ProviderKeyOf(BaseItem item)
    {
        if (item is MediaBrowser.Controller.Entities.TV.Series
            && item.ProviderIds.TryGetValue("Tvdb", out var tvdb) && !string.IsNullOrWhiteSpace(tvdb))
        {
            return "tvdb:" + tvdb.Trim();
        }

        if (item.ProviderIds.TryGetValue("Tmdb", out var tmdb) && !string.IsNullOrWhiteSpace(tmdb))
        {
            return "tmdb:" + tmdb.Trim();
        }

        return null;
    }

    /// <summary>One server's [{id,label}] tag list folded to id → label (pure).</summary>
    public static IReadOnlyDictionary<int, string> ParseTagList(string json)
    {
        var tags = new Dictionary<int, string>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return tags;
        }

        foreach (var entry in JArray.Parse(json).OfType<JObject>())
        {
            var id = entry["id"]?.Value<int?>();
            var label = entry["label"]?.Value<string>();
            if (id is { } tagId && !string.IsNullOrWhiteSpace(label))
            {
                tags[tagId] = label!.Trim();
            }
        }

        return tags;
    }

    /// <summary>
    /// One server's series/movie list folded to provider-key → labels (pure):
    /// resolves each item's tag ids against the server tag list.
    /// </summary>
    public static IReadOnlyDictionary<string, HashSet<string>> ParseItemTags(
        string json, string kind, IReadOnlyDictionary<int, string> tagLabels)
    {
        var byKey = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json))
        {
            return byKey;
        }

        var isRadarr = kind == ArrKinds.Radarr;
        foreach (var entry in JArray.Parse(json).OfType<JObject>())
        {
            var providerId = isRadarr
                ? entry["tmdbId"]?.Value<int?>()
                : entry["tvdbId"]?.Value<int?>();
            if (providerId is not > 0)
            {
                continue;
            }

            var key = (isRadarr ? "tmdb:" : "tvdb:") + providerId.Value.ToString(CultureInfo.InvariantCulture);
            var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var tagId in entry["tags"]?.Values<int>() ?? [])
            {
                if (tagLabels.TryGetValue(tagId, out var label))
                {
                    labels.Add(label);
                }
            }

            if (labels.Count > 0)
            {
                byKey[key] = labels;
            }
        }

        return byKey;
    }

    private async Task<IReadOnlyDictionary<string, HashSet<string>>> FetchServerTagsAsync(
        ArrServerResolved server, CancellationToken cancellationToken)
    {
        var tagLabels = ParseTagList(await GetJsonAsync(server, "tag", cancellationToken));
        if (tagLabels.Count == 0)
        {
            return new Dictionary<string, HashSet<string>>();
        }

        var itemsJson = await GetJsonAsync(
            server, server.Kind == ArrKinds.Radarr ? "movie" : "series", cancellationToken);
        return ParseItemTags(itemsJson, server.Kind, tagLabels);
    }

    private async Task<string> GetJsonAsync(ArrServerResolved server, string path, CancellationToken cancellationToken)
    {
        var url = server.BaseUrl.TrimEnd('/') + ArrKinds.ApiRoot(server.Kind) + "/" + path;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrEmpty(server.ApiKey))
        {
            request.Headers.TryAddWithoutValidation(ArrKinds.AuthHeader(server.Kind), server.ApiKey);
        }

        using var response = await _sender(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return string.Empty;
        }

        return await response.Content.ReadAsStringAsync(cancellationToken);
    }
}
