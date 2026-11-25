using System;
using System.IO;
using Exon.Core.Domain;
using Exon.Core.Storage;
using Xunit;

namespace Exon.Core.Tests;

public sealed class ClientDatabaseAndIsolationTests : IDisposable
{
    private readonly string _tempDbPath;
    private readonly ExonClientDatabase _db;

    public ClientDatabaseAndIsolationTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"exon_test_{Guid.NewGuid():N}.db");
        _db = new ExonClientDatabase(_tempDbPath);
    }

    [Fact]
    public void StrictSectionIsolation_QueuesPlaylistsFavoritesAndPlayCountsRemainIndependent()
    {
        var navTrack = new TrackDescriptor(
            TrackDescriptor.MakeId(MediaSection.Navidrome, "n1"),
            MediaSection.Navidrome, "n1", "Lossless Song", "Band A", "LP",
            TimeSpan.FromMinutes(4), "flac", 1411, 96000, 24,
            IsFavorite: true, PlayCount: 3, ReplayGainTrackDb: -6f, ReplayGainPeak: 0.98f, LocalFilePath: null);

        var locTrack = new TrackDescriptor(
            TrackDescriptor.MakeId(MediaSection.LocalStorage, "l1"),
            MediaSection.LocalStorage, "l1", "Phone Song", "Band B", null,
            TimeSpan.FromMinutes(3), "mp3", 320, 44100, 16,
            IsFavorite: false, PlayCount: 0, ReplayGainTrackDb: null, ReplayGainPeak: null, LocalFilePath: "/sdcard/Music/b.mp3");

        var ytTrack = new TrackDescriptor(
            TrackDescriptor.MakeId(MediaSection.YouTube, "vid123"),
            MediaSection.YouTube, "vid123", "Long Podcast", "Creator", null,
            TimeSpan.FromHours(2), "opus", 160, 48000, null,
            IsFavorite: true, PlayCount: 1, ReplayGainTrackDb: null, ReplayGainPeak: null,
            LocalFilePath: "/data/yt/vid123.opus", LocalVideoFilePath: "/data/yt/vid123.mp4");

        _db.UpsertTracks(new[] { navTrack, locTrack, ytTrack });

        Assert.Single(_db.GetTracks(MediaSection.Navidrome));
        Assert.Single(_db.GetTracks(MediaSection.LocalStorage));
        Assert.Single(_db.GetTracks(MediaSection.YouTube));
        Assert.Equal("FLAC • 24/96kHz", _db.GetTracks(MediaSection.Navidrome)[0].QualityBadge);

        // Favorites ("Понравившиеся") are strictly per section
        Assert.Single(_db.GetTracks(MediaSection.Navidrome, favoritesOnly: true));
        Assert.Empty(_db.GetTracks(MediaSection.LocalStorage, favoritesOnly: true));
        Assert.Single(_db.GetTracks(MediaSection.YouTube, favoritesOnly: true));

        // Cross-section playlist insertion MUST be blocked
        var navPlaylist = new PlaylistSummary("navpl:1", MediaSection.Navidrome, "1", "My Navidrome Mix", 1, TimeSpan.Zero, false, 100);
        Assert.Throws<InvalidOperationException>(() =>
            _db.SavePlaylist(navPlaylist, new[] { navTrack.Id, ytTrack.Id }));

        // Valid single-section playlist succeeds
        _db.SavePlaylist(navPlaylist, new[] { navTrack.Id });
        Assert.Single(_db.GetPlaylists(MediaSection.Navidrome));
        Assert.Empty(_db.GetPlaylists(MediaSection.YouTube));

        // Independent playback states (e.g. YouTube paused at 47:12 @ 1.5x while Navidrome plays at 01:15 @ 1.0x)
        _db.SaveSectionPlaybackState(new SectionPlaybackState(
            MediaSection.YouTube, new[] { ytTrack.Id }, 0, ytTrack.Id,
            PositionMs: 2_832_000L, PlaybackSpeed: 1.5f, IsSmartOrderEnabled: false, RepeatMode.Off, 100));

        _db.SaveSectionPlaybackState(new SectionPlaybackState(
            MediaSection.Navidrome, new[] { navTrack.Id }, 0, navTrack.Id,
            PositionMs: 75_000L, PlaybackSpeed: 1.0f, IsSmartOrderEnabled: true, RepeatMode.All, 105));

        var restoredYt = _db.GetSectionPlaybackState(MediaSection.YouTube);
        var restoredNav = _db.GetSectionPlaybackState(MediaSection.Navidrome);

        Assert.Equal(2_832_000L, restoredYt.PositionMs);
        Assert.Equal(1.5f, restoredYt.PlaybackSpeed);
        Assert.Equal(75_000L, restoredNav.PositionMs);
        Assert.True(restoredNav.IsSmartOrderEnabled);

        // Play count increment
        int newCount = _db.RecordListenOutcome(navTrack, ListenEventType.CompletedPlay, 0.95f);
        Assert.Equal(4, newCount);
        Assert.Single(_db.PeekTelemetryOutbox());
    }

    [Fact]
    public void YouTubeQuotaEviction_DeletesOldestWatched_WhileProtectingFavoritesAndPlaylists()
    {
        var favTrack = MakeYtTrack("favVid", isFavorite: true);
        var plTrack = MakeYtTrack("playlistVid", isFavorite: false);
        var watchedOld = MakeYtTrack("watchedOld", isFavorite: false);
        var unwatchedNew = MakeYtTrack("unwatchedNew", isFavorite: false);

        _db.UpsertTracks(new[] { favTrack, plTrack, watchedOld, unwatchedNew });

        // Put plTrack into a YouTube playlist
        _db.SavePlaylist(
            new PlaylistSummary("ytpl:1", MediaSection.YouTube, "1", "Watch Later", 1, TimeSpan.Zero, false, 100),
            new[] { plTrack.Id });

        const long gb = 1_000_000_000L;
        _db.UpsertYouTubeDownload(new YouTubeDownloadRecord(favTrack.Id, "favVid", "Fav", "Ch", 600_000, "/a1", "/v1", 2 * gb, 600_000, 1f, true, 10, 10));
        _db.UpsertYouTubeDownload(new YouTubeDownloadRecord(plTrack.Id, "playlistVid", "PL", "Ch", 600_000, "/a2", "/v2", 2 * gb, 600_000, 1f, true, 20, 20));
        _db.UpsertYouTubeDownload(new YouTubeDownloadRecord(watchedOld.Id, "watchedOld", "Old", "Ch", 600_000, "/a3", "/v3", 2 * gb, 590_000, 1f, true, 30, 30));
        _db.UpsertYouTubeDownload(new YouTubeDownloadRecord(unwatchedNew.Id, "unwatchedNew", "New", "Ch", 600_000, "/a4", "/v4", 2 * gb, 10_000, 1f, false, 40, 40));

        // Total = 8 GB, Quota = 6 GB -> Need to free 2 GB -> ONLY watchedOld should be evicted!
        var candidates = _db.SelectYouTubeEvictionCandidates(maxQuotaBytes: 6 * gb);
        Assert.Single(candidates);
        Assert.Equal(watchedOld.Id, candidates[0].TrackId);
    }

    private static TrackDescriptor MakeYtTrack(string vid, bool isFavorite) => new(
        TrackDescriptor.MakeId(MediaSection.YouTube, vid),
        MediaSection.YouTube, vid, vid, "Channel", null,
        TimeSpan.FromMinutes(10), "opus", 160, 48000, null,
        isFavorite, 0, null, null, $"/yt/{vid}.opus", $"/yt/{vid}.mp4");

    public void Dispose()
    {
        _db.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_tempDbPath))
            File.Delete(_tempDbPath);
    }
}
