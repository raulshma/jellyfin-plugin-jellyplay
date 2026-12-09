using System;
using System.IO;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Helpers;
using Jellyfin.Plugin.JellyPlay.Services.Hidden;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Jellyfin.Plugin.JellyPlay.Api;

/// <summary>
/// Registers the Hidden Content middleware beside the Spoiler Guard one
/// (both ride startup filters — ADR-0001's interception seam). Order
/// between the two does not matter: hidden drops items, spoiler strips
/// fields from whatever remains.
/// </summary>
public sealed class HiddenContentStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        => app =>
        {
            app.UseMiddleware<HiddenContentMiddleware>();
            next(app);
        };
}

/// <summary>
/// Wave 3.2 response shaping for GET JSON outside /jellyplay/*: drops the
/// calling user's hidden items (global + the surface scope the path maps
/// to — see <see cref="HiddenContentService.ScopeForPath"/>) from item
/// arrays and cast lists. Fail-open: any failure writes the original body
/// back untouched. User identity resolves after the downstream pipeline
/// ran (auth populates claims there), never before.
/// </summary>
public sealed class HiddenContentMiddleware
{
    private const int MaxJsonBytes = 8 * 1024 * 1024;

    private readonly RequestDelegate _next;
    private readonly HiddenContentService _hidden;
    private readonly Func<HiddenConfig> _config;
    private readonly ILogger<HiddenContentMiddleware> _logger;

    public HiddenContentMiddleware(
        RequestDelegate next,
        HiddenContentService hidden,
        Func<HiddenConfig> config,
        ILogger<HiddenContentMiddleware> logger)
    {
        _next = next;
        _hidden = hidden;
        _config = config;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        if (!_config().Enabled
            || !HttpMethods.IsGet(context.Request.Method)
            || path.StartsWith("/jellyplay", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/socket", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context);
            return;
        }

        var originalBody = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await _next(context);
        }
        finally
        {
            context.Response.Body = originalBody;
        }

        var bytes = buffer.ToArray();
        try
        {
            bytes = Transform(context, path, bytes);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Hidden Content transform failed open for {Path}", path);
        }

        context.Response.ContentLength = bytes.Length;
        await originalBody.WriteAsync(bytes, context.RequestAborted);
        await originalBody.FlushAsync(context.RequestAborted);
    }

    private byte[] Transform(HttpContext context, string path, byte[] bytes)
    {
        if (context.Response.StatusCode != StatusCodes.Status200OK || bytes.Length == 0 || bytes.Length > MaxJsonBytes)
        {
            return bytes;
        }

        var contentType = context.Response.ContentType ?? string.Empty;
        if (!contentType.Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            return bytes;
        }

        if (context.User.GetUserId() == Guid.Empty)
        {
            return bytes;
        }

        var (itemIds, seriesIds, personIds) = _hidden.Sets(
            context.User.GetUserIdString(),
            HiddenContentService.ScopeForPath(path));
        if (itemIds.Count == 0 && seriesIds.Count == 0 && personIds.Count == 0)
        {
            return bytes;
        }

        var root = JToken.Parse(System.Text.Encoding.UTF8.GetString(bytes));
        HiddenPayloadTransform.Apply(root, itemIds, seriesIds, personIds);
        return System.Text.Encoding.UTF8.GetBytes(root.ToString(Formatting.None));
    }
}
