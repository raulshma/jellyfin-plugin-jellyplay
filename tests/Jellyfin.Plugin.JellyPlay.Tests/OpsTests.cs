using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Api;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Services.Ops;
using Jellyfin.Plugin.JellyPlay.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Jellyfin.Plugin.JellyPlay.Tests;

/// <summary>Wave 4.4 ops: branding CRUD + asset slots, cache epoch bump, usage counters/preview, session redaction fold, v23 migration.</summary>
public sealed class OpsTests : TempDatabaseFixture
{
    private readonly FakeTimeProvider _clock = new();

    public OpsTests() : base("ops")
    {
    }

    private string DbPath => Path.Combine(_tempDir, "plugins", "JellyPlay", "jellyplay_plugin.db");

    [Fact]
    public void Branding_SetGetAndAssetSlots()
    {
        var service = new BrandingService(_db, _clock);
        Assert.False(service.Get().Enabled);
        Assert.False(service.HasBranding);

        var saved = service.Set(true, " https://x/logo.svg ", "https://x/splash.png", "", "My Server");
        Assert.True(saved.Enabled);
        Assert.Equal("https://x/logo.svg", saved.LogoUrl);
        Assert.Null(saved.BannerUrl);
        Assert.Equal("My Server", saved.ServerName);
        Assert.True(service.HasBranding);
        Assert.Equal("https://x/splash.png", service.AssetUrl("splash"));
        Assert.Null(service.AssetUrl("banner"));
        Assert.Null(service.AssetUrl("bogus"));

        service.Set(false, "https://x/logo.svg", null, null, null);
        Assert.False(service.HasBranding);
        Assert.Null(service.Get().LogoUrl);
    }

    [Fact]
    public void AssetSlotFor_OnlyConfiguredSlotsResolve()
    {
        Assert.Equal("logo", BrandingAssetMiddleware.AssetSlotFor("/jellyplay/branding/assets/logo"));
        Assert.Equal("splash", BrandingAssetMiddleware.AssetSlotFor("/jellyplay/branding/assets/splash"));
        Assert.Null(BrandingAssetMiddleware.AssetSlotFor("/jellyplay/branding/assets/evil"));
        Assert.Null(BrandingAssetMiddleware.AssetSlotFor("/jellyplay/cache/epoch"));
        Assert.Null(BrandingAssetMiddleware.AssetSlotFor("/Items/123"));
    }

    [Fact]
    public void CacheEpoch_BumpsMonotonically()
    {
        var service = new CacheInvalidationService(_db, clock: _clock);
        Assert.Equal(0, service.CurrentEpoch());
        Assert.Equal(1, service.Invalidate());
        Assert.Equal(2, service.Invalidate());
        Assert.Equal(2, service.CurrentEpoch());
    }

    [Fact]
    public void UsageCounters_RecordPreviewAndPayloadShape()
    {
        var enabled = new UsageStatsConfig { Enabled = true };
        var service = new UsageEventCounterService(_db, () => enabled, clock: _clock);
        service.Record("playback_start");
        service.Record("playback_start");
        service.Record("  Search  ");
        service.Record("");

        var preview = service.Preview();
        Assert.Equal(2, preview.Events.Count);
        Assert.Contains(preview.Events, e => e.EventName == "playback_start" && e.Count == 2);
        Assert.Contains(preview.Events, e => e.EventName == "search" && e.Count == 1);
        Assert.Contains("\"playback_start\"", preview.PayloadJson);

        var disabled = new UsageEventCounterService(_db, () => new UsageStatsConfig(), clock: _clock);
        disabled.Record("playback_start");
        Assert.Equal(2, service.Preview().Events.Single(e => e.EventName == "playback_start").Count);
    }

    [Fact]
    public void SessionsFold_RedactsRemoteForNonAdmins()
    {
        var facts = new List<ActiveSessionsService.SessionFact>
        {
            new("u1", "Kai", "TV", "Jellyfin Web", "i1", "Film", "Movie", "Transcode",
                ["Deinterlacing"], 50, 100, false, "203.0.113.7:54321")
        };
        var admin = ActiveSessionsService.Fold(facts, viewerIsAdmin: true);
        Assert.Equal("203.0.113.7:54321", admin.Single().RemoteEndPoint);
        Assert.Equal(50, admin.Single().ProgressPercent);

        var user = ActiveSessionsService.Fold(facts, viewerIsAdmin: false);
        Assert.Null(user.Single().RemoteEndPoint);
    }

    [Fact]
    public void WhatsNew_EntriesCarryRouteKinds()
    {
        Assert.Contains(WhatsNewService.Entries, e => e.RouteKind == "media_tag_settings");
        Assert.All(WhatsNewService.Entries, e => Assert.False(string.IsNullOrWhiteSpace(e.RouteKind)));
    }

    [Fact]
    public void V22Database_MigratesToV23_OpsTablesUsable()
    {
        using (var first = new JellyPlayDatabase(_tempDir))
        {
            first.UpsertBrandingState(new Jellyfin.Plugin.JellyPlay.Storage.Models.BrandingStateRow(true, "l", "", "", "n", 1));
        }

        using (var raw = new SqliteConnection($"Filename={DbPath}"))
        {
            raw.Open();
            using var downgrade = raw.CreateCommand();
            downgrade.CommandText =
                "drop table if exists branding_state; drop table if exists cache_invalidation_state; drop table if exists usage_counters; pragma user_version = 22;";
            downgrade.ExecuteNonQuery();
        }

        using (var second = new JellyPlayDatabase(_tempDir))
        {
            Assert.Equal(JellyPlayDatabase.CurrentSchemaVersion, second.UserVersion);
            Assert.Null(second.GetBrandingState());
            second.UpsertBrandingState(new Jellyfin.Plugin.JellyPlay.Storage.Models.BrandingStateRow(true, "l2", "", "", "n2", 2));
            Assert.Equal("l2", second.GetBrandingState()!.LogoUrl);
            Assert.Equal(1, second.BumpCacheEpoch(3));
            second.IncrementUsageCounter("playback_start", "2026-12-10");
            Assert.Single(second.GetUsageCounters());
        }
    }
}
