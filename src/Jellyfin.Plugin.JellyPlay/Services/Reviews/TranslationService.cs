using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyPlay.Configuration;
using Jellyfin.Plugin.JellyPlay.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyPlay.Services.Reviews;

/// <summary>
/// Review translation (Wave 4.3): plugin-proxied LibreTranslate with a
/// SQLite cache (schema v21). The endpoint is admin-configured — there is
/// no hardcoded default. Paragraph-aligned chunking keeps blank-line
/// structure; failures surface as null (clients keep the original text).
/// </summary>
public sealed class TranslationService
{
    private const int MaxChunkLength = 1800;
    private const int MaxInputLength = 10_000;

    private readonly JellyPlayDatabase _db;
    private readonly Func<ReviewsExtraConfig> _config;
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? _sender;
    private readonly IHttpClientFactory? _httpFactory;
    private readonly ILogger<TranslationService> _logger;
    private readonly TimeProvider _clock;

    public TranslationService(
        JellyPlayDatabase db,
        Func<ReviewsExtraConfig> config,
        IHttpClientFactory? httpFactory = null,
        ILogger<TranslationService>? logger = null,
        TimeProvider? clock = null,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? sender = null)
    {
        _db = db;
        _config = config;
        _httpFactory = httpFactory;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<TranslationService>.Instance;
        _clock = clock ?? TimeProvider.System;
        _sender = sender;
    }

    public bool IsConfigured
    {
        get
        {
            var config = _config();
            return config.TranslationEnabled && !string.IsNullOrWhiteSpace(config.LibreTranslateUrl);
        }
    }

    /// <summary>Translates English [text] into [target] (cached); null when unconfigured or the instance fails.</summary>
    public async Task<string?> TranslateAsync(string text, string target, CancellationToken cancellationToken)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(target))
        {
            return null;
        }

        var bounded = text.Length > MaxInputLength ? text[..MaxInputLength] : text;
        var cacheKey = CacheKey(target, bounded);
        var cached = _db.GetTranslation(cacheKey);
        if (cached is not null)
        {
            return cached;
        }

        var translated = await TranslateUncachedAsync(bounded, target.Trim(), cancellationToken);
        if (translated is null)
        {
            return null;
        }

        _db.UpsertTranslation(cacheKey, target.Trim(), translated, _clock.GetUtcNow().ToUnixTimeMilliseconds());
        return translated;
    }

    /// <summary>Language codes the configured instance accepts from English (empty when unconfigured/down).</summary>
    public async Task<IReadOnlyList<string>> GetTargetsAsync(CancellationToken cancellationToken)
    {
        if (!IsConfigured)
        {
            return [];
        }

        var body = await GetAsync("/languages", cancellationToken);
        if (body is null)
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            foreach (var lang in doc.RootElement.EnumerateArray())
            {
                if (lang.TryGetProperty("code", out var code) && code.GetString() == "en"
                    && lang.TryGetProperty("targets", out var targets) && targets.ValueKind == JsonValueKind.Array)
                {
                    return targets.EnumerateArray()
                        .Select(t => t.ValueKind == JsonValueKind.String ? t.GetString() : null)
                        .Where(t => !string.IsNullOrEmpty(t))
                        .Cast<string>()
                        .ToList();
                }
            }
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "JellyPlay translation languages parse failed open");
        }

        return [];
    }

    /// <summary>Prunes cache rows older than [maxAge] (the weekly clear task); returns the deleted count.</summary>
    public int ClearExpired(TimeSpan maxAge)
    {
        var cutoff = _clock.GetUtcNow().ToUnixTimeMilliseconds() - (long)maxAge.TotalMilliseconds;
        return _db.DeleteTranslationsOlderThan(cutoff);
    }

    public static string CacheKey(string target, string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target.Trim() + "\n" + text)))
            .ToLowerInvariant();

    /// <summary>Line/chunk plan for one translation call (pure): blank lines pass through untouched.</summary>
    public static (string[] ToTranslate, string[] Reassembled) PlanChunks(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var chunks = lines.Select(line => string.IsNullOrWhiteSpace(line) ? null : SplitIntoChunks(line)).ToArray();
        var toTranslate = chunks.Where(c => c is not null).SelectMany(c => c!)
            .Where(c => !string.IsNullOrWhiteSpace(c.Text)).Select(c => c.Text).ToArray();
        return (toTranslate, []);
    }

    /// <summary>Reassembles translated chunks back into the paragraph structure (pure).</summary>
    public static string Reassemble(string text, IReadOnlyList<string> translated)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var next = 0;
        var parts = new List<string>();
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                parts.Add(line);
                continue;
            }

            var chunks = SplitIntoChunks(line);
            var sb = new StringBuilder();
            foreach (var chunk in chunks)
            {
                if (string.IsNullOrWhiteSpace(chunk.Text))
                {
                    sb.Append(chunk.Text);
                }
                else if (next < translated.Count)
                {
                    sb.Append(translated[next++]);
                }
                else
                {
                    sb.Append(chunk.Text);
                }

                sb.Append(chunk.Separator);
            }

            parts.Add(sb.ToString());
        }

        return string.Join('\n', parts);
    }

    private readonly record struct Chunk(string Text, string Separator);

    private static IReadOnlyList<Chunk> SplitIntoChunks(string text)
    {
        if (text.Length <= MaxChunkLength)
        {
            return [new Chunk(text, string.Empty)];
        }

        var chunks = new List<Chunk>();
        var rest = text;
        while (rest.Length > MaxChunkLength)
        {
            var cut = rest.LastIndexOf(' ', MaxChunkLength);
            if (cut <= 0)
            {
                cut = MaxChunkLength;
            }

            var piece = rest[..cut];
            var separator = cut < rest.Length && rest[cut] == ' ' ? " " : string.Empty;
            chunks.Add(new Chunk(piece, separator));
            rest = rest[(cut + separator.Length)..];
        }

        if (rest.Length > 0)
        {
            chunks.Add(new Chunk(rest, string.Empty));
        }

        return chunks;
    }

    private async Task<string?> TranslateUncachedAsync(string text, string target, CancellationToken cancellationToken)
    {
        var (toTranslate, _) = PlanChunks(text);
        if (toTranslate.Length == 0)
        {
            return text;
        }

        var config = _config();
        var body = new Dictionary<string, object>
        {
            ["q"] = toTranslate,
            ["source"] = "en",
            ["target"] = target,
            ["format"] = "text"
        };
        if (!string.IsNullOrEmpty(config.LibreTranslateApiKey))
        {
            body["api_key"] = config.LibreTranslateApiKey;
        }

        var responseBody = await PostAsync("/translate", JsonSerializer.Serialize(body), cancellationToken);
        if (responseBody is null)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            var translated = doc.RootElement.GetProperty("translatedText").EnumerateArray()
                .Select(t => t.ValueKind == JsonValueKind.String ? t.GetString() ?? string.Empty : string.Empty)
                .ToList();
            if (translated.Count != toTranslate.Length)
            {
                _logger.LogDebug("JellyPlay translation response chunk count mismatch");
                return null;
            }

            return Reassemble(text, translated);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            _logger.LogDebug(ex, "JellyPlay translation response parse failed open");
            return null;
        }
    }

    private string BaseUrl() => _config().LibreTranslateUrl.TrimEnd('/');

    private async Task<string?> GetAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl() + path);
            var response = await SendAsync(request, cancellationToken);
            if (response is null)
            {
                return null;
            }

            using (response)
            {
                return response.IsSuccessStatusCode
                    ? await response.Content.ReadAsStringAsync(cancellationToken)
                    : null;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "JellyPlay translation GET failed open");
            return null;
        }
    }

    private async Task<string?> PostAsync(string path, string json, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl() + path)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            var response = await SendAsync(request, cancellationToken);
            if (response is null)
            {
                return null;
            }

            using (response)
            {
                return response.IsSuccessStatusCode
                    ? await response.Content.ReadAsStringAsync(cancellationToken)
                    : null;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "JellyPlay translation POST failed open");
            return null;
        }
    }

    private async Task<HttpResponseMessage?> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (_sender is not null)
        {
            return await _sender(request, cancellationToken);
        }

        if (_httpFactory is not null)
        {
            var client = _httpFactory.CreateClient("JellyPlayHttpClient");
            client.Timeout = TimeSpan.FromSeconds(20);
            return await client.SendAsync(request, cancellationToken);
        }

        return null;
    }
}
