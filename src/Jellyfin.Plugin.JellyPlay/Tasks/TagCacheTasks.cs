using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Services.Tags;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Tasks;

/// <summary>Daily: full tag-cache rebuild from current library metadata (the monitor keeps it fresh between runs).</summary>
public sealed class BuildTagCacheTask : IScheduledTask
{
    private readonly TagCacheService _tags;
    private readonly ILogger<BuildTagCacheTask> _logger;

    public BuildTagCacheTask(TagCacheService tags, ILogger<BuildTagCacheTask> logger)
    {
        _tags = tags;
        _logger = logger;
    }

    public string Name => "JellyPlay: build tag cache";
    public string Key => "JellyPlay.BuildTagCache";
    public string Description => "Rebuilds every extended-media-tag entry from current library metadata and streams.";
    public string Category => "JellyPlay";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var built = await _tags.BuildAllAsync(cancellationToken);
        _logger.LogInformation("JellyPlay tag cache rebuild finished: {Built} entries", built);
        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        => [new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(3).Ticks }];
}
