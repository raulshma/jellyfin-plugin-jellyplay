using System;
using System.ComponentModel.DataAnnotations;
using Jellyfin.Plugin.JellyPlay.Helpers;
using Jellyfin.Plugin.JellyPlay.Services.Maintenance;
using Jellyfin.Plugin.JellyPlay.Storage;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyPlay.Api;

/// <summary>
/// Maintenance Mode (Wave 3.5): the anonymous public state for the login
/// screen, the authenticated full state for in-app banners, and the admin
/// window writes. The scheduler service applies/expires windows; writes
/// here apply immediately.
/// </summary>
[ApiController]
[Route(JellyPlayContract.RoutePrefix + "/maintenance")]
public class MaintenanceController : JellyPlayControllerBase
{
    private readonly MaintenanceService _maintenance;
    private readonly JellyPlayDatabase _db;

    public MaintenanceController(MaintenanceService maintenance, JellyPlayDatabase db)
    {
        _maintenance = maintenance;
        _db = db;
    }

    /// <summary>Anonymous state for the login screen (active + rendered message + end).</summary>
    [HttpGet("public")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetPublic()
    {
        var now = DateTimeOffset.UtcNow;
        var window = _maintenance.Evaluate(now);
        return JellyPlayResponses.Camel(new
        {
            active = window.Active,
            message = MaintenanceService.RenderMessage(window.Message, window.EndsAtMs, now),
            endsAt = window.EndsAtMs,
            mode = window.Mode
        });
    }

    /// <summary>Authenticated full state (schedule fields + live lock count) for in-app banners/admin.</summary>
    [HttpGet]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetState()
        => JellyPlayResponses.Camel(new { state = ToDto() });

    /// <summary>Admin: sets (or disables) the maintenance window and applies it immediately.</summary>
    [HttpPost]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public IActionResult SetWindow([FromBody, Required] MaintenanceRequest request)
    {
        var row = _maintenance.SetWindow(
            request.Enabled,
            request.Mode,
            request.Message,
            request.EndsAt,
            request.DailyStartMinute,
            request.DailyEndMinute,
            request.LockMode,
            request.UserIds);
        return row is null
            ? JellyPlayResponses.Error(StatusCodes.Status400BadRequest, "invalid-maintenance-window")
            : JellyPlayResponses.Camel(new { state = ToDto() });
    }

    /// <summary>Admin: clears the window (disables + restores every journaled account).</summary>
    [HttpPost("clear")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult ClearWindow()
    {
        _maintenance.ClearWindow();
        return JellyPlayResponses.Camel(new { state = ToDto() });
    }

    private MaintenanceStateDto ToDto()
    {
        var now = DateTimeOffset.UtcNow;
        var window = _maintenance.Evaluate(now);
        var state = _db.GetMaintenanceState();
        return new MaintenanceStateDto(
            window.Active,
            window.Mode,
            MaintenanceService.RenderMessage(window.Message, window.EndsAtMs, now),
            window.EndsAtMs,
            state?.DailyStartMinute,
            state?.DailyEndMinute,
            state?.LockMode,
            _db.GetMaintenanceLocks().Count);
    }
}
