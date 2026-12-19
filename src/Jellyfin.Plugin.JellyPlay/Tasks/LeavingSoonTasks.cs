using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Services.LeavingSoon;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Tasks;

/// <summary>Daily: re-snapshots Maintainerr/Reclaimerr removals and re-patches tag-cache Leaving facts.</summary>
public sealed class RefreshLeavingSoonTagsTask : IScheduledTask
{
    private readonly LeavingSoonService _leavingSoon;
    private readonly ILogger<RefreshLeavingSoonTagsTask> _logger;

    public RefreshLeavingSoonTagsTask(LeavingSoonService leavingSoon, ILogger<RefreshLeavingSoonTagsTask> logger)
    {
        _leavingSoon = leavingSoon;
        _logger = logger;
    }

    public string Name => "JellyPlay: refresh leaving soon tags";
    public string Key => "JellyPlay.RefreshLeavingSoonTags";
    public string Description => "Re-reads Maintainerr/Reclaimerr removals and refreshes the Leaving facts in the tag cache.";
    public string Category => "JellyPlay";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var count = await _leavingSoon.RefreshAsync(cancellationToken);
        _logger.LogInformation("JellyPlay leaving-soon refresh finished: {Count} entries", count);
        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        => [new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(5).Ticks }];
}
