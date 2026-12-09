using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Realtime;
using Jellyfin.Plugin.JellyPlay.Services.Admin;
using Jellyfin.Plugin.JellyPlay.Storage;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Jellyfin.Plugin.JellyPlay.Services.Maintenance;

/// <summary>
/// Maintenance Mode domain (Wave 3.5): manual + daily-scheduled windows,
/// crash-safe lock journaling (pre-lock policy facts written BEFORE any
/// account changes; startup recovery restores when no window is active),
/// SSE state broadcasts, and the 15-minute playback reminder cadence.
/// The scheduler (<see cref="MaintenanceScheduleService"/>) drives
/// <see cref="EvaluateAndApply"/> on a 30s tick; admin writes drive it
/// immediately.
/// </summary>
public sealed class MaintenanceService
{
    public const string ModeManual = "manual";
    public const string ModeDaily = "daily";

    public const string LockAccounts = "accounts";
    public const string LockRemote = "remote";
    public const string LockBoth = "both";

    public const string DefaultMessage = "Server maintenance in progress";

    /// <summary>Playback reminder cadence per user (15 minutes).</summary>
    public const long RemindCooldownMs = 15 * 60 * 1000;

    /// <summary>The evaluated window: active?, the admin message template, and the end instant (null = open-ended).</summary>
    public sealed record MaintenanceWindow(bool Active, string Message, long? EndsAtMs, string Mode);

    private static readonly MaintenanceWindow InactiveWindow = new(false, string.Empty, null, ModeManual);

    private readonly JellyPlayDatabase _db;
    private readonly Func<MaintenanceConfig> _config;
    private readonly SseHub _hub;
    private readonly AdminUsers _adminUsers;
    private readonly IUserManager? _users;
    private readonly ILogger<MaintenanceService> _logger;
    private readonly TimeProvider _clock;
    private readonly object _remindGate = new();
    private readonly Dictionary<string, long> _lastRemindedMs = new();
    private bool _lastBroadcastActive;

    public MaintenanceService(
        JellyPlayDatabase db,
        Func<MaintenanceConfig> config,
        SseHub hub,
        AdminUsers adminUsers,
        IUserManager? users = null,
        ILogger<MaintenanceService>? logger = null,
        TimeProvider? clock = null)
    {
        _db = db;
        _config = config;
        _hub = hub;
        _adminUsers = adminUsers;
        _users = users;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<MaintenanceService>.Instance;
        _clock = clock ?? TimeProvider.System;
    }

    public bool Enabled => _config().Enabled;

    // ── Window evaluation (pure folds) ────────────────────────────────────

    /// <summary>The window in force at <paramref name="now"/> (inactive when unconfigured/disabled/module-off).</summary>
    public MaintenanceWindow Evaluate(DateTimeOffset now)
    {
        if (!_config().Enabled)
        {
            return InactiveWindow;
        }

        var state = _db.GetMaintenanceState();
        if (state is null || !state.Enabled)
        {
            return InactiveWindow;
        }

        if (string.Equals(state.Mode, ModeDaily, StringComparison.OrdinalIgnoreCase))
        {
            var local = now.ToLocalTime();
            var minuteOfDay = local.Hour * 60 + local.Minute;
            if (!IsWithinDailyWindow(minuteOfDay, state.DailyStartMinute, state.DailyEndMinute))
            {
                return InactiveWindow with { Mode = ModeDaily };
            }

            return new MaintenanceWindow(true, state.Message, DailyWindowEndMs(local, state), ModeDaily);
        }

        // Manual: EndsAt 0 = open-ended.
        var manualEnd = state.EndsAt > 0 && now.ToUnixTimeMilliseconds() < state.EndsAt;
        var openEnded = state.EndsAt == 0;
        return manualEnd || openEnded
            ? new MaintenanceWindow(true, state.Message, state.EndsAt > 0 ? state.EndsAt : null, ModeManual)
            : InactiveWindow;
    }

    /// <summary>Daily-window membership (midnight-crossing aware); start == end is the empty window.</summary>
    public static bool IsWithinDailyWindow(int minuteOfDay, int startMinute, int endMinute)
    {
        if (startMinute == endMinute)
        {
            return false;
        }

        return startMinute < endMinute
            ? minuteOfDay >= startMinute && minuteOfDay < endMinute
            : minuteOfDay >= startMinute || minuteOfDay < endMinute;
    }

    /// <summary>
    /// Renders an admin message template: `{countdown}` → human remaining
    /// span ("2h 15m" / "45m" / "indefinite"), `{ends_at}` → local end
    /// timestamp. An empty template falls back to the default banner copy.
    /// </summary>
    public static string RenderMessage(string? template, long? endsAtMs, DateTimeOffset now)
    {
        var text = string.IsNullOrWhiteSpace(template) ? DefaultMessage : template!;
        var countdown = endsAtMs is null
            ? "indefinite"
            : FormatCountdown(Math.Max(0, endsAtMs.Value - now.ToUnixTimeMilliseconds()));
        var endsAt = endsAtMs is null
            ? "indefinite"
            : DateTimeOffset.FromUnixTimeMilliseconds(endsAtMs.Value).ToLocalTime()
                .ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        return text.Replace("{countdown}", countdown, StringComparison.Ordinal)
            .Replace("{ends_at}", endsAt, StringComparison.Ordinal);
    }

    /// <summary>Human remaining span: "2h 15m", "45m", or "30s" under a minute.</summary>
    public static string FormatCountdown(long remainingMs)
    {
        if (remainingMs <= 0)
        {
            return "now";
        }

        var totalSeconds = remainingMs / 1000;
        var hours = totalSeconds / 3600;
        var minutes = totalSeconds % 3600 / 60;
        var seconds = totalSeconds % 60;
        return hours > 0 ? $"{hours}h {minutes}m" : minutes > 0 ? $"{minutes}m" : $"{seconds}s";
    }

    private static long DailyWindowEndMs(DateTimeOffset local, MaintenanceStateRow state)
    {
        var endToday = new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, local.Offset)
            .AddMinutes(state.DailyEndMinute);
        var minuteOfDay = local.Hour * 60 + local.Minute;
        // In the evening leg of a crossing window the end is tomorrow.
        if (state.DailyStartMinute > state.DailyEndMinute && minuteOfDay >= state.DailyStartMinute)
        {
            endToday = endToday.AddDays(1);
        }

        return endToday.ToUnixTimeMilliseconds();
    }

    // ── Admin writes ──────────────────────────────────────────────────────

    /// <summary>Validates + persists a window, applies locks, broadcasts. Null = invalid input.</summary>
    public MaintenanceStateRow? SetWindow(
        bool enabled, string mode, string? message, long? endsAt,
        int? dailyStartMinute, int? dailyEndMinute, string? lockMode, IReadOnlyList<string>? userIds)
    {
        var normalizedMode = (mode ?? ModeManual).ToLowerInvariant();
        var normalizedLock = (lockMode ?? LockBoth).ToLowerInvariant();
        if (normalizedMode is not (ModeManual or ModeDaily)
            || normalizedLock is not (LockAccounts or LockRemote or LockBoth))
        {
            return null;
        }

        var row = new MaintenanceStateRow(
            enabled,
            normalizedMode,
            message ?? string.Empty,
            normalizedMode == ModeManual ? endsAt ?? 0 : 0,
            ClampMinute(dailyStartMinute ?? 0),
            ClampMinute(dailyEndMinute ?? 0),
            normalizedLock,
            System.Text.Json.JsonSerializer.Serialize(userIds ?? []),
            _clock.GetUtcNow().ToUnixTimeMilliseconds());
        _db.UpsertMaintenanceState(row);
        EvaluateAndApply();
        return row;
    }

    /// <summary>Disables the window (config row kept, enabled=false), restores locks, broadcasts.</summary>
    public void ClearWindow()
    {
        var state = _db.GetMaintenanceState();
        if (state is not null && state.Enabled)
        {
            _db.UpsertMaintenanceState(state with { Enabled = false, UpdatedAt = _clock.GetUtcNow().ToUnixTimeMilliseconds() });
        }

        EvaluateAndApply();
    }

    // ── Lock application / restore ────────────────────────────────────────

    /// <summary>
    /// One scheduler/admin pass: active window → journal + lock targets;
    /// inactive → restore from the journal. Broadcasts only on transitions.
    /// </summary>
    public void EvaluateAndApply()
    {
        if (!_config().Enabled)
        {
            return;
        }

        var now = _clock.GetUtcNow();
        var window = Evaluate(now);
        try
        {
            if (window.Active)
            {
                ApplyLocks(_db.GetMaintenanceState()!, now.ToUnixTimeMilliseconds());
            }
            else
            {
                RestoreLocks();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "JellyPlay maintenance: lock pass failed");
        }

        if (window.Active != _lastBroadcastActive)
        {
            _lastBroadcastActive = window.Active;
            PublishState(window, now);
        }
    }

    /// <summary>Crash recovery: a non-empty journal with no active window restores immediately.</summary>
    public void RecoverOnStartup()
    {
        if (!_config().Enabled)
        {
            return;
        }

        if (_db.GetMaintenanceLocks().Count == 0)
        {
            return;
        }

        var window = Evaluate(_clock.GetUtcNow());
        _lastBroadcastActive = window.Active;
        if (!window.Active)
        {
            _logger.LogWarning("JellyPlay maintenance: recovering {Count} journaled account locks from a previous run", _db.GetMaintenanceLocks().Count);
            RestoreLocks();
        }
    }

    /// <summary>The 15-minute per-user playback-reminder cadence (true = remind now).</summary>
    public bool ShouldRemind(string userId, long nowMs)
    {
        lock (_remindGate)
        {
            if (_lastRemindedMs.TryGetValue(userId, out var last) && nowMs - last < RemindCooldownMs)
            {
                return false;
            }

            _lastRemindedMs[userId] = nowMs;
            return true;
        }
    }

    /// <summary>Broadcasts the rendered state on the events stream (all connected clients).</summary>
    public void PublishState(MaintenanceWindow window, DateTimeOffset? now = null)
    {
        var at = now ?? _clock.GetUtcNow();
        var payload = new JObject
        {
            ["type"] = "maintenance",
            ["active"] = window.Active,
            ["message"] = RenderMessage(window.Message, window.EndsAtMs, at),
            ["endsAt"] = window.EndsAtMs,
            ["mode"] = window.Mode,
            ["ts"] = at.ToUnixTimeMilliseconds()
        };
        _hub.PublishAll(SseHub.EventsStream, "maintenance", payload.ToString(Formatting.None));
    }

    /// <summary>Targeted playback reminder to one user (the 15-minute cadence gate lives in <see cref="ShouldRemind"/>).</summary>
    public void PublishReminder(string userId, MaintenanceWindow window)
    {
        var at = _clock.GetUtcNow();
        var payload = new JObject
        {
            ["type"] = "maintenance-reminder",
            ["active"] = true,
            ["message"] = RenderMessage(window.Message, window.EndsAtMs, at),
            ["endsAt"] = window.EndsAtMs,
            ["ts"] = at.ToUnixTimeMilliseconds()
        };
        _hub.PublishToUser(SseHub.EventsStream, userId, "maintenance-reminder", payload.ToString(Formatting.None));
    }

    private void ApplyLocks(MaintenanceStateRow state, long nowMs)
    {
        if (_users is null)
        {
            return;
        }

        var selected = ParseUserIds(state.UserIdsJson);
        var adminIds = _adminUsers.AdminUserIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var journaled = _db.GetMaintenanceLocks().Select(row => row.UserId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var user in _users.GetUsers())
        {
            var userId = user.Id.ToString();
            if (adminIds.Contains(userId) || journaled.Contains(userId))
            {
                continue;
            }

            if (selected.Count > 0 && !selected.Contains(userId))
            {
                continue;
            }

            var dto = _users.GetUserDto(user, remoteEndPoint: null);
            var policy = dto.Policy;
            // Journal BEFORE the lock lands — a crash between the two still
            // restores the pre-lock facts on the next pass/startup.
            _db.AddMaintenanceLock(new MaintenanceLockRow(userId, policy.IsDisabled, policy.EnableRemoteAccess, nowMs));
            if (state.LockMode is LockAccounts or LockBoth)
            {
                policy.IsDisabled = true;
            }

            if (state.LockMode is LockRemote or LockBoth)
            {
                policy.EnableRemoteAccess = false;
            }

            _users.UpdatePolicyAsync(user.Id, policy).GetAwaiter().GetResult();
        }
    }

    private void RestoreLocks()
    {
        if (_users is null)
        {
            _db.ClearMaintenanceLocks();
            return;
        }

        foreach (var row in _db.GetMaintenanceLocks())
        {
            var restored = false;
            if (Guid.TryParse(row.UserId, out var guid))
            {
                var user = _users.GetUserById(guid);
                if (user is not null)
                {
                    var dto = _users.GetUserDto(user, remoteEndPoint: null);
                    dto.Policy.IsDisabled = row.WasDisabled;
                    dto.Policy.EnableRemoteAccess = row.WasRemoteEnabled;
                    _users.UpdatePolicyAsync(guid, dto.Policy).GetAwaiter().GetResult();
                    restored = true;
                }
            }

            // Deleted users restore trivially (nothing to unlock).
            _db.RemoveMaintenanceLock(row.UserId);
            _ = restored;
        }
    }

    private static int ClampMinute(int minute) => Math.Clamp(minute, 0, 1439);

    private static HashSet<string> ParseUserIds(string json)
    {
        try
        {
            var parsed = System.Text.Json.JsonSerializer.Deserialize<List<string>>(json) ?? [];
            return parsed.Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }
}
