using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using SkiaSharp;

namespace Jellyfin.Plugin.JellyPlay.Services.Spoiler;

/// <summary>
/// Gaussian-blur artwork protection (Wave 3.1): decode → blur (radius
/// clamped 5..100) → JPEG, memoized in a 64 MiB byte-budgeted cache keyed by
/// (source hash, radius). Undecodable sources pass through untouched (the
/// host's own image pipeline stays the authority on formats we cannot read),
/// and <see cref="StockCard"/> mints the neutral placeholder used when no
/// usable source art exists.
/// </summary>
public sealed class ImageBlurService
{
    public const int MinRadius = 5;
    public const int MaxRadius = 100;
    public const int CacheBudgetBytes = 64 * 1024 * 1024;

    private readonly object _gate = new();
    private readonly Dictionary<string, byte[]> _cache = new();
    private readonly Queue<string> _insertOrder = new();
    private long _cacheBytes;

    /// <summary>Clamps a configured blur radius into the supported band.</summary>
    public static int ClampRadius(int radius) => Math.Clamp(radius, MinRadius, MaxRadius);

    /// <summary>
    /// Blurs <paramref name="sourceBytes"/> (any Skia-decodable image) at
    /// <paramref name="radius"/>. Returns the source bytes unchanged when the
    /// image cannot be decoded (fail-open: a broken spoiler blur must never
    /// break artwork serving).
    /// </summary>
    public byte[] Blur(byte[] sourceBytes, int radius)
    {
        var clamped = ClampRadius(radius);
        var key = Convert.ToHexString(SHA256.HashData(sourceBytes)) + ":" + clamped;
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var hit))
            {
                return hit;
            }
        }

        var blurred = BlurUncached(sourceBytes, clamped);
        if (!ReferenceEquals(blurred, sourceBytes))
        {
            lock (_gate)
            {
                _cache[key] = blurred;
                _insertOrder.Enqueue(key);
                _cacheBytes += blurred.Length;
                while (_cacheBytes > CacheBudgetBytes && _insertOrder.Count > 0)
                {
                    var oldest = _insertOrder.Dequeue();
                    if (_cache.Remove(oldest, out var evicted))
                    {
                        _cacheBytes -= evicted.Length;
                    }
                }
            }
        }

        return blurred;
    }

    /// <summary>The stock-card placeholder: a neutral dark JPEG at the requested size (never null, never throws).</summary>
    public byte[] StockCard(int width = 640, int height = 360)
    {
        var w = Math.Clamp(width, 16, 3840);
        var h = Math.Clamp(height, 16, 2160);
        using var bitmap = new SKBitmap(w, h);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(24, 24, 28));
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 85);
        return data.ToArray();
    }

    /// <summary>Bytes currently held by the blur cache (diagnostics/tests).</summary>
    public long CacheBytes
    {
        get
        {
            lock (_gate)
            {
                return _cacheBytes;
            }
        }
    }

    private static byte[] BlurUncached(byte[] sourceBytes, int radius)
    {
        try
        {
            using var source = SKBitmap.Decode(sourceBytes);
            if (source is null)
            {
                return sourceBytes;
            }

            // Radius → sigma: Skia's filter takes a sigma; radius/2 reads as
            // the JE-style blur strength across the supported band.
            var sigma = radius / 2f;
            using var effect = SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Clamp);
            using var paint = new SKPaint { ImageFilter = effect };
            using var canvasBitmap = new SKBitmap(source.Width, source.Height);
            using (var canvas = new SKCanvas(canvasBitmap))
            {
                canvas.DrawBitmap(source, 0, 0, paint);
            }

            using var image = SKImage.FromBitmap(canvasBitmap);
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, 88);
            return data.ToArray();
        }
        catch (Exception)
        {
            // A blur failure degrades to the untouched image, never a 500.
            return sourceBytes;
        }
    }
}
