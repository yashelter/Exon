using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.Provider;
using Exon.Core.Domain;
using Exon.Core.Storage;

namespace Exon.Android.Sections.Local;

/// <summary>
/// Manages the strictly isolated "Локальные папки" section:
/// scans user-selected device folders via MediaStore, manages local playlists,
/// separate "Понравившиеся", and local play counts.
/// </summary>
public sealed class LocalFolderService
{
    private const string FolderFilterKey = "local_allowed_folders";
    private readonly Context _context;
    private readonly ExonClientDatabase _db;

    public LocalFolderService(Context context, ExonClientDatabase db)
    {
        _context = context.ApplicationContext ?? context;
        _db = db;
    }

    public HashSet<string> GetSelectedFolders()
    {
        string? raw = _db.GetSetting(FolderFilterKey);
        if (string.IsNullOrWhiteSpace(raw))
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        return raw.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                  .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public void SetSelectedFolders(IEnumerable<string> folders)
    {
        string joined = string.Join('|', folders.Where(f => !string.IsNullOrWhiteSpace(f)));
        _db.SetSetting(FolderFilterKey, joined);
    }

    /// <summary>
    /// Discovers all distinct audio folders present on the device so the user can toggle which folders to include.
    /// </summary>
    public List<(string FolderPath, int TrackCount)> DiscoverAvailableAudioFolders()
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var uri = MediaStore.Audio.Media.ExternalContentUri;
        if (uri is null)
            return new List<(string, int)>();

        string[] projection =
        {
            MediaStore.Audio.Media.InterfaceConsts.Data,
            MediaStore.Audio.Media.InterfaceConsts.IsMusic,
            MediaStore.Audio.Media.InterfaceConsts.Duration
        };

        using var cursor = _context.ContentResolver?.Query(
            uri,
            projection,
            $"{MediaStore.Audio.Media.InterfaceConsts.IsMusic} != 0 AND {MediaStore.Audio.Media.InterfaceConsts.Duration} >= 5000",
            null,
            null);

        if (cursor is null)
            return new List<(string, int)>();

        int dataCol = cursor.GetColumnIndex(MediaStore.Audio.Media.InterfaceConsts.Data);
        while (cursor.MoveToNext())
        {
            string? path = dataCol >= 0 ? cursor.GetString(dataCol) : null;
            if (string.IsNullOrWhiteSpace(path))
                continue;

            string? dir = Path.GetDirectoryName(path);
            if (string.IsNullOrWhiteSpace(dir) || IsExcludedMessagingFolder(dir))
                continue;

            counts[dir] = counts.GetValueOrDefault(dir) + 1;
        }

        return counts.OrderByDescending(k => k.Value).Select(k => (k.Key, k.Value)).ToList();
    }

    public Task<int> ScanDeviceMusicAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var uri = MediaStore.Audio.Media.ExternalContentUri;
            if (uri is null)
                return 0;

            var allowedFolders = GetSelectedFolders();
            var existingById = _db.GetTracks(MediaSection.LocalStorage)
                .ToDictionary(t => t.Id, StringComparer.Ordinal);

            string[] projection =
            {
                MediaStore.Audio.Media.InterfaceConsts.Id,
                MediaStore.Audio.Media.InterfaceConsts.Title,
                MediaStore.Audio.Media.InterfaceConsts.Artist,
                MediaStore.Audio.Media.InterfaceConsts.Album,
                MediaStore.Audio.Media.InterfaceConsts.Duration,
                MediaStore.Audio.Media.InterfaceConsts.Data,
                MediaStore.Audio.Media.InterfaceConsts.Size,
                MediaStore.Audio.Media.InterfaceConsts.MimeType
            };

            using var cursor = _context.ContentResolver?.Query(
                uri,
                projection,
                $"{MediaStore.Audio.Media.InterfaceConsts.IsMusic} != 0 AND {MediaStore.Audio.Media.InterfaceConsts.Duration} >= 5000",
                null,
                $"{MediaStore.Audio.Media.InterfaceConsts.Title} ASC");

            if (cursor is null)
                return 0;

            int idCol = cursor.GetColumnIndex(MediaStore.Audio.Media.InterfaceConsts.Id);
            int titleCol = cursor.GetColumnIndex(MediaStore.Audio.Media.InterfaceConsts.Title);
            int artistCol = cursor.GetColumnIndex(MediaStore.Audio.Media.InterfaceConsts.Artist);
            int albumCol = cursor.GetColumnIndex(MediaStore.Audio.Media.InterfaceConsts.Album);
            int durCol = cursor.GetColumnIndex(MediaStore.Audio.Media.InterfaceConsts.Duration);
            int dataCol = cursor.GetColumnIndex(MediaStore.Audio.Media.InterfaceConsts.Data);
            int sizeCol = cursor.GetColumnIndex(MediaStore.Audio.Media.InterfaceConsts.Size);

            var discovered = new List<TrackDescriptor>();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            while (cursor.MoveToNext())
            {
                ct.ThrowIfCancellationRequested();
                string? filePath = dataCol >= 0 ? cursor.GetString(dataCol) : null;
                if (string.IsNullOrWhiteSpace(filePath))
                    continue;

                string? folder = Path.GetDirectoryName(filePath);
                if (string.IsNullOrWhiteSpace(folder) || IsExcludedMessagingFolder(folder))
                    continue;

                if (allowedFolders.Count > 0 && !allowedFolders.Contains(folder))
                    continue;

                long mediaId = cursor.GetLong(idCol);
                string extId = mediaId.ToString();
                string fullId = TrackDescriptor.MakeId(MediaSection.LocalStorage, extId);

                existingById.TryGetValue(fullId, out var prev);

                string title = (titleCol >= 0 ? cursor.GetString(titleCol) : null)
                               ?? Path.GetFileNameWithoutExtension(filePath);
                string artist = (artistCol >= 0 ? cursor.GetString(artistCol) : null) ?? "Неизвестный исполнитель";
                if (artist == "<unknown>")
                    artist = "Неизвестный исполнитель";

                string? album = albumCol >= 0 ? cursor.GetString(albumCol) : null;
                long durMs = durCol >= 0 ? cursor.GetLong(durCol) : 0L;
                long size = sizeCol >= 0 ? cursor.GetLong(sizeCol) : 0L;
                string ext = Path.GetExtension(filePath).TrimStart('.');

                int? approxBitrate = durMs > 1000 && size > 0
                    ? (int)((size * 8L) / durMs)
                    : null;

                discovered.Add(new TrackDescriptor(
                    Id: fullId,
                    Section: MediaSection.LocalStorage,
                    ExternalId: extId,
                    Title: title,
                    Artist: artist,
                    Album: album,
                    Duration: TimeSpan.FromMilliseconds(Math.Max(0, durMs)),
                    Codec: ext,
                    BitrateKbps: approxBitrate,
                    SampleRateHz: null,
                    BitDepth: null,
                    IsFavorite: prev?.IsFavorite ?? false,
                    PlayCount: prev?.PlayCount ?? 0,
                    ReplayGainTrackDb: prev?.ReplayGainTrackDb,
                    ReplayGainPeak: prev?.ReplayGainPeak,
                    LocalFilePath: filePath,
                    LocalVideoFilePath: null,
                    CoverArtIdOrUrl: null,
                    FileSizeBytes: size,
                    UpdatedAtUnix: now));
            }

            _db.UpsertTracks(discovered, preserveLocalPaths: false);
            return discovered.Count;
        }, ct);
    }

    public PlaylistSummary CreateLocalPlaylist(string name, IReadOnlyList<TrackDescriptor>? initialTracks = null)
    {
        string extId = Guid.NewGuid().ToString("N");
        var summary = new PlaylistSummary(
            $"locpl:{extId}",
            MediaSection.LocalStorage,
            extId,
            name.Trim(),
            initialTracks?.Count ?? 0,
            TimeSpan.Zero,
            IsOfflinePinned: true,
            UpdatedAtUnix: DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        _db.SavePlaylist(summary, initialTracks?.Select(t => t.Id).ToList() ?? new List<string>());
        return summary;
    }

    private static bool IsExcludedMessagingFolder(string dir)
    {
        return dir.Contains("WhatsApp Voice Notes", StringComparison.OrdinalIgnoreCase)
            || dir.Contains("Telegram Audio", StringComparison.OrdinalIgnoreCase)
            || dir.Contains("/Ringtones", StringComparison.OrdinalIgnoreCase)
            || dir.Contains("/Notifications", StringComparison.OrdinalIgnoreCase)
            || dir.Contains("/Alarms", StringComparison.OrdinalIgnoreCase);
    }
}
