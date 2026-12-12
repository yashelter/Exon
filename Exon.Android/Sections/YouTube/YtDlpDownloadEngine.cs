using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Android.Content;
using Android.Media;
using Com.Yausername.Youtubedl_android;
using Exon.Android.Diagnostics;

namespace Exon.Android.Sections.YouTube;

public sealed class YtDlpDownloadEngine(Context context, HttpClient http)
{
    private const int STAT_BLOCK_BYTES = 512;
    private bool _initialized;
    private bool _ariaInitialized;
    private bool _ffmpegInitialized;
    private const string RELEASE_URL = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
    private const string UPDATE_CHECK_KEY = "yt_dlp_release_checked_unix";
    private const string PROBE_EXTRACTOR_ARGS = "youtube:skip=hls,translated_subs";
    private const string PROBE_FALLBACK_EXTRACTOR_ARGS = "youtube:skip=translated_subs";
    private const int PROBE_TIMEOUT_SECONDS = 45;
    private const string PROBE_SOCKET_TIMEOUT_SECONDS = "10";
    private const string PROBE_EXTRACTOR_RETRIES = "1";
    private readonly SemaphoreSlim _runtime = new(1);
    private DateTimeOffset _lastAutoUpdateAttempt;

    internal async Task<DownloadedMedia> DownloadAsync(
        string videoId, YouTubeDownloadQuality quality, string staging,
        IProgress<YouTubeDownloadProgress>? progress, CancellationToken cancellationToken)
    {
        await _runtime.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            YoutubeDL engine = YoutubeDL.Instance;
            progress?.Report(new YouTubeDownloadProgress("Инициализация yt-dlp…", null));
            Stopwatch initWatch = Stopwatch.StartNew();
            await InitializeAsync(engine, cancellationToken).ConfigureAwait(false);
            ExonLog.Info("YouTube", $"[yt-dlp] Runtime initialized for {videoId} in {initWatch.Elapsed.TotalSeconds:0.1}s.");

            string cacheDir = EnsureCacheDir();
            string cookieCacheDir = context.CacheDir?.AbsolutePath ?? staging;
            using ExportedCookieFile cookies = YouTubeWebViewCookies.ExportNetscapeFile(cookieCacheDir);
            ExonLog.Info("YouTube", $"[yt-dlp] Browser cookies: {cookies.CookieCount}, authenticated: {cookies.HasAuthCookies}.");

            string stage = "probe";
            progress?.Report(new YouTubeDownloadProgress("Поиск форматов через yt-dlp…", null));
            string infoJsonPath = Path.Combine(staging, "probe.info.json");
            try
            {
                Stopwatch probeWatch = Stopwatch.StartNew();
                (string metadata, JsonDocument document, YtDlpFormat audio, YtDlpFormat? video, int totalCandidates) =
                    await ProbeAndSelectFormatsAsync(engine, videoId, quality, cookies, cacheDir, progress, cancellationToken)
                        .ConfigureAwait(false);
                probeWatch.Stop();
                using (document)
                {
                    JsonElement root = document.RootElement;
                    string title = ReadString(root, "title") ?? videoId;
                    progress?.Report(new YouTubeDownloadProgress("Выбор дорожек…", null, title));
                    string videoSummary = video is null
                        ? "none"
                        : $"{video.Id} ({video.Height}p {video.VideoCodec}, {FormatSizeMb(video)})";
                    ExonLog.Info("YouTube",
                        $"[yt-dlp] Probed {videoId} in {probeWatch.Elapsed.TotalSeconds:0.1}s: formats={totalCandidates}, audio={audio.Id} ({audio.AudioCodec}, {FormatSizeMb(audio)}), video={videoSummary}.");

                    File.WriteAllText(infoJsonPath, metadata, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                    try
                    {
                        _ariaInitialized = _ariaInitialized || await Task.Run(TryInitAria2c, cancellationToken).ConfigureAwait(false);
                        if (!_ffmpegInitialized && (!audio.IsDirectHttp || video is { IsDirectHttp: false }))
                        {
                            await Task.Run(() => global::Com.Yausername.Ffmpeg.FFmpeg.Instance.Init(context), cancellationToken).ConfigureAwait(false);
                            _ffmpegInitialized = true;
                        }
                        string audioPath;
                        string? videoPath;
                        if (video is { HasAudio: false })
                        {
                            stage = "audio + video";
                            // Each process writes back its cookie jar when it exits.
                            using ExportedCookieFile videoCookies = YouTubeWebViewCookies.ExportNetscapeFile(cookieCacheDir);
                            (audioPath, videoPath) = await SplitDownload.RunAsync(
                                (sink, token) => DownloadFormatAsync(engine, videoId, infoJsonPath, audio, staging, "audio",
                                    cookies.Path, cacheDir, cookies.HasAuthCookies, _ariaInitialized && audio.IsDirectHttp,
                                    0, 100, sink, token),
                                (sink, token) => DownloadFormatAsync(engine, videoId, infoJsonPath, video, staging, "video",
                                    videoCookies.Path, cacheDir, videoCookies.HasAuthCookies, _ariaInitialized && video.IsDirectHttp,
                                    0, 100, sink, token),
                                progress, cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            stage = video is null ? "audio" : "muxed";
                            audioPath = await DownloadFormatAsync(engine, videoId, infoJsonPath, audio, staging, stage,
                                cookies.Path, cacheDir, cookies.HasAuthCookies, _ariaInitialized && audio.IsDirectHttp,
                                0, 100, progress, cancellationToken).ConfigureAwait(false);
                            videoPath = video is null ? null : audioPath;
                        }

                        return new DownloadedMedia(
                            title, ReadString(root, "uploader") ?? "YouTube",
                            (long)(ReadNumber(root, "duration") * 1000), audioPath, videoPath,
                            audio.AudioCodec, audio.Bitrate > 0 ? (int)audio.Bitrate : null, video?.Height);
                    }
                    finally
                    {
                        TryDeleteFile(infoJsonPath);
                    }
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                ExonLog.Error("YouTube", $"[yt-dlp] {stage} failed for {videoId}: {ex.Message}", ex);
                throw;
            }
        }
        finally
        {
            _runtime.Release();
        }
    }

    private async Task InitializeAsync(YoutubeDL engine, CancellationToken cancellationToken)
    {
        if (!_initialized)
        {
            await Task.Run(() => engine.Init(context), cancellationToken).ConfigureAwait(false);
            RecoverInterruptedUpdate();
            _initialized = true;
        }
    }

    internal async Task<string> UpdateAsync(CancellationToken cancellationToken)
    {
        await _runtime.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            YoutubeDL engine = YoutubeDL.Instance;
            await InitializeAsync(engine, cancellationToken).ConfigureAwait(false);
            (string version, _) = await InstallReleaseAsync(engine, TimeSpan.FromSeconds(90), cancellationToken).ConfigureAwait(false);
            return version;
        }
        finally
        {
            _runtime.Release();
        }
    }

    private async Task<(string Metadata, JsonDocument Document, YtDlpFormat Audio, YtDlpFormat? Video, int CandidateCount)> ProbeAndSelectFormatsAsync(
        YoutubeDL engine, string videoId, YouTubeDownloadQuality quality, ExportedCookieFile cookies, string cacheDir,
        IProgress<YouTubeDownloadProgress>? progress, CancellationToken cancellationToken)
    {
        try
        {
            string metadata = await ProbeAsync(engine, videoId, cookies, cacheDir, PROBE_EXTRACTOR_ARGS,
                allowAutoUpdate: true, progress, cancellationToken).ConfigureAwait(false);
            JsonDocument document = JsonDocument.Parse(metadata);
            try
            {
                (YtDlpFormat audio, YtDlpFormat? video, int count) = SelectFormats(document.RootElement, quality, allowAdaptiveProtocols: false);
                return (metadata, document, audio, video, count);
            }
            catch
            {
                document.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && ex is YouTubeDownloadException or YoutubeDLException)
        {
            ExonLog.Warn("YouTube",
                $"[yt-dlp] Direct HTTP formats unavailable for {videoId} ({ex.Message}), retrying with HLS/DASH.", ex);
            progress?.Report(new YouTubeDownloadProgress("Поиск резервных потоков (HLS/DASH)…", null));
            string metadata = await ProbeAsync(engine, videoId, cookies, cacheDir, PROBE_FALLBACK_EXTRACTOR_ARGS,
                allowAutoUpdate: false, progress, cancellationToken).ConfigureAwait(false);
            JsonDocument document = JsonDocument.Parse(metadata);
            try
            {
                (YtDlpFormat audio, YtDlpFormat? video, int count) = SelectFormats(document.RootElement, quality, allowAdaptiveProtocols: true);
                return (metadata, document, audio, video, count);
            }
            catch
            {
                document.Dispose();
                throw;
            }
        }
    }

    private static (YtDlpFormat Audio, YtDlpFormat? Video, int CandidateCount) SelectFormats(
        JsonElement root, YouTubeDownloadQuality quality, bool allowAdaptiveProtocols)
    {
        if (!root.TryGetProperty("formats", out JsonElement formats) || formats.ValueKind != JsonValueKind.Array)
        {
            throw new YouTubeDownloadException("yt-dlp не вернул список форматов.");
        }

        List<YtDlpFormat> candidates = [];
        foreach (JsonElement entry in formats.EnumerateArray())
        {
            YtDlpFormat? format = ReadFormat(entry, allowAdaptiveProtocols);
            if (format is not null)
            {
                candidates.Add(format);
            }
        }

        YtDlpFormat? audio = candidates.Where(format => format.HasAudio && !format.HasVideo)
            .OrderByDescending(format => format.IsDirectHttp)
            .ThenByDescending(format => format.LanguagePreference)
            .ThenByDescending(format => format.AudioCodec == "opus")
            .ThenByDescending(format => format.Bitrate)
            .FirstOrDefault();
        YtDlpFormat? video = null;
        if (quality != YouTubeDownloadQuality.AudioOnlyOpus)
        {
            int maxHeight = quality == YouTubeDownloadQuality.Video720p ? 720 : 1080;
            video = candidates
                .Where(format => format.HasVideo && format.Height > 0 && format.Height <= maxHeight
                    && (format.HasAudio || audio is not null))
                .OrderByDescending(format => format.Height)
                .ThenByDescending(format => format.IsDirectHttp)
                .ThenBy(format => format.VideoCodec.StartsWith("av01", StringComparison.OrdinalIgnoreCase))
                .ThenBy(format => format.HasAudio)
                .ThenByDescending(format => format.Bitrate)
                .FirstOrDefault()
                ?? throw new YouTubeDownloadException("yt-dlp не нашёл подходящий видеоформат.");
        }

        if (video is { HasAudio: true })
        {
            audio = video;
        }

        if (audio is null)
        {
            throw new YouTubeDownloadException("yt-dlp не нашёл отдельный аудиоформат.");
        }

        return (audio, video, candidates.Count);
    }

    private async Task<string> ProbeAsync(
        YoutubeDL engine, string videoId, ExportedCookieFile cookies, string cacheDir,
        string extractorArgs, bool allowAutoUpdate,
        IProgress<YouTubeDownloadProgress>? progress, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(PROBE_TIMEOUT_SECONDS));
            using YoutubeDLRequest probe = CreateRequest(videoId, infoJsonPath: null, cookies.Path, cacheDir);
            probe.AddOption("--dump-single-json");
            probe.AddOption("--extractor-args", extractorArgs);
            probe.AddOption("--socket-timeout", PROBE_SOCKET_TIMEOUT_SECONDS);
            probe.AddOption("--extractor-retries", PROBE_EXTRACTOR_RETRIES);
            try
            {
                return await ExecuteAsync(engine, probe, null, null, 0, 0, null,
                    cookies.HasAuthCookies, useAria2c: false, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("yt-dlp не вернул список форматов вовремя.", ex);
            }
            catch (YoutubeDLException) when (allowAutoUpdate && attempt == 0 && !cancellationToken.IsCancellationRequested)
            {
                if (!await TryAutoUpdateAsync(engine, progress, cancellationToken).ConfigureAwait(false))
                {
                    throw;
                }
                progress?.Report(new YouTubeDownloadProgress("Повторный поиск форматов через yt-dlp…", null));
            }
        }
    }

    private async Task<bool> TryAutoUpdateAsync(
        YoutubeDL engine, IProgress<YouTubeDownloadProgress>? progress, CancellationToken cancellationToken)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using ISharedPreferences preferences = context.GetSharedPreferences(YoutubeDL.BaseName, FileCreationMode.Private)!;
        long lastChecked = preferences.GetLong(UPDATE_CHECK_KEY, 0);
        if (now - _lastAutoUpdateAttempt < TimeSpan.FromHours(6)
            || now.ToUnixTimeSeconds() - lastChecked < TimeSpan.FromDays(1).TotalSeconds)
        {
            return false;
        }

        _lastAutoUpdateAttempt = now;
        try
        {
            progress?.Report(new YouTubeDownloadProgress("Обновление yt-dlp после ошибки поиска форматов…", null));
            (string version, bool changed) = await InstallReleaseAsync(engine, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
            ExonLog.Info("YouTube", $"[yt-dlp] Installed version {version}, updated: {changed}.");
            return changed;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && ex is HttpRequestException or IOException or TimeoutException or YouTubeDownloadException or Java.Lang.Exception)
        {
            ExonLog.Warn("YouTube", "[yt-dlp] Could not check for updates, using the installed binary.", ex);
            return false;
        }
    }

    private async Task<(string Version, bool Changed)> InstallReleaseAsync(
        YoutubeDL engine, TimeSpan timeout, CancellationToken cancellationToken)
    {
        string installed = InstalledPath();
        string candidate = installed + ".download";
        string backup = installed + ".previous";
        string backupCandidate = backup + ".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        CancellationToken updateToken = deadline.Token;
        try
        {
            string checksums = await http.GetStringAsync(RELEASE_URL + "SHA2-256SUMS", updateToken).ConfigureAwait(false);
            Match checksum = Regex.Match(checksums, @"(?m)^(?<hash>[a-fA-F0-9]{64})[ \t]+\*?yt-dlp\r?$");
            if (!checksum.Success)
            {
                throw new YouTubeDownloadException("GitHub не вернул контрольную сумму yt-dlp.");
            }
            byte[] expected = Convert.FromHexString(checksum.Groups["hash"].Value);

            if (!await HasChecksumAsync(installed, expected, updateToken).ConfigureAwait(false))
            {
                using HttpResponseMessage response = await http.GetAsync(RELEASE_URL + YoutubeDL.YtdlpBin,
                    HttpCompletionOption.ResponseHeadersRead, updateToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using (FileStream target = new(candidate, FileMode.Create, FileAccess.Write, FileShare.None,
                    bufferSize: 81920, useAsync: true))
                {
                    await response.Content.CopyToAsync(target, updateToken).ConfigureAwait(false);
                }

                if (!await HasChecksumAsync(candidate, expected, updateToken).ConfigureAwait(false))
                {
                    throw new YouTubeDownloadException("Контрольная сумма обновления yt-dlp не совпала.");
                }

                bool hadInstalled = File.Exists(installed);
                if (hadInstalled)
                {
                    File.Copy(installed, backupCandidate, overwrite: true);
                    File.Move(backupCandidate, backup, overwrite: true);
                }
                File.Move(candidate, installed, overwrite: true);
                try
                {
                    string version = await VerifyVersionAsync(engine, updateToken).ConfigureAwait(false);
                    File.Delete(backup);
                    return (version, true);
                }
                catch
                {
                    if (hadInstalled && File.Exists(backup))
                    {
                        File.Move(backup, installed, overwrite: true);
                    }
                    throw;
                }
            }

            return (await VerifyVersionAsync(engine, updateToken).ConfigureAwait(false), false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Истекло время проверки обновления yt-dlp.", ex);
        }
        finally
        {
            File.Delete(candidate);
            File.Delete(backupCandidate);
        }
    }

    private string InstalledPath() =>
        Path.Combine(context.NoBackupFilesDir!.AbsolutePath, YoutubeDL.BaseName, YoutubeDL.YtdlpDirName, YoutubeDL.YtdlpBin);

    private void RecoverInterruptedUpdate()
    {
        string installed = InstalledPath();
        string backup = installed + ".previous";
        if (File.Exists(backup))
        {
            File.Move(backup, installed, overwrite: true);
        }
    }

    private static async Task<bool> HasChecksumAsync(string path, byte[] expected, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        await using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 81920, useAsync: true);
        byte[] actual = await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false);
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    private async Task<string> VerifyVersionAsync(YoutubeDL engine, CancellationToken cancellationToken)
    {
        using YoutubeDLRequest request = CreateRequest(null, infoJsonPath: null, cookiesFilePath: null, cacheDir: null);
        request.AddOption("--version");
        string version = (await ExecuteAsync(engine, request, null, null, 0, 0, null,
            hasAuthCookies: false, useAria2c: false, cancellationToken).ConfigureAwait(false)).Trim();
        if (!Regex.IsMatch(version, @"^\d{4}\.\d{2}\.\d{2}(\.\d+)?$"))
        {
            throw new YouTubeDownloadException("Не удалось проверить версию yt-dlp.");
        }

        using ISharedPreferences preferences = context.GetSharedPreferences(YoutubeDL.BaseName, FileCreationMode.Private)!;
        using ISharedPreferencesEditor editor = preferences.Edit()!;
        editor.PutLong(UPDATE_CHECK_KEY, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        editor.Apply();
        return version;
    }

    private bool TryInitAria2c()
    {
        try
        {
            global::Com.Yausername.Aria2cBinding.Aria2c.Instance.Init(context);
            return File.Exists(AriaBinary) && File.Exists(AriaCertificate);
        }
        catch (Exception ex)
        {
            ExonLog.Warn("YouTube", $"[yt-dlp] Could not initialize aria2c, using native downloader: {ex.Message}", ex);
            return false;
        }
    }

    private string EnsureCacheDir()
    {
        string baseDir = context.CacheDir?.AbsolutePath ?? context.NoBackupFilesDir!.AbsolutePath;
        string cacheDir = Path.Combine(baseDir, "yt-dlp-cache");
        Directory.CreateDirectory(cacheDir);
        return cacheDir;
    }

    private string? AriaBinary => context.ApplicationInfo?.NativeLibraryDir is string dir
        ? Path.Combine(dir, "libaria2c.so") : null;

    private string AriaCertificate => Path.Combine(context.NoBackupFilesDir!.AbsolutePath, YoutubeDL.BaseName,
        "packages", "python", "usr", "etc", "tls", "cert.pem");

    private void ConfigureAria2c(YoutubeDLRequest request)
    {
        request.AddOption("--downloader", AriaBinary!);
        request.AddOption("--downloader-args",
            $"aria2c:--summary-interval=1 --ca-certificate='{AriaCertificate}' -x 8 -s 8 -k 1M --file-allocation=none --max-tries=3 --retry-wait=1");
    }

    private static YoutubeDLRequest CreateRequest(
        string? videoId, string? infoJsonPath, string? cookiesFilePath, string? cacheDir)
    {
        YoutubeDLRequest request = !string.IsNullOrEmpty(infoJsonPath) || videoId is null
            ? new YoutubeDLRequest(Array.Empty<string>())
            : new YoutubeDLRequest($"https://www.youtube.com/watch?v={videoId}");
        if (!string.IsNullOrEmpty(infoJsonPath))
        {
            request.AddOption("--load-info-json", infoJsonPath);
        }

        request.AddOption("--ignore-config");
        request.AddOption("--no-playlist");
        request.AddOption("--socket-timeout", "20");
        request.AddOption("--retries", "2");
        request.AddOption("--fragment-retries", "2");
        request.AddOption("--no-mtime");
        if (!string.IsNullOrEmpty(cacheDir))
        {
            request.AddOption("--cache-dir", cacheDir);
        }
        if (!string.IsNullOrEmpty(cookiesFilePath))
        {
            request.AddOption("--cookies", cookiesFilePath);
        }
        return request;
    }

    private async Task<string> DownloadFormatAsync(
        YoutubeDL engine, string videoId, string infoJsonPath, YtDlpFormat format, string staging, string role,
        string? cookiesFilePath, string cacheDir, bool hasAuthCookies, bool aria2cReady,
        int startPercent, int endPercent, IProgress<YouTubeDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        string sizeKey = format.ExactSize?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
        string path = Path.Combine(staging, $"yt-dlp-{role}-{format.Id}-{sizeKey}.{format.Extension}");
        string partPath = path + ".part";
        string aria2ControlPath = partPath + ".aria2";
        string progressLabel = format.HasVideo ? $"yt-dlp скачивает видео {format.Height}p…" : "yt-dlp скачивает аудио…";
        progress?.Report(new YouTubeDownloadProgress(progressLabel, startPercent));
        if (IsUsableFile(path, format))
        {
            ExonLog.Info("YouTube", $"[yt-dlp] {role} ({format.Id}): reused completed local file ({FormatSizeMb(format)}).");
            return path;
        }

        TryDeleteFile(path);
        PreparePartialFile(partPath, aria2ControlPath, format, useAria2c: aria2cReady);

        Stopwatch stageWatch = Stopwatch.StartNew();
        string modeLabel = aria2cReady ? "load-info-json + aria2c" : "load-info-json";
        ExonLog.Info("YouTube", $"[yt-dlp] Starting {role} for {videoId} ({modeLabel}): format {format.Id} ({FormatSizeMb(format)}).");
        try
        {
            await RunSingleFormatDownloadAsync(engine, videoId, infoJsonPath, format, path, partPath,
                cookiesFilePath, cacheDir, hasAuthCookies, useAria2c: aria2cReady,
                startPercent, endPercent, progress, progressLabel, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception fastPathEx) when (CanFallbackFromFastPath(fastPathEx, cancellationToken))
        {
            ExonLog.Warn("YouTube",
                $"[yt-dlp] {role} ({modeLabel}) failed, retrying via native downloader: {fastPathEx.Message}",
                fastPathEx);
            TryDeleteFile(path);
            if (aria2cReady || File.Exists(aria2ControlPath))
            {
                // Built-in yt-dlp --continue cannot safely resume an aria2c sparse multi-chunk .part file.
                TryDeleteFile(partPath);
                TryDeleteFile(aria2ControlPath);
            }

            await RunSingleFormatDownloadAsync(engine, videoId, infoJsonPath: null, format, path, partPath,
                cookiesFilePath, cacheDir, hasAuthCookies, useAria2c: false,
                startPercent, endPercent, progress, progressLabel, cancellationToken).ConfigureAwait(false);
        }

        if (!IsUsableFile(path, format))
        {
            TryDeleteFile(path);
            TryDeleteFile(aria2ControlPath);
            throw new YouTubeDownloadException("yt-dlp сохранил неполный или повреждённый файл.");
        }

        stageWatch.Stop();
        TryDeleteFile(aria2ControlPath);
        ExonLog.Info("YouTube",
            $"[yt-dlp] Completed {role} for {videoId} in {stageWatch.Elapsed.TotalSeconds:0.1}s: {FormatBytesMb(GetFileLength(path))}.");
        return path;
    }

    private async Task RunSingleFormatDownloadAsync(
        YoutubeDL engine, string videoId, string? infoJsonPath, YtDlpFormat format, string path, string partPath,
        string? cookiesFilePath, string cacheDir, bool hasAuthCookies, bool useAria2c,
        int startPercent, int endPercent, IProgress<YouTubeDownloadProgress>? progress,
        string progressLabel, CancellationToken cancellationToken)
    {
        using YoutubeDLRequest request = CreateRequest(videoId, infoJsonPath, cookiesFilePath, cacheDir);
        request.AddOption("--format", format.Id);
        request.AddOption("--output", path.Replace("%", "%%"));
        if (format.IsDirectHttp && format.ExactSize is > 0)
        {
            request.AddOption("--continue");
            request.AddOption("--http-chunk-size", "10M");
        }
        else
        {
            request.AddOption("--no-continue");
            request.AddOption("--concurrent-fragments", "4");
            request.AddOption("--abort-on-unavailable-fragments");
            if (!format.IsDirectHttp)
            {
                request.AddOption("--fixup", "force");
            }
        }
        if (useAria2c)
        {
            ConfigureAria2c(request);
        }

        await ExecuteAsync(engine, request, partPath, format.ExactSize ?? format.ApproximateSize,
            startPercent, endPercent, progress, hasAuthCookies, useAria2c, cancellationToken, progressLabel)
            .ConfigureAwait(false);
    }

    private static void PreparePartialFile(string partPath, string aria2ControlPath, YtDlpFormat format, bool useAria2c)
    {
        bool hasAria2Control = File.Exists(aria2ControlPath);
        if (!format.IsDirectHttp || format.ExactSize is null || (!useAria2c && hasAria2Control))
        {
            TryDeleteFile(partPath);
            TryDeleteFile(aria2ControlPath);
            return;
        }

        long partLength = GetFileLength(partPath);
        if (partLength == 0)
        {
            return;
        }

        bool oversized = format.ExactSize is long exact
            ? partLength > exact || (!hasAria2Control && partLength >= exact)
            : format.ApproximateSize is long approx && partLength > (long)(approx * 1.25);
        if (oversized)
        {
            TryDeleteFile(partPath);
            TryDeleteFile(aria2ControlPath);
        }
    }

    private static bool CanFallbackFromFastPath(Exception ex, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested
        && ex is not OperationCanceledException
        && ex is not YouTubeAuthRequiredException
        && ex is not HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }
        && !(ex is IOException io && ((io.HResult & 0xFFFF) == 28 || io.Message.Contains("No space left on device", StringComparison.OrdinalIgnoreCase)));

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Ignore transient cleanup failure.
        }
    }

    private static string FormatSizeMb(YtDlpFormat format) =>
        format.ExactSize is long exact ? FormatBytesMb(exact)
        : format.ApproximateSize is long approx ? $"~{FormatBytesMb(approx)}"
        : "unknown size";

    private static string FormatBytesMb(long bytes) =>
        string.Format(CultureInfo.InvariantCulture, "{0:0.0} MB", bytes / (1024d * 1024d));

    private static async Task<string> ExecuteAsync(
        YoutubeDL engine, YoutubeDLRequest request, string? partPath, long? expectedSize,
        int startPercent, int endPercent, IProgress<YouTubeDownloadProgress>? progress,
        bool hasAuthCookies, bool useAria2c, CancellationToken cancellationToken,
        string progressLabel = "Скачивание через yt-dlp…")
    {
        string processId = Guid.NewGuid().ToString("N");
        int callbackReported = 0;
        using YtDlpProgressCallback? callback = progress is not null && endPercent > startPercent
            ? new YtDlpProgressCallback(startPercent, endPercent, progressLabel, progress, () => Volatile.Write(ref callbackReported, 1))
            : null;

        using CancellationTokenRegistration cancelReg = cancellationToken.Register(() =>
        {
            try
            {
                engine.DestroyProcessById(processId);
            }
            catch (Java.Lang.Exception)
            {
                // The native process may not have started yet or may already have exited.
            }
        });

        Task<YoutubeDLResponse> execution = Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return callback is null
                ? engine.Execute(request, processId)
                : engine.Execute(request, processId, callback);
        }, cancellationToken);

        using PeriodicTimer timer = new(TimeSpan.FromSeconds(1));
        int lastPercent = -1;
        while (!execution.IsCompleted)
        {
            Task<bool> nextTick = timer.WaitForNextTickAsync().AsTask();
            if (await Task.WhenAny(execution, nextTick).ConfigureAwait(false) == execution)
            {
                break;
            }

            if (cancellationToken.IsCancellationRequested && !execution.IsCompleted)
            {
                try
                {
                    engine.DestroyProcessById(processId);
                }
                catch (Java.Lang.Exception)
                {
                    // Safety net in case cancellation fired before processId was registered natively.
                }
            }
            else if ((useAria2c || Volatile.Read(ref callbackReported) == 0)
                && partPath is not null && expectedSize > 0 && progress is not null)
            {
                long bytes = useAria2c ? GetAllocatedBytes(partPath) : GetFileLength(partPath);
                double ratio = Math.Min(1d, (double)bytes / expectedSize.Value);
                int percent = Math.Min(99, startPercent + (int)((endPercent - startPercent) * ratio));
                if (percent != lastPercent)
                {
                    progress.Report(new YouTubeDownloadProgress(progressLabel, percent));
                    lastPercent = percent;
                }
            }
        }

        try
        {
            using YoutubeDLResponse response = await execution.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (response.ExitCode != 0)
            {
                throw new YouTubeDownloadException($"yt-dlp exited with code {response.ExitCode}: {response.Err}");
            }

            return response.Out;
        }
        catch (Java.Lang.Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("yt-dlp download cancelled.", ex, cancellationToken);
        }
        catch (YoutubeDLException ex) when (IsBotOrLoginRequiredMessage(ex.Message))
        {
            string message = hasAuthCookies
                ? "YouTube требует обновить вход в аккаунт: откройте вкладку «Браузер» (YouTube) и войдите заново."
                : "YouTube требует вход в аккаунт (проверка от ботов): войдите в YouTube во вкладке «Браузер» и повторите загрузку.";
            throw new YouTubeAuthRequiredException(message, ex);
        }
        catch (YoutubeDLException ex) when (IsTooManyRequestsMessage(ex.Message))
        {
            throw new HttpRequestException("yt-dlp HTTP 429.", ex, HttpStatusCode.TooManyRequests);
        }
        catch (YoutubeDLException ex) when (IsDiskFullMessage(ex.Message))
        {
            throw new IOException("No space left on device.", ex);
        }
    }

    private static bool IsBotOrLoginRequiredMessage(string? message) =>
        message is not null && (
            message.Contains("Sign in to confirm", StringComparison.OrdinalIgnoreCase)
            || message.Contains("not a bot", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Use --cookies", StringComparison.OrdinalIgnoreCase)
            || message.Contains("LOGIN_REQUIRED", StringComparison.OrdinalIgnoreCase));

    private static bool IsTooManyRequestsMessage(string? message) =>
        message is not null && (
            message.Contains("HTTP Error 429", StringComparison.OrdinalIgnoreCase)
            || message.Contains("429: Too Many Requests", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase));

    private static bool IsDiskFullMessage(string? message) =>
        message is not null && (
            message.Contains("No space left on device", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Errno 28", StringComparison.OrdinalIgnoreCase));

    private static long GetAllocatedBytes(string path)
    {
        try
        {
            // Multi-connection aria2c creates sparse files with their final logical length.
            return global::Android.Systems.Os.Stat(path)!.StBlocks * STAT_BLOCK_BYTES;
        }
        catch (global::Android.Systems.ErrnoException)
        {
            return GetFileLength(path);
        }
    }

    private static long GetFileLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (FileNotFoundException)
        {
            return 0;
        }
    }

    private static bool IsUsableFile(string path, YtDlpFormat format)
    {
        long length = GetFileLength(path);
        if (length == 0 || format.IsDirectHttp && format.ExactSize is long expected && expected != length)
        {
            return false;
        }

        using MediaExtractor extractor = new();
        try
        {
            extractor.SetDataSource(path);
            bool audio = false;
            bool video = false;
            for (int index = 0; index < extractor.TrackCount; index++)
            {
                using MediaFormat track = extractor.GetTrackFormat(index);
                string? type = track.GetString(MediaFormat.KeyMime);
                audio |= type?.StartsWith("audio/", StringComparison.Ordinal) == true;
                video |= type?.StartsWith("video/", StringComparison.Ordinal) == true;
            }

            return audio == format.HasAudio && video == format.HasVideo;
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

    private static YtDlpFormat? ReadFormat(JsonElement entry, bool allowAdaptiveProtocols)
    {
        string? id = ReadString(entry, "format_id");
        string? extension = ReadString(entry, "ext");
        string? protocol = ReadString(entry, "protocol");
        bool isDirectHttp = protocol is "http" or "https";
        bool isAdaptiveSupported = allowAdaptiveProtocols
            && protocol is "m3u8" or "m3u8_native" or "http_dash_segments";
        if (id is null || !Regex.IsMatch(id, @"^[A-Za-z0-9_.-]+$")
            || extension is null || !Regex.IsMatch(extension, @"^[a-z0-9]+$")
            || (!isDirectHttp && !isAdaptiveSupported))
        {
            return null;
        }

        string audioCodec = ReadString(entry, "acodec") ?? "none";
        string videoCodec = ReadString(entry, "vcodec") ?? "none";
        long exact = (long)ReadNumber(entry, "filesize");
        long estimate = (long)ReadNumber(entry, "filesize_approx");
        double audioBitrate = ReadNumber(entry, "abr");
        int width = (int)ReadNumber(entry, "width");
        int height = (int)ReadNumber(entry, "height");
        int resolution = width > 0 ? Math.Min(width, height) : height;
        int languagePreference = (int)ReadNumber(entry, "language_preference");
        return new YtDlpFormat(id, extension, protocol!, audioCodec, videoCodec, resolution,
            audioBitrate > 0 ? audioBitrate : ReadNumber(entry, "tbr"),
            exact > 0 ? exact : null, estimate > 0 ? estimate : null, languagePreference);
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static double ReadNumber(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out double number) ? number : 0;

    private sealed record YtDlpFormat(
        string Id, string Extension, string Protocol, string AudioCodec, string VideoCodec, int Height, double Bitrate,
        long? ExactSize, long? ApproximateSize, int LanguagePreference)
    {
        public bool IsDirectHttp => Protocol is "http" or "https";
        public bool HasAudio => AudioCodec != "none";
        public bool HasVideo => VideoCodec != "none";
    }

    private sealed class YtDlpProgressCallback(
        int startPercent,
        int endPercent,
        string progressLabel,
        IProgress<YouTubeDownloadProgress> progress,
        Action onProgressReported)
        : Java.Lang.Object, Kotlin.Jvm.Functions.IFunction3
    {
        private int _lastPercent = -1;

        public Java.Lang.Object? Invoke(Java.Lang.Object? p0, Java.Lang.Object? p1, Java.Lang.Object? p2)
        {
            if (p0 is Java.Lang.Float percentObj)
            {
                float raw = percentObj.FloatValue();
                if (raw >= 0f)
                {
                    onProgressReported();
                    double ratio = Math.Clamp(raw / 100d, 0d, 1d);
                    int mapped = Math.Min(99, startPercent + (int)((endPercent - startPercent) * ratio));
                    if (mapped != _lastPercent)
                    {
                        _lastPercent = mapped;
                        progress.Report(new YouTubeDownloadProgress(progressLabel, mapped));
                    }
                }
            }
            return Kotlin.Unit.Instance;
        }
    }
}
