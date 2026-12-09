using System;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Services.Spoiler;

/// <summary>
/// S1E1 auto-protect hook (Wave 3.1): when playback starts on season 1
/// episode 1 and the series has zero played episodes for this user, the
/// series joins their guard list. Pure verdict:
/// <see cref="SpoilerGuardService.ShouldAutoProtectOnPlaybackStart"/>; this
/// consumer only gathers the facts (episode numbers + played count).
/// Fail-open: any host-API hiccup logs and moves on.
/// </summary>
public sealed class SpoilerPlaybackStartedEvent : IEventConsumer<PlaybackStartEventArgs>
{
    private readonly SpoilerGuardService _guard;
    private readonly Func<SpoilerConfig> _config;
    private readonly ILibraryManager _library;
    private readonly IUserDataManager _userData;
    private readonly IUserManager _users;
    private readonly ILogger<SpoilerPlaybackStartedEvent> _logger;

    public SpoilerPlaybackStartedEvent(
        SpoilerGuardService guard,
        Func<SpoilerConfig> config,
        ILibraryManager library,
        IUserDataManager userData,
        IUserManager users,
        ILogger<SpoilerPlaybackStartedEvent> logger)
    {
        _guard = guard;
        _config = config;
        _library = library;
        _userData = userData;
        _users = users;
        _logger = logger;
    }

    public Task OnEvent(PlaybackStartEventArgs? eventArgs)
    {
        try
        {
            if (eventArgs?.Item is not Episode episode)
            {
                return Task.CompletedTask;
            }

            var userId = eventArgs.Session?.UserId ?? Guid.Empty;
            if (userId == Guid.Empty)
            {
                return Task.CompletedTask;
            }

            var user = _users.GetUserById(userId);
            if (user is null)
            {
                return Task.CompletedTask;
            }

            var seasonNumber = episode.ParentIndexNumber;
            var items = _library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [Jellyfin.Data.Enums.BaseItemKind.Episode],
                ParentId = episode.SeriesId,
                Recursive = true
            });
            var played = items.OfType<Episode>().Count(candidate => _userData.GetUserData(user, candidate).Played);
            if (!SpoilerGuardService.ShouldAutoProtectOnPlaybackStart(_config(), seasonNumber, episode.IndexNumber, played))
            {
                return Task.CompletedTask;
            }

            var series = _library.GetItemById(episode.SeriesId) as Series;
            _guard.Protect(
                userId.ToString(),
                episode.SeriesId.ToString(),
                SpoilerGuardService.KindSeries,
                series?.ProviderIds.TryGetValue("Tmdb", out var tmdb) == true ? tmdb : null,
                series?.ProviderIds.TryGetValue("Tvdb", out var tvdb) == true ? tvdb : null);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Spoiler Guard S1E1 hook failed open");
        }

        return Task.CompletedTask;
    }
}
