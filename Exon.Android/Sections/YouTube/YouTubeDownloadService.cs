using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Android.Webkit;
using Exon.Android.Audio;
using Exon.Core.Domain;
using Exon.Core.Storage;
using YoutubeExplode;
using YoutubeExplode.Common;
using YoutubeExplode.Videos;
using YoutubeExplode.Videos.Streams;

namespace Exon.Android.Sections.YouTube;

public enum YouTubeDownloadQuality
{
    AudioOnlyOpus = 1,
    Video720p = 2,
    Video1080p = 3
}

/// <summary>
/// 100% On-device YouTube downloader and storage manager (zero server involvement).
/// Stage 1: Pure C# YoutubeExplode (+ WebView cookies if signed in), preferring hardware-friendly H.264/VP9 over battery-heavy AV1.
/// Stage 2: Automatic fallback to self-updatable on-device yt-dlp extractor (--dump-single-json, 2s short-lived process, no FFmpeg).
/// Separate video + audio streams are saved raw for ExoPlayer MergingMediaSource (0% CPU wasted on FFmpeg muxing).
/// </summary>
public sealed class YouTubeDownloadService
{
    private const string QuotaGbSettingKey = "youtube_max_quota_gb";
    private const long BytesPerGb = 1_000_000_000L;

    private readonly ExonClientDatabase _db;
    private readonly LocalWaveformExtractor _waveformExtractor;
    private readonly HttpClient _http;
    private readonly string _ytDir;
    private readonly string _binDir;

    public event Action<string>? StatusChanged;

    public YouTubeDownloadService(
        ExonClientDatabase db,
        LocalWaveformExtractor waveformExtractor,
        HttpClient httpClient,
        string appFilesDir)
    {
        _db = db;
        _waveformExtractor = waveformExtractor;
        _http = httpClient;
        _ytDir = Path.Combine(appFilesDir, "offline", "youtube");
        _binDir = Path.Combine(appFilesDir, "bin");
        Directory.CreateDirectory(_ytDir);
        Directory.CreateDirectory(_binDir);
    }

    public int GetQuotaLimitGb()
    {
        string? raw = _db.GetSetting(QuotaGbSettingKey);
        return int.TryParse(raw, out int gb) && gb >= 1 ? gb : 10;
    }

    public void SetQuotaLimitGb(int gb)
    {
        _db.SetSetting(QuotaGbSettingKey, Math.Clamp(gb, 1, 250).ToString());
        EnforceStorageQuota();
    }

    public static string? TryExtractVideoId(string? urlOrText)
    {
        if (string.IsNullOrWhiteSpace(urlOrText))
            return null;

        // Extract URL from shared text if surrounded by title/description
        var urlMatch = Regex.Match(urlOrText, @"https?://[^\s]+", RegexOptions.IgnoreCase);
        string candidate = urlMatch.Success ? urlMatch.Value : urlOrText.Trim();

        var vid = VideoId.TryParse(candidate);
        return vid?.Value;
    }

    public async Task<TrackDescriptor> DownloadAsync(
        string urlOrVideoId,
        YouTubeDownloadQuality quality,
        CancellationToken ct = default)
    {
        string videoId = TryExtractVideoId(urlOrVideoId)
            ?? throw new ArgumentException("Не удалось распознать ссылку или ID ролика YouTube.", nameof(urlOrVideoId));

        StatusChanged?.Invoke($"YouTube: получение потоков ({videoId})...");

        ResolvedYouTubeStreams resolved;
        try
        {
            resolved = await ResolveViaYoutubeExplodeAsync(videoId, quality, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke($"YoutubeExplode ({ex.GetType().Name}) -> запуск локального фоллбэка yt-dlp...");
            resolved = await ResolveViaLocalYtDlpAsync(videoId, quality, ct).ConfigureAwait(false);
        }

        string safeId = Regex.Replace(videoId, @"[^a-zA-Z0-9_-]", "");
        string audioPath = Path.Combine(_ytDir, $"{safeId}.audio.{resolved.AudioExt}");
        string? videoPath = resolved.VideoStreamUrl is not null
            ? Path.Combine(_ytDir, $"{safeId}.video.{resolved.VideoExt ?? "mp4"}")
            : null;

        StatusChanged?.Invoke($"Скачивание аудио: {resolved.Title}");
        long audioBytes = await DownloadStreamWithResumeAsync(resolved.AudioStreamUrl, audioPath, ct).ConfigureAwait(false);

        long videoBytes = 0;
        if (videoPath is not null && resolved.VideoStreamUrl is not null)
        {
            StatusChanged?.Invoke($"Скачивание видео ({quality}): {resolved.Title}");
            videoBytes = await DownloadStreamWithResumeAsync(resolved.VideoStreamUrl, videoPath, ct).ConfigureAwait(false);
        }

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string trackId = TrackDescriptor.MakeId(MediaSection.YouTube, videoId);
        var existing = _db.GetTrackById(trackId);
        var existingRec = _db.GetYouTubeDownload(trackId);

        var descriptor = new TrackDescriptor(
            Id: trackId,
            Section: MediaSection.YouTube,
            ExternalId: videoId,
            Title: resolved.Title,
            Artist: resolved.Author,
            Album: quality == YouTubeDownloadQuality.AudioOnlyOpus ? "YouTube Audio" : "YouTube Video",
            Duration: TimeSpan.FromMilliseconds(resolved.DurationMs),
            Codec: videoPath is not null ? $"{resolved.VideoExt?.ToUpperInvariant()}+{resolved.AudioExt.ToUpperInvariant()}" : resolved.AudioExt,
            BitrateKbps: resolved.AudioBitrateKbps,
            SampleRateHz: 48000,
            BitDepth: null,
            IsFavorite: existing?.IsFavorite ?? false,
            PlayCount: existing?.PlayCount ?? 0,
            ReplayGainTrackDb: null,
            ReplayGainPeak: null,
            LocalFilePath: audioPath,
            LocalVideoFilePath: videoPath,
            CoverArtIdOrUrl: $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg",
            FileSizeBytes: audioBytes + videoBytes,
            UpdatedAtUnix: now);

        _db.UpsertTracks(new[] { descriptor }, preserveLocalPaths: false);
        _db.UpsertYouTubeDownload(new YouTubeDownloadRecord(
            TrackId: trackId,
            VideoId: videoId,
            Title: resolved.Title,
            Author: resolved.Author,
            DurationMs: resolved.DurationMs,
            AudioFilePath: audioPath,
            VideoFilePath: videoPath,
            TotalBytes: audioBytes + videoBytes,
            LastPositionMs: existingRec?.LastPositionMs ?? 0L,
            PreferredSpeed: existingRec?.PreferredSpeed ?? 1.0f,
            IsFullyWatched: existingRec?.IsFullyWatched ?? false,
            DownloadedAtUnix: now,
            LastWatchedAtUnix: now));

        // Lazily compute 160-bar waveform from the downloaded audio stream via hardware MediaCodec
        _ = _waveformExtractor.GetOrExtractAsync(descriptor, CancellationToken.None);

        int evicted = EnforceStorageQuota();
        StatusChanged?.Invoke(evicted > 0
            ? $"Готово: {resolved.Title} (автоочищено старых роликов: {evicted})"
            : $"Готово: {resolved.Title}");

        return descriptor;
    }

    /// <summary>
    /// Self-updates the standalone on-device yt-dlp binary directly on the phone without rebuilding the APK.
    /// </summary>
    public async Task<string> SelfUpdateYtDlpBinaryAsync(CancellationToken ct = default)
    {
        string binaryName = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "yt-dlp_linux_aarch64",
            Architecture.Arm => "yt-dlp_linux_armv7l",
            Architecture.X64 => "yt-dlp_linux",
            _ => "yt-dlp_linux_aarch64"
        };

        string downloadUrl = $"https://github.com/yt-dlp/yt-dlp/releases/latest/download/{binaryName}";
        string targetPath = Path.Combine(_binDir, "yt-dlp");
        string tempPath = $"{targetPath}.tmp";

        StatusChanged?.Invoke("Обновление локального экстрактора yt-dlp с GitHub Releases...");
        using var resp = await _http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        await using (var net = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
        {
            await net.CopyToAsync(fs, 65536, ct).ConfigureAwait(false);
        }

        if (File.Exists(targetPath))
            File.Delete(targetPath);
        File.Move(tempPath, targetPath);

        try
        {
            File.SetUnixFileMode(targetPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch
        {
            // Fallback chmod on older Android kernels
            try { Process.Start("chmod", $"700 \"{targetPath}\"")?.WaitForExit(2000); } catch { }
        }

        StatusChanged?.Invoke("Экстрактор yt-dlp успешно обновлён!");
        return targetPath;
    }

    /// <summary>
    /// Deletes ONLY the heavy video file while preserving the lightweight audio file and metadata.
    /// </summary>
    public void StripVideoKeepAudioOnly(string trackId)
    {
        var rec = _db.GetYouTubeDownload(trackId);
        if (rec is null || string.IsNullOrWhiteSpace(rec.VideoFilePath))
            return;

        if (File.Exists(rec.VideoFilePath))
            File.Delete(rec.VideoFilePath);

        long remainingBytes = File.Exists(rec.AudioFilePath) ? new FileInfo(rec.AudioFilePath).Length : 0L;
        _db.SetTrackLocalPath(trackId, rec.AudioFilePath, localVideoPath: null);
        _db.UpsertYouTubeDownload(rec with { VideoFilePath = null, TotalBytes = remainingBytes });
    }

    public void DeleteYouTubeItem(string trackId)
    {
        var rec = _db.GetYouTubeDownload(trackId);
        if (rec is not null)
        {
            if (File.Exists(rec.AudioFilePath)) File.Delete(rec.AudioFilePath);
            if (!string.IsNullOrWhiteSpace(rec.VideoFilePath) && File.Exists(rec.VideoFilePath))
                File.Delete(rec.VideoFilePath);
        }
        _db.RemoveYouTubeDownloadRecord(trackId);
    }

    public int EnforceStorageQuota()
    {
        long maxBytes = GetQuotaLimitGb() * BytesPerGb;
        var candidates = _db.SelectYouTubeEvictionCandidates(maxBytes);
        foreach (var item in candidates)
        {
            DeleteYouTubeItem(item.TrackId);
        }
        return candidates.Count;
    }

    public PlaylistSummary CreateYouTubePlaylist(string name, IReadOnlyList<TrackDescriptor>? initialTracks = null)
    {
        string extId = Guid.NewGuid().ToString("N");
        var summary = new PlaylistSummary(
            $"ytpl:{extId}",
            MediaSection.YouTube,
            extId,
            name.Trim(),
            initialTracks?.Count ?? 0,
            TimeSpan.Zero,
            IsOfflinePinned: true,
            UpdatedAtUnix: DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        _db.SavePlaylist(summary, initialTracks?.Select(t => t.Id).ToList() ?? new List<string>());
        return summary;
    }

    private async Task<ResolvedYouTubeStreams> ResolveViaYoutubeExplodeAsync(
        string videoId,
        YouTubeDownloadQuality quality,
        CancellationToken ct)
    {
        var cookies = ExtractWebViewCookies();
        var yt = cookies.Count > 0 ? new YoutubeClient(_http, cookies) : new YoutubeClient(_http);

        var video = await yt.Videos.GetAsync(videoId, ct).ConfigureAwait(false);
        var manifest = await yt.Videos.Streams.GetManifestAsync(videoId, ct).ConfigureAwait(false);

        var audioStreams = manifest.GetAudioOnlyStreams().ToList();
        var bestAudio = audioStreams
            .OrderByDescending(s => s.Container == Container.WebM ? 1 : 0) // Prefer Opus for efficiency
            .ThenByDescending(s => s.Bitrate.BitsPerSecond)
            .FirstOrDefault();

        if (bestAudio is null)
        {
            var muxed = manifest.GetMuxedStreams()
                .OrderByDescending(s => s.VideoQuality.MaxHeight)
                .FirstOrDefault()
                ?? throw new InvalidOperationException("Не найдено доступных медиапотоков для видео.");

            return new ResolvedYouTubeStreams(
                video.Title,
                video.Author.ChannelTitle,
                (long)(video.Duration?.TotalMilliseconds ?? 0),
                muxed.Url,
                muxed.Container.Name.ToLowerInvariant(),
                (int)(muxed.Bitrate.KiloBitsPerSecond),
                quality == YouTubeDownloadQuality.AudioOnlyOpus ? null : muxed.Url,
                muxed.Container.Name.ToLowerInvariant());
        }

        string? videoUrl = null;
        string? videoExt = null;

        if (quality != YouTubeDownloadQuality.AudioOnlyOpus)
        {
            int maxHeight = quality == YouTubeDownloadQuality.Video720p ? 720 : 1080;
            // Prefer H.264 (avc1) or VP9 over AV1 to guarantee low-power hardware decoding on all Android SoCs
            var bestVideo = manifest.GetVideoOnlyStreams()
                .Where(v => v.VideoQuality.MaxHeight <= maxHeight)
                .OrderByDescending(v => v.VideoQuality.MaxHeight)
                .ThenByDescending(v => !v.VideoCodec.StartsWith("av01", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenByDescending(v => v.Bitrate.BitsPerSecond)
                .FirstOrDefault();

            if (bestVideo is not null)
            {
                videoUrl = bestVideo.Url;
                videoExt = bestVideo.Container.Name.ToLowerInvariant();
            }
        }

        return new ResolvedYouTubeStreams(
            video.Title,
            video.Author.ChannelTitle,
            (long)(video.Duration?.TotalMilliseconds ?? 0),
            bestAudio.Url,
            bestAudio.Container.Name.ToLowerInvariant(),
            (int)bestAudio.Bitrate.KiloBitsPerSecond,
            videoUrl,
            videoExt);
    }

    private async Task<ResolvedYouTubeStreams> ResolveViaLocalYtDlpAsync(
        string videoId,
        YouTubeDownloadQuality quality,
        CancellationToken ct)
    {
        string ytDlpPath = Path.Combine(_binDir, "yt-dlp");
        if (!File.Exists(ytDlpPath))
        {
            ytDlpPath = await SelfUpdateYtDlpBinaryAsync(ct).ConfigureAwait(false);
        }

        var psi = new ProcessStartInfo
        {
            FileName = ytDlpPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("--dump-single-json");
        psi.ArgumentList.Add("--no-playlist");
        psi.ArgumentList.Add("--no-warnings");
        psi.ArgumentList.Add($"https://www.youtube.com/watch?v={videoId}");

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Не удалось запустить локальный экстрактор yt-dlp.");

        string stdout = await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        string stderr = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);

        if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            throw new InvalidOperationException($"yt-dlp завершился с ошибкой ({proc.ExitCode}): {stderr}");

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        string title = root.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? videoId : videoId;
        string uploader = root.TryGetProperty("uploader", out var uEl) ? uEl.GetString() ?? "YouTube" : "YouTube";
        long durationMs = root.TryGetProperty("duration", out var dEl) && dEl.TryGetDouble(out double dSec)
            ? (long)(dSec * 1000.0)
            : 0L;

        string? bestAudioUrl = null;
        string bestAudioExt = "webm";
        double bestAbr = -1;

        int maxHeight = quality == YouTubeDownloadQuality.Video720p ? 720 : 1080;
        string? bestVideoUrl = null;
        string bestVideoExt = "mp4";
        int bestHeight = -1;

        if (root.TryGetProperty("formats", out var formats) && formats.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in formats.EnumerateArray())
            {
                string? url = f.TryGetProperty("url", out var u) ? u.GetString() : null;
                if (string.IsNullOrWhiteSpace(url))
                    continue;

                string acodec = f.TryGetProperty("acodec", out var ac) ? ac.GetString() ?? "none" : "none";
                string vcodec = f.TryGetProperty("vcodec", out var vc) ? vc.GetString() ?? "none" : "none";
                string ext = f.TryGetProperty("ext", out var ex) ? ex.GetString() ?? "mp4" : "mp4";

                if (acodec != "none" && vcodec == "none")
                {
                    double abr = f.TryGetProperty("abr", out var ab) && ab.TryGetDouble(out double aVal) ? aVal : 64.0;
                    if (abr > bestAbr)
                    {
                        bestAbr = abr;
                        bestAudioUrl = url;
                        bestAudioExt = ext;
                    }
                }
                else if (quality != YouTubeDownloadQuality.AudioOnlyOpus && vcodec != "none" && acodec == "none")
                {
                    int h = f.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out int hv) ? hv : 0;
                    if (h > 0 && h <= maxHeight && !vcodec.StartsWith("av01", StringComparison.OrdinalIgnoreCase) && h >= bestHeight)
                    {
                        bestHeight = h;
                        bestVideoUrl = url;
                        bestVideoExt = ext;
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(bestAudioUrl))
            throw new InvalidOperationException("yt-dlp не вернул прямой URL аудиопотока.");

        return new ResolvedYouTubeStreams(
            title,
            uploader,
            durationMs,
            bestAudioUrl,
            bestAudioExt,
            (int)Math.Max(64, bestAbr),
            quality == YouTubeDownloadQuality.AudioOnlyOpus ? null : bestVideoUrl,
            bestVideoExt);
    }

    private async Task<long> DownloadStreamWithResumeAsync(string streamUrl, string finalPath, CancellationToken ct)
    {
        string partPath = $"{finalPath}.part";
        long existingOffset = File.Exists(partPath) ? new FileInfo(partPath).Length : 0L;

        using var req = new HttpRequestMessage(HttpMethod.Get, streamUrl);
        req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Linux; Android 14) AppleWebKit/537.36 Chrome/128.0.0.0 Mobile Safari/537.36");
        if (existingOffset > 0)
            req.Headers.Range = new RangeHeaderValue(existingOffset, null);

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        bool append = resp.StatusCode == HttpStatusCode.PartialContent && existingOffset > 0;
        if (!append)
            resp.EnsureSuccessStatusCode();

        await using (var net = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var fs = new FileStream(
            partPath,
            append ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 131072,
            useAsync: true))
        {
            await net.CopyToAsync(fs, 131072, ct).ConfigureAwait(false);
        }

        if (File.Exists(finalPath))
            File.Delete(finalPath);
        File.Move(partPath, finalPath);
        return new FileInfo(finalPath).Length;
    }

    private static List<Cookie> ExtractWebViewCookies()
    {
        var list = new List<Cookie>();
        try
        {
            string? raw = CookieManager.Instance?.GetCookie("https://www.youtube.com");
            if (string.IsNullOrWhiteSpace(raw))
                return list;

            foreach (var part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0)
                    continue;

                string name = part[..eq].Trim();
                string val = part[(eq + 1)..].Trim();
                list.Add(new Cookie(name, val, "/", ".youtube.com"));
            }
        }
        catch
        {
            // WebView CookieManager unavailable on headless thread
        }
        return list;
    }

    private sealed record ResolvedYouTubeStreams(
        string Title,
        string Author,
        long DurationMs,
        string AudioStreamUrl,
        string AudioExt,
        int AudioBitrateKbps,
        string? VideoStreamUrl,
        string? VideoExt);
}
