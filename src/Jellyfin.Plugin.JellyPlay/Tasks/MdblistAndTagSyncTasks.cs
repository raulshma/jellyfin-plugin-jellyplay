using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Services.Arr;
using Jellyfin.Plugin.JellyPlay.Services.Ratings;
using Jellyfin.Plugin.JellyPlay.Services.Tags;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Tasks;

/// <summary>Daily: warms the MDBList ratings cache for library titles within the quota reserve.</summary>
public sealed class MdblistRatingsFetchTask : IScheduledTask
{
    private readonly MdblistSyncService _sync;
    private readonly ILogger<MdblistRatingsFetchTask> _logger;

    public MdblistRatingsFetchTask(MdblistSyncService sync, ILogger<MdblistRatingsFetchTask> logger)
    {
        _sync = sync;
        _logger = logger;
    }

    public string Name => "JellyPlay: MDBList ratings fetch";
    public string Key => "JellyPlay.MdblistRatingsFetch";
    public string Description => "Batch-fetches MDBList ratings for library titles, stopping at the configured quota reserve.";
    public string Category => "JellyPlay";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var fetched = await _sync.FetchMissingAsync(cancellationToken);
        _logger.LogInformation("JellyPlay MDBList fetch finished: {Fetched} titles fetched", fetched);
        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        => [new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(2).Ticks }];
}

/// <summary>Daily: copies cached MDBList scores into Jellyfin Community/Critic ratings (overwrite-guarded).</summary>
public sealed class MdblistRatingsSyncTask : IScheduledTask
{
    private readonly MdblistSyncService _sync;
    private readonly ILogger<MdblistRatingsSyncTask> _logger;

    public MdblistRatingsSyncTask(MdblistSyncService sync, ILogger<MdblistRatingsSyncTask> logger)
    {
        _sync = sync;
        _logger = logger;
    }

    public string Name => "JellyPlay: MDBList ratings sync";
    public string Key => "JellyPlay.MdblistRatingsSync";
    public string Description => "Sets Jellyfin Community/Critic ratings from cached MDBList data (fills empty fields unless overwrite is on).";
    public string Category => "JellyPlay";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var updated = await _sync.SyncFromCacheAsync(cancellationToken);
        _logger.LogInformation("JellyPlay MDBList sync finished: {Updated} items updated", updated);
        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        => [new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(2.5).Ticks }];
}

/// <summary>Daily: mirrors Sonarr/Radarr tags into Jellyfin item tags.</summary>
public sealed class ArrTagsSyncTask : IScheduledTask
{
    private readonly ArrTagsSyncService _sync;
    private readonly ILogger<ArrTagsSyncTask> _logger;

    public ArrTagsSyncTask(ArrTagsSyncService sync, ILogger<ArrTagsSyncTask> logger)
    {
        _sync = sync;
        _logger = logger;
    }

    public string Name => "JellyPlay: *arr tags sync";
    public string Key => "JellyPlay.ArrTagsSync";
    public string Description => "Mirrors Sonarr/Radarr tags onto library items as JE Arr Tag metadata tags.";
    public string Category => "JellyPlay";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var updated = await _sync.SyncAsync(cancellationToken);
        _logger.LogInformation("JellyPlay arr tags sync finished: {Updated} items updated", updated);
        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        => [new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks }];
}

/// <summary>Daily: mirrors each item's audio languages into Jellyfin metadata tags.</summary>
public sealed class AudioLanguageTagsSyncTask : IScheduledTask
{
    private readonly AudioLanguageTagSyncService _sync;
    private readonly ILogger<AudioLanguageTagsSyncTask> _logger;

    public AudioLanguageTagsSyncTask(AudioLanguageTagSyncService sync, ILogger<AudioLanguageTagsSyncTask> logger)
    {
        _sync = sync;
        _logger = logger;
    }

    public string Name => "JellyPlay: audio language tags sync";
    public string Key => "JellyPlay.AudioLanguageTagsSync";
    public string Description => "Writes each movie/series' audio languages as JE Language metadata tags.";
    public string Category => "JellyPlay";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var updated = await _sync.SyncAsync(cancellationToken);
        _logger.LogInformation("JellyPlay audio language tags sync finished: {Updated} items updated", updated);
        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        => [new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4.5).Ticks }];
}
