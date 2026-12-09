using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyPlay.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Services.Tags;

/// <summary>
/// Audio-language tag sync (Wave 4.2): writes each movie/series' audio
/// languages (from the tag cache's language group) as prefixed Jellyfin
/// tags (`JE Language: English`), cleaned up when a language disappears.
/// Detail screens render them as clickable synced-tag chips.
/// </summary>
public sealed class AudioLanguageTagSyncService
{
    private readonly Func<TagSyncConfig> _config;
    private readonly TagCacheService _tagCache;
    private readonly ILibraryManager? _library;
    private readonly ILogger<AudioLanguageTagSyncService> _logger;
    private readonly Func<BaseItem, Task<bool>> _itemWriter;

    public AudioLanguageTagSyncService(
        Func<TagSyncConfig> config,
        TagCacheService tagCache,
        ILibraryManager? library = null,
        ILogger<AudioLanguageTagSyncService>? logger = null,
        Func<BaseItem, Task<bool>>? itemWriter = null)
    {
        _config = config;
        _tagCache = tagCache;
        _library = library;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<AudioLanguageTagSyncService>.Instance;
        _itemWriter = itemWriter ?? (async item =>
        {
            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
            return true;
        });
    }

    /// <summary>Syncs audio-language tags across the movie/series library; returns the updated count.</summary>
    public async Task<int> SyncAsync(CancellationToken cancellationToken)
    {
        var config = _config();
        if (!config.AudioLanguageTagsEnabled || _library is null)
        {
            return 0;
        }

        var items = _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
            IsVirtualItem = false,
            Recursive = true
        }).ToList();
        return await SyncItemsAsync(items, config, cancellationToken);
    }

    /// <summary>The per-item loop over explicit items (seam-driven for tests).</summary>
    internal async Task<int> SyncItemsAsync(
        IReadOnlyList<BaseItem> items, TagSyncConfig config, CancellationToken cancellationToken)
    {
        var updated = 0;
        var nameCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = await _tagCache.GetOrBuildAsync(item.Id.ToString("N"), cancellationToken);
            if (entry is null)
            {
                continue;
            }

            var next = BuildUpdatedTags(item.Tags, entry.AudioLanguages, config, nameCache);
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
    /// The tag merge fold (pure): stale prefixed tags drop, wanted languages
    /// append as `{prefix}{DisplayName}`; null when nothing changed.
    /// </summary>
    public static string[]? BuildUpdatedTags(
        IEnumerable<string>? existing,
        IEnumerable<string> audioLanguages,
        TagSyncConfig config,
        IDictionary<string, string>? nameCache = null)
    {
        var prefix = string.IsNullOrEmpty(config.AudioLanguageTagPrefix) ? "JE Language: " : config.AudioLanguageTagPrefix;
        var current = (existing ?? []).ToList();
        var wanted = audioLanguages
            .Select(code => TagCompute.NormalizeLanguage(code))
            .Where(code => code is not null)
            .Cast<string>()
            .Select(code => prefix + DisplayName(code, nameCache))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var kept = current
            .Where(tag => !tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var tag in wanted)
        {
            if (!kept.Any(existingTag => string.Equals(existingTag, tag, StringComparison.OrdinalIgnoreCase)))
            {
                kept.Add(tag);
            }
        }

        return kept.SequenceEqual(current, StringComparer.OrdinalIgnoreCase) ? null : [.. kept];
    }

    /// <summary>
    /// Display name for a normalized language code ("en" → "English",
    /// "es-419" → its culture English name); unknown codes render upper-cased.
    /// </summary>
    public static string DisplayName(string code, IDictionary<string, string>? nameCache = null)
    {
        var key = code.Trim();
        if (nameCache is not null && nameCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        string result;
        try
        {
            result = CultureInfo.GetCultureInfo(key).EnglishName;
            if (string.IsNullOrWhiteSpace(result) || string.Equals(result, key, StringComparison.OrdinalIgnoreCase))
            {
                result = key.Split('-')[0].ToUpperInvariant();
            }
        }
        catch (CultureNotFoundException)
        {
            var primary = key.Split('-')[0];
            try
            {
                result = CultureInfo.GetCultureInfo(primary).EnglishName;
            }
            catch (CultureNotFoundException)
            {
                result = primary.ToUpperInvariant();
            }
        }

        nameCache?.Add(key, result);
        return result;
    }
}
