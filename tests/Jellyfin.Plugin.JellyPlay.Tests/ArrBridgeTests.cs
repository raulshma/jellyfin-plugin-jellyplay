using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Services.Arr;
using Jellyfin.Plugin.JellyPlay.Services.Seerr;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.JellyPlay.Tests;

/// <summary>
/// Wave 2.3 *arr bridge: encrypted server storage (service + real SQLite +
/// real SecretBox), capability predicates, mapping CRUD/cascade, the pure
/// proxy rewrite, and the reachability probe over a fake transport.
/// </summary>
public sealed class ArrBridgeTests : TempDatabaseFixture
{
    private readonly SecretBox _box;
    private readonly FakeTimeProvider _clock = new();

    public ArrBridgeTests()
        : base("arr-bridge")
    {
        _box = SecretBox.LoadOrCreate(_tempDir);
    }

    private ArrBridgeService Service(ArrSender? sender = null)
        => new(_db, _box, sender ?? ((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))),
            NullLogger<ArrBridgeService>.Instance, _clock);

    private ArrProxyService Proxy(ArrSender? sender = null)
        => new(Service(sender), sender ?? ((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))),
            NullLogger<ArrProxyService>.Instance);

    [Fact]
    public void SchemaVersionIs10AndBridgeTablesExist()
    {
        // Schema pin ratchets with each migration: v11 Spoiler Guard (3.1), v12 Hidden Content (3.2), v13 Video Bookmarks (3.3), v14 Social (3.4), v15 Maintenance (3.5), v16 Watchlist retention (3.6).
        Assert.Equal(18, Jellyfin.Plugin.JellyPlay.Storage.JellyPlayDatabase.CurrentSchemaVersion);
        // Fresh fixture DB runs every migration; the tables answer queries.
        Assert.Empty(_db.GetArrServers());
        Assert.Empty(_db.GetArrPathMappings());
    }

    [Fact]
    public void SavedKeyIsEncryptedAtRestAndResolvesDecrypted()
    {
        var service = Service();
        var id = service.SaveServer(0, "Sonarr", "Main", "http://localhost:8989/", "s3cr3t-key", enabled: true);

        var row = _db.GetArrServer(id);
        Assert.NotNull(row);
        Assert.Equal("sonarr", row!.Kind);
        Assert.Equal("http://localhost:8989", row.BaseUrl);
        Assert.True(SecretBox.IsEncryptedPayload(row.ApiKeyEnc));
        Assert.DoesNotContain("s3cr3t-key", Encoding.UTF8.GetString(row.ApiKeyEnc!));

        var resolved = service.ResolveServer(id);
        Assert.Equal("s3cr3t-key", resolved!.ApiKey);

        var publicRow = Assert.Single(service.ListPublicServers());
        Assert.True(publicRow.HasApiKey);
        Assert.Equal(id, publicRow.Id);
    }

    [Fact]
    public void BlankKeyOnUpdateKeepsStoredKeyAndNewKeyReplaces()
    {
        var service = Service();
        var id = service.SaveServer(0, "radarr", "Main", "http://localhost:7878", "first-key", enabled: true);

        service.SaveServer(id, "radarr", "Renamed", "http://localhost:7878", null, enabled: true);
        Assert.Equal("first-key", service.ResolveServer(id)!.ApiKey);
        Assert.Equal("Renamed", service.ResolveServer(id)!.Name);

        service.SaveServer(id, "radarr", "Renamed", "http://localhost:7878", "second-key", enabled: true);
        Assert.Equal("second-key", service.ResolveServer(id)!.ApiKey);
    }

    [Fact]
    public void ValidationRejectsBadKindUrlNameAndKeylessCreate()
    {
        var service = Service();
        Assert.Throws<ArgumentException>(() => service.SaveServer(0, "lidarr", "X", "http://h:1", "k", true));
        Assert.Throws<ArgumentException>(() => service.SaveServer(0, "sonarr", "X", "localhost:8989", "k", true));
        Assert.Throws<ArgumentException>(() => service.SaveServer(0, "sonarr", " ", "http://h:1", "k", true));
        Assert.Throws<ArgumentException>(() => service.SaveServer(0, "sonarr", "X", "http://h:1", null, true));

        // Shoko may legitimately have no key; bazarr may not.
        var shokoId = service.SaveServer(0, "shoko", "Anime", "http://h:8111", null, enabled: true);
        Assert.False(service.ResolveServer(shokoId)!.ApiKey?.Length > 0);
        Assert.Throws<ArgumentException>(() => service.SaveServer(0, "bazarr", "Subs", "http://h:6767", "", true));
    }

    [Fact]
    public void CapabilityPredicatesFollowEnabledServersPerKind()
    {
        var service = Service();
        Assert.False(service.HasArrBridgeServers());
        Assert.False(service.HasShokoServers());

        var disabled = service.SaveServer(0, "radarr", "Off", "http://h:7878", "k", enabled: false);
        Assert.False(service.HasArrBridgeServers());

        service.SaveServer(disabled, "radarr", "Off", "http://h:7878", null, enabled: true);
        Assert.True(service.HasArrBridgeServers());
        Assert.False(service.HasShokoServers());

        service.SaveServer(0, "shoko", "Anime", "http://h:8111", null, enabled: true);
        Assert.True(service.HasShokoServers());
    }

    [Fact]
    public void ResolveServerReturnsNullForDisabledUnknownAndWrongKind()
    {
        var service = Service();
        var id = service.SaveServer(0, "sonarr", "Main", "http://h:8989", "k", enabled: false);
        Assert.Null(service.ResolveServer(id));
        Assert.Null(service.ResolveServer(9999));

        service.SaveServer(id, "sonarr", "Main", "http://h:8989", null, enabled: true);
        Assert.NotNull(service.ResolveServer(id));
        Assert.Null(service.ResolveServer(id, ArrKinds.Shoko));
    }

    [Fact]
    public void MappingsRoundTripTrimPathsAndCascadeOnServerDelete()
    {
        var service = Service();
        var id = service.SaveServer(0, "sonarr", "Main", "http://h:8989", "k", enabled: true);
        var mappingId = service.SaveMapping(0, id, "/media/anime/", "/tv/");

        var mapping = Assert.Single(service.ListPublicMappings(id));
        Assert.Equal("/media/anime", mapping.JellyfinPath);
        Assert.Equal("/tv", mapping.ArrPath);
        Assert.Equal(mappingId, mapping.Id);

        Assert.Throws<ArgumentException>(() => service.SaveMapping(0, 9999, "/a", "/b"));

        Assert.True(service.DeleteServer(id));
        Assert.Empty(service.ListPublicMappings());
        Assert.False(service.DeleteServer(id));
    }

    [Fact]
    public void ProxyRewriteTargetsKindRootsWithKindAuth()
    {
        var proxy = Proxy();
        var sonarr = new ArrServerResolved(1, ArrKinds.Sonarr, "S", "http://h:8989", "sonarr-key");
        using (var request = proxy.BuildOutboundRequest(sonarr, HttpMethod.Get, "queue", "?page=1"))
        {
            Assert.Equal("http://h:8989/api/v3/queue?page=1", request.RequestUri!.ToString());
            Assert.Equal("sonarr-key", Assert.Single(request.Headers.GetValues("X-Api-Key")));
        }

        var bazarr = new ArrServerResolved(2, ArrKinds.Bazarr, "B", "http://h:6767", "bazarr-key");
        using (var request = proxy.BuildOutboundRequest(bazarr, HttpMethod.Post, "/episodes/wanted", string.Empty))
        {
            Assert.Equal("http://h:6767/api/episodes/wanted", request.RequestUri!.ToString());
            Assert.Equal("bazarr-key", Assert.Single(request.Headers.GetValues("X-Api-Key")));
        }

        var shoko = new ArrServerResolved(3, ArrKinds.Shoko, "Sh", "http://h:8111", "shoko-key");
        using (var request = proxy.BuildOutboundRequest(shoko, HttpMethod.Get, "Episode", string.Empty))
        {
            Assert.Equal("http://h:8111/api/v3/Episode", request.RequestUri!.ToString());
            Assert.Equal("shoko-key", Assert.Single(request.Headers.GetValues("apikey")));
        }

        var keyless = new ArrServerResolved(4, ArrKinds.Shoko, "Sh", "http://h:8111", null);
        using (var request = proxy.BuildOutboundRequest(keyless, HttpMethod.Get, "Episode", string.Empty))
        {
            Assert.False(request.Headers.Contains("apikey"));
        }
    }

    [Fact]
    public async Task ProbeReportsReachableWithStatusAndCapturesKindRoute()
    {
        HttpRequestMessage? captured = null;
        ArrSender sender = (request, _) =>
        {
            captured = request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        };
        var service = Service(sender);
        var id = service.SaveServer(0, "radarr", "Main", "http://h:7878", "the-key", enabled: true);

        var probe = await service.ProbeAsync(id, CancellationToken.None);
        Assert.True(probe.Reachable);
        Assert.Equal(401, probe.StatusCode);
        Assert.Equal("http://h:7878/api/v3/system/status", captured!.RequestUri!.ToString());
        Assert.Equal("the-key", Assert.Single(captured.Headers.GetValues("X-Api-Key")));
        captured.Dispose();
    }

    [Fact]
    public async Task ProbeReportsUnreachableOnTransportFailureAndUnknownId()
    {
        ArrSender failing = (_, _) => throw new HttpRequestException("boom");
        var service = Service(failing);
        var id = service.SaveServer(0, "sonarr", "Main", "http://h:8989", "k", enabled: true);

        var down = await service.ProbeAsync(id, CancellationToken.None);
        Assert.False(down.Reachable);
        Assert.Null(down.StatusCode);

        var unknown = await service.ProbeAsync(4242, CancellationToken.None);
        Assert.False(unknown.Reachable);
    }
}
