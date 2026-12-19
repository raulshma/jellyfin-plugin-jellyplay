using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Services.Arr;
using Xunit;

namespace Jellyfin.Plugin.JellyPlay.Tests;

/// <summary>
/// The production *arr sender's timeout widening: interactive release
/// search (GET …/release) fans out to every indexer and answers well past
/// the pooled client's 15s budget, so only those requests get the 120s
/// timeout — every other call (including the fast POST grab to the same
/// path) keeps the shared budget.
/// </summary>
public sealed class ArrTransportTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }

    private sealed class StubFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private static (HttpClientArrSender Sender, HttpClient Client) Sender()
    {
        // Mirror the named pooled client's configuration.
        var client = new HttpClient(new StubHandler()) { Timeout = TimeSpan.FromSeconds(15) };
        return (new HttpClientArrSender(new StubFactory(client)), client);
    }

    [Fact]
    public async Task ReleaseSearchGetsTheLongTimeout()
    {
        var (sender, client) = Sender();
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://arr:8989/api/v3/release?episodeId=42");

        using var response = await sender.SendAsync(request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(120), client.Timeout);
    }

    [Fact]
    public async Task OrdinaryGetKeepsThePooledBudget()
    {
        var (sender, client) = Sender();
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://arr:8989/api/v3/series");

        await sender.SendAsync(request, CancellationToken.None);

        Assert.Equal(TimeSpan.FromSeconds(15), client.Timeout);
    }

    [Fact]
    public async Task ReleaseGrabPostKeepsThePooledBudget()
    {
        var (sender, client) = Sender();
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://arr:8989/api/v3/release");

        await sender.SendAsync(request, CancellationToken.None);

        Assert.Equal(TimeSpan.FromSeconds(15), client.Timeout);
    }
}
