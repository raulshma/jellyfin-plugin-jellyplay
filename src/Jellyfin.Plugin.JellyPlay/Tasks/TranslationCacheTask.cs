using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Services.Reviews;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Tasks;

/// <summary>Weekly: prunes translation-cache rows older than 30 days (bounds the cache).</summary>
public sealed class ClearTranslationCacheTask : IScheduledTask
{
    private readonly TranslationService _translation;
    private readonly ILogger<ClearTranslationCacheTask> _logger;

    public ClearTranslationCacheTask(TranslationService translation, ILogger<ClearTranslationCacheTask> logger)
    {
        _translation = translation;
        _logger = logger;
    }

    public string Name => "JellyPlay: clear translation cache";
    public string Key => "JellyPlay.ClearTranslationCache";
    public string Description => "Prunes review-translation cache rows older than 30 days.";
    public string Category => "JellyPlay";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var deleted = _translation.ClearExpired(TimeSpan.FromDays(30));
        _logger.LogInformation("JellyPlay translation cache clear finished: {Deleted} rows pruned", deleted);
        progress.Report(100);
        return Task.CompletedTask;
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        => [new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromDays(7).Ticks }];
}
