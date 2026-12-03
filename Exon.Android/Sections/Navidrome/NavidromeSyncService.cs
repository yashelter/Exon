using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Exon.Core.Companion;
using Exon.Core.Domain;
using Exon.Core.Storage;
using Exon.Core.Subsonic;

namespace Exon.Android.Sections.Navidrome;

public sealed class NavidromeSyncService
{
    private readonly ExonClientDatabase _db;
    private readonly OpenSubsonicClient _subsonic;
    private readonly CompanionApiClient _companion;
    private readonly HttpClient _http;
    private readonly string _offlineDir;
    private readonly ConcurrentDictionary<string, byte> _activeDownloads = new(StringComparer.Ordinal);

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
        string? pass = _db.GetSetting("nav_pass");
        string? compUrl = _db.GetSetting("companion_url");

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
            _db.SetSetting("nav_pass", password);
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

        SyncStatusChanged?.Invoke($"Синхронизировано: {tracks.Count} треков (+{deltaCount} профилей)");

        if (AutoDownloadOnSync)
        {
            var missing = _db.GetTracks(MediaSection.Navidrome).Where(t => !t.IsDownloadedLocally).ToList();
            if (missing.Count > 0)
            {
                SyncStatusChanged?.Invoke($"Автоскачивание: {missing.Count} треков в фоне...");
                _ = Task.Run(() => DownloadTrackBatchOfflineAsync(missing, forceRedownload: false, CancellationToken.None));
            }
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

    public async Task ToggleFavoriteAsync(TrackDescriptor track, CancellationToken ct = default)
    {
        bool nextFav = !track.IsFavorite;
        _db.SetTrackFavorite(track.Id, nextFav);

        if (!IsConfigured)
            return;

        try
        {
            await _subsonic.SetFavoriteAsync(track.ExternalId, nextFav, ct).ConfigureAwait(false);
        }
        catch
        {
            _db.EnqueuePendingSyncAction(PendingActionType.SetFavorite, track.ExternalId, nextFav ? "1" : "0");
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
        if (!IsConfigured || track.Section != MediaSection.Navidrome)
            return null;

        if (!forceRedownload && !string.IsNullOrWhiteSpace(track.LocalFilePath) && File.Exists(track.LocalFilePath))
            return track.LocalFilePath;

        if (!_activeDownloads.TryAdd(track.Id, 1))
            return null;

        DownloadStateChanged?.Invoke();
        try
        {
            string ext = string.IsNullOrWhiteSpace(track.Codec) ? "flac" : track.Codec.TrimStart('.').ToLowerInvariant();
            string safeId = string.Concat(track.ExternalId.Where(char.IsLetterOrDigit));
            if (string.IsNullOrEmpty(safeId))
                safeId = Guid.NewGuid().ToString("N");

            string destPath = Path.Combine(_offlineDir, $"{safeId}.{ext}");
            string tempPath = $"{destPath}.part";

            SyncStatusChanged?.Invoke($"⬇ Загрузка: {track.Title}...");
            Uri downloadUri = _subsonic.BuildDownloadUri(track.ExternalId);
            using var resp = await _http.GetAsync(downloadUri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            await using (var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                await netStream.CopyToAsync(fs, 65536, ct).ConfigureAwait(false);
            }

            if (File.Exists(destPath))
                File.Delete(destPath);
            File.Move(tempPath, destPath);

            _db.SetTrackLocalPath(track.Id, destPath);
            var refreshed = _db.GetTrackById(track.Id);
            if (refreshed is not null)
                ExonApp.Services.Playback.RefreshTrackInActiveQueue(refreshed);

            SyncStatusChanged?.Invoke($"✓ Скачано офлайн: {track.Title}");
            return destPath;
        }
        finally
        {
            _activeDownloads.TryRemove(track.Id, out _);
            DownloadStateChanged?.Invoke();
        }
    }

    public void DeleteOfflineCopy(TrackDescriptor track)
    {
        if (!string.IsNullOrWhiteSpace(track.LocalFilePath) && File.Exists(track.LocalFilePath))
        {
            try { File.Delete(track.LocalFilePath); } catch { }
        }

        _db.SetTrackLocalPath(track.Id, null);
        var refreshed = _db.GetTrackById(track.Id);
        if (refreshed is not null)
            ExonApp.Services.Playback.RefreshTrackInActiveQueue(refreshed);

        DownloadStateChanged?.Invoke();
    }

    public async Task<int> DownloadTrackBatchOfflineAsync(
        IReadOnlyList<TrackDescriptor> tracks,
        bool forceRedownload = false,
        CancellationToken ct = default)
    {
        int downloaded = 0;
        for (int i = 0; i < tracks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (!forceRedownload && tracks[i].IsDownloadedLocally && File.Exists(tracks[i].LocalFilePath))
                continue;

            SyncStatusChanged?.Invoke($"⬇ Загрузка ({i + 1}/{tracks.Count}): {tracks[i].Title}");
            try
            {
                string? path = await DownloadTrackOfflineAsync(tracks[i], forceRedownload, ct).ConfigureAwait(false);
                if (path is not null)
                    downloaded++;
            }
            catch (Exception ex)
            {
                SyncStatusChanged?.Invoke($"Ошибка загрузки «{tracks[i].Title}»: {ex.Message}");
            }
        }
        SyncStatusChanged?.Invoke($"✓ Завершено! Скачано офлайн треков: {downloaded}");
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
                        await _subsonic.SetFavoriteAsync(act.TargetId, act.PayloadJson == "1", ct).ConfigureAwait(false);
                        break;
                    case PendingActionType.ScrobblePlay:
                        long unix = long.TryParse(act.PayloadJson, out long u) ? u : act.CreatedAtUnix;
                        await _subsonic.ScrobbleAsync(act.TargetId, DateTimeOffset.FromUnixTimeSeconds(unix), submission: true, ct)
                            .ConfigureAwait(false);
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
