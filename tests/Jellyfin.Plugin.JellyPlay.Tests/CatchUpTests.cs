using System;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Services.CatchUp;
using Jellyfin.Plugin.JellyPlay.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Jellyfin.Plugin.JellyPlay.Tests;

/// <summary>Wave 4.3 Catch Up: record validation, feed viewer scoping, undo semantics, summary folds, v18 migration.</summary>
public sealed class CatchUpTests : TempDatabaseFixture
{
    private readonly FakeTimeProvider _clock = new();
    private readonly CatchUpConfig _config = new();

    public CatchUpTests() : base("catchup")
    {
    }

    private CatchUpService Service() => new(_db, () => _config, clock: _clock);

    private string DbPath => Path.Combine(_tempDir, "plugins", "JellyPlay", "jellyplay_plugin.db");

    [Fact]
    public void Record_ValidationAndDismissedSet()
    {
        var service = Service();
        Assert.True(service.Record("u1", "a", "dismissed", "Film A"));
        Assert.True(service.Record("u1", "b", "watched", "Film B"));
        Assert.True(service.Record("u1", "a", "watchlisted", "Film A"));
        Assert.False(service.Record("u1", "a", "bogus", "Film A"));
        Assert.False(service.Record("u1", "", "watched", "x"));
        Assert.False(service.Record("", "a", "watched", "x"));

        Assert.Equal(["a"], service.GetDismissedItemIds("u1"));
        Assert.Empty(service.GetDismissedItemIds("u2"));
    }

    [Fact]
    public void Feed_NonAdminSeesOwn_AdminSeesFiltered()
    {
        var service = Service();
        service.Record("u1", "a", "watched", "Alpha");
        _clock.Advance(TimeSpan.FromMinutes(1));
        service.Record("u2", "b", "dismissed", "Beta");
        _clock.Advance(TimeSpan.FromMinutes(1));
        service.Record("u1", "c", "watchlisted", "Gamma");

        var own = service.GetFeed("u1", viewerIsAdmin: false, null, null, null, null, 50);
        Assert.Equal(2, own.Count);
        Assert.All(own, row => Assert.Equal("u1", row.UserId));

        var all = service.GetFeed("admin", viewerIsAdmin: true, null, null, null, null, 50);
        Assert.Equal(3, all.Count);

        var filtered = service.GetFeed("admin", viewerIsAdmin: true, "u2", "dismissed", null, null, 50);
        Assert.Single(filtered);
        Assert.Equal("Beta", filtered[0].ItemName);

        var searched = service.GetFeed("admin", viewerIsAdmin: true, null, null, "ph", null, 50);
        Assert.Single(searched);
    }

    [Fact]
    public void Undo_DeletesCallersNewestOnly()
    {
        var service = Service();
        service.Record("u1", "a", "watched", "Alpha");
        service.Record("u2", "b", "watched", "Beta");
        service.Record("u1", "c", "dismissed", "Gamma");

        Assert.True(service.Undo("u1"));
        Assert.Empty(service.GetDismissedItemIds("u1"));
        Assert.Single(service.GetFeed("u1", false, null, null, null, null, 50));

        Assert.True(service.Undo("u1"));
        Assert.Empty(service.GetFeed("u1", false, null, null, null, null, 50));
        Assert.False(service.Undo("u1"));

        // u2's row untouched.
        Assert.Single(service.GetFeed("u2", false, null, null, null, null, 50));
    }

    [Fact]
    public void Summary_PerUserTotalsAndTopTitles()
    {
        var service = Service();
        service.Record("u1", "a", "watched", "Alpha");
        service.Record("u1", "a", "watched", "Alpha");
        service.Record("u1", "b", "dismissed", "Beta");
        service.Record("u2", "a", "watched", "Alpha");
        service.Record("u2", "c", "watchlisted", "Gamma");

        var summary = service.GetSummary();
        Assert.Equal(2, summary.Users.Count);
        var u1 = summary.Users.Single(user => user.UserId == "u1");
        Assert.Equal(2, u1.Watched);
        Assert.Equal(1, u1.Dismissed);
        Assert.Equal(0, u1.Watchlisted);

        Assert.Equal("a", summary.TopWatched[0].ItemId);
        Assert.Equal(3, summary.TopWatched[0].Count);
        Assert.Equal("Beta", summary.TopDismissed.Single().Title);
        Assert.Equal("Gamma", summary.TopWatchlisted.Single().Title);
    }

    [Fact]
    public void V17Database_MigratesToV18_CatchUpTableUsable()
    {
        using (var first = new JellyPlayDatabase(_tempDir))
        {
            first.RecordCatchUp(new Jellyfin.Plugin.JellyPlay.Storage.Models.CatchUpLogRow(0, "u", "i", "n", "watched", 1), 5000);
        }

        using (var raw = new SqliteConnection($"Filename={DbPath}"))
        {
            raw.Open();
            using var downgrade = raw.CreateCommand();
            downgrade.CommandText = "drop table if exists catchup_log; pragma user_version = 17;";
            downgrade.ExecuteNonQuery();
        }

        using (var second = new JellyPlayDatabase(_tempDir))
        {
            Assert.Equal(18, JellyPlayDatabase.CurrentSchemaVersion);
            Assert.Equal(18, second.UserVersion);
            Assert.Empty(second.GetAllCatchUpLog());
            second.RecordCatchUp(new Jellyfin.Plugin.JellyPlay.Storage.Models.CatchUpLogRow(0, "u", "i", "n", "watched", 1), 5000);
            Assert.Single(second.GetAllCatchUpLog());
        }
    }
}
