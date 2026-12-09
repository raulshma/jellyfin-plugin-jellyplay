using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Services.Ops;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Api;

/// <summary>
/// Branding asset proxy (Wave 4.4): serves the admin-configured
/// logo/splash/banner at same-origin `/jellyplay/branding/assets/{slot}`
/// paths (the [BrandingAssetStartupFilter] seam — ADR-0001's one
/// interception point). Only the three configured slots resolve; fetches
/// fail open to 404. Everything else passes through untouched.
/// </summary>
public sealed class BrandingAssetMiddleware
{
    private const string Prefix = "/jellyplay/branding/assets/";

    private readonly RequestDelegate _next;
    private readonly BrandingService _branding;
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? _sender;
    private readonly IHttpClientFactory? _httpFactory;
    private readonly ILogger<BrandingAssetMiddleware> _logger;

    public BrandingAssetMiddleware(
        RequestDelegate next,
        BrandingService branding,
        IHttpClientFactory? httpFactory = null,
        ILogger<BrandingAssetMiddleware>? logger = null,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? sender = null)
    {
        _next = next;
        _branding = branding;
        _httpFactory = httpFactory;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<BrandingAssetMiddleware>.Instance;
        _sender = sender;
    }

    /// <summary>The asset slot for a request path ("logo"|"splash"|"banner"), or null (pure).</summary>
    public static string? AssetSlotFor(string path)
    {
        if (!path.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var slot = path[Prefix.Length..].Trim('/').ToLowerInvariant();
        return slot is "logo" or "splash" or "banner" ? slot : null;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var slot = AssetSlotFor(context.Request.Path.Value ?? string.Empty);
        if (slot is null || !HttpMethods.IsGet(context.Request.Method))
        {
            await _next(context);
            return;
        }

        var upstream = _branding.AssetUrl(slot);
        if (string.IsNullOrWhiteSpace(upstream))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, upstream.Trim());
            HttpResponseMessage? response = null;
            if (_sender is not null)
            {
                response = await _sender(request, context.RequestAborted);
            }
            else if (_httpFactory is not null)
            {
                var client = _httpFactory.CreateClient("JellyPlayHttpClient");
                client.Timeout = TimeSpan.FromSeconds(15);
                response = await client.SendAsync(request, context.RequestAborted);
            }

            if (response is null || !response.IsSuccessStatusCode)
            {
                response?.Dispose();
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }

            using (response)
            {
                context.Response.StatusCode = (int)response.StatusCode;
                var contentType = response.Content.Headers.ContentType?.ToString();
                if (!string.IsNullOrEmpty(contentType))
                {
                    context.Response.ContentType = contentType;
                }

                context.Response.Headers.CacheControl = "public, max-age=3600";
                await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "JellyPlay branding asset fetch failed open for {Slot}", slot);
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
            }
        }
    }
}

/// <summary>Registers [BrandingAssetMiddleware] ahead of the host pipeline (ADR-0001).</summary>
public sealed class BrandingAssetStartupFilter : Microsoft.AspNetCore.Hosting.IStartupFilter
{
    public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(
        Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next)
        => app =>
        {
            app.UseMiddleware<BrandingAssetMiddleware>();
            next(app);
        };
}
