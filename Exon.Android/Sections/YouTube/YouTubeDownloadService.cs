using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Exon.Android.Audio;
using Exon.Android.Diagnostics;
using Exon.Core.Domain;
using Exon.Core.Storage;
using Exon.Core.YouTube;
using YoutubeExplode;
using YoutubeExplode.Common;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using YoutubeExplode.Videos;
using YoutubeExplode.Videos.Streams;

namespace Exon.Android.Sections.YouTube;

public enum YouTubeDownloadQuality
{
    AudioOnlyOpus = 1,
    Video720p = 2,
    Video1080p = 3
}

public sealed class YouTubeDownloadService
{
    private const string QUOTA_GB_SETTING_KEY = "youtube_max_quota_gb";
    private const long BYTES_PER_GB = 1_000_000_000L;
    private const int RESUME_OVERLAP_BYTES = 8192;
    private const string PARTIAL_DIRECTORY = ".partial";
    private const int MANIFEST_TIMEOUT_SECONDS = 20;

    private readonly ExonClientDatabase _db;
    private readonly LocalWaveformExtractor _waveformExtractor;
    private readonly SocketsHttpHandler _youtubeSocketsHandler;
    private readonly string _ytDir;
    private readonly YtDlpDownloadEngine _ytDlp;
    private readonly ConcurrentDictionary<string, byte> _activeDownloads = new();
    private readonly object _libraryLock = new();

    public event Action<string>? StatusChanged;

    public YouTubeDownloadService(
        ExonClientDatabase db,
        LocalWaveformExtractor waveformExtractor,
        HttpClient httpClient,
        YtDlpDownloadEngine ytDlp,
        string appFilesDir)
    {
        _db = db;
        _waveformExtractor = waveformExtractor;
        _ = httpClient;
        _youtubeSocketsHandler = new SocketsHttpHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.Brotli | DecompressionMethods.GZip | DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 8
        };
        _ytDir = Path.Combine(appFilesDir, "offline", "youtube");
        _ytDlp = ytDlp;
        Directory.CreateDirectory(_ytDir);
    }

    public int GetQuotaLimitGb()
    {
        string? raw = _db.GetSetting(QUOTA_GB_SETTING_KEY);
        return int.TryParse(raw, out int gb) && gb >= 1 ? gb : 10;
    }

    public void SetQuotaLimitGb(int gb)
    {
        _db.SetSetting(QUOTA_GB_SETTING_KEY, Math.Clamp(gb, 1, 250).ToString());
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
        if (vid is null && urlMatch.Success)
        {
            vid = VideoId.TryParse(candidate.TrimEnd('.', ',', '!', '?', ')', ']', ';', '"', '\''));
        }
        return vid?.Value;
    }

    public long GetCacheUsageBytes()
    {
        try
        {
            if (!Directory.Exists(_ytDir)) return 0L;
            return Directory.EnumerateFiles(_ytDir, "*", SearchOption.AllDirectories)
                .Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
        }
        catch { return 0L; }
    }

    internal async Task<TrackDescriptor> DownloadAsync(
        YouTubeDownloadJob job,
        IProgress<YouTubeDownloadProgress> progress,
        CancellationToken cancellationToken)
    {
        string videoId = job.VideoId;
        YouTubeDownloadQuality quality = (YouTubeDownloadQuality)job.Quality;
        lock (_libraryLock)
        {
            if (!_activeDownloads.TryAdd(videoId, 0))
            {
                throw new YouTubeDownloadBusyException();
            }
        }

        string staging = Path.Combine(_ytDir, PARTIAL_DIRECTORY, videoId, ((int)quality).ToString());
        try
        {
            Directory.CreateDirectory(staging);
            YouTubeCookieSnapshot cookieSnapshot = YouTubeWebViewCookies.Capture();
            bool preferYtDlp = cookieSnapshot.HasAuthCookies;
            string primaryEngine = preferYtDlp ? "yt-dlp" : "YoutubeExplode";
            string fallbackEngine = preferYtDlp ? "YoutubeExplode" : "yt-dlp";
            string engineUsed = primaryEngine;

            ExonLog.Info("YouTube",
                $"Выбор движка для {videoId} ({quality}): основной={primaryEngine}, резерв={fallbackEngine} (cookies: {cookieSnapshot.RawCookies.Count}, авторизация: {(cookieSnapshot.HasAuthCookies ? "да" : "нет")}).");

            DownloadedMedia downloaded;
            try
            {
                downloaded = preferYtDlp
                    ? await _ytDlp.DownloadAsync(videoId, quality, staging, progress, cancellationToken).ConfigureAwait(false)
                    : await DownloadWithYoutubeExplodeAsync(videoId, quality, staging, cookieSnapshot, progress, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception primary) when (IsSourceFailure(primary) && !cancellationToken.IsCancellationRequested)
            {
                ExonLog.Warn("YouTube", $"[{primaryEngine}] Не удалось скачать {videoId} ({quality}), переход на резерв {fallbackEngine}: {primary.Message}", primary);
                Report(progress, $"Резервная загрузка через {fallbackEngine}…");
                engineUsed = fallbackEngine;
                try
                {
                    downloaded = preferYtDlp
                        ? await DownloadWithYoutubeExplodeAsync(videoId, quality, staging, cookieSnapshot, progress, cancellationToken).ConfigureAwait(false)
                        : await _ytDlp.DownloadAsync(videoId, quality, staging, progress, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception fallback) when (IsSourceFailure(fallback) && !cancellationToken.IsCancellationRequested)
                {
                    ExonLog.Error("YouTube", $"[{fallbackEngine}] Резервная загрузка {videoId} ({quality}) завершилась ошибкой: {fallback.Message}", fallback);
                    throw new YouTubeDownloadException("Оба способа загрузки завершились ошибкой.",
                        new AggregateException(primary, fallback));
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            VerifyCompletedMedia(downloaded, quality);
            TrackDescriptor track = Publish(job.Id, videoId, quality, downloaded);
            TryDeleteStaging(Path.GetDirectoryName(staging)!);
            ExonLog.Info("YouTube", $"[{engineUsed}] Этап «publish» завершён для {videoId} ({quality}): {downloaded.Title}");
            _ = _waveformExtractor.GetOrExtractAsync(track, CancellationToken.None);
            Report(progress, $"Готово: {downloaded.Title}", 100);
            return track;
        }
        finally
        {
            _activeDownloads.TryRemove(videoId, out _);
        }
    }

    public async Task SelfUpdateYtDlpBinaryAsync(CancellationToken cancellationToken = default)
    {
        Report(null, "Обновление yt-dlp…");
        string version = await _ytDlp.UpdateAsync(cancellationToken).ConfigureAwait(false);
        Report(null, $"yt-dlp готов к работе ({version}).");
    }

    private void Report(IProgress<YouTubeDownloadProgress>? progress, string message, int? percent = null)
    {
        if (progress is null)
        {
            StatusChanged?.Invoke(message);
        }
        else
        {
            progress.Report(new YouTubeDownloadProgress(message, percent));
        }
    }

    private TrackDescriptor Publish(int jobId, string videoId, YouTubeDownloadQuality quality, DownloadedMedia downloaded)
    {
        lock (_libraryLock)
        {
            string generation = Guid.NewGuid().ToString("N");
            string audioPath = Path.Combine(_ytDir, $"{videoId}.{generation}.audio{Path.GetExtension(downloaded.AudioPath)}");
            string? videoPath = downloaded.VideoPath is null
                ? null
                : downloaded.VideoPath == downloaded.AudioPath
                    ? audioPath
                    : Path.Combine(_ytDir, $"{videoId}.{generation}.video{Path.GetExtension(downloaded.VideoPath)}");

            long totalBytes = new FileInfo(downloaded.AudioPath).Length;
            if (downloaded.VideoPath is not null && downloaded.VideoPath != downloaded.AudioPath)
            {
                totalBytes += new FileInfo(downloaded.VideoPath).Length;
            }

            string trackId = TrackDescriptor.MakeId(MediaSection.YouTube, videoId);
            YouTubeDownloadRecord? previous = _db.GetYouTubeDownload(trackId);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            TrackDescriptor descriptor = new(
                Id: trackId,
                Section: MediaSection.YouTube,
                ExternalId: videoId,
                Title: downloaded.Title,
                Artist: downloaded.Author,
                Album: quality == YouTubeDownloadQuality.AudioOnlyOpus ? "YouTube Audio" : "YouTube Video",
                Duration: TimeSpan.FromMilliseconds(downloaded.DurationMs),
                Codec: downloaded.AudioCodec,
                BitrateKbps: downloaded.AudioBitrateKbps,
                SampleRateHz: null,
                BitDepth: null,
                IsFavorite: false,
                PlayCount: 0,
                ReplayGainTrackDb: null,
                ReplayGainPeak: null,
                LocalFilePath: audioPath,
                LocalVideoFilePath: videoPath,
                CoverArtIdOrUrl: $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg",
                FileSizeBytes: totalBytes,
                UpdatedAtUnix: now);
            YouTubeDownloadRecord record = new(
                trackId, videoId, downloaded.Title, downloaded.Author, downloaded.DurationMs,
                audioPath, videoPath, totalBytes, 0, 1f, false, now, now);

            try
            {
                File.Move(downloaded.AudioPath, audioPath);
                if (videoPath is not null && videoPath != audioPath)
                {
                    File.Move(downloaded.VideoPath!, videoPath);
                }

                if (!_db.SaveCompletedYouTubeDownload(descriptor, record, jobId))
                {
                    throw new OperationCanceledException();
                }
            }
            catch
            {
                RestoreStagedFile(audioPath, downloaded.AudioPath);
                if (videoPath is not null && videoPath != audioPath)
                {
                    RestoreStagedFile(videoPath, downloaded.VideoPath!);
                }
                throw;
            }

            DeleteObsoleteFile(previous?.AudioFilePath);
            if (previous?.VideoFilePath != previous?.AudioFilePath)
            {
                DeleteObsoleteFile(previous?.VideoFilePath);
            }

            try
            {
                EnforceStorageQuota(trackId);
            }
            catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
            {
                ExonLog.Warn("YouTube", "Could not enforce the YouTube storage quota after publishing.", ex);
            }
            return descriptor;
        }
    }

    private static void RestoreStagedFile(string published, string staging)
    {
        try
        {
            if (File.Exists(published))
            {
                File.Move(published, staging, overwrite: true);
            }
        }
        catch (IOException ex)
        {
            ExonLog.Warn("YouTube", "Could not restore staged file.", ex);
        }
    }

    private static void DeleteObsoleteFile(string? path)
    {
        try
        {
            if (path is not null)
            {
                File.Delete(path);
            }
        }
        catch (IOException ex)
        {
            ExonLog.Warn("YouTube", "Could not remove obsolete download file.", ex);
        }
    }

    private static void TryDeleteStaging(string staging)
    {
        try
        {
            Directory.Delete(staging, recursive: true);
        }
        catch (IOException ex)
        {
            ExonLog.Warn("YouTube", "Could not remove download staging directory.", ex);
        }
    }

    internal void CleanUpInterruptedDownloads()
    {
        lock (_libraryLock)
        {
            try
            {
                HashSet<string> published = new(_db.GetPublishedYouTubePaths(), StringComparer.Ordinal);
                foreach (string path in Directory.EnumerateFiles(_ytDir))
                {
                    if (Regex.IsMatch(Path.GetFileName(path), @"^[\w-]{11}\.[a-f0-9]{32}\.(audio|video)\.")
                        && !published.Contains(path))
                    {
                        DeleteObsoleteFile(path);
                    }
                }

                string partial = Path.Combine(_ytDir, PARTIAL_DIRECTORY);
                if (Directory.Exists(partial))
                {
                    DateTime cutoff = DateTime.UtcNow.AddDays(-7);
                    foreach (string folder in Directory.EnumerateDirectories(partial))
                    {
                        string videoId = Path.GetFileName(folder);
                        if (!_activeDownloads.ContainsKey(videoId) &&
                            Directory.GetLastWriteTimeUtc(folder) < cutoff &&
                            !Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                                .Any(path => File.GetLastWriteTimeUtc(path) >= cutoff))
                        {
                            TryDeleteStaging(folder);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
            {
                ExonLog.Warn("YouTube", "Could not clean interrupted downloads.", ex);
            }
        }
    }

    /// <summary>
    /// Deletes ONLY the heavy video file while preserving the lightweight audio file and metadata.
    /// </summary>
    public void StripVideoKeepAudioOnly(string trackId)
    {
        lock (_libraryLock)
        {
            YouTubeDownloadRecord? rec = _db.GetYouTubeDownload(trackId);
            if (rec is null || string.IsNullOrWhiteSpace(rec.VideoFilePath))
            {
                return;
            }

            if (rec.AudioFilePath == rec.VideoFilePath)
            {
                StatusChanged?.Invoke("В этом файле аудио и видео объединены. Скачайте ролик в режиме «Звук».");
                return;
            }

            File.Delete(rec.VideoFilePath);
            long remainingBytes = File.Exists(rec.AudioFilePath) ? new FileInfo(rec.AudioFilePath).Length : 0L;
            _db.SetTrackLocalPath(trackId, rec.AudioFilePath, localVideoPath: null);
            _db.UpsertYouTubeDownload(rec with { VideoFilePath = null, TotalBytes = remainingBytes });
        }
    }

    public void DeleteYouTubeItem(string trackId)
    {
        lock (_libraryLock)
        {
            YouTubeDownloadRecord? rec = _db.GetYouTubeDownload(trackId);
            if (rec is not null)
            {
                File.Delete(rec.AudioFilePath);
                if (rec.VideoFilePath is not null && rec.VideoFilePath != rec.AudioFilePath)
                {
                    File.Delete(rec.VideoFilePath);
                }
            }
            _db.RemoveYouTubeDownloadRecord(trackId);
        }
    }

    public int EnforceStorageQuota(string? keepTrackId = null)
    {
        lock (_libraryLock)
        {
            long maxBytes = GetQuotaLimitGb() * BYTES_PER_GB;
            IReadOnlyList<YouTubeDownloadRecord> candidates = _db.SelectYouTubeEvictionCandidates(maxBytes, keepTrackId);
            foreach (YouTubeDownloadRecord item in candidates)
            {
                DeleteYouTubeItem(item.TrackId);
            }
            return candidates.Count;
        }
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

    private async Task<DownloadedMedia> DownloadWithYoutubeExplodeAsync(
        string videoId, YouTubeDownloadQuality quality, string staging,
        YouTubeCookieSnapshot cookies,
        IProgress<YouTubeDownloadProgress>? progress, CancellationToken cancellationToken)
    {
        using HttpClient client = new(new YoutubeExplodeHttpHandler(_youtubeSocketsHandler, cookies), disposeHandler: false)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        using YoutubeClient youtube = cookies.NetCookies.Count > 0
            ? new YoutubeClient(client, cookies.NetCookies)
            : new YoutubeClient(client);

        for (int attempt = 0; ; attempt++)
        {
            string stage = "manifest";
            try
            {
                ExonLog.Info("YouTube",
                    $"[YoutubeExplode] Попытка {attempt + 1}, этап «{stage}» для {videoId} ({quality}), cookies: {cookies.NetCookies.Count} (авторизация: {(cookies.HasAuthCookies ? "да" : "нет")}).");
                Report(progress, "Получение форматов через YoutubeExplode…");
                (Video video, StreamManifest manifest) = await ResolveManifestAsync(youtube, videoId, cancellationToken)
                    .ConfigureAwait(false);

                AudioOnlyStreamInfo? audio = manifest.GetAudioOnlyStreams()
                    .OrderByDescending(stream => stream.AudioCodec.Equals("opus", StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(stream => stream.Bitrate.BitsPerSecond)
                    .FirstOrDefault();
                IVideoStreamInfo? picture = null;
                if (quality != YouTubeDownloadQuality.AudioOnlyOpus)
                {
                    int maxHeight = quality == YouTubeDownloadQuality.Video720p ? 720 : 1080;
                    IEnumerable<IVideoStreamInfo> candidates = manifest.GetMuxedStreams();
                    if (audio is not null)
                    {
                        candidates = candidates.Concat(manifest.GetVideoOnlyStreams());
                    }

                    picture = candidates.Where(stream => GetResolution(stream) <= maxHeight)
                        .OrderByDescending(GetResolution)
                        .ThenBy(stream => stream.VideoCodec.StartsWith("av01", StringComparison.OrdinalIgnoreCase))
                        .ThenByDescending(stream => stream is VideoOnlyStreamInfo)
                        .ThenByDescending(stream => stream.Bitrate.BitsPerSecond)
                        .FirstOrDefault();
                    if (picture is null)
                    {
                        throw new YouTubeDownloadException("Не найден подходящий видеопоток.");
                    }
                }

                IAudioStreamInfo sound = (picture as IAudioStreamInfo) ?? audio
                    ?? throw new YouTubeDownloadException("Не найден отдельный аудиопоток.");
                bool muxed = picture is MuxedStreamInfo;
                stage = muxed ? "muxed" : "audio";
                Report(progress, muxed ? "Скачивание видео со звуком…" : "Скачивание аудио…");
                string audioPath = await CopyYoutubeStreamAsync(youtube, sound, staging, "audio",
                    expectAudio: true, expectVideo: muxed,
                    progress, 0, picture is VideoOnlyStreamInfo ? 20 : 100, cancellationToken).ConfigureAwait(false);

                string? videoPath = picture is null ? null : audioPath;
                if (picture is VideoOnlyStreamInfo videoOnly)
                {
                    stage = "video";
                    Report(progress, $"Скачивание видео {GetResolution(videoOnly)}p…");
                    videoPath = await CopyYoutubeStreamAsync(youtube, videoOnly, staging, "video",
                        expectAudio: false, expectVideo: true,
                        progress, 20, 100, cancellationToken).ConfigureAwait(false);
                }

                return new DownloadedMedia(video.Title, video.Author.ChannelTitle,
                    (long)(video.Duration?.TotalMilliseconds ?? 0), audioPath, videoPath, sound.AudioCodec,
                    (int)sound.Bitrate.KiloBitsPerSecond);
            }
            catch (Exception ex) when (attempt == 0 && stage != "manifest" && IsForbidden(ex) && !cancellationToken.IsCancellationRequested)
            {
                ExonLog.Warn("YouTube", $"[YoutubeExplode] Этап «{stage}» вернул HTTP 403 для {videoId}; обновление манифеста: {ex.Message}", ex);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                ExonLog.Warn("YouTube", $"[YoutubeExplode] Сбой на этапе «{stage}» (попытка {attempt + 1}) для {videoId}: {ex.Message}", ex);
                throw;
            }
        }
    }

    private static int GetResolution(IVideoStreamInfo stream) =>
        Math.Min(stream.VideoResolution.Height, stream.VideoResolution.Width);

    private static async Task<(Video, StreamManifest)> ResolveManifestAsync(
        YoutubeClient youtube, string videoId, CancellationToken cancellationToken)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(MANIFEST_TIMEOUT_SECONDS));
        Stopwatch watch = Stopwatch.StartNew();
        Task<Video> videoTask = youtube.Videos.GetAsync(videoId, deadline.Token).AsTask();
        Task<StreamManifest> manifestTask = youtube.Videos.Streams.GetManifestAsync(videoId, deadline.Token).AsTask();
        try
        {
            Task first = await Task.WhenAny(videoTask, manifestTask).ConfigureAwait(false);
            await first.ConfigureAwait(false);
            await Task.WhenAll(videoTask, manifestTask).ConfigureAwait(false);
            ExonLog.Info("YouTube", $"[YoutubeExplode] Metadata and formats resolved for {videoId} in {watch.Elapsed.TotalSeconds:0.1}s.");
            return (await videoTask.ConfigureAwait(false), await manifestTask.ConfigureAwait(false));
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("YouTube не вернул список форматов вовремя.", ex);
        }
        finally
        {
            await deadline.CancelAsync().ConfigureAwait(false);
            try
            {
                await Task.WhenAll(videoTask, manifestTask).ConfigureAwait(false);
            }
            catch (Exception) when (videoTask.IsFaulted || videoTask.IsCanceled || manifestTask.IsFaulted || manifestTask.IsCanceled)
            {
                // Observe both concurrent requests while preserving the original failure.
            }
        }
    }

    private static async Task<string> CopyYoutubeStreamAsync(
        YoutubeClient youtube, IStreamInfo format, string staging, string role,
        bool expectAudio, bool expectVideo,
        IProgress<YouTubeDownloadProgress>? progress, int startPercent, int endPercent, CancellationToken cancellationToken)
    {
        long expected = format.Size.Bytes;
        if (expected <= 0)
        {
            throw new YouTubeDownloadException("YouTube не сообщил размер потока.");
        }

        Match itag = Regex.Match(format.Url, @"[?&]itag=(\d+)(?:&|$)", RegexOptions.CultureInvariant);
        string identity = itag.Success ? itag.Groups[1].Value : format.Url;
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{identity}|{format.Size.Bytes}|{format.Bitrate.BitsPerSecond}|{format.Container.Name}")));
        string path = Path.Combine(staging, $"youtubeexplode-{role}-{hash}.{format.Container.Name.ToLowerInvariant()}");

        if (File.Exists(path) && new FileInfo(path).Length == expected)
        {
            if (IsUsableMediaFile(path, expectAudio, expectVideo))
            {
                return path;
            }
            File.Delete(path);
        }

        await using (FileStream destination = new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
            bufferSize: 128 * 1024, useAsync: true))
        {
            if (destination.Length > expected)
            {
                destination.SetLength(0);
            }

            long offset = destination.Length;
            await using Stream source = await OpenYoutubeStreamAsync(youtube, format, cancellationToken).ConfigureAwait(false);
            using CancellationTokenSource readDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (offset > 0)
            {
                offset = await VerifyResumeAsync(source, destination, offset, readDeadline, cancellationToken).ConfigureAwait(false);
            }

            byte[] buffer = new byte[128 * 1024];
            int lastPercent = -1;
            while (offset < expected)
            {
                int read;
                readDeadline.CancelAfter(TimeSpan.FromSeconds(45));
                try
                {
                    read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, expected - offset)),
                        readDeadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException("Тайм-аут чтения потока YouTube.", ex);
                }
                catch (IOException ex)
                {
                    throw new YouTubeDownloadException("Соединение при скачивании с YouTube прервано.", ex);
                }

                readDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
                if (read == 0)
                {
                    throw new YouTubeDownloadException("YouTube оборвал поток раньше ожидаемого размера.");
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                offset += read;
                int percent = Math.Min(99, startPercent + (int)((endPercent - startPercent) * (double)offset / expected));
                if (percent != lastPercent)
                {
                    progress?.Report(new YouTubeDownloadProgress("Скачивание через YoutubeExplode…", percent));
                    lastPercent = percent;
                }
            }

            await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        if (new FileInfo(path).Length != expected || !IsUsableMediaFile(path, expectAudio, expectVideo))
        {
            File.Delete(path);
            throw new YouTubeDownloadException("YoutubeExplode сохранил неполный или повреждённый файл.");
        }

        return path;
    }

    private static void VerifyCompletedMedia(DownloadedMedia downloaded, YouTubeDownloadQuality quality)
    {
        if (!File.Exists(downloaded.AudioPath) || new FileInfo(downloaded.AudioPath).Length <= 0)
        {
            throw new YouTubeDownloadException("Аудиофайл отсутствует или пуст после завершения загрузки.");
        }

        if (quality != YouTubeDownloadQuality.AudioOnlyOpus)
        {
            if (string.IsNullOrWhiteSpace(downloaded.VideoPath)
                || !File.Exists(downloaded.VideoPath)
                || new FileInfo(downloaded.VideoPath).Length <= 0)
            {
                throw new YouTubeDownloadException("Видеофайл отсутствует или пуст — один звук не считается успехом.");
            }
        }
    }

    private static bool IsUsableMediaFile(string path, bool expectAudio, bool expectVideo)
    {
        using global::Android.Media.MediaExtractor extractor = new();
        try
        {
            extractor.SetDataSource(path);
            bool audio = false;
            bool video = false;
            for (int index = 0; index < extractor.TrackCount; index++)
            {
                using global::Android.Media.MediaFormat track = extractor.GetTrackFormat(index);
                string? type = track.GetString(global::Android.Media.MediaFormat.KeyMime);
                audio |= type?.StartsWith("audio/", StringComparison.Ordinal) == true;
                video |= type?.StartsWith("video/", StringComparison.Ordinal) == true;
            }

            return audio == expectAudio && video == expectVideo;
        }
        catch (Java.Lang.Exception)
        {
            return false;
        }
        finally
        {
            try
            {
                extractor.Release();
            }
            catch (Java.Lang.Exception)
            {
            }
        }
    }

    private static async Task<long> VerifyResumeAsync(
        Stream source, FileStream destination, long offset, CancellationTokenSource deadline, CancellationToken cancellationToken)
    {
        int length = (int)Math.Min(offset, RESUME_OVERLAP_BYTES);
        long start = offset - length;
        byte[] saved = new byte[length];
        byte[] remote = new byte[length];
        destination.Position = start;
        await destination.ReadExactlyAsync(saved, cancellationToken).ConfigureAwait(false);
        source.Seek(start, SeekOrigin.Begin);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            await source.ReadExactlyAsync(remote, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Истекло время проверки докачки YouTube.", ex);
        }
        catch (IOException ex)
        {
            throw new YouTubeDownloadException("Не удалось проверить данные для докачки YouTube.", ex);
        }
        finally
        {
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
        }

        if (saved.AsSpan().SequenceEqual(remote))
        {
            return offset;
        }

        destination.SetLength(0);
        destination.Position = 0;
        source.Seek(0, SeekOrigin.Begin);
        return 0;
    }

    private static async Task<Stream> OpenYoutubeStreamAsync(
        YoutubeClient youtube, IStreamInfo format, CancellationToken cancellationToken)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            return await youtube.Videos.Streams.GetAsync(format, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Тайм-аут подключения к потоку YouTube.", ex);
        }
        catch (IOException ex)
        {
            throw new YouTubeDownloadException("Не удалось открыть поток YouTube.", ex);
        }
    }

    private static bool IsSourceFailure(Exception exception) =>
        exception is not YouTubeAuthRequiredException && !IsTooManyRequests(exception) && !IsDiskFull(exception) && (
            exception is YoutubeExplode.Exceptions.YoutubeExplodeException or TimeoutException or YouTubeDownloadException
                or Java.Lang.Exception or System.Text.Json.JsonException or HttpRequestException);

    private static bool IsTooManyRequests(Exception exception) =>
        exception is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }
        || exception is AggregateException aggregate && aggregate.InnerExceptions.Any(IsTooManyRequests)
        || exception.InnerException is not null && IsTooManyRequests(exception.InnerException);

    private static bool IsDiskFull(Exception exception) =>
        exception is IOException io && ((io.HResult & 0xFFFF) == 28 || io.Message.Contains("No space left on device", StringComparison.OrdinalIgnoreCase))
        || exception is AggregateException aggregate && aggregate.InnerExceptions.Any(IsDiskFull)
        || exception.InnerException is not null && IsDiskFull(exception.InnerException);

    private static bool IsForbidden(Exception exception) =>
        exception is HttpRequestException { StatusCode: HttpStatusCode.Forbidden }
        || exception.InnerException is not null && IsForbidden(exception.InnerException);

    private sealed class YoutubeExplodeHttpHandler(SocketsHttpHandler inner, YouTubeCookieSnapshot cookies)
        : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri? uri = request.RequestUri;
            bool isYoutubeHost = uri is not null
                && (uri.Host.Equals("youtube.com", StringComparison.OrdinalIgnoreCase)
                    || uri.Host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase));
            bool isYoutubeApiPost = isYoutubeHost
                && request.Method == HttpMethod.Post
                && uri!.AbsolutePath.StartsWith("/youtubei/", StringComparison.Ordinal);
            bool isPlayerRequest = isYoutubeApiPost
                && uri!.AbsolutePath.StartsWith("/youtubei/v1/player", StringComparison.Ordinal);

            byte[]? bufferedApiBody = null;
            string? clientName = null;
            if (isYoutubeApiPost && request.Content is not null)
            {
                bufferedApiBody = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                if (isPlayerRequest)
                {
                    clientName = YouTubeCookieFormatter.ExtractInnertubeClientName(bufferedApiBody);
                }

                ByteArrayContent jsonContent = new(bufferedApiBody);
                jsonContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json")
                {
                    CharSet = "utf-8"
                };
                request.Content = jsonContent;
            }

            bool isNativeNonWebPlayer = isPlayerRequest && YouTubeCookieFormatter.IsNativeNonWebClient(clientName);
            if (isNativeNonWebPlayer)
            {
                // Native Innertube clients (VISIONOS / ANDROID) reject Web Cookie + SAPISIDHASH with HTTP 400 INVALID_ARGUMENT.
                request.Headers.Remove("Authorization");
                request.Headers.Remove("Cookie");
                request.Headers.Remove("X-Origin");
            }
            else if (isYoutubeHost && request.Headers.Contains("Authorization") && cookies.RawCookies.Count > 0)
            {
                string origin = $"{uri!.Scheme}://{uri.Host}";
                string? auth = YouTubeCookieFormatter.BuildYoutubeAuthorizationHeader(cookies.RawCookies, origin);
                if (!string.IsNullOrEmpty(auth))
                {
                    request.Headers.Remove("Authorization");
                    request.Headers.TryAddWithoutValidation("Authorization", auth);
                    if (!request.Headers.Contains("X-Origin"))
                    {
                        request.Headers.TryAddWithoutValidation("X-Origin", origin);
                    }
                }
            }

            bool hadAuth = request.Headers.Contains("Authorization") || request.Headers.Contains("Cookie");
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (isNativeNonWebPlayer)
            {
                response.Headers.Remove("Set-Cookie");
            }

            if (isYoutubeApiPost && response.StatusCode == HttpStatusCode.BadRequest)
            {
                string errBody = await ReadErrorSnippetAsync(response, cancellationToken).ConfigureAwait(false);
                ExonLog.Warn("YouTube",
                    $"[YoutubeExplode] HTTP 400 от {uri!.AbsolutePath} (client={clientName ?? "?"}, withAuth={hadAuth}): {errBody}");

                if (!hadAuth || bufferedApiBody is null)
                {
                    return response;
                }

                response.Dispose();
                using HttpRequestMessage unauthRequest = CloneWithoutWebAuth(request, uri, bufferedApiBody);
                HttpResponseMessage retryResponse = await base.SendAsync(unauthRequest, cancellationToken).ConfigureAwait(false);
                retryResponse.RequestMessage = request;
                retryResponse.Headers.Remove("Set-Cookie");
                if (retryResponse.StatusCode == HttpStatusCode.BadRequest)
                {
                    string retryErr = await ReadErrorSnippetAsync(retryResponse, cancellationToken).ConfigureAwait(false);
                    ExonLog.Warn("YouTube",
                        $"[YoutubeExplode] HTTP 400 от {uri.AbsolutePath} (client={clientName ?? "?"}, withAuth=false): {retryErr}");
                }
                return retryResponse;
            }

            if (!isPlayerRequest || !response.IsSuccessStatusCode)
            {
                return response;
            }

            byte[] primaryBytes = await BufferResponseContentAsync(response, cancellationToken).ConfigureAwait(false);
            YouTubePlayerPlayability primary = YouTubeCookieFormatter.ParsePlayerPlayability(primaryBytes);
            if (primary.IsOk)
            {
                return response;
            }

            ExonLog.Warn("YouTube",
                $"[YoutubeExplode] /youtubei/v1/player (client={clientName ?? "?"}, withAuth={hadAuth}) -> status={primary.Status}, videoDetails={primary.HasVideoDetails}, streams={primary.HasStreamingData}, reason={primary.Reason}");
            return response;
        }

        private static HttpRequestMessage CloneWithoutWebAuth(HttpRequestMessage request, Uri uri, byte[] body)
        {
            HttpRequestMessage clone = new(request.Method, uri);
            foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
            {
                if (header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Equals("X-Origin", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            ByteArrayContent content = new(body);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json")
            {
                CharSet = "utf-8"
            };
            clone.Content = content;
            return clone;
        }

        private static async Task<byte[]> BufferResponseContentAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            System.Net.Http.Headers.MediaTypeHeaderValue? contentType = response.Content.Headers.ContentType;
            byte[] bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            ByteArrayContent replacement = new(bytes);
            if (contentType is not null)
            {
                replacement.Headers.ContentType = contentType;
            }
            response.Content = replacement;
            return bytes;
        }

        private static async Task<string> ReadErrorSnippetAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            try
            {
                string text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                text = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
                return text.Length > 500 ? text[..500] + "…" : text;
            }
            catch
            {
                return "(не удалось прочитать тело ответа)";
            }
        }

        protected override void Dispose(bool disposing)
        {
            // Keep shared _youtubeSocketsHandler alive for connection pooling.
        }
    }

}

public sealed record YouTubeDownloadProgress(string Message, int? Percent);

internal sealed record DownloadedMedia(
    string Title, string Author, long DurationMs, string AudioPath,
    string? VideoPath, string AudioCodec, int? AudioBitrateKbps);

internal sealed class YouTubeDownloadException(string message, Exception? innerException = null)
    : Exception(message, innerException);

internal sealed class YouTubeAuthRequiredException(string message, Exception? innerException = null)
    : Exception(message, innerException);

internal sealed class YouTubeDownloadBusyException : Exception;
