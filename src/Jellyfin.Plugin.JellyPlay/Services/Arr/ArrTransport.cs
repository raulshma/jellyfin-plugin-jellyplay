using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.JellyPlay.Services.Arr;

/// <summary>
/// Transport seam for the *arr bridge (the SeerrTransport pattern): issue one
/// prepared request against a configured *arr/Shoko instance; tests substitute
/// a fake, production uses the named pooled client with
/// <see cref="HttpCompletionOption.ResponseHeadersRead"/> so proxied bodies
/// stream instead of buffering inside the client's 15s budget. Callers own the
/// returned response's lifetime.
/// </summary>
public delegate Task<HttpResponseMessage> ArrSender(HttpRequestMessage request, CancellationToken cancellationToken);

/// <summary>Production adapter for <see cref="ArrSender"/>.</summary>
public sealed class HttpClientArrSender
{
    private readonly IHttpClientFactory _httpFactory;

    public HttpClientArrSender(IHttpClientFactory httpFactory)
    {
        _httpFactory = httpFactory;
    }

    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var client = _httpFactory.CreateClient("JellyPlayHttpClient");
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    }
}
