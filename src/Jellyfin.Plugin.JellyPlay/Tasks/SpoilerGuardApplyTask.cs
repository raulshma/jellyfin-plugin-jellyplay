using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Services.Spoiler;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Tasks;

/// <summary>
/// "Apply to existing titles" sweep (Wave 3.1): promotes every pending
/// Seerr pre-arm whose item has arrived, and — when library-add
/// auto-protect is configured — protects matching existing titles for
/// every user. Runs daily and on demand from the dashboard; idempotent
/// (promotions consume their pending rows, protections upsert).
/// </summary>
public sealed class SpoilerGuardApplyTask : IScheduledTask
{
    private readonly SpoilerGuardService _guard;
    private readonly Func<SpoilerConfig> _config;
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly ILogger<SpoilerGuardApplyTask> _logger;

    public SpoilerGuardApplyTask(
        SpoilerGuardService guard,
        Func<SpoilerConfig> config,
        ILibraryManager library,
        IUserManager users,
        ILogger<SpoilerGuardApplyTask> logger)
    {
        _guard = guard;
        _config = config;
        _library = library;
        _users = users;
        _logger = logger;
    }

    public string Name => "JellyPlay: spoiler guard apply";
    public string Key => "JellyPlay.SpoilerGuardApply";
    public string Description => "Promotes pending Spoiler Guard pre-arms for arrived titles and applies configured auto-protect to the existing library.";
    public string Category => "JellyPlay";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var promoted = 0;
        var applied = 0;
        try
        {
            var config = _config();
            if (config.Enabled)
            {
                var items = _library.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = [Jellyfin.Data.Enums.BaseItemKind.Series, Jellyfin.Data.Enums.BaseItemKind.Movie],
                    Recursive = true
                });
                var users = _users.GetUsers().Select(user => user.Id.ToString()).ToList();
                foreach (var item in items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var kind = item is Series ? SpoilerGuardService.KindSeries : SpoilerGuardService.KindMovie;
                    var tmdb = item.ProviderIds.TryGetValue("Tmdb", out var tmdbValue) ? tmdbValue : null;
                    var tvdb = item.ProviderIds.TryGetValue("Tvdb", out var tvdbValue) ? tvdbValue : null;
                    var libraryId = item.GetTopParent()?.Id.ToString();
                    foreach (var userId in users)
                    {
                        if (_guard.PromotePending(userId, item.Id.ToString(), kind, tmdb, tvdb))
                        {
                            promoted++;
                        }
                        else if (SpoilerGuardService.ShouldAutoProtectOnLibraryAdd(config, kind, libraryId))
                        {
                            _guard.Protect(userId, item.Id.ToString(), kind, tmdb, tvdb);
                            applied++;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Spoiler Guard apply sweep failed");
            throw;
        }

        _logger.LogInformation("JellyPlay spoiler guard apply finished: {Promoted} promotions, {Applied} auto-protects", promoted, applied);
        progress.Report(100);
        return Task.CompletedTask;
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        => [new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromDays(1).Ticks }];
}
