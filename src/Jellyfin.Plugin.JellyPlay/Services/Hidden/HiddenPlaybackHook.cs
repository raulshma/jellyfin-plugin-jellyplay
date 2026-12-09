using System;
using System.Threading.Tasks;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Services.Hidden;

/// <summary>
/// CW-on-resume clear (Wave 3.2): starting playback of an item lifts its
/// continue-watching-scoped suppression (the user is watching again);
/// global and Next Up suppressions survive. Fail-open.
/// </summary>
public sealed class HiddenPlaybackStartedEvent : IEventConsumer<PlaybackStartEventArgs>
{
    private readonly HiddenContentService _hidden;
    private readonly ILogger<HiddenPlaybackStartedEvent> _logger;

    public HiddenPlaybackStartedEvent(HiddenContentService hidden, ILogger<HiddenPlaybackStartedEvent> logger)
    {
        _hidden = hidden;
        _logger = logger;
    }

    public Task OnEvent(PlaybackStartEventArgs? eventArgs)
    {
        try
        {
            var itemId = eventArgs?.Item?.Id;
            var userId = eventArgs?.Session?.UserId;
            if (itemId is not null && userId is not null && userId.Value != Guid.Empty)
            {
                _hidden.ClearContinueWatchingOnResume(userId.Value.ToString(), itemId.Value.ToString());
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Hidden Content CW-on-resume clear failed open");
        }

        return Task.CompletedTask;
    }
}
