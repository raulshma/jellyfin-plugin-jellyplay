using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Services.Ops;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Tasks;

/// <summary>Daily: posts the usage-statistics preview to the admin-configured endpoint (local-only when unset).</summary>
public sealed class UsageStatsSendTask : IScheduledTask
{
    private readonly UsageEventCounterService _usage;
    private readonly ILogger<UsageStatsSendTask> _logger;

    public UsageStatsSendTask(UsageEventCounterService usage, ILogger<UsageStatsSendTask> logger)
    {
        _usage = usage;
        _logger = logger;
    }

    public string Name => "JellyPlay: usage stats send";
    public string Key => "JellyPlay.UsageStatsSend";
    public string Description => "Posts the opt-in usage-statistics payload to the configured endpoint (no-op when unconfigured).";
    public string Category => "JellyPlay";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var sent = await _usage.SendAsync(cancellationToken);
        _logger.LogInformation("JellyPlay usage stats send finished: sent={Sent}", sent);
        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        => [new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks }];
}
