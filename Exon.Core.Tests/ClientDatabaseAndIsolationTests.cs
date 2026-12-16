using System;
using System.IO;
using Exon.Core.Domain;
using Exon.Core.Storage;
using Exon.Core.YouTube;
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

        var ytTrack = new TrackDescriptor(
            TrackDescriptor.MakeId(MediaSection.YouTube, "vid123"),
            MediaSection.YouTube, "vid123", "Long Podcast", "Creator", null,
            TimeSpan.FromHours(2), "opus", 160, 48000, null,
            IsFavorite: true, PlayCount: 1, ReplayGainTrackDb: null, ReplayGainPeak: null,
            LocalFilePath: "/data/yt/vid123.opus", LocalVideoFilePath: "/data/yt/vid123.mp4");

        _db.UpsertTracks(new[] { navTrack, ytTrack });

        Assert.Single(_db.GetTracks(MediaSection.Navidrome));
        Assert.Single(_db.GetTracks(MediaSection.YouTube));
        Assert.Equal("FLAC • 24/96kHz", _db.GetTracks(MediaSection.Navidrome)[0].QualityBadge);

        // Favorites ("Понравившиеся") are strictly per section
        Assert.Single(_db.GetTracks(MediaSection.Navidrome, favoritesOnly: true));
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
        Assert.Empty(_db.SelectYouTubeEvictionCandidates(6 * gb, unwatchedNew.Id, watchedOld.Id));
        Assert.Equal(unwatchedNew.Id, Assert.Single(_db.SelectYouTubeEvictionCandidates(6 * gb,
            playingTrackId: watchedOld.Id)).TrackId);
    }

    [Fact]
    public void YouTubeDownloadJobs_SurviveReopenAndLimitRetries()
    {
        int id = Assert.IsType<int>(_db.TryCreateYouTubeJob("video123", 3));
        Assert.Null(_db.TryCreateYouTubeJob("video123", 3));

        using ExonClientDatabase reopened = new(_tempDbPath);
        Assert.Equal([new PendingYouTubeDownloadJob(id, false)], reopened.GetPendingYouTubeJobs());
        Assert.Equal(new YouTubeDownloadJob(id, "video123", 3), reopened.StartYouTubeJob(id));
        Assert.Equal([new PendingYouTubeDownloadJob(id, true)], reopened.GetPendingYouTubeJobs());
        Assert.True(reopened.TryRetryYouTubeJob(id, 1));
        Assert.False(reopened.TryRetryYouTubeJob(id, 1));

        reopened.RemoveYouTubeJob(id);
        Assert.False(_db.HasYouTubeJob(id));
        Assert.NotEqual(id, _db.TryCreateYouTubeJob("video123", 1));
    }

    [Fact]
    public void PublishYouTubeDownload_ReplacesFilesAndPreservesPlaybackState()
    {
        TrackDescriptor original = MakeYtTrack("video123", isFavorite: true) with { PlayCount = 5 };
        YouTubeDownloadRecord record = new(original.Id, original.ExternalId, original.Title, original.Artist,
            600_000, original.LocalFilePath!, original.LocalVideoFilePath, 200, 12_000, 1.5f, false, 1, 2);
        _db.SaveCompletedYouTubeDownload(original, record);

        TrackDescriptor replacement = original with
        {
            LocalFilePath = "/yt/new.webm", LocalVideoFilePath = null, IsFavorite = false, PlayCount = 0
        };
        int jobId = _db.TryCreateYouTubeJob(original.ExternalId, 1)!.Value;
        Assert.True(_db.SaveCompletedYouTubeDownload(replacement, record with
        {
            AudioFilePath = replacement.LocalFilePath!, VideoFilePath = null,
            TotalBytes = 100, LastPositionMs = 0, PreferredSpeed = 1f, DownloadedAtUnix = 3
        }, jobId));
        Assert.False(_db.HasYouTubeJob(jobId));

        TrackDescriptor savedTrack = Assert.IsType<TrackDescriptor>(_db.GetTrackById(original.Id));
        YouTubeDownloadRecord savedRecord = Assert.IsType<YouTubeDownloadRecord>(_db.GetYouTubeDownload(original.Id));
        Assert.Equal(replacement.LocalFilePath, savedTrack.LocalFilePath);
        Assert.Equal(replacement.LocalFilePath, savedRecord.AudioFilePath);
        Assert.Null(savedTrack.LocalVideoFilePath);
        Assert.True(savedTrack.IsFavorite);
        Assert.Equal(5, savedTrack.PlayCount);
        Assert.Equal(12_000, savedRecord.LastPositionMs);
        Assert.Equal(1.5f, savedRecord.PreferredSpeed);
        Assert.Equal(3, savedRecord.DownloadedAtUnix);
    }

    [Fact]
    public void PublishYouTubeDownload_RollsBackTrackOnRecordConflict()
    {
        TrackDescriptor original = MakeYtTrack("video123", isFavorite: false);
        YouTubeDownloadRecord record = new(original.Id, original.ExternalId, original.Title, original.Artist,
            600_000, original.LocalFilePath!, original.LocalVideoFilePath, 200, 0, 1f, false, 1, 1);
        _db.SaveCompletedYouTubeDownload(original, record);

        TrackDescriptor other = MakeYtTrack("other", isFavorite: false);
        int jobId = _db.TryCreateYouTubeJob(other.ExternalId, 1)!.Value;
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() =>
            _db.SaveCompletedYouTubeDownload(other, record with { TrackId = other.Id }, jobId));
        Assert.True(_db.HasYouTubeJob(jobId));
        Assert.Null(_db.GetTrackById(other.Id));
        Assert.NotNull(_db.GetYouTubeDownload(original.Id));
    }

    [Fact]
    public void YouTubeCookieFormatter_ParsesMergesDetectsAuthAndWritesNetscapeFormat()
    {
        var anonymous = YouTubeCookieFormatter.ParseCookieHeaders([
            "VISITOR_INFO1_LIVE=abc123; PREF=tz=Europe.Moscow&f6=40000; SOCS=CAISEwgDEgk=="
        ]);
        Assert.Equal(3, anonymous.Count);
        Assert.Equal("tz=Europe.Moscow&f6=40000", anonymous["PREF"]);
        Assert.False(YouTubeCookieFormatter.HasAuthenticationCookies(anonymous));

        var signedIn = YouTubeCookieFormatter.ParseCookieHeaders([
            "SAPISID=sapi1/xyz; __Secure-3PSID=psid3; PREF=from_www; BAD\tKEY=skip",
            "PREF=from_mobile; __Host-GAPS=hostval; LOGIN_INFO=AFmm123"
        ]);
        Assert.Equal("from_www", signedIn["PREF"]);
        Assert.False(signedIn.ContainsKey("BAD\tKEY"));
        Assert.True(YouTubeCookieFormatter.HasAuthenticationCookies(signedIn));

        string netscape = YouTubeCookieFormatter.FormatNetscapeFile(
            YouTubeCookieFormatter.ToNetCookies([("m.youtube.com", "SAPISID=sapi1/xyz; __Host-GAPS=hostval")]),
            new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero));
        Assert.StartsWith("# Netscape HTTP Cookie File\n", netscape);
        Assert.Contains(".youtube.com\tTRUE\t/\tTRUE\t", netscape);
        Assert.Contains("\tSAPISID\tsapi1/xyz\n", netscape);
        Assert.Contains("m.youtube.com\tFALSE\t/\tTRUE\t", netscape);
        Assert.Contains("\t__Host-GAPS\thostval\n", netscape);

        string? auth = YouTubeCookieFormatter.BuildYoutubeAuthorizationHeader(
            new Dictionary<string, string>
            {
                ["SAPISID"] = "sapi1/xyz",
                ["__Secure-1PAPISID"] = "sapi1p/abc",
                ["__Secure-3PAPISID"] = "sapi3p/def"
            },
            "https://www.youtube.com",
            DateTimeOffset.FromUnixTimeSeconds(1700000000));
        Assert.NotNull(auth);
        Assert.Contains("SAPISIDHASH 1700000000_", auth);
        Assert.Contains("SAPISID1PHASH 1700000000_", auth);
        Assert.Contains("SAPISID3PHASH 1700000000_", auth);
        Assert.DoesNotMatch("[A-F]", auth.Replace("SAPISIDHASH", "").Replace("SAPISID1PHASH", "").Replace("SAPISID3PHASH", ""));

        string? authFallback = YouTubeCookieFormatter.BuildYoutubeAuthorizationHeader(
            new Dictionary<string, string> { ["__Secure-3PAPISID"] = "sapi3p/only" },
            "https://www.youtube.com",
            DateTimeOffset.FromUnixTimeSeconds(1700000000));
        Assert.NotNull(authFallback);
        Assert.Contains("SAPISIDHASH 1700000000_", authFallback);
        Assert.Contains("SAPISID3PHASH 1700000000_", authFallback);
    }

    [Fact]
    public void YouTubeCookieFormatter_ExtractsClientNameAndParsesPlayability()
    {
        byte[] req = System.Text.Encoding.UTF8.GetBytes("""
            {"videoId":"oXAoxiYvquM","context":{"client":{"clientName":"ANDROID","clientVersion":"21.26.364"}}}
            """);
        string? client = YouTubeCookieFormatter.ExtractInnertubeClientName(req);
        Assert.Equal("ANDROID", client);
        Assert.True(YouTubeCookieFormatter.IsNativeNonWebClient(client));
        Assert.True(YouTubeCookieFormatter.IsNativeNonWebClient("VISIONOS"));
        Assert.False(YouTubeCookieFormatter.IsNativeNonWebClient("TVHTML5_SIMPLY_EMBEDDED_PLAYER"));
        Assert.False(YouTubeCookieFormatter.IsNativeNonWebClient(null));

        byte[] okJson = System.Text.Encoding.UTF8.GetBytes("""
            {"playabilityStatus":{"status":"OK"},"videoDetails":{"videoId":"oXAoxiYvquM"},"streamingData":{"formats":[]}}
            """);
        YouTubePlayerPlayability ok = YouTubeCookieFormatter.ParsePlayerPlayability(okJson);
        Assert.True(ok.IsOk);
        Assert.True(ok.IsAvailable);
        Assert.True(ok.HasStreamingData);

        byte[] loginReqJson = System.Text.Encoding.UTF8.GetBytes("""
            {"playabilityStatus":{"status":"LOGIN_REQUIRED","reason":"Sign in to confirm you're not a bot"}}
            """);
        YouTubePlayerPlayability loginReq = YouTubeCookieFormatter.ParsePlayerPlayability(loginReqJson);
        Assert.False(loginReq.IsOk);
        Assert.False(loginReq.IsAvailable);
        Assert.Equal("LOGIN_REQUIRED", loginReq.Status);
        Assert.Contains("not a bot", loginReq.Reason);

        byte[] unplayableWithDetails = System.Text.Encoding.UTF8.GetBytes("""
            {"playabilityStatus":{"status":"UNPLAYABLE","messages":["Video unavailable on this client"]},"videoDetails":{"videoId":"oXAoxiYvquM"}}
            """);
        YouTubePlayerPlayability unplayable = YouTubeCookieFormatter.ParsePlayerPlayability(unplayableWithDetails);
        Assert.False(unplayable.IsOk);
        Assert.True(unplayable.IsAvailable);
        Assert.Equal("Video unavailable on this client", unplayable.Reason);
    }

    [Fact]
    public void FavoriteOutbox_PreservesLatestValueUntilAcknowledgedAndLimitsRetries()
    {
        TrackDescriptor track = MakeYtTrack("n", false) with { Id = "nav:n", Section = MediaSection.Navidrome };
        _db.UpsertTracks([track]);
        _db.SetTrackFavorite(track.Id, true);
        long oldId = Assert.Single(_db.GetPendingSyncActions()).Id;
        _db.SetTrackFavorite(track.Id, false);
        _db.CompletePendingSyncAction(oldId);
        PendingSyncAction latest = Assert.Single(_db.GetPendingSyncActions());
        Assert.Equal("0", latest.PayloadJson);
        Assert.Equal(latest.Id, _db.GetPendingFavoriteId(track.ExternalId));

        _db.UpsertTracks([track with { IsFavorite = true }]);
        Assert.False(_db.GetTrackById(track.Id)!.IsFavorite);
        for (int i = 1; i < 5; i++)
        {
            _db.RetryPendingSyncAction(latest.Id);
            Assert.Equal(i, Assert.Single(_db.GetPendingSyncActions()).RetryCount);
        }
        _db.RetryPendingSyncAction(latest.Id);
        Assert.Empty(_db.GetPendingSyncActions());
        _db.UpsertTracks([track with { IsFavorite = true }]);
        Assert.True(_db.GetTrackById(track.Id)!.IsFavorite);
    }

    [Fact]
    public void OfflinePlaylistDeletion_RemovesOnlyItsPendingOperations()
    {
        PlaylistSummary playlist = new("navpl:offline-1", MediaSection.Navidrome, "offline-1", "Mix",
            0, TimeSpan.Zero, false, 1);
        _db.SavePlaylist(playlist);
        _db.EnqueuePendingSyncAction(PendingActionType.CreatePlaylist, playlist.Id);
        _db.EnqueuePendingSyncAction(PendingActionType.UpdatePlaylist, playlist.ExternalId);
        _db.EnqueuePendingSyncAction(PendingActionType.ScrobblePlay, playlist.ExternalId);
        _db.DeletePlaylist(playlist.Id);
        Assert.Equal(PendingActionType.ScrobblePlay, Assert.Single(_db.GetPendingSyncActions()).ActionType);
    }

    [Fact]
    public void SearchTreatsLikeWildcardsLiterallyAndSortsByInsertionTime()
    {
        _db.UpsertTracks([MakeYtTrack("abc", false), MakeYtTrack("a!%_b", false)]);
        foreach (string query in new[] { "%", "_", "!", "!%_" })
        {
            Assert.Equal("a!%_b", Assert.Single(_db.GetTracks(MediaSection.YouTube, searchQuery: query)).ExternalId);
        }
        _db.UpsertTracks([MakeYtTrack("abc", true)]);
        Assert.Equal("a!%_b", _db.GetTracks(MediaSection.YouTube, newestFirst: true)[0].ExternalId);
    }

    [Fact]
    public async Task ParallelReadersAndWritersKeepLocalAndServerAffinityIndependentAsync()
    {
        TrackDescriptor track = MakeYtTrack("n", false) with { Id = "nav:n", Section = MediaSection.Navidrome };
        _db.UpsertTracks([track]);
        await Parallel.ForEachAsync(Enumerable.Range(0, 40), new ParallelOptions { MaxDegreeOfParallelism = 4 },
            (index, token) =>
            {
                _db.RecordListenOutcome(track, ListenEventType.CompletedPlay, 1f);
                Assert.NotNull(_db.GetTrackById(track.Id));
                return ValueTask.CompletedTask;
            });
        UserTrackAffinity older = new(track.Id, 10, 5, 0.1f, 10);
        _db.MergeServerAffinities([older]);
        _db.MergeServerAffinities([older]);
        UserTrackAffinity merged = _db.GetAllAffinities()[track.Id];
        Assert.Equal(40, merged.CompletedPlays);
        Assert.Equal(5, merged.EarlySkips);
        Assert.Equal(1f, merged.EmaCompletionRatio);
        Assert.Equal(40, _db.PeekTelemetryOutbox().Count);
    }

    [Fact]
    public void FailedYouTubeJobs_ArePreservedAcrossReopen_DoNotBlockQueue_AndCanBeRetried()
    {
        int firstId = Assert.IsType<int>(_db.TryCreateYouTubeJob("failVid0001", 3, "Important Video"));
        int secondId = Assert.IsType<int>(_db.TryCreateYouTubeJob("nextVid0002", 2, "Second Video"));
        int pausedId = Assert.IsType<int>(_db.TryCreateYouTubeJob("pausVid0003", 1, "Paused Video"));
        Assert.True(_db.SetYouTubeJobPaused(pausedId, true));

        Assert.NotNull(_db.StartYouTubeJob(firstId));
        Assert.True(_db.TryRetryYouTubeJob(firstId, 2));
        Assert.True(_db.MarkYouTubeJobFailed(firstId, "Обрыв сети."));

        // Failed job must not block the pending queue or auto-start on restart.
        using ExonClientDatabase reopened = new(_tempDbPath);
        Assert.Equal([new PendingYouTubeDownloadJob(secondId, false)], reopened.GetPendingYouTubeJobs());
        Assert.Null(reopened.StartYouTubeJob(firstId));
        Assert.False(reopened.HasYouTubeJob(firstId, includePaused: false, includeFailed: false));
        Assert.True(reopened.HasYouTubeJob(firstId, includePaused: true, includeFailed: true));

        // Detailed list keeps the failed video with title and error message, ordered after active/pending/paused jobs.
        IReadOnlyList<YouTubeDownloadJobDetail> detailed = reopened.GetDetailedPendingYouTubeJobs();
        Assert.Equal(3, detailed.Count);
        YouTubeDownloadJobDetail failed = detailed[^1];
        Assert.Equal(firstId, failed.Id);
        Assert.Equal("failVid0001", failed.VideoId);
        Assert.Equal("Important Video", failed.Title);
        Assert.Equal(3, failed.Quality);
        Assert.True(failed.IsFailed);
        Assert.Equal("Обрыв сети.", failed.ErrorMessage);

        // Background handoff (updateQuality: false) must not overwrite a failed higher-quality job.
        Assert.Null(reopened.TryCreateYouTubeJob("failVid0001", 1, null, updateQuality: false));
        Assert.Equal(3, reopened.GetYouTubeJobDetail(firstId)!.Quality);

        // Retrying with a new quality clears failure state and resets retries.
        Assert.True(reopened.RetryYouTubeJob(firstId, 2));
        YouTubeDownloadJobDetail retried = Assert.IsType<YouTubeDownloadJobDetail>(reopened.GetYouTubeJobDetail(firstId));
        Assert.False(retried.IsFailed);
        Assert.Null(retried.ErrorMessage);
        Assert.Equal(0, retried.NetworkRetries);
        Assert.Equal(2, retried.Quality);
        Assert.Equal("Important Video", retried.Title);

        // Mark both first and second failed, then bulk retry without unpausing pausedId.
        Assert.True(reopened.MarkYouTubeJobFailed(firstId, "Err 1"));
        Assert.True(reopened.MarkYouTubeJobFailed(secondId, "Err 2"));
        Assert.Equal(2, reopened.RetryAllFailedYouTubeJobs());
        Assert.Equal(2, reopened.GetPendingYouTubeJobs().Count);
        Assert.True(reopened.GetYouTubeJobDetail(pausedId)!.IsPaused);

        // Explicit re-enqueue revives a failed job and preserves its existing title when new title is null.
        Assert.True(reopened.MarkYouTubeJobFailed(firstId, "Err 3"));
        Assert.Equal(firstId, reopened.TryCreateYouTubeJob("failVid0001", 3, null, updateQuality: true));
        YouTubeDownloadJobDetail revived = Assert.IsType<YouTubeDownloadJobDetail>(reopened.GetYouTubeJobDetail(firstId));
        Assert.False(revived.IsFailed);
        Assert.Null(revived.ErrorMessage);
        Assert.Equal(3, revived.Quality);
        Assert.Equal("Important Video", revived.Title);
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
