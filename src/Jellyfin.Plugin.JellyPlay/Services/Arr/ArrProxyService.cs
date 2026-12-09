using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Services.Arr;

/// <summary>
/// Catch-all *arr/Shoko proxy: streams client requests to the addressed
/// configured instance with the server-side decrypted key — the plugin is the
/// auth boundary, keys never reach clients (the Seerr proxy's shape, per-server
/// instead of per-user). Sonarr/Radarr forward under <c>/api/v3</c> with
/// <c>X-Api-Key</c>, Bazarr under <c>/api</c> with <c>X-Api-Key</c>, Shoko
/// under <c>/api/v3</c> with <c>apikey</c>. Request rewriting is a pure
/// internal step so the boundary is testable without a host.
/// </summary>
public sealed class ArrProxyService
{
    private readonly ArrBridgeService _bridge;
    private readonly ArrSender _sender;
    private readonly ILogger<ArrProxyService> _logger;

    private static readonly string[] ForwardedHeaders =
    [
        "Accept", "Content-Type", "Accept-Language"
    ];

    public ArrProxyService(ArrBridgeService bridge, ArrSender sender, ILogger<ArrProxyService> logger)
    {
        _bridge = bridge;
        _sender = sender;
        _logger = logger;
    }

    /// <summary>
    /// Streams one proxied call. <paramref name="requiredKind"/> pins the
    /// addressed server to a kind (the Shoko controller passes
    /// <see cref="ArrKinds.Shoko"/>); a mismatch answers exactly like an
    /// unknown id — 503 <c>arr-not-configured</c> through the gate.
    /// </summary>
    public async Task ProxyAsync(HttpContext context, long serverId, string path, string? requiredKind, CancellationToken cancellationToken)
    {
        var server = _bridge.ResolveServer(serverId, requiredKind);
        if (server is null)
        {
            await JellyPlayResponses.WriteErrorAsync(
                context.Response, StatusCodes.Status503ServiceUnavailable, "arr-not-configured", cancellationToken);
            return;
        }

        var request = context.Request;
        var method = new HttpMethod(request.Method);
        var outbound = BuildOutboundRequest(server, method, path, request.QueryString.ToString());
        foreach (var header in ForwardedHeaders)
        {
            if (request.Headers.TryGetValue(header, out var values))
            {
                outbound.Headers.TryAddWithoutValidation(header, values.ToString());
            }
        }

        if (request.ContentLength is > 0 || (request.ContentType is not null && method != HttpMethod.Get && method != HttpMethod.Delete))
        {
            outbound.Content = new StreamContent(request.Body);
            if (request.ContentType is not null)
            {
                outbound.Content.Headers.TryAddWithoutValidation("Content-Type", request.ContentType);
            }
        }

        try
        {
            using var response = await _sender(outbound, cancellationToken);

            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var header in response.Headers)
            {
                if (header.Key.StartsWith("X-", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.Headers[header.Key] = header.Value.ToArray();
                }
            }

            if (response.Content.Headers.ContentType is not null)
            {
                context.Response.ContentType = response.Content.Headers.ContentType.ToString();
            }

            await response.Content.CopyToAsync(context.Response.Body, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Arr proxy failure for server {ServerId} path {Path}", serverId, path);
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
            }
        }
        finally
        {
            outbound.Dispose();
        }
    }

    /// <summary>
    /// Pure request rewrite: absolute URL under the kind's API root plus the
    /// server-side auth header when a key resolved. No transport, no session.
    /// </summary>
    internal HttpRequestMessage BuildOutboundRequest(ArrServerResolved server, HttpMethod method, string path, string queryString)
    {
        var request = new HttpRequestMessage(
            method, $"{server.BaseUrl}{ArrKinds.ApiRoot(server.Kind)}/{path.TrimStart('/')}{queryString}");
        if (!string.IsNullOrEmpty(server.ApiKey))
        {
            request.Headers.TryAddWithoutValidation(ArrKinds.AuthHeader(server.Kind), server.ApiKey);
        }

        return request;
    }
}
