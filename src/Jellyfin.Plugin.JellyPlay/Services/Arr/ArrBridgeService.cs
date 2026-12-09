using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Services.Seerr;
using Jellyfin.Plugin.JellyPlay.Storage;
using Jellyfin.Plugin.JellyPlay.Storage.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Services.Arr;

/// <summary>The bridge server kinds stored in <c>arr_servers.Kind</c> (lowercase wire spellings).</summary>
public static class ArrKinds
{
    public const string Sonarr = "sonarr";
    public const string Radarr = "radarr";
    public const string Bazarr = "bazarr";
    public const string Shoko = "shoko";

    public static readonly string[] All = [Sonarr, Radarr, Bazarr, Shoko];

    /// <summary>The upstream API root appended to the instance base URL per kind.</summary>
    public static string ApiRoot(string kind) => kind switch
    {
        Bazarr => "/api",
        _ => "/api/v3"
    };

    /// <summary>The auth header each kind's API expects the server-side key under.</summary>
    public static string AuthHeader(string kind) => kind == Shoko ? "apikey" : "X-Api-Key";
}

/// <summary>The key-free projection every client-facing listing returns — the API key never crosses the wire.</summary>
public sealed record ArrServerPublic(long Id, string Kind, string Name, string BaseUrl, bool Enabled, bool HasApiKey);

/// <summary>A bridge server with its decrypted key — proxy/probe internal use only, never serialized to a client.</summary>
public sealed record ArrServerResolved(long Id, string Kind, string Name, string BaseUrl, string? ApiKey);

/// <summary>One path-mapping projection: Jellyfin library path ↔ the owning instance's path.</summary>
public sealed record ArrPathMappingPublic(long Id, long ServerId, string JellyfinPath, string ArrPath);

/// <summary>Reachability probe outcome: any HTTP response counts reachable; exceptions do not.</summary>
public sealed record ArrProbeResult(bool Reachable, int? StatusCode);

/// <summary>
/// The *arr bridge module (Wave 2.3): encrypted Sonarr/Radarr/Bazarr/Shoko
/// server configs + per-instance path mappings in the plugin database, the
/// <c>arr-bridge</c>/<c>shoko</c> capability predicates, and the reachability
/// probe behind the admin status endpoint. Keys are SecretBox-encrypted at
/// rest (the Seerr-session precedent; an inert key box falls back to plaintext
/// at save and read-through at load, mirroring legacy Seerr rows) and are
/// decrypted only inside <see cref="ResolveServer"/> for the proxy.
/// </summary>
public sealed class ArrBridgeService
{
    private readonly JellyPlayDatabase _db;
    private readonly SecretBox _box;
    private readonly ArrSender _sender;
    private readonly ILogger<ArrBridgeService> _logger;
    private readonly TimeProvider _clock;

    public ArrBridgeService(
        JellyPlayDatabase db,
        SecretBox box,
        ArrSender sender,
        ILogger<ArrBridgeService> logger,
        TimeProvider? clock = null)
    {
        _db = db;
        _box = box;
        _sender = sender;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    private long NowMs => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>Capability predicate: at least one enabled Sonarr/Radarr instance is configured.</summary>
    public bool HasArrBridgeServers() => _db.HasEnabledArrServer(ArrKinds.Sonarr, ArrKinds.Radarr);

    /// <summary>Capability predicate: at least one enabled Shoko instance is configured.</summary>
    public bool HasShokoServers() => _db.HasEnabledArrServer(ArrKinds.Shoko);

    /// <summary>Every configured server as the key-free public projection (any authenticated client may list).</summary>
    public IReadOnlyList<ArrServerPublic> ListPublicServers(string? kind = null)
        => _db.GetArrServers(kind).Select(ToPublic).ToList();

    /// <summary>Every path mapping as its public projection, optionally narrowed to one server.</summary>
    public IReadOnlyList<ArrPathMappingPublic> ListPublicMappings(long? serverId = null)
        => _db.GetArrPathMappings(serverId)
            .Select(row => new ArrPathMappingPublic(row.Id, row.ServerId, row.JellyfinPath, row.ArrPath))
            .ToList();

    /// <summary>
    /// Creates (id 0) or updates one server. A null/blank <paramref name="apiKey"/>
    /// on update keeps the stored key; on create it is required for every kind
    /// except Shoko (whose apikey may legitimately be empty). Returns the id.
    /// </summary>
    public long SaveServer(
        long id, string kind, string name, string baseUrl, string? apiKey, bool enabled)
    {
        kind = NormalizeKind(kind);
        name = RequireText(name, "name");
        baseUrl = NormalizeBaseUrl(baseUrl);
        var trimmedKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        if (id == 0 && trimmedKey is null && kind != ArrKinds.Shoko)
        {
            throw new ArgumentException("An API key is required when adding a server.", nameof(apiKey));
        }

        var enc = trimmedKey is null ? null : Protect(trimmedKey);
        return _db.UpsertArrServer(id, kind, name, baseUrl, enc, enabled, NowMs);
    }

    /// <summary>Deletes one server (and its path mappings, service-side cascade).</summary>
    public bool DeleteServer(long id) => _db.DeleteArrServer(id);

    /// <summary>
    /// Creates (id 0) or updates one path mapping for an existing server.
    /// Paths are stored trimmed of trailing separators (root kept as "/").
    /// </summary>
    public long SaveMapping(long id, long serverId, string jellyfinPath, string arrPath)
    {
        if (_db.GetArrServer(serverId) is null)
        {
            throw new ArgumentException($"No arr server with id {serverId}.", nameof(serverId));
        }

        return _db.UpsertArrPathMapping(
            id, serverId, NormalizeMappingPath(jellyfinPath, nameof(jellyfinPath)),
            NormalizeMappingPath(arrPath, nameof(arrPath)), NowMs);
    }

    /// <summary>Deletes one path mapping by id.</summary>
    public bool DeleteMapping(long id) => _db.DeleteArrPathMapping(id);

    /// <summary>
    /// Resolves an enabled server with its decrypted key for the proxy, or
    /// null when the id is unknown/disabled or the stored key no longer
    /// decrypts (wrong key file — fail closed like the Seerr sessions).
    /// </summary>
    public ArrServerResolved? ResolveServer(long id, string? requiredKind = null)
    {
        var row = _db.GetArrServer(id);
        if (row is null || !row.Enabled)
        {
            return null;
        }

        if (requiredKind is not null && !string.Equals(row.Kind, requiredKind, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new ArrServerResolved(row.Id, row.Kind, row.Name, row.BaseUrl, DecryptKey(row.ApiKeyEnc));
    }

    /// <summary>
    /// Reachability probe for the admin status endpoint: one GET against the
    /// kind's status route with the decrypted key. Any HTTP response (even
    /// 401) proves reachability; transport failure does not.
    /// </summary>
    public async Task<ArrProbeResult> ProbeAsync(long id, CancellationToken cancellationToken)
    {
        var server = ResolveServer(id);
        if (server is null)
        {
            return new ArrProbeResult(false, null);
        }

        var path = server.Kind switch
        {
            ArrKinds.Bazarr => "/api/system/status",
            ArrKinds.Shoko => "/api/v3/Server/status",
            _ => "/api/v3/system/status"
        };
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{server.BaseUrl}{path}");
            if (!string.IsNullOrEmpty(server.ApiKey))
            {
                request.Headers.TryAddWithoutValidation(ArrKinds.AuthHeader(server.Kind), server.ApiKey);
            }

            using var response = await _sender(request, cancellationToken);
            return new ArrProbeResult(true, (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Arr probe failed for server {ServerId} ({Kind})", id, server.Kind);
            return new ArrProbeResult(false, null);
        }
    }

    private static ArrServerPublic ToPublic(ArrServerRow row)
        => new(row.Id, row.Kind, row.Name, row.BaseUrl, row.Enabled, row.ApiKeyEnc is { Length: > 0 });

    private byte[]? Protect(string plaintext)
        => _box.Protect(plaintext) ?? Encoding.UTF8.GetBytes(plaintext);

    private string? DecryptKey(byte[]? enc)
    {
        if (enc is null || enc.Length == 0)
        {
            return null;
        }

        if (SecretBox.IsEncryptedPayload(enc))
        {
            // Wrong key file / tampered payload: fail closed (null key) rather
            // than forwarding garbage bytes as the credential.
            return _box.TryUnprotect(enc);
        }

        return Encoding.UTF8.GetString(enc);
    }

    private static string NormalizeKind(string kind)
    {
        var normalized = RequireText(kind, nameof(kind)).ToLowerInvariant();
        if (!ArrKinds.All.Contains(normalized))
        {
            throw new ArgumentException(
                $"Unknown arr server kind '{kind}'. Expected one of: {string.Join(", ", ArrKinds.All)}.",
                nameof(kind));
        }

        return normalized;
    }

    private static string NormalizeBaseUrl(string baseUrl)
    {
        var trimmed = RequireText(baseUrl, nameof(baseUrl)).TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("BaseUrl must be an absolute http(s) URL.", nameof(baseUrl));
        }

        return trimmed;
    }

    private static string NormalizeMappingPath(string path, string paramName)
    {
        var trimmed = RequireText(path, paramName).TrimEnd('/');
        return trimmed.Length == 0 ? "/" : trimmed;
    }

    private static string RequireText(string? value, string paramName)
        => string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("A non-blank value is required.", paramName)
            : value.Trim();
}
