using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Services.Seerr;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyPlay.Api;

/// <summary>
/// Seerr automations admin surface (Wave 3.6): permission audit plus the
/// on-demand user-import and watchlist-sync runs (the scheduled tasks run
/// the same cores daily).
/// </summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route(JellyPlayContract.RoutePrefix + "/seerrautomation")]
public class SeerrAutomationsController : JellyPlayControllerBase
{
    private readonly SeerrAutomationService _automations;
    private readonly IUserManager _users;

    public SeerrAutomationsController(SeerrAutomationService automations, IUserManager users)
    {
        _automations = automations;
        _users = users;
    }

    /// <summary>Permission audit: Jellyfin admin-ness vs the linked Seerr account per user.</summary>
    [HttpGet("audit")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAudit(CancellationToken cancellationToken)
    {
        var rows = await _automations.GetPermissionAuditAsync(cancellationToken);
        return JellyPlayResponses.Camel(new { audit = rows });
    }

    /// <summary>Runs the Jellyfin→Seerr user import now.</summary>
    [HttpPost("import-users")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> ImportUsers(CancellationToken cancellationToken)
    {
        var created = await _automations.RunUserImportAsync(cancellationToken);
        return JellyPlayResponses.Camel(new { created });
    }

    /// <summary>Runs the bidirectional watchlist sync for every Jellyfin user now.</summary>
    [HttpPost("sync-watchlist")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> SyncWatchlist(CancellationToken cancellationToken)
    {
        var added = 0;
        var removed = 0;
        foreach (var user in _users.GetUsers())
        {
            var (userAdded, userRemoved) = await _automations.SyncWatchlistForUserAsync(user.Id.ToString(), cancellationToken);
            added += userAdded;
            removed += userRemoved;
        }

        return JellyPlayResponses.Camel(new { added, removed });
    }
}
