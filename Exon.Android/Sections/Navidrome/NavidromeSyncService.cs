using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Exon.Android.Diagnostics;
using Exon.Android.Security;
using Exon.Core.Companion;
using Exon.Core.Domain;
using Exon.Core.Storage;
using Exon.Core.Subsonic;

namespace Exon.Android.Sections.Navidrome;

public sealed class NavidromeSyncService
{
    private const int PARALLEL_REQUESTS = 3;
    private const string WIFI_ONLY_KEY = "nav_auto_download_wifi_only";
    private const string PASSWORD_KEY = "nav_pass";
    private const int DOWNLOAD_ATTEMPTS = 3;
    private const int DOWNLOAD_BUFFER_SIZE = 65_536;
    private const int DOWNLOAD_RETRY_DELAY_MS = 750;

    private readonly ExonClientDatabase _db;
    private readonly OpenSubsonicClient _subsonic;
    private readonly CompanionApiClient _companion;
    private readonly HttpClient _http;
    private readonly string _offlineDir;
    private readonly ConcurrentDictionary<string, byte> _activeDownloads = new(StringComparer.Ordinal);
    private readonly Func<bool> _isWifiConnected;
    private readonly SemaphoreSlim _batchGate = new(1, 1);
    private readonly SemaphoreSlim _syncGate = new(1, 1);

    public event Action<string>? SyncStatusChanged;
    public event Action<string>? TrackDeleted;
    public event Action<string>? TrackLocalPathChanged;
    public event Action? DownloadStateChanged;

    public NavidromeSyncService(
        ExonClientDatabase db,
        OpenSubsonicClient subsonic,
        CompanionApiClient companion,
        HttpClient httpClient,
        string appFilesDir,
        Func<bool> isWifiConnected)
    {
        _isWifiConnected = isWifiConnected;
        _db = db;
        _subsonic = subsonic;
        _companion = companion;
        _http = httpClient;
        _offlineDir = Path.Combine(appFilesDir, "offline", "navidrome");
        Directory.CreateDirectory(_offlineDir);
    }

    public bool IsConfigured => _subsonic.Credentials is not null;

    public bool AutoDownloadOnSync
    {
        get => _db.GetSetting("nav_auto_download_on_sync") == "1";
        set => _db.SetSetting("nav_auto_download_on_sync", value ? "1" : "0");
    }

    public bool AutoDownloadWifiOnly
    {
        get => _db.GetSetting(WIFI_ONLY_KEY) == "1";
        set => _db.SetSetting(WIFI_ONLY_KEY, value ? "1" : "0");
    }

    public bool IsTrackDownloading(string trackId) => _activeDownloads.ContainsKey(trackId);

    public int ActiveDownloadCount => _activeDownloads.Count;

    public void LoadSavedCredentials()
    {
        string? url = _db.GetSetting("nav_url");
        string? user = _db.GetSetting("nav_user");
        string? rawPass = _db.GetSetting(PASSWORD_KEY);
        string? compUrl = _db.GetSetting("companion_url");

        string pass = AndroidSecretStore.Unprotect(rawPass);
        if (!string.IsNullOrWhiteSpace(rawPass) &&
            !AndroidSecretStore.IsProtected(rawPass) &&
            !string.IsNullOrEmpty(pass))
        {
            try
            {
                _db.SetSetting(PASSWORD_KEY, AndroidSecretStore.Protect(pass));
            }
            catch (InvalidOperationException)
            {
                SyncStatusChanged?.Invoke("Не удалось защитить сохранённый пароль. Проверьте хранилище Android.");
            }
        }

        if (!string.IsNullOrWhiteSpace(url) &&
            !string.IsNullOrWhiteSpace(user) &&
            !string.IsNullOrWhiteSpace(pass))
        {
            SubsonicCredentials creds = new(url, user, pass);
            _subsonic.Configure(creds);
            _companion.Configure(creds, compUrl);
        }
    }

    public async Task<bool> SaveAndVerifyCredentialsAsync(
        string serverUrl,
        string username,
        string password,
        string? customCompanionUrl = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(password))
        {
            password = AndroidSecretStore.Unprotect(_db.GetSetting(PASSWORD_KEY));
            if (string.IsNullOrEmpty(password))
            {
                throw new InvalidOperationException("Введите пароль Navidrome.");
            }
        }

        SubsonicCredentials creds = new(serverUrl, username.Trim(), password);
        OpenSubsonicClient probe = new(_http, creds);
        if (!await probe.PingAsync(ct).ConfigureAwait(false))
        {
            return false;
        }

        string protectedPassword = AndroidSecretStore.Protect(password);
        _db.SetSetting("nav_url", creds.NormalizedBaseUrl);
        _db.SetSetting("nav_user", creds.Username);
        _db.SetSetting(PASSWORD_KEY, protectedPassword);
        _db.SetSetting("companion_url", customCompanionUrl?.Trim() ?? string.Empty);
        _subsonic.Configure(creds);
        _companion.Configure(creds, customCompanionUrl);
        return true;
    }

    public async Task<(int TracksSynced, int ProfilesSynced)> SyncAllAsync(CancellationToken ct = default)
    {
        if (!IsConfigured)
        {
            return (0, 0);
        }

        await _syncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await SyncLibraryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task<(int TracksSynced, int ProfilesSynced)> SyncLibraryAsync(CancellationToken ct)
    {
        SyncStatusChanged?.Invoke("Отправка офлайн-действий и скробблов...");
        await FlushOfflineOutboxAsync(ct).ConfigureAwait(false);

        SyncStatusChanged?.Invoke("Загрузка медиатеки Navidrome...");
        List<TrackDescriptor> tracks = await _subsonic.FetchFullLibraryAsync(ct).ConfigureAwait(false);
        IReadOnlyList<TrackDescriptor> starred = await _subsonic.GetFavoritesAsync(ct).ConfigureAwait(false);
        HashSet<string> starredSet = new(starred.Select(s => s.Id), StringComparer.Ordinal);

        Dictionary<string, TrackDescriptor> existingById = _db.GetTracks(MediaSection.Navidrome, cancellationToken: ct)
            .ToDictionary(t => t.Id, StringComparer.Ordinal);

        for (int i = 0; i < tracks.Count; i++)
        {
            TrackDescriptor t = tracks[i];
            if (starredSet.Contains(t.Id) && !t.IsFavorite)
            {
                t = t with { IsFavorite = true };
            }

            if (existingById.TryGetValue(t.Id, out TrackDescriptor? prev) &&
                !string.IsNullOrWhiteSpace(prev.LocalFilePath) &&
                File.Exists(prev.LocalFilePath))
            {
                t = t with { LocalFilePath = prev.LocalFilePath };
            }

            tracks[i] = t;
        }

        _db.UpsertTracks(tracks, preserveLocalPaths: false);

        if (tracks.Count > 0)
        {
            var validTrackIds = tracks.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            var removedTracks = _db.DeleteMissingNavidromeTracks(validTrackIds);
            foreach (var (removedId, localPath) in removedTracks)
            {
                if (!string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath))
                {
                    try { File.Delete(localPath); } catch { }
                }
                TrackDeleted?.Invoke(removedId);
            }
        }

        SyncStatusChanged?.Invoke("Синхронизация плейлистов Navidrome...");
        IReadOnlyList<PlaylistSummary> playlists = await _subsonic.GetPlaylistsAsync(ct).ConfigureAwait(false);
        HashSet<string> existingPinned = _db.GetPlaylists(MediaSection.Navidrome, ct)
            .Where(p => p.IsOfflinePinned)
            .Select(p => p.Id)
            .ToHashSet(StringComparer.Ordinal);

        ParallelOptions options = new() { MaxDegreeOfParallelism = PARALLEL_REQUESTS, CancellationToken = ct };
        await Parallel.ForEachAsync(playlists, options, async (playlist, token) =>
        {
            PlaylistDetail? detail = await _subsonic.GetPlaylistAsync(playlist.ExternalId, token).ConfigureAwait(false);
            PlaylistSummary summary = playlist with { IsOfflinePinned = existingPinned.Contains(playlist.Id) };
            if (detail is not null && detail.Tracks.Count > 0)
            {
                _db.UpsertTracks(detail.Tracks, preserveLocalPaths: true, preserveEngagement: true);
            }
            _db.SavePlaylist(summary, detail?.Tracks.Select(t => t.Id).ToList());
        }).ConfigureAwait(false);

        if (tracks.Count > 0)
        {
            var validPlaylistIds = playlists.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            _db.DeleteMissingNavidromePlaylists(validPlaylistIds);
        }

        int deltaCount = 0;
        try
        {
            SyncStatusChanged?.Invoke("Загрузка вейвформ и векторов из Companion...");
            long sinceVer = _db.GetLatestCompanionProfileVersion();
            var (latestVer, deltaItems) = await _companion.FetchProfilesDeltaAsync(sinceVer, ct).ConfigureAwait(false);
            if (deltaItems.Count > 0 || latestVer > sinceVer)
            {
                var mapped = deltaItems
                    .Select(x => (TrackDescriptor.MakeId(MediaSection.Navidrome, x.SubsonicId), (string?)x.MatchFingerprint, x.Version, x.Profile))
                    .ToList();
                _db.UpsertTrackProfiles(mapped, latestVer);
                deltaCount = mapped.Count;
            }
        }
        catch (Exception ex) when (IsRemoteError(ex, ct))
        {
            ExonLog.Warn("Navidrome", "Companion profile sync failed.", ex);
        }

        try
        {
            IReadOnlyList<UserTrackAffinity> affinities = await _companion.FetchServerAffinitiesAsync(ct).ConfigureAwait(false);
            _db.MergeServerAffinities(affinities);
        }
        catch (Exception ex) when (IsRemoteError(ex, ct))
        {
            ExonLog.Warn("Navidrome", "Companion affinity sync failed.", ex);
        }

        string syncStatus = $"Медиатека обновлена: {tracks.Count} треков (+{deltaCount} профилей).";
        if (AutoDownloadOnSync && AutoDownloadWifiOnly && !_isWifiConnected())
        {
            SyncStatusChanged?.Invoke($"{syncStatus} Автоскачивание доступно только по Wi-Fi.");
        }
        else if (AutoDownloadOnSync)
        {
            List<TrackDescriptor> missing = _db.GetTracks(MediaSection.Navidrome)
                .Where(t => !File.Exists(t.LocalFilePath)).ToList();
            if (missing.Count > 0)
            {
                SyncStatusChanged?.Invoke($"{syncStatus} В очереди на скачивание: {missing.Count}.");
                _ = Task.Run(() => DownloadBatchAsync(missing, forceRedownload: false, automatic: true, CancellationToken.None));
            }
            else
            {
                SyncStatusChanged?.Invoke($"{syncStatus} Все треки доступны офлайн.");
            }
        }
        else
        {
            SyncStatusChanged?.Invoke($"{syncStatus} Автоскачивание выключено.");
        }

        return (tracks.Count, deltaCount);
    }

    public async Task<string> DeleteTrackLocallyAndOnServerAsync(TrackDescriptor track, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(track.LocalFilePath) && File.Exists(track.LocalFilePath))
        {
            try { File.Delete(track.LocalFilePath); } catch { }
        }
        _db.DeleteTrackCompletely(track.Id);
        TrackDeleted?.Invoke(track.Id);
        DownloadStateChanged?.Invoke();

        if (!IsConfigured)
        {
            return $"Удалено локально: {track.Title}";
        }

        try
        {
            TrackDeleteResultDto res = await _companion.DeleteTrackAsync(track.ExternalId, ct).ConfigureAwait(false);
            return res.Message;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            return "Удалено только на устройстве. Сервер запретил удаление для этого пользователя.";
        }
        catch (Exception ex) when (IsRemoteError(ex, ct))
        {
            return $"Удалено локально (сервер Companion недоступен: {ex.Message})";
        }
    }

    public async Task SyncFavoriteAsync(string externalId, bool isFavorite, CancellationToken ct = default)
    {
        if (!IsConfigured)
        {
            return;
        }

        await _syncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            long? id = _db.GetPendingFavoriteId(externalId);
            if (id.HasValue)
            {
                await SendLatestFavoriteAsync(externalId, isFavorite, ct).ConfigureAwait(false);
                _db.CompletePendingSyncAction(id.Value);
            }
        }
        catch (Exception ex) when (IsRemoteError(ex, ct))
        {
            ExonLog.Warn("Navidrome", "Favorite change queued for retry.", ex);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task SendLatestFavoriteAsync(string externalId, bool fallbackFavorite, CancellationToken ct)
    {
        string trackId = TrackDescriptor.MakeId(MediaSection.Navidrome, externalId);
        bool isFavorite = _db.GetTrackById(trackId)?.IsFavorite ?? fallbackFavorite;
        await _subsonic.SetFavoriteAsync(externalId, isFavorite, ct).ConfigureAwait(false);
    }

    public async Task CreatePlaylistAsync(string name, IReadOnlyList<TrackDescriptor>? initialTracks = null, CancellationToken ct = default)
    {
        var extIds = initialTracks?.Select(t => t.ExternalId).ToList();
        if (IsConfigured)
        {
            try
            {
                var created = await _subsonic.CreatePlaylistAsync(name, extIds, ct).ConfigureAwait(false);
                if (created is not null)
                {
                    _db.SavePlaylist(created.Summary, created.Tracks.Select(t => t.Id).ToList());
                    return;
                }
            }
            catch (Exception ex) when (IsRemoteError(ex, ct))
            {
                ExonLog.Warn("Navidrome", "Playlist creation queued for retry.", ex);
            }
        }

        string tempExtId = $"offline-{Guid.NewGuid():N}";
        var summary = new PlaylistSummary(
            $"navpl:{tempExtId}",
            MediaSection.Navidrome,
            tempExtId,
            name,
            initialTracks?.Count ?? 0,
            TimeSpan.Zero,
            false,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        _db.SavePlaylist(summary, initialTracks?.Select(t => t.Id).ToList() ?? new List<string>());
        _db.EnqueuePendingSyncAction(PendingActionType.CreatePlaylist, summary.Id, name);
    }

    public async Task AddTrackToPlaylistAsync(PlaylistSummary playlist, TrackDescriptor track, CancellationToken ct = default)
    {
        var detail = _db.GetPlaylistDetail(playlist.Id);
        var ids = detail?.Tracks.Select(t => t.Id).ToList() ?? new List<string>();
        ids.Add(track.Id);
        _db.SavePlaylist(playlist, ids);

        if (IsConfigured && !playlist.ExternalId.StartsWith("offline-", StringComparison.Ordinal))
        {
            try
            {
                await _subsonic.UpdatePlaylistAsync(playlist.ExternalId, songIdsToAdd: new[] { track.ExternalId }, ct: ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (IsRemoteError(ex, ct))
            {
                _db.EnqueuePendingSyncAction(PendingActionType.UpdatePlaylist, playlist.ExternalId, track.ExternalId);
            }
        }
    }

    public async Task DeletePlaylistAsync(PlaylistSummary playlist, CancellationToken ct = default)
    {
        _db.DeletePlaylist(playlist.Id);
        if (IsConfigured && !playlist.ExternalId.StartsWith("offline-", StringComparison.Ordinal))
        {
            try
            {
                await _subsonic.DeletePlaylistAsync(playlist.ExternalId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsRemoteError(ex, ct))
            {
                _db.EnqueuePendingSyncAction(PendingActionType.DeletePlaylist, playlist.ExternalId);
            }
        }
    }

    /// <summary>
    /// Downloads original untouched audio file (FLAC/Hi-Res/MP3) from Navidrome.
    /// Supports forceRedownload=true to overwrite/re-fetch any track on demand.
    /// </summary>
    public async Task<string?> DownloadTrackOfflineAsync(
        TrackDescriptor track,
        bool forceRedownload = false,
        CancellationToken ct = default)
    {
        if (!IsConfigured)
        {
            throw new InvalidOperationException("Сначала настройте подключение к Navidrome.");
        }

        if (track.Section != MediaSection.Navidrome || !_activeDownloads.TryAdd(track.Id, 1))
        {
            return null;
        }

        string? tempPath = null;
        try
        {
            string? localPath = _db.GetTrackById(track.Id)?.LocalFilePath;
            if (!forceRedownload && File.Exists(localPath))
            {
                return null;
            }

            string ext = string.IsNullOrWhiteSpace(track.Codec) ? "flac" : track.Codec.TrimStart('.').ToLowerInvariant();
            string safeId = string.Concat(track.ExternalId.Where(char.IsLetterOrDigit));
            if (string.IsNullOrEmpty(safeId))
            {
                safeId = Guid.NewGuid().ToString("N");
            }

            string destPath = Path.Combine(_offlineDir, $"{safeId}.{ext}");
            tempPath = $"{destPath}.part";

            DownloadStateChanged?.Invoke();
            SyncStatusChanged?.Invoke($"Загрузка: {track.Title}...");
            for (int attempt = 1; ; attempt++)
            {
                Uri downloadUri = attempt == DOWNLOAD_ATTEMPTS
                    ? _subsonic.BuildStreamUri(track.ExternalId)
                    : _subsonic.BuildDownloadUri(track.ExternalId);
                try
                {
                    await TransferTrackAsync(downloadUri, tempPath, ct).ConfigureAwait(false);
                    break;
                }
                catch (Exception ex) when (attempt < DOWNLOAD_ATTEMPTS && !ct.IsCancellationRequested && IsTransientDownloadFailure(ex))
                {
                    SyncStatusChanged?.Invoke($"Повтор загрузки «{track.Title}» ({attempt + 1}/{DOWNLOAD_ATTEMPTS})");
                    await Task.Delay(DOWNLOAD_RETRY_DELAY_MS, ct).ConfigureAwait(false);
                }
            }

            ct.ThrowIfCancellationRequested();
            File.Move(tempPath, destPath, overwrite: true);

            _db.SetTrackLocalPath(track.Id, destPath);
            TrackLocalPathChanged?.Invoke(track.Id);

            SyncStatusChanged?.Invoke($"Скачано офлайн: {track.Title}");
            return destPath;
        }
        finally
        {
            if (tempPath is not null)
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (IOException ex)
                {
                    ExonLog.Warn("Navidrome", $"Could not remove partial download for track {track.Id}.", ex);
                }
                catch (UnauthorizedAccessException ex)
                {
                    ExonLog.Warn("Navidrome", $"Could not remove partial download for track {track.Id}.", ex);
                }
            }

            _activeDownloads.TryRemove(track.Id, out _);
            DownloadStateChanged?.Invoke();
        }
    }

    private async Task TransferTrackAsync(Uri downloadUri, string tempPath, CancellationToken ct)
    {
        using HttpResponseMessage response = await _http.GetAsync(downloadUri, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        if (response.StatusCode != HttpStatusCode.OK ||
            mediaType is "application/json" or "application/xml" or "text/xml" or "text/html")
        {
            throw new InvalidDataException("Сервер Navidrome не вернул аудиофайл.");
        }

        await using Stream source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using FileStream file = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, DOWNLOAD_BUFFER_SIZE, useAsync: true);
        await source.CopyToAsync(file, DOWNLOAD_BUFFER_SIZE, ct).ConfigureAwait(false);
        long? expectedBytes = response.Content.Headers.ContentLength;
        if (file.Length == 0 || (expectedBytes.HasValue && file.Length != expectedBytes.Value))
        {
            throw new HttpIOException(HttpRequestError.ResponseEnded, "Navidrome returned an incomplete audio file.");
        }
    }

    private static bool IsTransientDownloadFailure(Exception ex) =>
        ex is HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded }
        or HttpRequestException
        {
            StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.BadGateway
                or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
        }
        or OperationCanceledException { InnerException: TimeoutException }
        or IOException { InnerException: SocketException };

    public void DeleteOfflineCopy(TrackDescriptor track)
    {
        if (!string.IsNullOrWhiteSpace(track.LocalFilePath) && File.Exists(track.LocalFilePath))
        {
            try { File.Delete(track.LocalFilePath); } catch { }
        }

        _db.SetTrackLocalPath(track.Id, null);
        TrackLocalPathChanged?.Invoke(track.Id);

        DownloadStateChanged?.Invoke();
    }

    public Task<int> DownloadTrackBatchOfflineAsync(
        IReadOnlyList<TrackDescriptor> tracks,
        bool forceRedownload = false,
        CancellationToken ct = default)
        => DownloadBatchAsync(tracks, forceRedownload, automatic: false, ct);

    private async Task<int> DownloadBatchAsync(
        IReadOnlyList<TrackDescriptor> tracks, bool forceRedownload, bool automatic, CancellationToken ct)
    {
        if (!await _batchGate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            SyncStatusChanged?.Invoke("Пакетная загрузка уже выполняется.");
            return 0;
        }

        try
        {
            return await DownloadTracksAsync(tracks, forceRedownload, automatic, ct).ConfigureAwait(false);
        }
        finally
        {
            _batchGate.Release();
        }
    }

    private async Task<int> DownloadTracksAsync(
        IReadOnlyList<TrackDescriptor> tracks, bool forceRedownload, bool automatic, CancellationToken ct)
    {
        if (!IsConfigured)
        {
            SyncStatusChanged?.Invoke("Сначала настройте подключение к Navidrome.");
            return 0;
        }

        int downloaded = 0;
        int failed = 0;
        int started = 0;
        ParallelOptions options = new() { MaxDegreeOfParallelism = PARALLEL_REQUESTS, CancellationToken = ct };
        await Parallel.ForEachAsync(tracks, options, async (track, token) =>
        {
            if ((!forceRedownload && File.Exists(track.LocalFilePath)) ||
                (automatic && (!AutoDownloadOnSync || AutoDownloadWifiOnly && !_isWifiConnected())))
            {
                return;
            }

            SyncStatusChanged?.Invoke($"Загрузка ({Interlocked.Increment(ref started)}/{tracks.Count}): {track.Title}");
            try
            {
                string? path = await DownloadTrackOfflineAsync(track, forceRedownload, token).ConfigureAwait(false);
                if (path is not null)
                {
                    Interlocked.Increment(ref downloaded);
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Interlocked.Increment(ref failed);
                ExonLog.Error("Navidrome", $"Offline download failed for track {track.Id} ({track.Title}).", ex);
                SyncStatusChanged?.Invoke($"Не удалось скачать «{track.Title}».");
            }
        }).ConfigureAwait(false);
        SyncStatusChanged?.Invoke($"Скачано офлайн: {downloaded}. Ошибок загрузки: {failed}.");
        return downloaded;
    }

    private async Task FlushOfflineOutboxAsync(CancellationToken ct)
    {
        IReadOnlyList<PendingSyncAction> actions = _db.GetPendingSyncActions();
        foreach (PendingSyncAction act in actions)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                switch (act.ActionType)
                {
                    case PendingActionType.SetFavorite:
                        await SendLatestFavoriteAsync(act.TargetId, act.PayloadJson == "1", ct).ConfigureAwait(false);
                        break;
                    case PendingActionType.ScrobblePlay:
                        long unix = long.TryParse(act.PayloadJson, out long u) ? u : act.CreatedAtUnix;
                        await _subsonic.ScrobbleAsync(act.TargetId, DateTimeOffset.FromUnixTimeSeconds(unix), submission: true, ct)
                            .ConfigureAwait(false);
                        break;
                    case PendingActionType.CreatePlaylist:
                        PlaylistDetail? localDetail = _db.GetPlaylistDetail(act.TargetId);
                        if (localDetail is null)
                        {
                            break;
                        }
                        string plName = !string.IsNullOrWhiteSpace(act.PayloadJson)
                            ? act.PayloadJson
                            : localDetail.Summary.Name;
                        List<string> songExtIds = localDetail.Tracks.Select(t => t.ExternalId).ToList();
                        PlaylistDetail created = await _subsonic.CreatePlaylistAsync(plName, songExtIds, ct).ConfigureAwait(false)
                            ?? throw new InvalidDataException("Playlist response is missing.");
                        _db.SavePlaylist(created.Summary, created.Tracks.Select(t => t.Id).ToList());
                        _db.DeletePlaylist(act.TargetId);
                        break;
                    case PendingActionType.UpdatePlaylist:
                        await _subsonic.UpdatePlaylistAsync(act.TargetId, songIdsToAdd: new[] { act.PayloadJson }, ct: ct)
                            .ConfigureAwait(false);
                        break;
                    case PendingActionType.DeletePlaylist:
                        await _subsonic.DeletePlaylistAsync(act.TargetId, ct).ConfigureAwait(false);
                        break;
                }
                _db.CompletePendingSyncAction(act.Id);
            }
            catch (Exception ex) when (ex is SubsonicException { Code: SubsonicException.NOT_FOUND }
                or HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone })
            {
                _db.CompletePendingSyncAction(act.Id);
            }
            catch (Exception ex) when (IsRemoteError(ex, ct) || ex is ArgumentException)
            {
                if (ex is not (HttpRequestException { StatusCode: null } or OperationCanceledException))
                {
                    _db.RetryPendingSyncAction(act.Id);
                }
                ExonLog.Warn("Navidrome", $"Sync action {act.Id} failed.", ex);
            }
        }

        IReadOnlyList<(long Id, TelemetryEventDto Event)> telemetry = _db.PeekTelemetryOutbox(150);
        if (telemetry.Count > 0)
        {
            try
            {
                await _companion.PushTelemetryBatchAsync(telemetry.Select(t => t.Event).ToList(), ct).ConfigureAwait(false);
                _db.DeleteTelemetryOutboxUpTo(telemetry[^1].Id);
            }
            catch (Exception ex) when (IsRemoteError(ex, ct))
            {
                ExonLog.Warn("Navidrome", "Companion telemetry upload failed.", ex);
            }
        }
    }

    public async Task<TrackUploadResultDto> UploadLocalFileAsync(
        string localPath,
        string? targetFileName = null,
        bool triggerScan = true,
        CancellationToken ct = default)
    {
        if (!IsConfigured)
            throw new InvalidOperationException("Сначала настройте сервер Navidrome в Настройках.");

        if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
            throw new FileNotFoundException("Аудиофайл не найден на устройстве.", localPath);

        string fileName = string.IsNullOrWhiteSpace(targetFileName) ? Path.GetFileName(localPath) : targetFileName;
        await using var stream = new FileStream(
            localPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            DOWNLOAD_BUFFER_SIZE,
            useAsync: true);
        return await _companion.UploadTrackAsync(fileName, stream, triggerScan, ct).ConfigureAwait(false);
    }

    public async Task<string> UploadYouTubeTrackToNavidromeAsync(TrackDescriptor track, CancellationToken ct = default)
    {
        if (!IsConfigured)
            return "Сначала настройте сервер Navidrome в Настройках.";

        if (string.IsNullOrWhiteSpace(track.LocalFilePath) || !File.Exists(track.LocalFilePath))
            return "Локальный аудиофайл трека не найден на устройстве.";

        string ext = Path.GetExtension(track.LocalFilePath);
        if (string.IsNullOrWhiteSpace(ext))
            ext = ".opus";

        string rawArtist = track.Artist?.Trim() ?? string.Empty;
        string rawTitle = string.IsNullOrWhiteSpace(track.Title) ? track.ExternalId : track.Title.Trim();
        string targetFileName = rawArtist.Length > 0 && !rawArtist.Equals("YouTube", StringComparison.OrdinalIgnoreCase)
            ? $"{rawArtist} - {rawTitle}{ext}"
            : $"{rawTitle}{ext}";

        try
        {
            SyncStatusChanged?.Invoke($"Отправка в Navidrome: {targetFileName}...");
            TrackUploadResultDto res = await UploadLocalFileAsync(
                track.LocalFilePath, targetFileName, triggerScan: true, ct).ConfigureAwait(false);
            ScheduleDelayedResync();
            SyncStatusChanged?.Invoke(res.Message);
            return $"Загружено в Navidrome: {res.SavedFileName}";
        }
        catch (HttpRequestException ex)
        {
            return FormatUploadHttpError(ex);
        }
        catch (Exception ex) when (IsRemoteError(ex, ct))
        {
            ExonLog.Warn("Navidrome", "YouTube track upload failed.", ex);
            return $"Ошибка загрузки в Navidrome: {ex.Message}";
        }
    }

    public async Task<(int Uploaded, int Failed, string Summary)> UploadStagedBatchAsync(
        IReadOnlyList<StagedAudioUpload> files,
        CancellationToken ct = default)
    {
        if (files is null || files.Count == 0)
            return (0, 0, "Файлы не выбраны.");

        if (!IsConfigured)
        {
            CleanupStagedFiles(files);
            return (0, files.Count, "Сначала настройте сервер Navidrome в Настройках.");
        }

        int uploaded = 0;
        int failed = 0;
        string? lastSaved = null;
        string? firstError = null;

        for (int i = 0; i < files.Count; i++)
        {
            StagedAudioUpload item = files[i];
            try
            {
                ct.ThrowIfCancellationRequested();
                SyncStatusChanged?.Invoke($"Загрузка в Navidrome ({i + 1}/{files.Count}): {item.DisplayFileName}...");
                bool triggerScan = i == files.Count - 1;
                TrackUploadResultDto res = await UploadLocalFileAsync(
                    item.TempFilePath, item.DisplayFileName, triggerScan, ct).ConfigureAwait(false);
                uploaded++;
                lastSaved = res.SavedFileName;
            }
            catch (HttpRequestException ex)
            {
                failed++;
                firstError ??= FormatUploadHttpError(ex);
                ExonLog.Warn("Navidrome", $"Upload failed for {item.DisplayFileName}.", ex);
            }
            catch (Exception ex) when (IsRemoteError(ex, ct))
            {
                failed++;
                firstError ??= ex.Message;
                ExonLog.Warn("Navidrome", $"Upload failed for {item.DisplayFileName}.", ex);
            }
            finally
            {
                try
                {
                    if (File.Exists(item.TempFilePath))
                        File.Delete(item.TempFilePath);
                }
                catch { }
            }
        }

        if (uploaded > 0)
        {
            ScheduleDelayedResync();
        }

        string summary = (uploaded, failed) switch
        {
            (0, > 0) => firstError ?? "Не удалось загрузить треки в Navidrome.",
            (> 0, 0) when uploaded == 1 => $"Загружено в Navidrome: {lastSaved}",
            (> 0, 0) => $"Загружено в Navidrome: {uploaded} шт.",
            _ => $"Загружено: {uploaded}, с ошибкой: {failed} ({firstError ?? "см. логи"})."
        };

        SyncStatusChanged?.Invoke(summary);
        return (uploaded, failed, summary);
    }

    private void ScheduleDelayedResync()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2500).ConfigureAwait(false);
                if (IsConfigured)
                    await SyncAllAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ExonLog.Warn("Navidrome", "Delayed resync after upload failed.", ex);
            }
        });
    }

    private static void CleanupStagedFiles(IReadOnlyList<StagedAudioUpload> files)
    {
        foreach (StagedAudioUpload item in files)
        {
            try
            {
                if (File.Exists(item.TempFilePath))
                    File.Delete(item.TempFilePath);
            }
            catch { }
        }
    }

    private static string FormatUploadHttpError(HttpRequestException ex) => ex.StatusCode switch
    {
        HttpStatusCode.Forbidden => "Сервер запретил загрузку для этого пользователя (проверь EXON_UPLOAD_ALLOWED_USERS).",
        HttpStatusCode.ServiceUnavailable => "На сервере не настроен каталог EXON_MUSIC_DIR.",
        HttpStatusCode.RequestEntityTooLarge => "Файл превышает лимит размера на сервере.",
        HttpStatusCode.BadRequest => "Неподдерживаемый формат файла.",
        HttpStatusCode.Unauthorized => "Ошибка авторизации на сервере Navidrome/Companion.",
        _ => $"Ошибка сервера ({(int?)ex.StatusCode ?? 0}): {ex.Message}"
    };

    private static bool IsRemoteError(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or IOException
            or InvalidDataException or System.Text.Json.JsonException or SubsonicException;
}
