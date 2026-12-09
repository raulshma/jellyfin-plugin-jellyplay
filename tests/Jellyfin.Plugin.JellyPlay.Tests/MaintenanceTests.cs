using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Realtime;
using Jellyfin.Plugin.JellyPlay.Services.Admin;
using Jellyfin.Plugin.JellyPlay.Services.Maintenance;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Users;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using UserEntity = Jellyfin.Database.Implementations.Entities.User;

namespace Jellyfin.Plugin.JellyPlay.Tests;

/// <summary>Wave 3.5 Maintenance: window folds, message rendering, journaled lock/restore, crash recovery.</summary>
public sealed class MaintenanceTests : TempDatabaseFixture
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 5, 12, 0, 0, TimeSpan.Zero));
    private readonly MaintenanceConfig _config = new();
    private readonly FakeUserManager _users = new();

    public MaintenanceTests() : base("maintenance")
    {
        _users.AddUser(Guid.Parse("11111111-1111-1111-1111-111111111111"), "alice", disabled: false, remote: true);
        _users.AddUser(Guid.Parse("22222222-2222-2222-2222-222222222222"), "bob", disabled: true, remote: true);
        _users.AddUser(Guid.Parse("33333333-3333-3333-3333-333333333333"), "root", disabled: false, remote: true, admin: true);
    }

    private MaintenanceService Service() => new(
        _db,
        () => _config,
        new SseHub(NullLogger<SseHub>.Instance),
        new AdminUsers(_users, _clock),
        _users,
        NullLogger<MaintenanceService>.Instance,
        _clock);

    [Fact]
    public void DailyWindow_MidnightCrossing()
    {
        // 22:00 → 02:00 crossing window.
        Assert.True(MaintenanceService.IsWithinDailyWindow(22 * 60, 22 * 60, 2 * 60));
        Assert.True(MaintenanceService.IsWithinDailyWindow(23 * 60 + 59, 22 * 60, 2 * 60));
        Assert.True(MaintenanceService.IsWithinDailyWindow(0, 22 * 60, 2 * 60));
        Assert.True(MaintenanceService.IsWithinDailyWindow(119, 22 * 60, 2 * 60));
        Assert.False(MaintenanceService.IsWithinDailyWindow(120, 22 * 60, 2 * 60));
        Assert.False(MaintenanceService.IsWithinDailyWindow(12 * 60, 22 * 60, 2 * 60));
        // Plain window.
        Assert.True(MaintenanceService.IsWithinDailyWindow(60, 0, 120));
        Assert.False(MaintenanceService.IsWithinDailyWindow(120, 0, 120));
        // Empty window.
        Assert.False(MaintenanceService.IsWithinDailyWindow(60, 60, 60));
    }

    [Fact]
    public void RenderMessage_CountdownAndEndsAt()
    {
        var now = new DateTimeOffset(2026, 1, 5, 12, 0, 0, TimeSpan.Zero);
        var ends = now.AddHours(2).AddMinutes(15).ToUnixTimeMilliseconds();
        var rendered = MaintenanceService.RenderMessage("Back in {countdown} ({ends_at})", ends, now);
        Assert.Contains("Back in 2h 15m", rendered);
        Assert.DoesNotContain("{countdown}", rendered);
        Assert.DoesNotContain("{ends_at}", rendered);

        Assert.Equal("indefinite", MaintenanceService.RenderMessage("{countdown}", null, now));
        Assert.Equal(MaintenanceService.DefaultMessage, MaintenanceService.RenderMessage("", ends, now));
        Assert.Equal("45m", MaintenanceService.FormatCountdown(45 * 60 * 1000));
        Assert.Equal("30s", MaintenanceService.FormatCountdown(30_000));
    }

    [Fact]
    public void ManualWindow_LocksJournalRestores_AcrossClearAndRecovery()
    {
        var service = Service();
        var ends = _clock.GetUtcNow().AddHours(1).ToUnixTimeMilliseconds();
        var row = service.SetWindow(true, "manual", "Upgrading {countdown}", ends, null, null, "both", null);
        Assert.NotNull(row);

        // alice locked (was enabled), bob stays disabled (was already), root untouched.
        Assert.True(_users.PolicyOf("alice").IsDisabled);
        Assert.False(_users.PolicyOf("alice").EnableRemoteAccess);
        Assert.True(_users.PolicyOf("bob").IsDisabled);
        Assert.False(_users.PolicyOf("root").IsDisabled);
        Assert.True(_users.PolicyOf("root").EnableRemoteAccess);

        // Journal holds pre-lock facts for the two non-admins only.
        var journal = _db.GetMaintenanceLocks();
        Assert.Equal(2, journal.Count);
        Assert.Contains(journal, entry => entry.UserId.Contains("1111") && !entry.WasDisabled && entry.WasRemoteEnabled);
        Assert.Contains(journal, entry => entry.UserId.Contains("2222") && entry.WasDisabled && entry.WasRemoteEnabled);

        // Simulated crash: a fresh service recovers (window inactive in the
        // new row set after ClearWindow disables it) — first clear via the
        // original service to prove restore, journal empties.
        service.ClearWindow();
        Assert.False(_users.PolicyOf("alice").IsDisabled);
        Assert.True(_users.PolicyOf("alice").EnableRemoteAccess);
        Assert.True(_users.PolicyOf("bob").IsDisabled); // pre-lock state restored, not blanket-enabled
        Assert.Empty(_db.GetMaintenanceLocks());

        // Crash-recovery path: lock again, then a NEW service whose window is
        // no longer active restores from the journal alone.
        Assert.NotNull(service.SetWindow(true, "manual", "", ends, null, null, "accounts", null));
        Assert.True(_users.PolicyOf("alice").IsDisabled);
        Assert.Equal(2, _db.GetMaintenanceLocks().Count);
        _clock.Advance(TimeSpan.FromHours(2)); // window now expired
        var recovered = Service();
        recovered.RecoverOnStartup();
        Assert.False(_users.PolicyOf("alice").IsDisabled);
        Assert.Empty(_db.GetMaintenanceLocks());
    }

    [Fact]
    public void DailyWindow_EvaluatesByLocalClock()
    {
        var service = Service();
        // Local-clock evaluation: pin instants by LOCAL wall time so the
        // test is timezone-independent (noon inactive, 03:00 active).
        _clock.Set(new DateTimeOffset(new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Local)));
        Assert.NotNull(service.SetWindow(true, "daily", "", null, dailyStartMinute: 0, dailyEndMinute: 8 * 60, "remote", null));
        Assert.False(service.Evaluate(_clock.GetUtcNow()).Active);

        _clock.Set(new DateTimeOffset(new DateTime(2026, 1, 6, 3, 0, 0, DateTimeKind.Local)));
        var window = service.Evaluate(_clock.GetUtcNow());
        Assert.True(window.Active);
        Assert.NotNull(window.EndsAtMs);
        // End lands today 08:00 local.
        Assert.Equal(
            new DateTimeOffset(new DateTime(2026, 1, 6, 8, 0, 0, DateTimeKind.Local)).ToUnixTimeMilliseconds(),
            window.EndsAtMs);
    }

    [Fact]
    public void SetWindow_RejectsBadModeAndLockMode_ReminderCadence()
    {
        var service = Service();
        Assert.Null(service.SetWindow(true, "weekly", "", null, null, null, "both", null));
        Assert.Null(service.SetWindow(true, "manual", "", null, null, null, "everything", null));

        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        Assert.True(service.ShouldRemind("user1", now));
        Assert.False(service.ShouldRemind("user1", now + 60_000));
        Assert.True(service.ShouldRemind("user2", now + 60_000));
        Assert.True(service.ShouldRemind("user1", now + MaintenanceService.RemindCooldownMs + 1));
    }

    /// <summary>Minimal IUserManager fake: only the members the maintenance service calls behave; the rest throw.</summary>
    private sealed class FakeUserManager : IUserManager
    {
        private readonly Dictionary<Guid, UserEntity> _users = new();
        private readonly Dictionary<Guid, UserPolicy> _policies = new();

        public void AddUser(Guid id, string name, bool disabled, bool remote, bool admin = false)
        {
            var user = new UserEntity(name, "TestAuthProvider", "TestResetProvider")
            {
                Id = id,
            };
            if (admin)
            {
                user.Permissions.Add(new Permission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsAdministrator, true));
            }

            _users[id] = user;
            _policies[id] = new UserPolicy { IsDisabled = disabled, EnableRemoteAccess = remote };
        }

        public UserPolicy PolicyOf(string name) =>
            _policies[_users.Values.Single(u => u.Username == name).Id];

        public event EventHandler<Jellyfin.Data.Events.GenericEventArgs<UserEntity>>? OnUserUpdated
        {
            add { }
            remove { }
        }

        public IEnumerable<UserEntity> GetUsers() => _users.Values;
        public IEnumerable<Guid> GetUsersIds() => _users.Keys;
        public UserEntity? GetUserById(Guid id) => _users.GetValueOrDefault(id);
        public UserEntity? GetFirstUser() => _users.Values.FirstOrDefault();
        public UserEntity? GetUserByName(string name) =>
            _users.Values.FirstOrDefault(u => string.Equals(u.Username, name, StringComparison.OrdinalIgnoreCase));

        public MediaBrowser.Model.Dto.UserDto GetUserDto(UserEntity user, string? remoteEndPoint) =>
            new() { Id = user.Id, Name = user.Username, Policy = _policies[user.Id] };

        public Task UpdatePolicyAsync(Guid userId, UserPolicy policy)
        {
            _policies[userId] = policy;
            return Task.CompletedTask;
        }

        public Task InitializeAsync() => Task.CompletedTask;
        public Task RenameUser(Guid userId, string oldName, string newName) => throw new NotImplementedException();
        public Task UpdateUserAsync(UserEntity user) => throw new NotImplementedException();
        public Task<UserEntity> CreateUserAsync(string name) => throw new NotImplementedException();
        public Task DeleteUserAsync(Guid userId) => throw new NotImplementedException();
        public Task ResetPassword(Guid userId) => throw new NotImplementedException();
        public Task ChangePassword(Guid userId, string newPassword) => throw new NotImplementedException();
        public Task<UserEntity?> AuthenticateUser(string username, string password, string remoteEndPoint, bool isUserSession) => throw new NotImplementedException();
        public Task<MediaBrowser.Model.Users.ForgotPasswordResult> StartForgotPasswordProcess(string enteredUsername, bool isInNetwork) => throw new NotImplementedException();
        public Task<MediaBrowser.Model.Users.PinRedeemResult> RedeemPasswordResetPin(string pin) => throw new NotImplementedException();
        public MediaBrowser.Model.Dto.NameIdPair[] GetAuthenticationProviders() => throw new NotImplementedException();
        public MediaBrowser.Model.Dto.NameIdPair[] GetPasswordResetProviders() => throw new NotImplementedException();
        public Task UpdateConfigurationAsync(Guid userId, MediaBrowser.Model.Configuration.UserConfiguration config) => throw new NotImplementedException();
        public Task ClearProfileImageAsync(UserEntity user) => throw new NotImplementedException();
    }
}
