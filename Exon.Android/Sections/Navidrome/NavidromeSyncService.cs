using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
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

    public event Action<string>? SyncStatusChanged;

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

    /// <summary>
    /// Performs full two-way sync: flushes offline mutations/scrobbles, fetches library,
    /// separate "Понравившиеся", playlists, and binary 432-byte profile delta from Exon.Companion.
    /// </summary>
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

        for (int i = 0; i < tracks.Count; i++)
        {
            if (starredSet.Contains(tracks[i].Id) && !tracks[i].IsFavorite)
                tracks[i] = tracks[i] with { IsFavorite = true };
        }

        _db.UpsertTracks(tracks, preserveLocalPaths: true);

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
        catch
        {
            // Companion may not be populated yet; library remains fully usable
        }

        SyncStatusChanged?.Invoke($"Синхронизировано: {tracks.Count} треков (+{deltaCount} профилей)");
        return (tracks.Count, deltaCount);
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
            catch
            {
                // Offline fallback below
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
    /// Downloads original untouched audio file (FLAC/Hi-Res/MP3) from Navidrome for offline playback.
    /// </summary>
    public async Task<string?> DownloadTrackOfflineAsync(TrackDescriptor track, CancellationToken ct = default)
    {
        if (!IsConfigured || track.Section != MediaSection.Navidrome)
            return null;

        if (!string.IsNullOrWhiteSpace(track.LocalFilePath) && File.Exists(track.LocalFilePath))
            return track.LocalFilePath;

        string ext = string.IsNullOrWhiteSpace(track.Codec) ? "flac" : track.Codec.TrimStart('.').ToLowerInvariant();
        string safeId = string.Concat(track.ExternalId.Where(char.IsLetterOrDigit));
        if (string.IsNullOrEmpty(safeId))
            safeId = Guid.NewGuid().ToString("N");

        string destPath = Path.Combine(_offlineDir, $"{safeId}.{ext}");
        string tempPath = $"{destPath}.part";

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
        return destPath;
    }

    public async Task<int> DownloadTrackBatchOfflineAsync(IReadOnlyList<TrackDescriptor> tracks, CancellationToken ct = default)
    {
        int downloaded = 0;
        for (int i = 0; i < tracks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            SyncStatusChanged?.Invoke($"Скачивание офлайн ({i + 1}/{tracks.Count}): {tracks[i].Title}");
            string? path = await DownloadTrackOfflineAsync(tracks[i], ct).ConfigureAwait(false);
            if (path is not null)
                downloaded++;
        }
        SyncStatusChanged?.Invoke($"Скачано офлайн треков: {downloaded}");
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
                break; // Still offline; retry later without draining battery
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
            catch
            {
                // Keep in outbox until next sync
            }
        }
    }
}
