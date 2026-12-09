using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Timer = System.Threading.Timer;

namespace Jellyfin.Plugin.JellyPlay.Services.Maintenance;

/// <summary>
/// The 30-second maintenance tick (Wave 3.5): startup crash recovery, then
/// <see cref="MaintenanceService.EvaluateAndApply"/> per tick so manual and
/// daily windows open/close on time and lock transitions broadcast once.
/// </summary>
public sealed class MaintenanceScheduleService : IHostedService, IDisposable
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(30);

    private readonly MaintenanceService _maintenance;
    private readonly ILogger<MaintenanceScheduleService> _logger;
    private Timer? _timer;

    public MaintenanceScheduleService(MaintenanceService maintenance, ILogger<MaintenanceScheduleService> logger)
    {
        _maintenance = maintenance;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            _maintenance.RecoverOnStartup();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "JellyPlay maintenance: startup recovery failed");
        }

        _timer = new Timer(_ => Tick(), null, TickInterval, TickInterval);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _timer?.Dispose();
        _timer = null;
        return Task.CompletedTask;
    }

    public void Dispose() => _timer?.Dispose();

    private void Tick()
    {
        try
        {
            _maintenance.EvaluateAndApply();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "JellyPlay maintenance: tick failed open");
        }
    }
}

/// <summary>
/// Playback-start reminder (Wave 3.5): during an active window, non-admin
/// users starting playback get the maintenance SSE nudge at most once per
/// 15 minutes per user.
/// </summary>
public sealed class MaintenancePlaybackStartedEvent : MediaBrowser.Controller.Events.IEventConsumer<PlaybackStartEventArgs>
{
    private readonly MaintenanceService _maintenance;
    private readonly Services.Admin.AdminUsers _adminUsers;
    private readonly ILogger<MaintenancePlaybackStartedEvent> _logger;

    public MaintenancePlaybackStartedEvent(
        MaintenanceService maintenance,
        Services.Admin.AdminUsers adminUsers,
        ILogger<MaintenancePlaybackStartedEvent> logger)
    {
        _maintenance = maintenance;
        _adminUsers = adminUsers;
        _logger = logger;
    }

    public Task OnEvent(PlaybackStartEventArgs? eventArgs)
    {
        try
        {
            var userId = eventArgs?.Session?.UserId ?? Guid.Empty;
            if (userId == Guid.Empty)
            {
                return Task.CompletedTask;
            }

            var userIdString = userId.ToString();
            if (_adminUsers.AdminUserIds.Contains(userIdString, StringComparer.OrdinalIgnoreCase))
            {
                return Task.CompletedTask;
            }

            var now = DateTimeOffset.UtcNow;
            var window = _maintenance.Evaluate(now);
            if (window.Active && _maintenance.ShouldRemind(userIdString, now.ToUnixTimeMilliseconds()))
            {
                _maintenance.PublishReminder(userIdString, window);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "JellyPlay maintenance: playback reminder failed open");
        }

        return Task.CompletedTask;
    }
}
