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
    private const int DOWNLOAD_ATTEMPTS = 3;
    private const int DOWNLOAD_BUFFER_SIZE = 65_536;
    private const int DOWNLOAD_RETRY_DELAY_MS = 750;

    private readonly ExonClientDatabase _db;
    private readonly OpenSubsonicClient _subsonic;
    private readonly CompanionApiClient _companion;
    private readonly HttpClient _http;
    private readonly string _offlineDir;
    private readonly ConcurrentDictionary<string, byte> _activeDownloads = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _favoriteSyncGate = new(1, 1);

    public event Action<string>? SyncStatusChanged;
    public event Action? DownloadStateChanged;

    public NavidromeSyncService(
        ExonClientDatabase db,
        OpenSubsonicClient subsonic,
        CompanionApiClient companion,
        HttpClient httpClient,
        string appFilesDir)
    {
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

    public bool IsTrackDownloading(string trackId) => _activeDownloads.ContainsKey(trackId);

    public int ActiveDownloadCount => _activeDownloads.Count;

    public void LoadSavedCredentials()
    {
        string? url = _db.GetSetting("nav_url");
        string? user = _db.GetSetting("nav_user");
        string? rawPass = _db.GetSetting("nav_pass");
        string? compUrl = _db.GetSetting("companion_url");

        string pass = AndroidSecretStore.Unprotect(rawPass);
        if (!string.IsNullOrWhiteSpace(rawPass) &&
            !AndroidSecretStore.IsProtected(rawPass) &&
            !string.IsNullOrEmpty(pass))
        {
            string protectedPass = AndroidSecretStore.Protect(pass);
            if (AndroidSecretStore.IsProtected(protectedPass))
                _db.SetSetting("nav_pass", protectedPass);
        }

        if (!string.IsNullOrWhiteSpace(url) &&
            !string.IsNullOrWhiteSpace(user) &&
            !string.IsNullOrWhiteSpace(pass))
        {
            var creds = new SubsonicCredentials(url, user, pass);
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
        var creds = new SubsonicCredentials(serverUrl, username, password);
        _subsonic.Configure(creds);
        _companion.Configure(creds, customCompanionUrl);

        bool ok = await _subsonic.PingAsync(ct).ConfigureAwait(false);
        if (ok)
        {
            _db.SetSetting("nav_url", creds.NormalizedBaseUrl);
            _db.SetSetting("nav_user", username.Trim());
            _db.SetSetting("nav_pass", AndroidSecretStore.Protect(password));
            if (!string.IsNullOrWhiteSpace(customCompanionUrl))
                _db.SetSetting("companion_url", customCompanionUrl.Trim());
        }
        return ok;
    }

    public async Task<(int TracksSynced, int ProfilesSynced)> SyncAllAsync(CancellationToken ct = default)
    {
        if (!IsConfigured)
            return (0, 0);

        SyncStatusChanged?.Invoke("Отправка офлайн-действий и скробблов...");
        await FlushOfflineOutboxAsync(ct).ConfigureAwait(false);

        SyncStatusChanged?.Invoke("Загрузка медиатеки Navidrome...");
        var tracks = await _subsonic.FetchFullLibraryAsync(ct).ConfigureAwait(false);
        var starred = await _subsonic.GetFavoritesAsync(ct).ConfigureAwait(false);
        var starredSet = new HashSet<string>(starred.Select(s => s.Id), StringComparer.Ordinal);

        // Verify existing offline files still exist on disk
        var existingById = _db.GetTracks(MediaSection.Navidrome).ToDictionary(t => t.Id, StringComparer.Ordinal);

        for (int i = 0; i < tracks.Count; i++)
        {
            var t = tracks[i];
            if (starredSet.Contains(t.Id) && !t.IsFavorite)
                t = t with { IsFavorite = true };

            if (existingById.TryGetValue(t.Id, out var prev) &&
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
                ExonApp.Services.Playback.RemoveTrackByIdFromQueue(removedId);
            }
        }

        SyncStatusChanged?.Invoke("Синхронизация плейлистов Navidrome...");
        var playlists = await _subsonic.GetPlaylistsAsync(ct).ConfigureAwait(false);
        var existingPinned = _db.GetPlaylists(MediaSection.Navidrome)
            .Where(p => p.IsOfflinePinned)
            .Select(p => p.Id)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var pl in playlists)
        {
            var detail = await _subsonic.GetPlaylistAsync(pl.ExternalId, ct).ConfigureAwait(false);
            var summary = pl with { IsOfflinePinned = existingPinned.Contains(pl.Id) };
            var orderedIds = detail?.Tracks.Select(t => t.Id).ToList();
            if (detail is not null && detail.Tracks.Count > 0)
                _db.UpsertTracks(detail.Tracks, preserveLocalPaths: true);
            _db.SavePlaylist(summary, orderedIds);
        }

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
        catch { }

        string syncStatus = $"Медиатека обновлена: {tracks.Count} треков (+{deltaCount} профилей).";
        if (AutoDownloadOnSync)
        {
            List<TrackDescriptor> missing = _db.GetTracks(MediaSection.Navidrome)
                .Where(t => !File.Exists(t.LocalFilePath)).ToList();
            if (missing.Count > 0)
            {
                SyncStatusChanged?.Invoke($"{syncStatus} В очереди на скачивание: {missing.Count}.");
                _ = Task.Run(() => DownloadTrackBatchOfflineAsync(missing, forceRedownload: false, CancellationToken.None));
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
        // 1. Delete local offline copy & remove from local SQLite + active queue immediately
        if (!string.IsNullOrWhiteSpace(track.LocalFilePath) && File.Exists(track.LocalFilePath))
        {
            try { File.Delete(track.LocalFilePath); } catch { }
        }
        _db.DeleteTrackCompletely(track.Id);
        ExonApp.Services.Playback.RemoveTrackByIdFromQueue(track.Id);
        DownloadStateChanged?.Invoke();

        // 2. Delete on server via Exon.Companion (which also removes file if EXON_MUSIC_DIR is mounted & triggers Navidrome scan)
        if (!IsConfigured)
            return $"Удалено локально: {track.Title}";

        try
        {
            var res = await _companion.DeleteTrackAsync(track.ExternalId, ct).ConfigureAwait(false);
            return res.Message;
        }
        catch (Exception ex)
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

        try
        {
            await SendLatestFavoriteAsync(externalId, isFavorite, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            _db.EnqueuePendingSyncAction(PendingActionType.SetFavorite, externalId, isFavorite ? "1" : "0");
        }
    }

    private async Task SendLatestFavoriteAsync(string externalId, bool fallbackFavorite, CancellationToken ct)
    {
        await _favoriteSyncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string trackId = TrackDescriptor.MakeId(MediaSection.Navidrome, externalId);
            bool isFavorite = _db.GetTrackById(trackId)?.IsFavorite ?? fallbackFavorite;
            await _subsonic.SetFavoriteAsync(externalId, isFavorite, ct).ConfigureAwait(false);
        }
        finally
        {
            _favoriteSyncGate.Release();
        }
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
            catch { }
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
            catch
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
            catch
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
            SyncStatusChanged?.Invoke($"⬇ Загрузка: {track.Title}...");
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
            ExonApp.Services.Playback.RefreshTrackInActiveQueue(track.Id);

            SyncStatusChanged?.Invoke($"✓ Скачано офлайн: {track.Title}");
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
        ExonApp.Services.Playback.RefreshTrackInActiveQueue(track.Id);

        DownloadStateChanged?.Invoke();
    }

    public async Task<int> DownloadTrackBatchOfflineAsync(
        IReadOnlyList<TrackDescriptor> tracks,
        bool forceRedownload = false,
        CancellationToken ct = default)
    {
        if (!IsConfigured)
        {
            SyncStatusChanged?.Invoke("Сначала настройте подключение к Navidrome.");
            return 0;
        }

        int downloaded = 0;
        int failed = 0;
        for (int i = 0; i < tracks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            TrackDescriptor track = tracks[i];
            if (!forceRedownload && File.Exists(track.LocalFilePath))
            {
                continue;
            }

            SyncStatusChanged?.Invoke($"⬇ Загрузка ({i + 1}/{tracks.Count}): {track.Title}");
            try
            {
                string? path = await DownloadTrackOfflineAsync(track, forceRedownload, ct).ConfigureAwait(false);
                if (path is not null)
                {
                    downloaded++;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                failed++;
                ExonLog.Error("Navidrome", $"Offline download failed for track {track.Id} ({track.Title}).", ex);
                SyncStatusChanged?.Invoke($"Не удалось скачать «{track.Title}».");
            }
        }
        SyncStatusChanged?.Invoke($"Скачано офлайн: {downloaded}. Ошибок загрузки: {failed}.");
        return downloaded;
    }

    public async Task FlushOfflineOutboxAsync(CancellationToken ct = default)
    {
        if (!IsConfigured)
            return;

        var actions = _db.GetPendingSyncActions();
        foreach (var act in actions)
        {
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
                        var localDetail = _db.GetPlaylistDetail(act.TargetId);
                        string plName = !string.IsNullOrWhiteSpace(act.PayloadJson)
                            ? act.PayloadJson
                            : localDetail?.Summary.Name ?? "Плейлист";
                        var songExtIds = localDetail?.Tracks.Select(t => t.ExternalId).ToList();
                        var created = await _subsonic.CreatePlaylistAsync(plName, songExtIds, ct).ConfigureAwait(false);
                        if (created is not null)
                        {
                            _db.SavePlaylist(created.Summary, created.Tracks.Select(t => t.Id).ToList());
                            _db.DeletePlaylist(act.TargetId);
                        }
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
            catch
            {
                break;
            }
        }

        var telemetry = _db.PeekTelemetryOutbox(150);
        if (telemetry.Count > 0)
        {
            try
            {
                await _companion.PushTelemetryBatchAsync(telemetry.Select(t => t.Event).ToList(), ct).ConfigureAwait(false);
                _db.DeleteTelemetryOutboxUpTo(telemetry[^1].Id);
            }
            catch { }
        }
    }
}
