using System;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Helpers;
using Jellyfin.Plugin.JellyPlay.Services.Arr;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyPlay.Api;

/// <summary>
/// *arr bridge: encrypted server configs (admin CRUD, key-free listings for
/// every client), per-instance path mappings, the admin reachability probe,
/// and the catch-all API proxy clients route through when the bridge is
/// preferred over their direct *arr connections.
/// </summary>
[ApiController]
[Authorize]
[Route(JellyPlayContract.RoutePrefix + "/arr")]
public class ArrController : JellyPlayControllerBase
{
    private readonly ArrBridgeService _bridge;
    private readonly ArrProxyService _proxy;
    private readonly ArrProgressService _progress;

    public ArrController(ArrBridgeService bridge, ArrProxyService proxy, ArrProgressService progress)
    {
        _bridge = bridge;
        _proxy = proxy;
        _progress = progress;
    }

    /// <summary>Live queue progress for provider keys ("tmdb:{id},tvdb:{id}") — poster rings / detail download state.</summary>
    [HttpGet("progress")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetProgress([FromQuery] string? keys, CancellationToken cancellationToken)
    {
        var wanted = (keys ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        var rows = await _progress.GetProgressAsync(wanted, cancellationToken);
        return JellyPlayResponses.Camel(new { progress = rows.Select(row => new { key = row.Key, fraction = row.Fraction, state = row.State, kind = row.Kind }) });
    }

    /// <summary>Every configured server, key-free (id/kind/name/baseUrl/enabled/hasApiKey).</summary>
    [HttpGet("servers")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetServers()
        => JellyPlayResponses.Camel(new { servers = _bridge.ListPublicServers() });

    /// <summary>Creates or updates one server (admin). The key is encrypted at rest and never echoed back.</summary>
    [HttpPost("servers")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public IActionResult SaveServer([FromBody, Required] ArrServerRequest request)
    {
        try
        {
            var id = _bridge.SaveServer(request.Id, request.Kind, request.Name, request.BaseUrl, request.ApiKey, request.Enabled);
            return JellyPlayResponses.Camel(new { id });
        }
        catch (ArgumentException ex)
        {
            return JellyPlayResponses.Error(StatusCodes.Status400BadRequest, ex.Message);
        }
    }

    /// <summary>Deletes one server and its path mappings (admin).</summary>
    [HttpDelete("servers/{serverId}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public IActionResult DeleteServer([FromRoute, Required] long serverId)
        => _bridge.DeleteServer(serverId) ? NoContent() : NotFound();

    /// <summary>Reachability probe for one server (admin): any HTTP response counts reachable.</summary>
    [HttpGet("servers/{serverId}/status")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> ServerStatus([FromRoute, Required] long serverId, CancellationToken cancellationToken)
    {
        var probe = await _bridge.ProbeAsync(serverId, cancellationToken);
        return JellyPlayResponses.Camel(new { id = serverId, reachable = probe.Reachable, statusCode = probe.StatusCode });
    }

    /// <summary>Every path mapping (optionally narrowed with ?serverId=), key-free.</summary>
    [HttpGet("pathMappings")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetPathMappings([FromQuery] long? serverId)
        => JellyPlayResponses.Camel(new { mappings = _bridge.ListPublicMappings(serverId) });

    /// <summary>Creates or updates one path mapping (admin).</summary>
    [HttpPost("pathMappings")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public IActionResult SavePathMapping([FromBody, Required] ArrPathMappingRequest request)
    {
        try
        {
            var id = _bridge.SaveMapping(request.Id, request.ServerId, request.JellyfinPath, request.ArrPath);
            return JellyPlayResponses.Camel(new { id });
        }
        catch (ArgumentException ex)
        {
            return JellyPlayResponses.Error(StatusCodes.Status400BadRequest, ex.Message);
        }
    }

    /// <summary>Deletes one path mapping (admin).</summary>
    [HttpDelete("pathMappings/{mappingId}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public IActionResult DeletePathMapping([FromRoute, Required] long mappingId)
        => _bridge.DeleteMapping(mappingId) ? NoContent() : NotFound();

    /// <summary>Catch-all *arr API proxy (server-side key; 503 arr-not-configured for unknown/disabled ids).</summary>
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
        return _proxy.ProxyAsync(HttpContext, serverId, path, requiredKind: null, cancellationToken);
    }
}
