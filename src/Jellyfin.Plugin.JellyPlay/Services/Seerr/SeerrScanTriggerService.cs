using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Services.Seerr;

/// <summary>
/// Debounced recently-added scan trigger (Wave 3.6): library ItemAdded
/// bursts coalesce into one Seerr recently-added scan after the configured
/// debounce window, so a season import does not stampede the scan job.
/// </summary>
public sealed class SeerrScanTriggerService : IHostedService, IDisposable
{
    private readonly SeerrAutomationService _automations;
    private readonly Func<AutomationsConfig> _config;
    private readonly ILibraryManager _library;
    private readonly ILogger<SeerrScanTriggerService> _logger;
    private readonly object _gate = new();
    private Timer? _timer;
    private bool _pending;

    public SeerrScanTriggerService(
        SeerrAutomationService automations,
        Func<AutomationsConfig> config,
        ILibraryManager library,
        ILogger<SeerrScanTriggerService> logger)
    {
        _automations = automations;
        _config = config;
        _library = library;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _library.ItemAdded += OnItemAdded;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _library.ItemAdded -= OnItemAdded;
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
            _pending = false;
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _library.ItemAdded -= OnItemAdded;
        _timer?.Dispose();
    }

    private void OnItemAdded(object? sender, ItemChangeEventArgs args)
    {
        if (!_automations.Enabled)
        {
            return;
        }

        lock (_gate)
        {
            _pending = true;
            // (Re)arm the debounce: bursts keep pushing the scan out.
            _timer?.Dispose();
            var delay = TimeSpan.FromSeconds(Math.Max(1, _config().ScanDebounceSeconds));
            _timer = new Timer(_ => Fire(), null, delay, Timeout.InfiniteTimeSpan);
        }
    }

    private void Fire()
    {
        lock (_gate)
        {
            if (!_pending)
            {
                return;
            }

            _pending = false;
            _timer?.Dispose();
            _timer = null;
        }

        _ = _automations.TriggerRecentlyAddedScanAsync(CancellationToken.None)
            .ContinueWith(
                task => _logger.LogDebug(task.Exception, "JellyPlay automations: scan trigger failed open"),
                TaskContinuationOptions.OnlyOnFaulted);
    }
}
