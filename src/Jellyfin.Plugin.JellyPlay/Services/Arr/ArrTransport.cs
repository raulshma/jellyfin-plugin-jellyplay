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
/// returned response's lifetime. The one exception to the 15s budget is the
/// interactive release search (<c>GET …/release</c>): the service fans the
/// search out to every indexer and routinely answers past 15s, so those
/// requests get <see cref="ReleaseSearchTimeout"/> (the client carries the
/// matching read floor; grab answers immediately and stays on 15s).
/// </summary>
public delegate Task<HttpResponseMessage> ArrSender(HttpRequestMessage request, CancellationToken cancellationToken);

/// <summary>Production adapter for <see cref="ArrSender"/>.</summary>
public sealed class HttpClientArrSender
{
    /// <summary>Budget for interactive release searches — mirrors the client-side floor.</summary>
    public static readonly TimeSpan ReleaseSearchTimeout = TimeSpan.FromSeconds(120);

    private readonly IHttpClientFactory _httpFactory;

    public HttpClientArrSender(IHttpClientFactory httpFactory)
    {
        _httpFactory = httpFactory;
    }

    /// <summary>
    /// The slow fan-out: a GET whose path ends in the <c>release</c> segment
    /// (the proxy forwards under <c>/api/v3/release</c>). POST grabs to the
    /// same path answer immediately and keep the pooled client's budget.
    /// </summary>
    internal static bool IsReleaseSearch(HttpRequestMessage request)
    {
        if (request.Method != HttpMethod.Get || request.RequestUri is null)
        {
            return false;
        }

        var path = request.RequestUri.AbsolutePath.TrimEnd('/');
        return path.EndsWith("/release", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var client = _httpFactory.CreateClient("JellyPlayHttpClient");
        if (IsReleaseSearch(request))
        {
            // Per-instance timeout: CreateClient returns a fresh HttpClient
            // over the pooled handler, so this never widens the shared
            // client's 15s budget for other calls (the TranslationService
            // per-request override pattern).
            client.Timeout = ReleaseSearchTimeout;
        }

        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    }
}
