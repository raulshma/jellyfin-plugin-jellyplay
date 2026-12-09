using System;
using System.Collections.Generic;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Services.Hidden;
using Jellyfin.Plugin.JellyPlay.Storage;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Jellyfin.Plugin.JellyPlay.Tests;

/// <summary>Wave 3.2 Hidden Content: store CRUD, scope sets, path-scope fold, payload transform, CW-on-resume clear.</summary>
public sealed class HiddenContentTests : TempDatabaseFixture
{
    private readonly FakeTimeProvider _clock = new();
    private readonly HiddenConfig _config = new();

    public HiddenContentTests() : base("hidden-content")
    {
    }

    private HiddenContentService Service() => new(_db, () => _config, _clock);

    [Fact]
    public void Hide_List_Unhide_Clear_RoundTrips()
    {
        var service = Service();
        Assert.NotNull(service.Hide("user1", "movie-1", "movie", scope: null, seriesId: null));
        Assert.NotNull(service.Hide("user1", "series-1", "series", "nextup", null));
        Assert.Equal(2, service.List("user1").Count);
        Assert.Single(service.List("user1", "nextup"));
        Assert.Empty(service.List("user2"));

        // Idempotent re-hide (same key) does not duplicate.
        Assert.NotNull(service.Hide("user1", "movie-1", "movie", "global", null));
        Assert.Equal(2, service.List("user1").Count);

        Assert.Equal(1, service.Unhide("user1", "movie-1"));
        Assert.Equal(0, service.Unhide("user1", "movie-1"));
        Assert.Equal(1, service.Clear("user1"));
        Assert.Empty(service.List("user1"));
    }

    [Fact]
    public void Hide_RejectsUnknownScopeAndType()
    {
        var service = Service();
        Assert.Null(service.Hide("user1", "x", "movie", "bogus-scope", null));
        Assert.Null(service.Hide("user1", "x", "bogus-type", "global", null));
        Assert.Null(service.Hide("user1", "", "movie", "global", null));
        Assert.Empty(service.List("user1"));
    }

    [Fact]
    public void Sets_GlobalPlusSurfaceScope_AndSeriesInheritance()
    {
        var service = Service();
        service.Hide("user1", "series-1", "series", "global", null);
        service.Hide("user1", "movie-2", "movie", "nextup", null);
        service.Hide("user1", "person-1", "person", "global", null);

        var nextUp = service.Sets("user1", JellyPlayDatabase.HiddenScopes.NextUp);
        Assert.Contains("series-1", nextUp.ItemIds);
        Assert.Contains("series-1", nextUp.SeriesIds);
        Assert.Contains("movie-2", nextUp.ItemIds);
        Assert.Contains("person-1", nextUp.PersonIds);

        // The continue-watching surface sees global only (not the nextup row).
        var cw = service.Sets("user1", JellyPlayDatabase.HiddenScopes.ContinueWatching);
        Assert.DoesNotContain("movie-2", cw.ItemIds);
        Assert.Contains("series-1", cw.ItemIds);
    }

    [Fact]
    public void ClearContinueWatchingOnResume_KeepsGlobalAndNextUp()
    {
        var service = Service();
        service.Hide("user1", "ep-1", "episode", "continuewatching", "series-1");
        service.Hide("user1", "ep-1", "episode", "nextup", "series-1");
        service.Hide("user1", "ep-1", "episode", "global", "series-1");

        Assert.Equal(1, service.ClearContinueWatchingOnResume("user1", "ep-1"));
        Assert.Equal(2, service.List("user1").Count);
        Assert.Empty(service.List("user1", "continuewatching"));
        Assert.Equal(2, service.List("user1", "nextup").Count + service.List("user1", "global").Count);
    }

    [Fact]
    public void ScopeForPath_FoldsSurfaces()
    {
        Assert.Equal("continuewatching", HiddenContentService.ScopeForPath("/Users/x/Items/Resume"));
        Assert.Equal("continuewatching", HiddenContentService.ScopeForPath("/Shows/NextUp".Replace("NextUp", "Resume")));
        Assert.Equal("nextup", HiddenContentService.ScopeForPath("/Shows/s1/NextUp"));
        Assert.Equal("home", HiddenContentService.ScopeForPath("/Users/x/Items/Latest"));
        Assert.Equal("home", HiddenContentService.ScopeForPath("/Library/Upcoming"));
        Assert.Equal("home", HiddenContentService.ScopeForPath("/Items/Suggestions"));
        Assert.Equal("global", HiddenContentService.ScopeForPath("/Items"));
        Assert.Equal("global", HiddenContentService.ScopeForPath("/Search/SearchHints"));
    }

    [Fact]
    public void Transform_DropsFromRootArrayQueryResultAndPeople()
    {
        var rootArray = JToken.Parse("""
            [
              { "Id": "keep-1", "Type": "Movie", "Name": "Keep" },
              { "Id": "hide-1", "Type": "Movie", "Name": "Hide" },
              { "Id": "ep-1", "Type": "Episode", "Name": "Child", "SeriesId": "series-1" }
            ]
            """);
        HiddenPayloadTransform.Apply(
            rootArray,
            new HashSet<string> { "hide-1" },
            new HashSet<string> { "series-1" },
            new HashSet<string>());
        var rootItems = (JArray)rootArray;
        Assert.Single(rootItems);
        Assert.Equal("keep-1", rootItems[0]!["Id"]!.Value<string>());

        var query = JToken.Parse("""
            {
              "Items": [
                { "Id": "keep-1", "Type": "Movie", "People": [
                    { "Id": "person-1", "Name": "Hidden Actor", "Type": "Actor" },
                    { "Id": "person-2", "Name": "Visible Actor", "Type": "Actor" }
                ] },
                { "Id": "hide-2", "Type": "Series", "Name": "Hidden Show" }
              ],
              "TotalRecordCount": 2
            }
            """);
        HiddenPayloadTransform.Apply(
            query,
            new HashSet<string> { "hide-2" },
            new HashSet<string>(),
            new HashSet<string> { "person-1" });
        var items = (JArray)query["Items"]!;
        Assert.Single(items);
        Assert.Equal(1, query["TotalRecordCount"]!.Value<int>());
        var people = (JArray)items[0]!["People"]!;
        Assert.Single(people);
        Assert.Equal("person-2", people[0]!["Id"]!.Value<string>());
    }

    [Fact]
    public void Transform_PersonRowsDropFromCastLists()
    {
        var payload = JToken.Parse("""
            {
              "Items": [
                { "Id": "person-1", "Type": "Person", "Name": "Hidden" },
                { "Id": "person-2", "Type": "Person", "Name": "Visible" }
              ],
              "TotalRecordCount": 2
            }
            """);
        HiddenPayloadTransform.Apply(
            payload,
            new HashSet<string>(),
            new HashSet<string>(),
            new HashSet<string> { "person-1" });
        var items = (JArray)payload["Items"]!;
        Assert.Single(items);
        Assert.Equal(1, payload["TotalRecordCount"]!.Value<int>());
    }
}
