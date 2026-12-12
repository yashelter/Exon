using Exon.Android.UI.Obsidian;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Android.Graphics;
using Android.Media;
using Android.OS;
using Android.Util;
using Android.Widget;
using Exon.Core.Domain;
using Exon.Core.Subsonic;

namespace Exon.Android.UI;

/// <summary>
/// Fast, battery-efficient cover art pipeline (RAM LRU cache + persistent disk cache):
/// - Navidrome: downloads and caches /rest/getCoverArt
/// - YouTube: downloads and caches video thumbnail
/// Also supplies raw JPEG/PNG bytes for Android MediaSession system notifications and lock screen!
/// </summary>
public sealed class CoverArtLoader
{
    private const long MaxDiskCacheBytes = 64L * 1024L * 1024L;

    private readonly HttpClient _http;
    private readonly OpenSubsonicClient _subsonic;
    private readonly string _diskCacheDir;
    private readonly LruCache _memoryCache;
    private readonly Handler _mainHandler = new(Looper.MainLooper!);
    private readonly ConcurrentDictionary<string, Task<byte[]?>> _inFlight = new(StringComparer.Ordinal);
    private int _writeCount;
    private int _trimmingDisk;

    public CoverArtLoader(HttpClient http, OpenSubsonicClient subsonic, string baseCacheDir)
    {
        _http = http;
        _subsonic = subsonic;
        _diskCacheDir = System.IO.Path.Combine(baseCacheDir, "cover_art_v1");
        Directory.CreateDirectory(_diskCacheDir);

        // ~16 MB RAM LRU bitmap cache
        _memoryCache = new BitmapMemoryLruCache(16 * 1024 * 1024);
    }

    public long CacheBytesUsed => new DirectoryInfo(_diskCacheDir).EnumerateFiles("*.img").Sum(file => file.Length);

    public void TrimMemory() => _memoryCache.EvictAll();

    public void ClearCache()
    {
        TrimMemory();
        foreach (string file in Directory.EnumerateFiles(_diskCacheDir, "*.img"))
        {
            File.Delete(file);
        }
    }

    private sealed class Cover(Bitmap bitmap, Color accent) : Java.Lang.Object
    {
        public Bitmap Image { get; } = bitmap;
        public Color Accent { get; } = accent;
    }

    public void BindToImageView(
        ImageView imageView,
        TrackDescriptor? track,
        int targetSizePx,
        Action<Color>? onDominantColorReady = null,
        global::Android.Views.View? fallback = null)
    {
        void ShowFallback(bool visible)
        {
            if (fallback is not null)
            {
                fallback.Visibility = visible ? global::Android.Views.ViewStates.Visible : global::Android.Views.ViewStates.Invisible;
            }
        }

        ShowFallback(true);
        if (track is null)
        {
            imageView.Tag = null;
            imageView.SetImageBitmap(null);
            return;
        }

        string cacheKey = GetCacheKey(track);
        string memKey = $"{cacheKey}:{ (targetSizePx > 220 ? "lg" : "sm") }";
        bool keepImage = (string?)imageView.Tag == memKey;
        imageView.Tag = memKey;

        if (_memoryCache.Get(memKey) is Cover cached && !cached.Image.IsRecycled)
        {
            ShowFallback(false);
            imageView.SetImageBitmap(cached.Image);
            onDominantColorReady?.Invoke(cached.Accent);
            return;
        }

        if (!keepImage)
        {
            imageView.SetImageBitmap(null);
        }

        _ = Task.Run(async () =>
        {
            byte[]? rawBytes = await GetOrFetchRawBytesAsync(track, CancellationToken.None).ConfigureAwait(false);
            if (rawBytes is null || rawBytes.Length == 0)
                return;

            Bitmap? decoded = DecodeSampledBitmap(rawBytes, targetSizePx);
            if (decoded is null)
                return;

            Color dominant = ExtractAccentColor(decoded);
            _memoryCache.Put(memKey, new Cover(decoded, dominant));
            _mainHandler.Post(() =>
            {
                if ((string?)imageView.Tag == memKey && !decoded.IsRecycled)
                {
                    imageView.SetImageBitmap(decoded);
                    ShowFallback(false);
                    onDominantColorReady?.Invoke(dominant);
                }
            });
        });
    }

    private static Color ExtractAccentColor(Bitmap bmp)
    {
        try
        {
            int w = bmp.Width;
            int h = bmp.Height;
            if (w <= 0 || h <= 0)
                return ObsidianColors.AccentNavidrome;

            long rSum = 0, gSum = 0, bSum = 0, weightSum = 0;
            const int samples = 10;
            float[] hsv = new float[3];

            for (int sy = 0; sy < samples; sy++)
            {
                int y = Math.Clamp((int)((sy + 0.5f) * h / samples), 0, h - 1);
                for (int sx = 0; sx < samples; sx++)
                {
                    int x = Math.Clamp((int)((sx + 0.5f) * w / samples), 0, w - 1);
                    int pixel = bmp.GetPixel(x, y);
                    int r = Color.GetRedComponent(pixel);
                    int g = Color.GetGreenComponent(pixel);
                    int b = Color.GetBlueComponent(pixel);
                    Color.RGBToHSV(r, g, b, hsv);
                    // Prefer vibrant mid-brightness hues for Obsidian ambient glow
                    int weight = (int)(1 + hsv[1] * 8f) * (hsv[2] is > 0.18f and < 0.92f ? 3 : 1);
                    rSum += r * weight;
                    gSum += g * weight;
                    bSum += b * weight;
                    weightSum += weight;
                }
            }

            if (weightSum <= 0)
                return ObsidianColors.AccentNavidrome;

            int ar = (int)(rSum / weightSum);
            int ag = (int)(gSum / weightSum);
            int ab = (int)(bSum / weightSum);
            Color.RGBToHSV(ar, ag, ab, hsv);
            hsv[1] = Math.Clamp(hsv[1] * 1.25f, 0.35f, 0.88f);
            hsv[2] = Math.Clamp(hsv[2], 0.45f, 0.88f);
            return Color.HSVToColor(hsv);
        }
        catch
        {
            return ObsidianColors.AccentNavidrome;
        }
    }

    public Task<byte[]?> GetOrFetchRawBytesAsync(TrackDescriptor track, CancellationToken ct = default)
    {
        string key = GetCacheKey(track);
        string diskPath = System.IO.Path.Combine(_diskCacheDir, $"{key}.img");

        if (File.Exists(diskPath))
        {
            try
            {
                byte[] existing = File.ReadAllBytes(diskPath);
                if (existing.Length > 0)
                    return Task.FromResult<byte[]?>(existing);
            }
            catch { }
        }

        return _inFlight.GetOrAdd(key, _ => FetchAndStoreInternalAsync(track, diskPath, key, ct));
    }

    private async Task<byte[]?> FetchAndStoreInternalAsync(
        TrackDescriptor track,
        string diskPath,
        string key,
        CancellationToken ct)
    {
        try
        {
            byte[]? bytes = null;

            if (track.Section == MediaSection.Navidrome &&
                !string.IsNullOrWhiteSpace(track.CoverArtIdOrUrl) &&
                _subsonic.Credentials is not null)
            {
                Uri uri = track.CoverArtIdOrUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? new Uri(track.CoverArtIdOrUrl)
                    : _subsonic.BuildCoverArtUri(track.CoverArtIdOrUrl, sizePx: 512);

                bytes = await _http.GetByteArrayAsync(uri, ct).ConfigureAwait(false);
            }
            else if (track.Section == MediaSection.YouTube)
            {
                string url = !string.IsNullOrWhiteSpace(track.CoverArtIdOrUrl)
                    ? track.CoverArtIdOrUrl
                    : $"https://i.ytimg.com/vi/{track.ExternalId}/hqdefault.jpg";

                bytes = await _http.GetByteArrayAsync(url, ct).ConfigureAwait(false);
            }

            if (bytes is { Length: > 64 })
            {
                try
                {
                    string tmp = $"{diskPath}.tmp";
                    await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
                    if (File.Exists(diskPath)) File.Delete(diskPath);
                    File.Move(tmp, diskPath);
                    if (Interlocked.Increment(ref _writeCount) % 16 == 0)
                        _ = Task.Run(TrimDiskCacheIfNeeded);
                }
                catch { }
                return bytes;
            }
        }
        catch
        {
            // Offline or missing artwork; fail silently without crashing
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
        }

        return null;
    }

    private static Bitmap? DecodeSampledBitmap(byte[] data, int reqSizePx)
    {
        try
        {
            using var boundsOpts = new BitmapFactory.Options { InJustDecodeBounds = true };
            BitmapFactory.DecodeByteArray(data, 0, data.Length, boundsOpts);

            int sampleSize = 1;
            int minDim = Math.Min(boundsOpts.OutWidth, boundsOpts.OutHeight);
            while (minDim / (sampleSize * 2) >= Math.Max(64, reqSizePx))
            {
                sampleSize *= 2;
            }

            using var decodeOpts = new BitmapFactory.Options
            {
                InSampleSize = sampleSize,
                InPreferredConfig = Bitmap.Config.Argb8888
            };
            return BitmapFactory.DecodeByteArray(data, 0, data.Length, decodeOpts);
        }
        catch
        {
            return null;
        }
    }

    private void TrimDiskCacheIfNeeded()
    {
        if (Interlocked.CompareExchange(ref _trimmingDisk, 1, 0) != 0)
            return;
        try
        {
            var files = new DirectoryInfo(_diskCacheDir).GetFiles("*.img");
            long totalBytes = 0;
            foreach (var f in files)
                totalBytes += f.Length;

            if (totalBytes <= MaxDiskCacheBytes)
                return;

            Array.Sort(files, static (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            long targetBytes = (long)(MaxDiskCacheBytes * 0.75);
            foreach (var f in files)
            {
                if (totalBytes <= targetBytes)
                    break;
                try
                {
                    long len = f.Length;
                    f.Delete();
                    totalBytes -= len;
                }
                catch { }
            }
        }
        catch { }
        finally
        {
            Volatile.Write(ref _trimmingDisk, 0);
        }
    }

    private static string GetCacheKey(TrackDescriptor track)
    {
        string raw = $"{(int)track.Section}:{track.CoverArtIdOrUrl ?? track.ExternalId}";
        byte[] hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexStringLower(hash[..12]);
    }

    private sealed class BitmapMemoryLruCache : LruCache
    {
        public BitmapMemoryLruCache(int maxSizeBytes) : base(maxSizeBytes)
        {
        }

        protected override int SizeOf(Java.Lang.Object? key, Java.Lang.Object? value)
        {
            if (value is Cover cover && !cover.Image.IsRecycled)
                return Math.Max(1, cover.Image.AllocationByteCount);
            return 1;
        }
    }
}
