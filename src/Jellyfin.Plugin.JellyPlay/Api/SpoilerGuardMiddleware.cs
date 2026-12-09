using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Helpers;
using Jellyfin.Plugin.JellyPlay.Services.Spoiler;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Jellyfin.Plugin.JellyPlay.Api;

/// <summary>
/// Registers the Spoiler Guard middleware at the head of the host pipeline.
/// Plugin <c>MvcOptions</c> configurators never reach Jellyfin's effective
/// options (ADR-0001), so response shaping rides an <see cref="IStartupFilter"/>
/// instead: if the host honors startup filters the middleware wraps the
/// whole pipeline; if it does not, clients still enforce the same policy
/// client-side (the transform here is the shared fold either way).
/// </summary>
public sealed class SpoilerGuardStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        => app =>
        {
            app.UseMiddleware<SpoilerGuardMiddleware>();
            next(app);
        };
}

/// <summary>
/// Wave 3.1 response shaping for GET traffic outside /jellyplay/*: buffers
/// JSON item payloads and strips spoiler fields from protected unplayed
/// items (<see cref="SpoilerPayloadTransform"/>), and blurs/substitutes
/// artwork for protected unplayed items. Fail-open everywhere — any
/// resolution or transform failure writes the original body back untouched.
/// User identity resolves AFTER the downstream pipeline ran (auth populates
/// claims there), never before.
/// </summary>
public sealed class SpoilerGuardMiddleware
{
    private const int MaxJsonBytes = 8 * 1024 * 1024;

    private readonly RequestDelegate _next;
    private readonly SpoilerGuardService _guard;
    private readonly ImageBlurService _blur;
    private readonly Func<SpoilerConfig> _config;
    private readonly ILogger<SpoilerGuardMiddleware> _logger;

    public SpoilerGuardMiddleware(
        RequestDelegate next,
        SpoilerGuardService guard,
        ImageBlurService blur,
        Func<SpoilerConfig> config,
        ILogger<SpoilerGuardMiddleware> logger)
    {
        _next = next;
        _guard = guard;
        _blur = blur;
        _config = config;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var config = _config();
        var path = context.Request.Path.Value ?? string.Empty;
        if (!config.Enabled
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
            bytes = Transform(context, config, path, bytes);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Spoiler Guard transform failed open for {Path}", path);
        }

        context.Response.ContentLength = bytes.Length;
        await originalBody.WriteAsync(bytes, context.RequestAborted);
        await originalBody.FlushAsync(context.RequestAborted);
    }

    private byte[] Transform(HttpContext context, SpoilerConfig config, string path, byte[] bytes)
    {
        if (context.Response.StatusCode != StatusCodes.Status200OK || bytes.Length == 0)
        {
            return bytes;
        }

        var userId = context.User.GetUserIdString();
        if (context.User.GetUserId() == Guid.Empty)
        {
            return bytes; // anonymous/unresolved: client-side enforcement still applies
        }

        var contentType = context.Response.ContentType ?? string.Empty;
        if (contentType.Contains("json", StringComparison.OrdinalIgnoreCase) && bytes.Length <= MaxJsonBytes)
        {
            return TransformJson(userId, bytes) ?? bytes;
        }

        if (contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return TransformImage(context, config, userId, path, bytes) ?? bytes;
        }

        return bytes;
    }

    private byte[]? TransformJson(string userId, byte[] bytes)
    {
        var root = JToken.Parse(System.Text.Encoding.UTF8.GetString(bytes));
        var revealed = _guard.RevealedCategories(userId);
        var advanced = _guard.AdvancedMode(userId);
        SpoilerPayloadTransform.Apply(root, item => IsProtectedItem(userId, item), revealed, advanced);
        return System.Text.Encoding.UTF8.GetBytes(root.ToString(Formatting.None));
    }

    /// <summary>Per-object protection verdict over the ids the DTO itself carries.</summary>
    private bool IsProtectedItem(string userId, JObject item)
    {
        var id = item["Id"]?.Value<string>() ?? string.Empty;
        var seriesId = item["SeriesId"]?.Value<string>();
        var collections = new List<string>();
        foreach (var field in new[] { "ParentId", "CollectionId" })
        {
            var value = item[field]?.Value<string>();
            if (!string.IsNullOrEmpty(value))
            {
                collections.Add(value!);
            }
        }

        var providers = item["ProviderIds"] as JObject;
        var tmdb = providers?["Tmdb"]?.Value<string>();
        var tvdb = providers?["Tvdb"]?.Value<string>();
        return _guard.IsProtected(userId, id, seriesId, collections, tmdb, tvdb);
    }

    private byte[]? TransformImage(HttpContext context, SpoilerConfig config, string userId, string path, byte[] bytes)
    {
        var itemId = ParseImageItemId(path);
        if (itemId is null)
        {
            return null;
        }

        var services = context.RequestServices;
        var libraryManager = services.GetService<MediaBrowser.Controller.Library.ILibraryManager>();
        var item = libraryManager?.GetItemById(itemId.Value);
        if (item is null)
        {
            return null;
        }

        var kind = item switch
        {
            MediaBrowser.Controller.Entities.TV.Series => SpoilerGuardService.KindSeries,
            MediaBrowser.Controller.Entities.Movies.Movie => SpoilerGuardService.KindMovie,
            MediaBrowser.Controller.Entities.TV.Episode => SpoilerGuardService.KindSeries,
            MediaBrowser.Controller.Entities.TV.Season => SpoilerGuardService.KindSeries,
            // BoxSet lives outside the trimmed refs' obvious namespaces; the
            // type name is the stable kind key either way.
            _ when item.GetType().Name == "BoxSet" => SpoilerGuardService.KindCollection,
            _ => null
        };
        if (kind is null)
        {
            return null;
        }

        string? seriesId = item switch
        {
            MediaBrowser.Controller.Entities.TV.Episode episode => episode.SeriesId.ToString("N"),
            MediaBrowser.Controller.Entities.TV.Season season => season.SeriesId.ToString("N"),
            _ => null
        };
        var tmdb = item.ProviderIds.TryGetValue("Tmdb", out var tmdbValue) ? tmdbValue : null;
        var tvdb = item.ProviderIds.TryGetValue("Tvdb", out var tvdbValue) ? tvdbValue : null;
        if (!_guard.IsProtected(userId, item.Id.ToString("N"), seriesId, null, tmdb, tvdb)
            && !_guard.IsProtected(userId, item.Id.ToString(), seriesId, null, tmdb, tvdb))
        {
            return null;
        }

        // Played items stay clear (movies/episodes the user finished).
        var userDataManager = services.GetService<MediaBrowser.Controller.Library.IUserDataManager>();
        var userManager = services.GetService<MediaBrowser.Controller.Library.IUserManager>();
        var user = userManager?.GetUserById(Guid.Parse(userId));
        if (user is not null && userDataManager is not null
            && userDataManager.GetUserData(user, item).Played)
        {
            return null;
        }

        // Config exemptions + the Season 0/1 stock exemption.
        var imageType = ParseImageType(path);
        if (item is MediaBrowser.Controller.Entities.Movies.Movie
            && config.KeepMovieArtClear
            && imageType is "Primary" or "Backdrop")
        {
            return null;
        }

        if (item is MediaBrowser.Controller.Entities.TV.Season seasonItem)
        {
            if (config.KeepSeasonPosterClear && imageType == "Primary")
            {
                return null;
            }

            if (IsStockMode(config) && imageType == "Primary" && seasonItem.IndexNumber is 0 or 1)
            {
                return null;
            }
        }

        if (item is MediaBrowser.Controller.Entities.TV.Episode
            && !IsStockMode(config)
            && config.KeepEpisodeThumbnailClear
            && imageType == "Primary")
        {
            return null;
        }

        if (IsStockMode(config))
        {
            // Series artwork stays clear in stock mode; episodes/seasons get
            // the neutral stock card (series-art substitution needs the
            // host image cache — the client mirrors the same placeholder).
            if (item is MediaBrowser.Controller.Entities.TV.Series || item.GetType().Name == "BoxSet")
            {
                return null;
            }

            context.Response.ContentType = "image/jpeg";
            return _blur.StockCard();
        }

        context.Response.ContentType = "image/jpeg";
        return _blur.Blur(bytes, config.BlurRadius);
    }

    private static bool IsStockMode(SpoilerConfig config)
        => string.Equals(config.ImageMode, "stock", StringComparison.OrdinalIgnoreCase);

    /// <summary>/Items/{id}/Images/{type}/... → the item id segment.</summary>
    private static Guid? ParseImageItemId(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i + 2 < parts.Length; i++)
        {
            if (string.Equals(parts[i], "Items", StringComparison.OrdinalIgnoreCase)
                && Guid.TryParse(parts[i + 1], out var id)
                && string.Equals(parts[i + 2], "Images", StringComparison.OrdinalIgnoreCase))
            {
                return id;
            }
        }

        return null;
    }

    private static string? ParseImageType(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var imagesIndex = Array.FindIndex(parts, segment => string.Equals(segment, "Images", StringComparison.OrdinalIgnoreCase));
        return imagesIndex >= 0 && imagesIndex + 1 < parts.Length ? parts[imagesIndex + 1] : null;
    }
}
