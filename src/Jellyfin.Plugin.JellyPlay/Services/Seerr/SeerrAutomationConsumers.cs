using System;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Services.Seerr;

/// <summary>
/// Auto-season hook (Wave 3.6): an episode playback stop near the finale
/// may request the next season for the viewer. Fail-open (fire-and-forget
/// into the automation service's own guards).
/// </summary>
public sealed class AutoSeasonPlaybackStoppedEvent : IEventConsumer<PlaybackStopEventArgs>
{
    private readonly SeerrAutomationService _automations;
    private readonly ILogger<AutoSeasonPlaybackStoppedEvent> _logger;

    public AutoSeasonPlaybackStoppedEvent(SeerrAutomationService automations, ILogger<AutoSeasonPlaybackStoppedEvent> logger)
    {
        _automations = automations;
        _logger = logger;
    }

    public Task OnEvent(PlaybackStopEventArgs? eventArgs)
    {
        try
        {
            if (eventArgs?.Item is Episode episode)
            {
                var userId = eventArgs.Session?.UserId ?? Guid.Empty;
                if (userId != Guid.Empty)
                {
                    _ = _automations.MaybeAutoRequestSeasonAsync(
                        userId.ToString(), episode, System.Threading.CancellationToken.None);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "JellyPlay automations: auto-season hook failed open");
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// Auto-movie hook (Wave 3.6): a movie playback progress past the
/// configured minutes may request the next collection entry. The progress
/// args carry position ticks + the item runtime, so watched minutes fold
/// locally before the (async) automation check runs.
/// </summary>
public sealed class AutoMoviePlaybackProgressEvent : IEventConsumer<PlaybackProgressEventArgs>
{
    private readonly SeerrAutomationService _automations;
    private readonly ILogger<AutoMoviePlaybackProgressEvent> _logger;

    public AutoMoviePlaybackProgressEvent(SeerrAutomationService automations, ILogger<AutoMoviePlaybackProgressEvent> logger)
    {
        _automations = automations;
        _logger = logger;
    }

    public Task OnEvent(PlaybackProgressEventArgs? eventArgs)
    {
        try
        {
            if (eventArgs?.Item is Movie movie)
            {
                var userId = eventArgs.Session?.UserId ?? Guid.Empty;
                var positionTicks = eventArgs.PlaybackPositionTicks ?? 0;
                if (userId != Guid.Empty && positionTicks > 0)
                {
                    var watchedMinutes = positionTicks / (double)TimeSpan.TicksPerMinute;
                    _ = _automations.MaybeAutoRequestNextMovieAsync(
                        userId.ToString(), movie, watchedMinutes, System.Threading.CancellationToken.None);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "JellyPlay automations: auto-movie hook failed open");
        }

        return Task.CompletedTask;
    }
}
