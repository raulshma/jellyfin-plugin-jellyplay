using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Services.Fetching;
using Jellyfin.Plugin.JellyPlay.Storage;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Jellyfin.Plugin.JellyPlay.Services.Seerr;

/// <summary>
/// Server-side Seerr automations (Wave 3.6): auto season/movie requests on
/// playback, auto request removal once watched, bidirectional watchlist
/// sync with retention proofs, debounced recently-added scans, and
/// Jellyfin→Seerr user import + permission audit. OFF by default
/// (automations act in users' names); every write rides the user's linked
/// Seerr session when one exists, admin reads ride the API key.
/// </summary>
public sealed class SeerrAutomationService
{
    public const string SourceSeerr = "seerr";
    public const string SourceJellyfin = "jellyfin";

    /// <summary>Watchlist sync retention window (24h) a removal proof stays authoritative.</summary>
    public static readonly TimeSpan RetentionWindow = TimeSpan.FromHours(24);

    private readonly JellyPlayDatabase _db;
    private readonly Func<AutomationsConfig> _automations;
    private readonly Func<SeerrConfig> _seerr;
    private readonly Func<RatingsConfig> _ratings;
    private readonly SeerrSender _sender;
    private readonly SeerrSessionService _sessions;
    private readonly ResilientFetcher? _fetcher;
    private readonly ILibraryManager? _library;
    private readonly IUserDataManager? _userData;
    private readonly IUserManager? _users;
    private readonly ILogger<SeerrAutomationService> _logger;
    private readonly TimeProvider _clock;

    public SeerrAutomationService(
        JellyPlayDatabase db,
        Func<AutomationsConfig> automations,
        Func<SeerrConfig> seerr,
        Func<RatingsConfig> ratings,
        SeerrSender sender,
        SeerrSessionService sessions,
        ResilientFetcher? fetcher = null,
        ILibraryManager? library = null,
        IUserDataManager? userData = null,
        IUserManager? users = null,
        ILogger<SeerrAutomationService>? logger = null,
        TimeProvider? clock = null)
    {
        _db = db;
        _automations = automations;
        _seerr = seerr;
        _ratings = ratings;
        _sender = sender;
        _sessions = sessions;
        _fetcher = fetcher;
        _library = library;
        _userData = userData;
        _users = users;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<SeerrAutomationService>.Instance;
        _clock = clock ?? TimeProvider.System;
    }

    public bool Enabled => _automations().Enabled && _sessions.IsConfigured;

    // ── Pure folds ────────────────────────────────────────────────────────

    /// <summary>
    /// Auto-season verdict: within the lookahead of the finale, and (when
    /// required) every prior episode played. [remainingAfterCurrent] counts
    /// unplayed episodes after the current one in the season.
    /// </summary>
    public static bool ShouldAutoRequestSeason(
        AutomationsConfig config, int remainingAfterCurrent, int priorPlayedCount, int priorEpisodeCount)
    {
        if (!config.AutoSeasonEnabled || remainingAfterCurrent > Math.Max(0, config.AutoSeasonLookaheadEpisodes))
        {
            return false;
        }

        return !config.AutoSeasonRequireAllPriorWatched || priorPlayedCount >= priorEpisodeCount;
    }

    /// <summary>Auto-movie verdict: watched minutes reached the threshold (release gating happens on the candidate pick).</summary>
    public static bool ShouldAutoRequestNextMovie(AutomationsConfig config, double watchedMinutes)
        => config.AutoMovieEnabled && watchedMinutes >= Math.Max(0, config.AutoMovieAfterMinutes);

    /// <summary>Removal-policy decision for one watchlist delta (which side's removal wins).</summary>
    public static bool RemovalAllowed(string policy, bool removedFromJellyfin, bool removedFromSeerr) => policy switch
    {
        "jellyfin" => removedFromJellyfin,
        "seerr" => removedFromSeerr,
        "both" => removedFromJellyfin && removedFromSeerr,
        _ => false // never / unknown
    };

    /// <summary>Watchlist item key shared by both sync directions ("tmdb:{id}" preferred, tvdb fallback).</summary>
    public static string WatchlistKey(string? mediaType, int? tmdbId, int? tvdbId)
        => tmdbId is > 0 ? $"tmdb:{tmdbId}" : tvdbId is > 0 ? $"tvdb:{tvdbId}" : string.Empty;

    // ── Auto season / movie (playback hooks call these) ───────────────────

    /// <summary>
    /// Playback-stop hook: an episode stop near the finale auto-requests the
    /// next season as the viewer (linked session required).
    /// </summary>
    public async Task MaybeAutoRequestSeasonAsync(string userId, Episode episode, CancellationToken cancellationToken)
    {
        var config = _automations();
        if (!Enabled || !config.AutoSeasonEnabled || _library is null || _userData is null || _users is null)
        {
            return;
        }

        try
        {
            var user = _users.GetUserById(Guid.Parse(userId));
            var seasonId = episode.FindSeasonId();
            if (user is null || seasonId == Guid.Empty)
            {
                return;
            }

            var seasonItems = _library.GetItemList(new InternalItemsQuery(user)
            {
                IncludeItemTypes = [Jellyfin.Data.Enums.BaseItemKind.Episode],
                ParentId = seasonId,
                Recursive = true
            }).OfType<Episode>().OrderBy(item => item.IndexNumber ?? int.MaxValue).ToList();
            var prior = seasonItems.Where(item => (item.IndexNumber ?? 0) < (episode.IndexNumber ?? 0)).ToList();
            var priorPlayed = prior.Count(item => _userData.GetUserData(user, item).Played);
            var remainingUnplayedAfter = seasonItems.Count(item =>
                (item.IndexNumber ?? 0) > (episode.IndexNumber ?? 0) && !_userData.GetUserData(user, item).Played);
            if (!ShouldAutoRequestSeason(config, remainingUnplayedAfter, priorPlayed, prior.Count))
            {
                return;
            }

            var nextSeason = (episode.ParentIndexNumber ?? 0) + 1;
            var series = _library.GetItemById(episode.SeriesId) as Series;
            var tmdbId = ProviderId(series, "Tmdb");
            if (tmdbId is null)
            {
                return;
            }

            await CreateRequestAsUserAsync(
                userId,
                new JObject
                {
                    ["mediaType"] = "tv",
                    ["mediaId"] = tmdbId,
                    ["seasons"] = new JArray(nextSeason)
                },
                cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "JellyPlay automations: auto-season check failed open");
        }
    }

    /// <summary>
    /// Playback-progress hook: a movie watched past the threshold requests
    /// the next released collection entry not yet in the library.
    /// </summary>
    public async Task MaybeAutoRequestNextMovieAsync(string userId, Movie movie, double watchedMinutes, CancellationToken cancellationToken)
    {
        var config = _automations();
        if (!Enabled || !ShouldAutoRequestNextMovie(config, watchedMinutes) || _fetcher is null)
        {
            return;
        }

        var tmdbKey = ProviderId(movie, "Tmdb");
        var apiKey = _ratings().TmdbApiKey;
        if (tmdbKey is null || string.IsNullOrEmpty(apiKey))
        {
            return;
        }

        try
        {
            var details = await _fetcher.GetOrFetchAsync<Newtonsoft.Json.Linq.JObject?>(
                $"tmdb-movie-{tmdbKey}",
                TimeSpan.FromDays(7),
                async (client, ct) =>
                {
                    var json = await client.GetStringAsync(
                        $"https://api.themoviedb.org/3/movie/{tmdbKey}?api_key={apiKey}", ct);
                    return JObject.Parse(json);
                },
                breaker: null);
            var collectionId = details?["belongs_to_collection"]?["id"]?.Value<int?>();
            if (collectionId is null)
            {
                return;
            }

            var collection = await _fetcher.GetOrFetchAsync<Newtonsoft.Json.Linq.JObject?>(
                $"tmdb-collection-{collectionId}",
                TimeSpan.FromDays(7),
                async (client, ct) =>
                {
                    var json = await client.GetStringAsync(
                        $"https://api.themoviedb.org/3/collection/{collectionId}?api_key={apiKey}", ct);
                    return JObject.Parse(json);
                },
                breaker: null);
            var candidate = NextCollectionCandidate(collection, tmdbKey, _clock.GetUtcNow());
            if (candidate is null)
            {
                return;
            }

            await CreateRequestAsUserAsync(
                userId,
                new JObject
                {
                    ["mediaType"] = "movie",
                    ["mediaId"] = candidate
                },
                cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "JellyPlay automations: auto-movie check failed open");
        }
    }

    /// <summary>
    /// The next collection candidate: the first part after the current movie
    /// (release-date order) with a past release date that is not already in
    /// the library (provider lookup). Pure over the collection payload +
    /// an in-library predicate, so the pick is testable without TMDB.
    /// </summary>
    public static int? NextCollectionCandidate(JObject? collection, string currentTmdbId, DateTimeOffset now, Func<int, bool>? inLibrary = null)
    {
        if (collection?["parts"] is not JArray parts)
        {
            return null;
        }

        var ordered = parts.OfType<JObject>()
            .Select(part => (
                Id: part["id"]?.Value<int>() ?? 0,
                Release: DateTimeOffset.TryParse(part["release_date"]?.Value<string>(), CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : (DateTimeOffset?)null))
            .Where(part => part.Id > 0)
            .OrderBy(part => part.Release ?? DateTimeOffset.MaxValue)
            .ToList();
        var currentIndex = ordered.FindIndex(part => part.Id.ToString(CultureInfo.InvariantCulture) == currentTmdbId);
        if (currentIndex < 0)
        {
            return null;
        }

        for (var i = currentIndex + 1; i < ordered.Count; i++)
        {
            var part = ordered[i];
            if (part.Release is null || part.Release > now)
            {
                continue;
            }

            if (inLibrary?.Invoke(part.Id) == true)
            {
                continue;
            }

            return part.Id;
        }

        return null;
    }

    // ── Scheduled cores (tasks call these) ────────────────────────────────

    /// <summary>
    /// Auto-removal: deletes Seerr requests whose media is fully watched in
    /// Jellyfin (movie played / every episode played). Returns the count.
    /// </summary>
    public async Task<int> RunAutoRemovalAsync(CancellationToken cancellationToken)
    {
        if (!Enabled || !_automations().AutoRemovalEnabled || _library is null || _userData is null || _users is null)
        {
            return 0;
        }

        var removed = 0;
        var requests = await ListSeerrRequestsAsync(cancellationToken);
        foreach (var request in requests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await IsRequestFullyWatchedAsync(request, cancellationToken))
            {
                if (await DeleteSeerrRequestAsync(request.Id, cancellationToken))
                {
                    removed++;
                }
            }
        }

        return removed;
    }

    /// <summary>
    /// Bidirectional watchlist sync for one user: Seerr watchlist ↔ Jellyfin
    /// likes, reconciled through the retention table so policy removals do
    /// not flap. Returns (added, removed) counts.
    /// </summary>
    public async Task<(int Added, int Removed)> SyncWatchlistForUserAsync(string userId, CancellationToken cancellationToken)
    {
        var config = _automations();
        if (!Enabled || !config.WatchlistSyncEnabled || _library is null || _userData is null || _users is null)
        {
            return (0, 0);
        }

        var user = _users.GetUserById(Guid.Parse(userId));
        if (user is null)
        {
            return (0, 0);
        }

        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var seerrKeys = await ListSeerrWatchlistAsync(userId, cancellationToken);
        var jellyfinKeys = JellyfinLikesKeys(user);
        var retention = _db.GetWatchlistRetention(userId)
            .GroupBy(row => row.ItemKey)
            .ToDictionary(group => group.Key, group => group.ToList());
        var added = 0;
        var removed = 0;

        // Seerr → Jellyfin: watchlisted on Seerr, missing here (and not a
        // fresh jellyfin-side removal) → like it in Jellyfin.
        foreach (var key in seerrKeys)
        {
            if (jellyfinKeys.Contains(key))
            {
                continue;
            }

            var jellyfinRemoval = retention.TryGetValue(key, out var rows)
                && rows.Any(row => row.Source == SourceJellyfin && now - row.Ts < RetentionWindow.TotalMilliseconds);
            if (jellyfinRemoval && RemovalAllowed(config.WatchlistRemovalPolicy, removedFromJellyfin: true, removedFromSeerr: false))
            {
                continue;
            }

            if (await LikeJellyfinItemAsync(user, key, like: true, cancellationToken))
            {
                added++;
                _db.UpsertWatchlistRetention(new WatchlistRetentionRow(userId, key, SourceSeerr, now));
            }
        }

        // Jellyfin → Seerr: liked here, missing on Seerr (and not a fresh
        // seerr-side removal) → add to the Seerr watchlist.
        foreach (var key in jellyfinKeys)
        {
            if (seerrKeys.Contains(key))
            {
                continue;
            }

            var seerrRemoval = retention.TryGetValue(key, out var rows)
                && rows.Any(row => row.Source == SourceSeerr && now - row.Ts < RetentionWindow.TotalMilliseconds);
            if (seerrRemoval && RemovalAllowed(config.WatchlistRemovalPolicy, removedFromJellyfin: false, removedFromSeerr: true))
            {
                continue;
            }

            if (await AddSeerrWatchlistAsync(userId, key, cancellationToken))
            {
                added++;
                _db.UpsertWatchlistRetention(new WatchlistRetentionRow(userId, key, SourceJellyfin, now));
            }
        }

        // Removals honored per policy: keys present on exactly one side with
        // a fresh retention proof of removal on that side propagate the
        // removal to the other side when the policy allows it.
        foreach (var (key, rows) in retention)
        {
            var freshJellyfinRemoval = rows.Any(row => row.Source == SourceJellyfin && now - row.Ts < RetentionWindow.TotalMilliseconds);
            var freshSeerrRemoval = rows.Any(row => row.Source == SourceSeerr && now - row.Ts < RetentionWindow.TotalMilliseconds);
            if (freshJellyfinRemoval && seerrKeys.Contains(key)
                && RemovalAllowed(config.WatchlistRemovalPolicy, removedFromJellyfin: true, removedFromSeerr: false))
            {
                if (await RemoveSeerrWatchlistAsync(userId, key, cancellationToken))
                {
                    removed++;
                }
            }

            if (freshSeerrRemoval && jellyfinKeys.Contains(key)
                && RemovalAllowed(config.WatchlistRemovalPolicy, removedFromJellyfin: false, removedFromSeerr: true))
            {
                if (await LikeJellyfinItemAsync(user, key, like: false, cancellationToken))
                {
                    removed++;
                }
            }
        }

        return (added, removed);
    }

    /// <summary>Imports Jellyfin users missing from Seerr (blocked ids skipped). Returns the created count.</summary>
    public async Task<int> RunUserImportAsync(CancellationToken cancellationToken)
    {
        var config = _automations();
        if (!Enabled || !config.UserImportEnabled || _users is null)
        {
            return 0;
        }

        var existing = await ListSeerrUsersAsync(cancellationToken);
        var knownJellyfinIds = existing.Select(entry => entry.JellyfinUserId).Where(id => !string.IsNullOrEmpty(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var blocked = config.BlockedUserIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var created = 0;
        foreach (var user in _users.GetUsers())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var jellyfinId = user.Id.ToString();
            if (knownJellyfinIds.Contains(jellyfinId) || blocked.Contains(jellyfinId))
            {
                continue;
            }

            if (await CreateSeerrUserAsync(user.Username, jellyfinId, cancellationToken))
            {
                created++;
            }
        }

        return created;
    }

    /// <summary>
    /// Permission audit: per Jellyfin user, whether a Seerr account exists
    /// and whether its permission flag disagrees with Jellyfin admin-ness.
    /// </summary>
    public async Task<IReadOnlyList<Api.SeerrPermissionAuditEntry>> GetPermissionAuditAsync(CancellationToken cancellationToken)
    {
        if (!Enabled || _users is null)
        {
            return [];
        }

        var seerrUsers = await ListSeerrUsersAsync(cancellationToken);
        var byJellyfinId = seerrUsers
            .Where(entry => !string.IsNullOrEmpty(entry.JellyfinUserId))
            .GroupBy(entry => entry.JellyfinUserId!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var rows = new List<Api.SeerrPermissionAuditEntry>();
        foreach (var user in _users.GetUsers())
        {
            var jellyfinId = user.Id.ToString();
            var isAdmin = user.HasPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsAdministrator);
            byJellyfinId.TryGetValue(jellyfinId, out var seerrUser);
            rows.Add(new Api.SeerrPermissionAuditEntry(
                jellyfinId,
                user.Username,
                isAdmin,
                seerrUser is not null,
                seerrUser?.Username,
                seerrUser?.Permissions,
                seerrUser is not null && isAdmin != IsSeerrAdmin(seerrUser.Permissions)));
        }

        return rows;
    }

    /// <summary>Debounced recently-added scan trigger (best-effort admin-key call).</summary>
    public async Task TriggerRecentlyAddedScanAsync(CancellationToken cancellationToken)
    {
        if (!Enabled)
        {
            return;
        }

        try
        {
            using var response = await SendSeerrAdminAsync(
                HttpMethod.Post, "/api/v1/settings/recently-added-scan", null, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug("JellyPlay automations: recently-added scan answered {Status}", (int)response.StatusCode);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "JellyPlay automations: recently-added scan failed open");
        }
    }

    // ── Seerr transport ───────────────────────────────────────────────────

    private sealed record SeerrRequestInfo(long Id, string? MediaType, int? TmdbId, int? TvdbId);
    private sealed record SeerrUserInfo(string? Username, string? JellyfinUserId, int? Permissions);

    private async Task<HttpResponseMessage> SendSeerrAdminAsync(
        HttpMethod method, string path, string? jsonBody, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(method, _sessions.ServerUrl + path);
        request.Headers.TryAddWithoutValidation("X-Api-Key", _seerr().ApiKey);
        if (jsonBody is not null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        return await _sender(request, null, cancellationToken);
    }

    private async Task<HttpResponseMessage?> SendSeerrAsUserAsync(
        string userId, HttpMethod method, string path, string? jsonBody, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(method, _sessions.ServerUrl + path);
        if (!_sessions.TryApplySession(userId, request))
        {
            return null; // no linked Seerr session for this user — automations skip them
        }

        if (jsonBody is not null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        return await _sender(request, null, cancellationToken);
    }

    private async Task<bool> CreateRequestAsUserAsync(string userId, JObject body, CancellationToken cancellationToken)
    {
        using var response = await SendSeerrAsUserAsync(
            userId, HttpMethod.Post, "/api/v1/request", body.ToString(Formatting.None), cancellationToken);
        return response?.IsSuccessStatusCode == true;
    }

    private async Task<IReadOnlyList<SeerrRequestInfo>> ListSeerrRequestsAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendSeerrAdminAsync(
                HttpMethod.Get, "/api/v1/request?take=100&skip=0", null, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return [];
            }

            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            var root = JObject.Parse(text);
            var results = root["results"] as JArray ?? [];
            return results.OfType<JObject>().Select(obj => new SeerrRequestInfo(
                obj["id"]?.Value<long>() ?? 0,
                obj["media"]?["mediaType"]?.Value<string>() ?? obj["mediaType"]?.Value<string>(),
                obj["media"]?["tmdbId"]?.Value<int?>() ?? obj["tmdbId"]?.Value<int?>(),
                obj["media"]?["tvdbId"]?.Value<int?>() ?? obj["tvdbId"]?.Value<int?>())).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "JellyPlay automations: request list failed open");
            return [];
        }
    }

    private async Task<bool> DeleteSeerrRequestAsync(long id, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendSeerrAdminAsync(
                HttpMethod.Delete, $"/api/v1/request/{id}", null, cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "JellyPlay automations: request delete failed open");
            return false;
        }
    }

    private async Task<bool> IsRequestFullyWatchedAsync(SeerrRequestInfo request, CancellationToken cancellationToken)
    {
        if (_library is null || _userData is null)
        {
            return false;
        }

        var item = FindItemByProvider(request.TmdbId, request.TvdbId);
        if (item is null)
        {
            return false;
        }

        // Any Jellyfin user having watched it all frees the quota (JE semantics are
        // requester-scoped; the server-side pass approximates with any-user-watched).
        foreach (var user in _users?.GetUsers() ?? [])
        {
            if (IsFullyWatched(user, item))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsFullyWatched(Jellyfin.Database.Implementations.Entities.User user, BaseItem item)
    {
        if (_userData is null || _library is null)
        {
            return false;
        }

        if (item is Movie)
        {
            return _userData.GetUserData(user, item).Played;
        }

        if (item is Series series)
        {
            var episodes = _library.GetItemList(new InternalItemsQuery(user)
            {
                IncludeItemTypes = [Jellyfin.Data.Enums.BaseItemKind.Episode],
                ParentId = series.Id,
                Recursive = true
            }).OfType<Episode>().Where(episode => !episode.IsVirtualItem).ToList();
            return episodes.Count > 0 && episodes.All(episode => _userData.GetUserData(user, episode).Played);
        }

        return _userData.GetUserData(user, item).Played;
    }

    private async Task<IReadOnlySet<string>> ListSeerrWatchlistAsync(string userId, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendSeerrAsUserAsync(
                userId, HttpMethod.Get, "/api/v1/watchlist?take=100&skip=0", null, cancellationToken);
            if (response is null || !response.IsSuccessStatusCode)
            {
                return new HashSet<string>();
            }

            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            var rootToken = JToken.Parse(text);
            var results = rootToken["results"] as JArray ?? rootToken as JArray ?? [];
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in results.OfType<JObject>())
            {
                var key = WatchlistKey(
                    entry["mediaType"]?.Value<string>(),
                    entry["tmdbId"]?.Value<int?>() ?? entry["mediaId"]?.Value<int?>(),
                    entry["tvdbId"]?.Value<int?>());
                if (!string.IsNullOrEmpty(key))
                {
                    keys.Add(key);
                }
            }

            return keys;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "JellyPlay automations: watchlist list failed open");
            return new HashSet<string>();
        }
    }

    private async Task<bool> AddSeerrWatchlistAsync(string userId, string itemKey, CancellationToken cancellationToken)
    {
        var (prefix, id) = SplitKey(itemKey);
        if (id is null)
        {
            return false;
        }

        var body = new JObject { ["mediaId"] = id, ["mediaType"] = SeerrMediaType(prefix) };
        using var response = await SendSeerrAsUserAsync(
            userId, HttpMethod.Post, "/api/v1/watchlist", body.ToString(Formatting.None), cancellationToken);
        return response?.IsSuccessStatusCode == true;
    }

    private async Task<bool> RemoveSeerrWatchlistAsync(string userId, string itemKey, CancellationToken cancellationToken)
    {
        var (prefix, id) = SplitKey(itemKey);
        if (id is null)
        {
            return false;
        }

        var body = new JObject { ["mediaId"] = id, ["mediaType"] = SeerrMediaType(prefix) };
        using var response = await SendSeerrAsUserAsync(
            userId, HttpMethod.Delete, "/api/v1/watchlist", body.ToString(Formatting.None), cancellationToken);
        return response?.IsSuccessStatusCode == true;
    }

    private async Task<IReadOnlyList<SeerrUserInfo>> ListSeerrUsersAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendSeerrAdminAsync(
                HttpMethod.Get, "/api/v1/user?take=1000&skip=0", null, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return [];
            }

            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            var root = JObject.Parse(text);
            var results = root["results"] as JArray ?? [];
            return results.OfType<JObject>().Select(obj => new SeerrUserInfo(
                obj["username"]?.Value<string>(),
                obj["jellyfinUserId"]?.Value<string>(),
                obj["permissions"]?.Value<int?>())).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "JellyPlay automations: user list failed open");
            return [];
        }
    }

    private async Task<bool> CreateSeerrUserAsync(string username, string jellyfinUserId, CancellationToken cancellationToken)
    {
        try
        {
            var body = new JObject
            {
                ["username"] = username,
                ["jellyfinUserId"] = jellyfinUserId,
                ["userType"] = "JELLYFIN",
                ["permissions"] = 0
            };
            using var response = await SendSeerrAdminAsync(
                HttpMethod.Post, "/api/v1/user", body.ToString(Formatting.None), cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "JellyPlay automations: user create failed open");
            return false;
        }
    }

    // ── Jellyfin-side helpers ─────────────────────────────────────────────

    private HashSet<string> JellyfinLikesKeys(Jellyfin.Database.Implementations.Entities.User user)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_library is null || _userData is null)
        {
            return keys;
        }

        var items = _library.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes =
            [
                Jellyfin.Data.Enums.BaseItemKind.Movie,
                Jellyfin.Data.Enums.BaseItemKind.Series,
                Jellyfin.Data.Enums.BaseItemKind.Episode
            ],
            Recursive = true,
            Limit = 5000
        });
        foreach (var item in items)
        {
            if (_userData.GetUserData(user, item).Likes == true)
            {
                var key = WatchlistKey(
                    null,
                    int.TryParse(ProviderId(item, "Tmdb"), out var tmdb) ? tmdb : null,
                    int.TryParse(ProviderId(item, "Tvdb"), out var tvdb) ? tvdb : null);
                if (!string.IsNullOrEmpty(key))
                {
                    keys.Add(key);
                }
            }
        }

        return keys;
    }

    private Task<bool> LikeJellyfinItemAsync(
        Jellyfin.Database.Implementations.Entities.User user, string itemKey, bool like, CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        if (_library is null || _userData is null)
        {
            return Task.FromResult(false);
        }

        var (prefix, id) = SplitKey(itemKey);
        var item = prefix == "tmdb"
            ? FindItemByProvider(id, null)
            : FindItemByProvider(null, id);
        if (item is null)
        {
            return Task.FromResult(false);
        }

        _userData.SaveUserData(
            user,
            item,
            new MediaBrowser.Model.Dto.UpdateUserItemDataDto { Likes = like },
            MediaBrowser.Model.Entities.UserDataSaveReason.UpdateUserRating);
        return Task.FromResult(true);
    }

    private BaseItem? FindItemByProvider(int? tmdbId, int? tvdbId)
    {
        if (_library is null)
        {
            return null;
        }

        var items = _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes =
            [
                Jellyfin.Data.Enums.BaseItemKind.Movie,
                Jellyfin.Data.Enums.BaseItemKind.Series
            ],
            Recursive = true,
            Limit = 5000
        });
        return items.FirstOrDefault(item =>
            (tmdbId is > 0 && ProviderId(item, "Tmdb") == tmdbId.Value.ToString(CultureInfo.InvariantCulture)) ||
            (tvdbId is > 0 && ProviderId(item, "Tvdb") == tvdbId.Value.ToString(CultureInfo.InvariantCulture)));
    }

    private static string? ProviderId(BaseItem? item, string kind)
        => item is not null && item.ProviderIds.TryGetValue(kind, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;

    private static (string Prefix, int? Id) SplitKey(string itemKey)
    {
        var parts = itemKey.Split(':', 2);
        if (parts.Length != 2 || !int.TryParse(parts[1], out var id))
        {
            return (string.Empty, null);
        }

        return (parts[0].ToLowerInvariant(), id);
    }

    /// <summary>Seerr media type for a watchlist key prefix (tmdb keys are movies; tvdb keys are shows).</summary>
    private static string SeerrMediaType(string prefix) => prefix == "tmdb" ? "movie" : "tv";

    private static bool IsSeerrAdmin(int? permissions) => permissions is > 0 && (permissions.Value & 1) != 0;
}
