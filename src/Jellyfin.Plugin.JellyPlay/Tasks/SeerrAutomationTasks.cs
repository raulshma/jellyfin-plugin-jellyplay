using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Services.Seerr;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Tasks;

/// <summary>Daily: deletes Seerr requests whose media is fully watched in Jellyfin (quota reclaim).</summary>
public sealed class AutoRequestRemovalTask : IScheduledTask
{
    private readonly SeerrAutomationService _automations;
    private readonly ILogger<AutoRequestRemovalTask> _logger;

    public AutoRequestRemovalTask(SeerrAutomationService automations, ILogger<AutoRequestRemovalTask> logger)
    {
        _automations = automations;
        _logger = logger;
    }

    public string Name => "JellyPlay: auto request removal";
    public string Key => "JellyPlay.AutoRequestRemoval";
    public string Description => "Deletes Seerr requests once the requested media is fully watched in Jellyfin.";
    public string Category => "JellyPlay";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var removed = await _automations.RunAutoRemovalAsync(cancellationToken);
        _logger.LogInformation("JellyPlay auto request removal finished: {Removed} requests deleted", removed);
        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        => [new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks }];
}

/// <summary>Daily: bidirectional Seerr watchlist ↔ Jellyfin likes sync for every linked user.</summary>
public sealed class WatchlistSyncTask : IScheduledTask
{
    private readonly SeerrAutomationService _automations;
    private readonly IUserManager _users;
    private readonly ILogger<WatchlistSyncTask> _logger;

    public WatchlistSyncTask(SeerrAutomationService automations, IUserManager users, ILogger<WatchlistSyncTask> logger)
    {
        _automations = automations;
        _users = users;
        _logger = logger;
    }

    public string Name => "JellyPlay: watchlist sync";
    public string Key => "JellyPlay.WatchlistSync";
    public string Description => "Syncs Seerr watchlists with Jellyfin likes under the configured retention policy.";
    public string Category => "JellyPlay";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var added = 0;
        var removed = 0;
        foreach (var user in _users.GetUsers())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (userAdded, userRemoved) = await _automations.SyncWatchlistForUserAsync(user.Id.ToString(), cancellationToken);
            added += userAdded;
            removed += userRemoved;
        }

        _logger.LogInformation("JellyPlay watchlist sync finished: {Added} added, {Removed} removed", added, removed);
        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        => [new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(5).Ticks }];
}

/// <summary>Daily: imports Jellyfin users missing from Seerr (blocked ids skipped).</summary>
public sealed class JellyseerrUserImportTask : IScheduledTask
{
    private readonly SeerrAutomationService _automations;
    private readonly ILogger<JellyseerrUserImportTask> _logger;

    public JellyseerrUserImportTask(SeerrAutomationService automations, ILogger<JellyseerrUserImportTask> logger)
    {
        _automations = automations;
        _logger = logger;
    }

    public string Name => "JellyPlay: Seerr user import";
    public string Key => "JellyPlay.SeerrUserImport";
    public string Description => "Creates Seerr accounts for Jellyfin users that do not have one yet (blocked ids excluded).";
    public string Category => "JellyPlay";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var created = await _automations.RunUserImportAsync(cancellationToken);
        _logger.LogInformation("JellyPlay Seerr user import finished: {Created} accounts created", created);
        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        => [new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(6).Ticks }];
}
