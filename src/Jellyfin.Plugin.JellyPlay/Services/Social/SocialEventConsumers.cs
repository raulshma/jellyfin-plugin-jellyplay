using System;
using System.Linq;
using System.Threading.Tasks;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Services.Social;

/// <summary>
/// Activity sightings from host playback stops (Wave 3.4): a stop at ≥5% of
/// runtime records a "watched" row. Fail-open like every consumer here.
/// </summary>
public sealed class PlaybackStoppedActivityConsumer : IEventConsumer<PlaybackStopEventArgs>
{
    private readonly SocialService _social;
    private readonly ILogger<PlaybackStoppedActivityConsumer> _logger;

    public PlaybackStoppedActivityConsumer(SocialService social, ILogger<PlaybackStoppedActivityConsumer> logger)
    {
        _social = social;
        _logger = logger;
    }

    public Task OnEvent(PlaybackStopEventArgs? eventArgs)
    {
        try
        {
            if (eventArgs?.Item is null)
            {
                return Task.CompletedTask;
            }

            var userId = eventArgs.Session?.UserId ?? eventArgs.Users?.FirstOrDefault()?.Id ?? Guid.Empty;
            if (userId == Guid.Empty)
            {
                return Task.CompletedTask;
            }

            var position = eventArgs.PlaybackPositionTicks
                ?? eventArgs.Session?.PlayState?.PositionTicks
                ?? 0;
            _social.RecordWatched(
                userId.ToString(),
                eventArgs.Item.Id.ToString(),
                eventArgs.Item.Name ?? string.Empty,
                position,
                eventArgs.Item.RunTimeTicks);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "JellyPlay activity: playback-stop sighting failed open");
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// Activity sightings from user-data saves (Wave 3.4): a save whose data is
/// favorited records a "favorited" row (the service de-dupes per hour).
/// </summary>
public sealed class UserDataSaveActivityConsumer : IEventConsumer<UserDataSaveEventArgs>
{
    private readonly SocialService _social;
    private readonly ILogger<UserDataSaveActivityConsumer> _logger;

    public UserDataSaveActivityConsumer(SocialService social, ILogger<UserDataSaveActivityConsumer> logger)
    {
        _social = social;
        _logger = logger;
    }

    public Task OnEvent(UserDataSaveEventArgs? eventArgs)
    {
        try
        {
            if (eventArgs?.Item is null || eventArgs.UserData is null || !eventArgs.UserData.IsFavorite)
            {
                return Task.CompletedTask;
            }

            var userId = eventArgs.UserId;
            if (userId == Guid.Empty)
            {
                return Task.CompletedTask;
            }

            _social.RecordFavorited(
                userId.ToString(),
                eventArgs.Item.Id.ToString(),
                eventArgs.Item.Name ?? string.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "JellyPlay activity: favorite sighting failed open");
        }

        return Task.CompletedTask;
    }
}
