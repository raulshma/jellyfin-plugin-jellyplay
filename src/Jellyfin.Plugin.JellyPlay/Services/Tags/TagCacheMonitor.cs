using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Services.Tags;

/// <summary>
/// Keeps the tag cache fresh between daily rebuilds (Wave 4.1): library
/// ItemAdded/ItemUpdated events coalesce (5s debounce) into single-item
/// rebuilds; ItemRemoved drops the entry. Fail-open throughout.
/// </summary>
public sealed class TagCacheMonitor : IHostedService, IDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(5);

    private readonly TagCacheService _tags;
    private readonly Func<MediaTagsConfig> _config;
    private readonly ILibraryManager _library;
    private readonly ILogger<TagCacheMonitor> _logger;
    private readonly object _gate = new();
    private readonly HashSet<Guid> _pending = [];
    private Timer? _timer;

    public TagCacheMonitor(
        TagCacheService tags,
        Func<MediaTagsConfig> config,
        ILibraryManager library,
        ILogger<TagCacheMonitor> logger)
    {
        _tags = tags;
        _config = config;
        _library = library;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _library.ItemAdded += OnItemChanged;
        _library.ItemUpdated += OnItemChanged;
        _library.ItemRemoved += OnItemRemoved;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Unsubscribe();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        Unsubscribe();
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    private void Unsubscribe()
    {
        _library.ItemAdded -= OnItemChanged;
        _library.ItemUpdated -= OnItemChanged;
        _library.ItemRemoved -= OnItemRemoved;
    }

    private void OnItemChanged(object? sender, ItemChangeEventArgs args)
    {
        if (!_config().Enabled || args.Item is null)
        {
            return;
        }

        lock (_gate)
        {
            _pending.Add(args.Item.Id);
            _timer?.Dispose();
            _timer = new Timer(_ => Flush(), null, Debounce, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnItemRemoved(object? sender, ItemChangeEventArgs args)
    {
        if (args.Item is not null)
        {
            _tags.Invalidate(args.Item.Id.ToString("N"));
        }
    }

    private void Flush()
    {
        List<Guid> ids;
        lock (_gate)
        {
            ids = [.. _pending];
            _pending.Clear();
            _timer?.Dispose();
            _timer = null;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var id in ids)
                {
                    var item = _library.GetItemById(id);
                    if (item is not null)
                    {
                        await _tags.BuildEntryAsync(item, CancellationToken.None);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "JellyPlay tag-cache monitor flush failed open");
            }
        });
    }
}
