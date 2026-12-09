using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Services.Arr;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyPlay.Api;

/// <summary>
/// Shoko bridge proxy: the catch-all twin of the *arr proxy pinned to
/// kind=shoko. Server configs are managed through the arr servers CRUD
/// (kind "shoko"); this prefix exists so Shoko's <c>apikey</c> auth and
/// <c>/api/v3</c> root stay their own surface.
/// </summary>
[ApiController]
[Authorize]
[Route(JellyPlayContract.RoutePrefix + "/shoko")]
public class ShokoController : JellyPlayControllerBase
{
    private readonly ArrProxyService _proxy;

    public ShokoController(ArrProxyService proxy)
    {
        _proxy = proxy;
    }

    /// <summary>Catch-all Shoko API proxy (server-side apikey; 503 arr-not-configured for unknown/disabled/non-Shoko ids).</summary>
    [HttpGet("{serverId}/{**path}")]
    [HttpPost("{serverId}/{**path}")]
    [HttpPut("{serverId}/{**path}")]
    [HttpDelete("{serverId}/{**path}")]
    [HttpPatch("{serverId}/{**path}")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public Task Proxy(CancellationToken cancellationToken)
    {
        var serverId = long.TryParse(
            HttpContext.Request.RouteValues["serverId"]?.ToString(), out var id) ? id : 0;
        var path = (string?)HttpContext.Request.RouteValues["path"] ?? string.Empty;
        return _proxy.ProxyAsync(HttpContext, serverId, path, ArrKinds.Shoko, cancellationToken);
    }
}
