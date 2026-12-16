using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Exon.Core.Companion;
using Exon.Core.Domain;
using Microsoft.Data.Sqlite;

namespace Exon.Core.Storage;

[JsonSerializable(typeof(List<string>))]
internal partial class StorageJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Local SQLite storage engine for Exon.Android (WAL mode, low-flash-wear batched transactions).
/// Enforces strict separation between Navidrome and YouTube sections.
/// </summary>
public sealed partial class ExonClientDatabase : IDisposable
{
    private readonly string _connectionString;

    public ExonClientDatabase(string databaseFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseFilePath);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databaseFilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            ForeignKeys = true
        }.ToString();

        InitializeSchema();
    }

    private SqliteConnection OpenConnection()
    {
        SqliteConnection conn = new(_connectionString);
        conn.Open();
        using SqliteCommand command = conn.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout = 5000;";
        command.ExecuteNonQuery();
        return conn;
    }

    private void InitializeSchema()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA foreign_keys = ON;

            CREATE TABLE IF NOT EXISTS app_kv (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS tracks (
                id TEXT PRIMARY KEY,
                section INTEGER NOT NULL,
                external_id TEXT NOT NULL,
                title TEXT NOT NULL,
                artist TEXT NOT NULL,
                album TEXT,
                duration_ms INTEGER NOT NULL,
                codec TEXT,
                bitrate_kbps INTEGER,
                sample_rate_hz INTEGER,
                bit_depth INTEGER,
                is_favorite INTEGER NOT NULL DEFAULT 0,
                play_count INTEGER NOT NULL DEFAULT 0,
                rg_track_db REAL,
                rg_peak REAL,
                local_file_path TEXT,
                local_video_path TEXT,
                cover_art TEXT,
                file_size_bytes INTEGER NOT NULL DEFAULT 0,
                updated_unix INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_tracks_section ON tracks(section);
            CREATE INDEX IF NOT EXISTS idx_tracks_section_fav ON tracks(section, is_favorite);

            CREATE TABLE IF NOT EXISTS track_profiles (
                track_id TEXT PRIMARY KEY,
                match_fingerprint TEXT,
                profile_blob BLOB NOT NULL,
                version INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS playlists (
                id TEXT PRIMARY KEY,
                section INTEGER NOT NULL,
                external_id TEXT NOT NULL,
                name TEXT NOT NULL,
                is_offline_pinned INTEGER NOT NULL DEFAULT 0,
                updated_unix INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_playlists_section ON playlists(section);

            CREATE TABLE IF NOT EXISTS playlist_tracks (
                playlist_id TEXT NOT NULL,
                position INTEGER NOT NULL,
                track_id TEXT NOT NULL,
                PRIMARY KEY (playlist_id, position),
                FOREIGN KEY (playlist_id) REFERENCES playlists(id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS section_playback_state (
                section INTEGER PRIMARY KEY,
                queue_json TEXT NOT NULL,
                current_index INTEGER NOT NULL,
                current_track_id TEXT,
                position_ms INTEGER NOT NULL,
                playback_speed REAL NOT NULL,
                is_smart_order INTEGER NOT NULL,
                repeat_mode INTEGER NOT NULL,
                updated_unix INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS user_affinity (
                track_id TEXT PRIMARY KEY,
                completed_plays INTEGER NOT NULL DEFAULT 0,
                early_skips INTEGER NOT NULL DEFAULT 0,
                ema_completion REAL NOT NULL DEFAULT 0.5,
                last_played_unix INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS pending_sync_actions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                action_type INTEGER NOT NULL,
                target_id TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                created_unix INTEGER NOT NULL,
                retry_count INTEGER NOT NULL DEFAULT 0
            );

            CREATE INDEX IF NOT EXISTS idx_sync_target ON pending_sync_actions(action_type, target_id);
            CREATE TABLE IF NOT EXISTS telemetry_outbox (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                subsonic_id TEXT NOT NULL,
                event_type INTEGER NOT NULL,
                listened_ratio REAL NOT NULL,
                created_unix INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS youtube_downloads (
                track_id TEXT PRIMARY KEY,
                video_id TEXT NOT NULL UNIQUE,
                title TEXT NOT NULL,
                author TEXT NOT NULL,
                duration_ms INTEGER NOT NULL,
                audio_path TEXT NOT NULL,
                video_path TEXT,
                total_bytes INTEGER NOT NULL,
                last_position_ms INTEGER NOT NULL DEFAULT 0,
                preferred_speed REAL NOT NULL DEFAULT 1.0,
                is_fully_watched INTEGER NOT NULL DEFAULT 0,
                downloaded_unix INTEGER NOT NULL,
                last_watched_unix INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS youtube_download_jobs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                video_id TEXT NOT NULL UNIQUE,
                quality INTEGER NOT NULL,
                started INTEGER NOT NULL DEFAULT 0,
                network_retries INTEGER NOT NULL DEFAULT 0,
                title TEXT,
                paused INTEGER NOT NULL DEFAULT 0,
                failed INTEGER NOT NULL DEFAULT 0,
                error_message TEXT
            );
            """;
        cmd.ExecuteNonQuery();
        MigrateYouTubeJobs(conn);
    }

    public string? GetSetting(string key)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM app_kv WHERE key = $key;";
        cmd.Parameters.AddWithValue("$key", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SetSetting(string key, string value)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO app_kv (key, value) VALUES ($key, $val)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$val", value);
        cmd.ExecuteNonQuery();
    }

    public long GetLatestCompanionProfileVersion()
    {
        var raw = GetSetting("companion_profile_version");
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : 0L;
    }

    public void UpsertTracks(IReadOnlyList<TrackDescriptor> tracks, bool preserveLocalPaths = true, bool preserveEngagement = false)
    {
        if (tracks.Count == 0)
            return;

        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();
        UpsertTracks(conn, tx, tracks, preserveLocalPaths, preserveEngagement);
        tx.Commit();
    }

    private static void UpsertTracks(
        SqliteConnection conn, SqliteTransaction tx, IReadOnlyList<TrackDescriptor> tracks,
        bool preserveLocalPaths, bool preserveEngagement = false)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;

        string localConflictSql = preserveLocalPaths
            ? """
              local_file_path = COALESCE(excluded.local_file_path, tracks.local_file_path),
              local_video_path = COALESCE(excluded.local_video_path, tracks.local_video_path),
              play_count = MAX(tracks.play_count, excluded.play_count)
              """
            : """
              local_file_path = excluded.local_file_path,
              local_video_path = excluded.local_video_path,
              """;
        if (!preserveLocalPaths)
        {
            localConflictSql += " play_count = MAX(tracks.play_count, excluded.play_count)";
        }

        cmd.CommandText = $"""
            INSERT INTO tracks (
                id, section, external_id, title, artist, album, duration_ms,
                codec, bitrate_kbps, sample_rate_hz, bit_depth,
                is_favorite, play_count, rg_track_db, rg_peak,
                local_file_path, local_video_path, cover_art, file_size_bytes, updated_unix
            ) VALUES (
                $id, $sec, $ext, $title, $artist, $album, $dur,
                $codec, $br, $sr, $bd,
                $fav, $plays, $rgdb, $rgpeak,
                $lpath, $vpath, $art, $size, $upd
            )
            ON CONFLICT(id) DO UPDATE SET
                title = excluded.title,
                artist = excluded.artist,
                album = excluded.album,
                duration_ms = excluded.duration_ms,
                codec = excluded.codec,
                bitrate_kbps = excluded.bitrate_kbps,
                sample_rate_hz = excluded.sample_rate_hz,
                bit_depth = excluded.bit_depth,
                is_favorite = CASE WHEN excluded.section = {(int)MediaSection.Navidrome}
                    AND EXISTS (SELECT 1 FROM pending_sync_actions
                        WHERE action_type = {(int)PendingActionType.SetFavorite} AND target_id = excluded.external_id)
                    THEN tracks.is_favorite
                    ELSE {(preserveEngagement ? "tracks.is_favorite" : "excluded.is_favorite")} END,
                rg_track_db = COALESCE(excluded.rg_track_db, tracks.rg_track_db),
                rg_peak = COALESCE(excluded.rg_peak, tracks.rg_peak),
                cover_art = COALESCE(excluded.cover_art, tracks.cover_art),
                file_size_bytes = CASE WHEN excluded.file_size_bytes > 0 THEN excluded.file_size_bytes ELSE tracks.file_size_bytes END,
                updated_unix = excluded.updated_unix,
                {localConflictSql};
            """;

        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        var pSec = cmd.Parameters.Add("$sec", SqliteType.Integer);
        var pExt = cmd.Parameters.Add("$ext", SqliteType.Text);
        var pTitle = cmd.Parameters.Add("$title", SqliteType.Text);
        var pArtist = cmd.Parameters.Add("$artist", SqliteType.Text);
        var pAlbum = cmd.Parameters.Add("$album", SqliteType.Text);
        var pDur = cmd.Parameters.Add("$dur", SqliteType.Integer);
        var pCodec = cmd.Parameters.Add("$codec", SqliteType.Text);
        var pBr = cmd.Parameters.Add("$br", SqliteType.Integer);
        var pSr = cmd.Parameters.Add("$sr", SqliteType.Integer);
        var pBd = cmd.Parameters.Add("$bd", SqliteType.Integer);
        var pFav = cmd.Parameters.Add("$fav", SqliteType.Integer);
        var pPlays = cmd.Parameters.Add("$plays", SqliteType.Integer);
        var pRgDb = cmd.Parameters.Add("$rgdb", SqliteType.Real);
        var pRgPeak = cmd.Parameters.Add("$rgpeak", SqliteType.Real);
        var pLPath = cmd.Parameters.Add("$lpath", SqliteType.Text);
        var pVPath = cmd.Parameters.Add("$vpath", SqliteType.Text);
        var pArt = cmd.Parameters.Add("$art", SqliteType.Text);
        var pSize = cmd.Parameters.Add("$size", SqliteType.Integer);
        var pUpd = cmd.Parameters.Add("$upd", SqliteType.Integer);

        foreach (TrackDescriptor t in tracks)
        {
            pId.Value = t.Id;
            pSec.Value = (int)t.Section;
            pExt.Value = t.ExternalId;
            pTitle.Value = t.Title;
            pArtist.Value = t.Artist;
            pAlbum.Value = (object?)t.Album ?? DBNull.Value;
            pDur.Value = (long)t.Duration.TotalMilliseconds;
            pCodec.Value = (object?)t.Codec ?? DBNull.Value;
            pBr.Value = (object?)t.BitrateKbps ?? DBNull.Value;
            pSr.Value = (object?)t.SampleRateHz ?? DBNull.Value;
            pBd.Value = (object?)t.BitDepth ?? DBNull.Value;
            pFav.Value = t.IsFavorite ? 1 : 0;
            pPlays.Value = t.PlayCount;
            pRgDb.Value = (object?)t.ReplayGainTrackDb ?? DBNull.Value;
            pRgPeak.Value = (object?)t.ReplayGainPeak ?? DBNull.Value;
            pLPath.Value = (object?)t.LocalFilePath ?? DBNull.Value;
            pVPath.Value = (object?)t.LocalVideoFilePath ?? DBNull.Value;
            pArt.Value = (object?)t.CoverArtIdOrUrl ?? DBNull.Value;
            pSize.Value = t.FileSizeBytes;
            pUpd.Value = t.UpdatedAtUnix > 0 ? t.UpdatedAtUnix : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            cmd.ExecuteNonQuery();
        }
    }

    public List<TrackDescriptor> GetTracks(MediaSection section, bool favoritesOnly = false, string? searchQuery = null,
        bool newestFirst = false, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();

        string favFilter = favoritesOnly ? "AND is_favorite = 1" : string.Empty;
        string searchFilter = !string.IsNullOrWhiteSpace(searchQuery)
            ? "AND (title LIKE $q ESCAPE '!' OR artist LIKE $q ESCAPE '!' OR album LIKE $q ESCAPE '!')"
            : string.Empty;

        cmd.CommandText = $"""
            SELECT id, section, external_id, title, artist, album, duration_ms,
                   codec, bitrate_kbps, sample_rate_hz, bit_depth,
                   is_favorite, play_count, rg_track_db, rg_peak,
                   local_file_path, local_video_path, cover_art, file_size_bytes, updated_unix
            FROM tracks
            WHERE section = $sec {favFilter} {searchFilter}
            ORDER BY {(newestFirst ? "rowid DESC" : "title COLLATE NOCASE ASC")};
            """;
        cmd.Parameters.AddWithValue("$sec", (int)section);
        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            string literal = searchQuery.Trim().Replace("!", "!!").Replace("%", "!%").Replace("_", "!_");
            cmd.Parameters.AddWithValue("$q", $"%{literal}%");
        }

        var list = new List<TrackDescriptor>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            list.Add(ReadTrack(reader));
        }
        return list;
    }

    public TrackDescriptor? GetTrackById(string trackId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, section, external_id, title, artist, album, duration_ms,
                   codec, bitrate_kbps, sample_rate_hz, bit_depth,
                   is_favorite, play_count, rg_track_db, rg_peak,
                   local_file_path, local_video_path, cover_art, file_size_bytes, updated_unix
            FROM tracks WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", trackId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadTrack(reader) : null;
    }

    /// <summary>
    /// Updates the separate "Понравившиеся" state for a track within its section.
    /// </summary>
    public void SetTrackFavorite(string trackId, bool isFavorite)
    {
        using SqliteConnection conn = OpenConnection();
        using SqliteTransaction tx = conn.BeginTransaction();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE tracks SET is_favorite = $fav, updated_unix = $now WHERE id = $id;
            DELETE FROM pending_sync_actions WHERE action_type = $type AND target_id =
                (SELECT external_id FROM tracks WHERE id = $id AND section = $section);
            INSERT INTO pending_sync_actions(action_type, target_id, payload_json, created_unix)
                SELECT $type, external_id, CAST($fav AS TEXT), $now FROM tracks WHERE id = $id AND section = $section;
            """;
        cmd.Parameters.AddWithValue("$section", (int)MediaSection.Navidrome);
        cmd.Parameters.AddWithValue("$type", (int)PendingActionType.SetFavorite);
        cmd.Parameters.AddWithValue("$fav", isFavorite ? 1 : 0);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$id", trackId);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public void SetTrackLocalPath(string trackId, string? localAudioPath, string? localVideoPath = null)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE tracks
            SET local_file_path = $lpath,
                local_video_path = $vpath,
                updated_unix = $now
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$lpath", (object?)localAudioPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$vpath", (object?)localVideoPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$id", trackId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Records play or early skip, updating play_count, local affinity, and telemetry outbox atomically.
    /// </summary>
    public int RecordListenOutcome(TrackDescriptor track, ListenEventType eventType, float listenedRatio)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        int updatedPlayCount = track.PlayCount;
        if (eventType == ListenEventType.CompletedPlay)
        {
            using var incCmd = conn.CreateCommand();
            incCmd.Transaction = tx;
            incCmd.CommandText = """
                UPDATE tracks SET play_count = play_count + 1, updated_unix = $now WHERE id = $id;
                SELECT play_count FROM tracks WHERE id = $id;
                """;
            incCmd.Parameters.AddWithValue("$now", now);
            incCmd.Parameters.AddWithValue("$id", track.Id);
            var scalar = incCmd.ExecuteScalar();
            if (scalar is long cnt)
                updatedPlayCount = (int)cnt;
        }

        if (eventType is ListenEventType.CompletedPlay or ListenEventType.EarlySkip)
        {
            using var affCmd = conn.CreateCommand();
            affCmd.Transaction = tx;
            affCmd.CommandText = """
                INSERT INTO user_affinity (track_id, completed_plays, early_skips, ema_completion, last_played_unix)
                VALUES ($id, $comp, $skip, $ratio, $now)
                ON CONFLICT(track_id) DO UPDATE SET
                    completed_plays = user_affinity.completed_plays + excluded.completed_plays,
                    early_skips = user_affinity.early_skips + excluded.early_skips,
                    ema_completion = (0.75 * user_affinity.ema_completion) + (0.25 * excluded.ema_completion),
                    last_played_unix = excluded.last_played_unix;
                """;
            affCmd.Parameters.AddWithValue("$id", track.Id);
            affCmd.Parameters.AddWithValue("$comp", eventType == ListenEventType.CompletedPlay ? 1 : 0);
            affCmd.Parameters.AddWithValue("$skip", eventType == ListenEventType.EarlySkip ? 1 : 0);
            affCmd.Parameters.AddWithValue("$ratio", Math.Clamp(listenedRatio, 0f, 1f));
            affCmd.Parameters.AddWithValue("$now", now);
            affCmd.ExecuteNonQuery();

            if (track.Section == MediaSection.Navidrome)
            {
                using var outboxCmd = conn.CreateCommand();
                outboxCmd.Transaction = tx;
                outboxCmd.CommandText = """
                    INSERT INTO telemetry_outbox (subsonic_id, event_type, listened_ratio, created_unix)
                    VALUES ($subId, $ev, $ratio, $now);
                    """;
                outboxCmd.Parameters.AddWithValue("$subId", track.ExternalId);
                outboxCmd.Parameters.AddWithValue("$ev", (int)eventType);
                outboxCmd.Parameters.AddWithValue("$ratio", Math.Clamp(listenedRatio, 0f, 1f));
                outboxCmd.Parameters.AddWithValue("$now", now);
                outboxCmd.ExecuteNonQuery();
            }
        }

        tx.Commit();
        return updatedPlayCount;
    }

    public void MergeServerAffinities(IReadOnlyList<UserTrackAffinity> affinities)
    {
        using SqliteConnection conn = OpenConnection();
        using SqliteTransaction tx = conn.BeginTransaction();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO user_affinity (track_id, completed_plays, early_skips, ema_completion, last_played_unix)
            VALUES ($id, $plays, $skips, $ratio, $time)
            ON CONFLICT(track_id) DO UPDATE SET
                completed_plays = MAX(user_affinity.completed_plays, excluded.completed_plays),
                early_skips = MAX(user_affinity.early_skips, excluded.early_skips),
                ema_completion = CASE WHEN excluded.last_played_unix >= user_affinity.last_played_unix
                    THEN excluded.ema_completion ELSE user_affinity.ema_completion END,
                last_played_unix = MAX(user_affinity.last_played_unix, excluded.last_played_unix);
            """;
        SqliteParameter id = cmd.Parameters.Add("$id", SqliteType.Text);
        SqliteParameter plays = cmd.Parameters.Add("$plays", SqliteType.Integer);
        SqliteParameter skips = cmd.Parameters.Add("$skips", SqliteType.Integer);
        SqliteParameter ratio = cmd.Parameters.Add("$ratio", SqliteType.Real);
        SqliteParameter time = cmd.Parameters.Add("$time", SqliteType.Integer);
        foreach (UserTrackAffinity affinity in affinities)
        {
            if (!affinity.TrackId.StartsWith("nav:", StringComparison.Ordinal))
            {
                continue;
            }

            id.Value = affinity.TrackId;
            plays.Value = affinity.CompletedPlays;
            skips.Value = affinity.EarlySkips;
            ratio.Value = affinity.EmaCompletionRatio;
            time.Value = affinity.LastPlayedUnix;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public Dictionary<string, UserTrackAffinity> GetAllAffinities()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT track_id, completed_plays, early_skips, ema_completion, last_played_unix FROM user_affinity;";

        var dict = new Dictionary<string, UserTrackAffinity>(StringComparer.Ordinal);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string id = r.GetString(0);
            dict[id] = new UserTrackAffinity(
                id,
                r.GetInt32(1),
                r.GetInt32(2),
                r.GetFloat(3),
                r.GetInt64(4));
        }
        return dict;
    }

    public void UpsertTrackProfiles(
        IReadOnlyList<(string TrackId, string? MatchFingerprint, long Version, TrackAudioProfile Profile)> items,
        long? newCompanionVersion = null)
    {
        if (items.Count == 0 && newCompanionVersion is null)
            return;

        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        if (items.Count > 0)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO track_profiles (track_id, match_fingerprint, profile_blob, version)
                VALUES ($id, $fp, $blob, $ver)
                ON CONFLICT(track_id) DO UPDATE SET
                    match_fingerprint = COALESCE(excluded.match_fingerprint, track_profiles.match_fingerprint),
                    profile_blob = excluded.profile_blob,
                    version = excluded.version
                WHERE excluded.version >= track_profiles.version;

                UPDATE tracks
                SET rg_track_db = COALESCE(tracks.rg_track_db, $rgdb),
                    rg_peak = COALESCE(tracks.rg_peak, $rgpeak)
                WHERE id = $id;
                """;

            var pId = cmd.Parameters.Add("$id", SqliteType.Text);
            var pFp = cmd.Parameters.Add("$fp", SqliteType.Text);
            var pBlob = cmd.Parameters.Add("$blob", SqliteType.Blob);
            var pVer = cmd.Parameters.Add("$ver", SqliteType.Integer);
            var pRgDb = cmd.Parameters.Add("$rgdb", SqliteType.Real);
            var pRgPeak = cmd.Parameters.Add("$rgpeak", SqliteType.Real);

            foreach (var item in items)
            {
                pId.Value = item.TrackId;
                pFp.Value = (object?)item.MatchFingerprint ?? DBNull.Value;
                pBlob.Value = item.Profile.ToBytes();
                pVer.Value = item.Version;
                pRgDb.Value = item.Profile.ReplayGainDb != 0f ? item.Profile.ReplayGainDb : DBNull.Value;
                pRgPeak.Value = item.Profile.ReplayGainPeak > 0f ? item.Profile.ReplayGainPeak : DBNull.Value;
                cmd.ExecuteNonQuery();
            }
        }

        if (newCompanionVersion is not null)
        {
            using var kvCmd = conn.CreateCommand();
            kvCmd.Transaction = tx;
            kvCmd.CommandText = """
                INSERT INTO app_kv (key, value) VALUES ('companion_profile_version', $v)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """;
            kvCmd.Parameters.AddWithValue("$v", newCompanionVersion.Value.ToString(CultureInfo.InvariantCulture));
            kvCmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public TrackAudioProfile? GetTrackProfile(string trackId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT profile_blob FROM track_profiles WHERE track_id = $id;";
        cmd.Parameters.AddWithValue("$id", trackId);
        if (cmd.ExecuteScalar() is byte[] bytes && bytes.Length >= TrackAudioProfile.BinaryPayloadBytes)
            return TrackAudioProfile.FromBytes(bytes);
        return null;
    }

    public Dictionary<string, TrackAudioProfile> GetProfilesForSection(MediaSection section)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT tp.track_id, tp.profile_blob
            FROM track_profiles tp
            INNER JOIN tracks t ON t.id = tp.track_id
            WHERE t.section = $sec;
            """;
        cmd.Parameters.AddWithValue("$sec", (int)section);

        var dict = new Dictionary<string, TrackAudioProfile>(StringComparer.Ordinal);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string id = r.GetString(0);
            byte[] blob = (byte[])r[1];
            if (blob.Length >= TrackAudioProfile.BinaryPayloadBytes)
                dict[id] = TrackAudioProfile.FromBytes(blob);
        }
        return dict;
    }

    /// <summary>
    /// Creates or updates a playlist strictly bound to a single MediaSection.
    /// Rejects cross-section tracks so Navidrome and YouTube remain isolated.
    /// </summary>
    public void SavePlaylist(PlaylistSummary playlist, IReadOnlyList<string>? orderedTrackIds = null)
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        if (orderedTrackIds is { Count: > 0 })
        {
            using var verifyCmd = conn.CreateCommand();
            verifyCmd.Transaction = tx;
            verifyCmd.CommandText = "SELECT section FROM tracks WHERE id = $tid;";
            var pTid = verifyCmd.Parameters.Add("$tid", SqliteType.Text);

            foreach (var tid in orderedTrackIds)
            {
                pTid.Value = tid;
                if (verifyCmd.ExecuteScalar() is long trackSec && trackSec != (int)playlist.Section)
                {
                    throw new InvalidOperationException(
                        $"Cross-section playlist contamination blocked: cannot add {(MediaSection)trackSec} track '{tid}' to {playlist.Section} playlist.");
                }
            }
        }

        using (var plCmd = conn.CreateCommand())
        {
            plCmd.Transaction = tx;
            plCmd.CommandText = """
                INSERT INTO playlists (id, section, external_id, name, is_offline_pinned, updated_unix)
                VALUES ($id, $sec, $ext, $name, $pin, $upd)
                ON CONFLICT(id) DO UPDATE SET
                    name = excluded.name,
                    is_offline_pinned = excluded.is_offline_pinned,
                    updated_unix = excluded.updated_unix;
                """;
            plCmd.Parameters.AddWithValue("$id", playlist.Id);
            plCmd.Parameters.AddWithValue("$sec", (int)playlist.Section);
            plCmd.Parameters.AddWithValue("$ext", playlist.ExternalId);
            plCmd.Parameters.AddWithValue("$name", playlist.Name);
            plCmd.Parameters.AddWithValue("$pin", playlist.IsOfflinePinned ? 1 : 0);
            plCmd.Parameters.AddWithValue("$upd", playlist.UpdatedAtUnix > 0 ? playlist.UpdatedAtUnix : DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            plCmd.ExecuteNonQuery();
        }

        if (orderedTrackIds is not null)
        {
            using (var delCmd = conn.CreateCommand())
            {
                delCmd.Transaction = tx;
                delCmd.CommandText = "DELETE FROM playlist_tracks WHERE playlist_id = $pid;";
                delCmd.Parameters.AddWithValue("$pid", playlist.Id);
                delCmd.ExecuteNonQuery();
            }

            using var insCmd = conn.CreateCommand();
            insCmd.Transaction = tx;
            insCmd.CommandText = "INSERT INTO playlist_tracks (playlist_id, position, track_id) VALUES ($pid, $pos, $tid);";
            var pPid = insCmd.Parameters.Add("$pid", SqliteType.Text);
            var pPos = insCmd.Parameters.Add("$pos", SqliteType.Integer);
            var pTid = insCmd.Parameters.Add("$tid", SqliteType.Text);
            pPid.Value = playlist.Id;

            for (int i = 0; i < orderedTrackIds.Count; i++)
            {
                pPos.Value = i;
                pTid.Value = orderedTrackIds[i];
                insCmd.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }

    public List<PlaylistSummary> GetPlaylists(MediaSection section, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT p.id, p.section, p.external_id, p.name, p.is_offline_pinned, p.updated_unix,
                   COUNT(pt.track_id) AS cnt,
                   COALESCE(SUM(t.duration_ms), 0) AS total_ms
            FROM playlists p
            LEFT JOIN playlist_tracks pt ON pt.playlist_id = p.id
            LEFT JOIN tracks t ON t.id = pt.track_id
            WHERE p.section = $sec
            GROUP BY p.id
            ORDER BY p.name COLLATE NOCASE ASC;
            """;
        cmd.Parameters.AddWithValue("$sec", (int)section);

        var list = new List<PlaylistSummary>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            list.Add(new PlaylistSummary(
                Id: r.GetString(0),
                Section: (MediaSection)r.GetInt32(1),
                ExternalId: r.GetString(2),
                Name: r.GetString(3),
                TrackCount: r.GetInt32(6),
                TotalDuration: TimeSpan.FromMilliseconds(r.GetInt64(7)),
                IsOfflinePinned: r.GetInt32(4) != 0,
                UpdatedAtUnix: r.GetInt64(5)));
        }
        return list;
    }

    public PlaylistDetail? GetPlaylistDetail(string playlistId)
    {
        using var conn = OpenConnection();
        PlaylistSummary? summary = null;

        using (var pCmd = conn.CreateCommand())
        {
            pCmd.CommandText = "SELECT id, section, external_id, name, is_offline_pinned, updated_unix FROM playlists WHERE id = $id;";
            pCmd.Parameters.AddWithValue("$id", playlistId);
            using var r = pCmd.ExecuteReader();
            if (r.Read())
            {
                summary = new PlaylistSummary(
                    r.GetString(0),
                    (MediaSection)r.GetInt32(1),
                    r.GetString(2),
                    r.GetString(3),
                    0,
                    TimeSpan.Zero,
                    r.GetInt32(4) != 0,
                    r.GetInt64(5));
            }
        }

        if (summary is null)
            return null;

        var tracks = new List<TrackDescriptor>();
        long totalMs = 0;

        using (var tCmd = conn.CreateCommand())
        {
            tCmd.CommandText = """
                SELECT t.id, t.section, t.external_id, t.title, t.artist, t.album, t.duration_ms,
                       t.codec, t.bitrate_kbps, t.sample_rate_hz, t.bit_depth,
                       t.is_favorite, t.play_count, t.rg_track_db, t.rg_peak,
                       t.local_file_path, t.local_video_path, t.cover_art, t.file_size_bytes, t.updated_unix
                FROM playlist_tracks pt
                INNER JOIN tracks t ON t.id = pt.track_id
                WHERE pt.playlist_id = $pid
                ORDER BY pt.position ASC;
                """;
            tCmd.Parameters.AddWithValue("$pid", playlistId);
            using var r = tCmd.ExecuteReader();
            while (r.Read())
            {
                var tr = ReadTrack(r);
                tracks.Add(tr);
                totalMs += (long)tr.Duration.TotalMilliseconds;
            }
        }

        summary = summary with
        {
            TrackCount = tracks.Count,
            TotalDuration = TimeSpan.FromMilliseconds(totalMs)
        };
        return new PlaylistDetail(summary, tracks);
    }

    public void DeletePlaylist(string playlistId)
    {
        using SqliteConnection conn = OpenConnection();
        using SqliteTransaction tx = conn.BeginTransaction();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DELETE FROM pending_sync_actions
            WHERE action_type IN ($create, $update, $delete)
              AND EXISTS (SELECT 1 FROM playlists WHERE id = $id AND section = $nav
                          AND (target_id = playlists.id OR target_id = playlists.external_id));
            DELETE FROM playlists WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", playlistId);
        cmd.Parameters.AddWithValue("$nav", (int)MediaSection.Navidrome);
        cmd.Parameters.AddWithValue("$create", (int)PendingActionType.CreatePlaylist);
        cmd.Parameters.AddWithValue("$update", (int)PendingActionType.UpdatePlaylist);
        cmd.Parameters.AddWithValue("$delete", (int)PendingActionType.DeletePlaylist);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public List<(string TrackId, string? LocalFilePath)> DeleteMissingNavidromeTracks(IReadOnlySet<string> validTrackIds)
    {
        var toDelete = new List<(string TrackId, string? LocalFilePath)>();
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT id, local_file_path FROM tracks WHERE section = $sec;";
            sel.Parameters.AddWithValue("$sec", (int)MediaSection.Navidrome);
            using var r = sel.ExecuteReader();
            while (r.Read())
            {
                string id = r.GetString(0);
                if (!validTrackIds.Contains(id))
                {
                    string? lpath = r.IsDBNull(1) ? null : r.GetString(1);
                    toDelete.Add((id, lpath));
                }
            }
        }

        if (toDelete.Count > 0)
        {
            using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = """
                DELETE FROM playlist_tracks WHERE track_id = $id;
                DELETE FROM track_profiles WHERE track_id = $id;
                DELETE FROM user_affinity WHERE track_id = $id;
                DELETE FROM tracks WHERE id = $id;
                """;
            var pId = del.Parameters.Add("$id", SqliteType.Text);
            foreach (var (trackId, _) in toDelete)
            {
                pId.Value = trackId;
                del.ExecuteNonQuery();
            }
        }

        tx.Commit();
        return toDelete;
    }

    public int DeleteMissingNavidromePlaylists(IReadOnlySet<string> validPlaylistIds)
    {
        var toDelete = new List<string>();
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = """
                SELECT id, external_id FROM playlists
                WHERE section = $sec AND external_id NOT LIKE 'offline-%';
                """;
            sel.Parameters.AddWithValue("$sec", (int)MediaSection.Navidrome);
            using var r = sel.ExecuteReader();
            while (r.Read())
            {
                string id = r.GetString(0);
                if (!validPlaylistIds.Contains(id))
                {
                    toDelete.Add(id);
                }
            }
        }

        if (toDelete.Count > 0)
        {
            using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = """
                DELETE FROM playlist_tracks WHERE playlist_id = $id;
                DELETE FROM playlists WHERE id = $id;
                """;
            var pId = del.Parameters.Add("$id", SqliteType.Text);
            foreach (string pid in toDelete)
            {
                pId.Value = pid;
                del.ExecuteNonQuery();
            }
        }

        tx.Commit();
        return toDelete.Count;
    }

    /// <summary>
    /// Persists the isolated playback queue, index, speed, and exact timestamp for a single MediaSection.
    /// </summary>
    public void SaveSectionPlaybackState(SectionPlaybackState state)
    {
        string queueJson = JsonSerializer.Serialize(
            new List<string>(state.QueueTrackIds),
            StorageJsonContext.Default.ListString);

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO section_playback_state (
                section, queue_json, current_index, current_track_id,
                position_ms, playback_speed, is_smart_order, repeat_mode, updated_unix
            ) VALUES (
                $sec, $json, $idx, $tid, $pos, $spd, $smart, $rep, $upd
            )
            ON CONFLICT(section) DO UPDATE SET
                queue_json = excluded.queue_json,
                current_index = excluded.current_index,
                current_track_id = excluded.current_track_id,
                position_ms = excluded.position_ms,
                playback_speed = excluded.playback_speed,
                is_smart_order = excluded.is_smart_order,
                repeat_mode = excluded.repeat_mode,
                updated_unix = excluded.updated_unix;
            """;
        cmd.Parameters.AddWithValue("$sec", (int)state.Section);
        cmd.Parameters.AddWithValue("$json", queueJson);
        cmd.Parameters.AddWithValue("$idx", state.CurrentIndex);
        cmd.Parameters.AddWithValue("$tid", (object?)state.CurrentTrackId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$pos", state.PositionMs);
        cmd.Parameters.AddWithValue("$spd", state.PlaybackSpeed);
        cmd.Parameters.AddWithValue("$smart", state.IsSmartOrderEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$rep", (int)state.RepeatMode);
        cmd.Parameters.AddWithValue("$upd", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.ExecuteNonQuery();
    }

    public SectionPlaybackState GetSectionPlaybackState(MediaSection section)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT queue_json, current_index, current_track_id, position_ms,
                   playback_speed, is_smart_order, repeat_mode, updated_unix
            FROM section_playback_state WHERE section = $sec;
            """;
        cmd.Parameters.AddWithValue("$sec", (int)section);
        using var r = cmd.ExecuteReader();
        if (!r.Read())
            return SectionPlaybackState.CreateEmpty(section);

        var ids = JsonSerializer.Deserialize(r.GetString(0), StorageJsonContext.Default.ListString) ?? new List<string>();
        return new SectionPlaybackState(
            Section: section,
            QueueTrackIds: ids,
            CurrentIndex: r.GetInt32(1),
            CurrentTrackId: r.IsDBNull(2) ? null : r.GetString(2),
            PositionMs: r.GetInt64(3),
            PlaybackSpeed: r.GetFloat(4),
            IsSmartOrderEnabled: r.GetInt32(5) != 0,
            RepeatMode: (RepeatMode)r.GetInt32(6),
            UpdatedAtUnix: r.GetInt64(7));
    }

    public void EnqueuePendingSyncAction(PendingActionType type, string targetId, string payloadJson = "{}")
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO pending_sync_actions (action_type, target_id, payload_json, created_unix)
            VALUES ($t, $id, $json, $now);
            """;
        cmd.Parameters.AddWithValue("$t", (int)type);
        cmd.Parameters.AddWithValue("$id", targetId);
        cmd.Parameters.AddWithValue("$json", payloadJson);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.ExecuteNonQuery();
    }

    public List<PendingSyncAction> GetPendingSyncActions(int limit = 100)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, action_type, target_id, payload_json, created_unix, retry_count
            FROM pending_sync_actions ORDER BY id ASC LIMIT $lim;
            """;
        cmd.Parameters.AddWithValue("$lim", limit);

        var list = new List<PendingSyncAction>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new PendingSyncAction(
                r.GetInt64(0),
                (PendingActionType)r.GetInt32(1),
                r.GetString(2),
                r.GetString(3),
                r.GetInt64(4),
                r.GetInt32(5)));
        }
        return list;
    }

    public long? GetPendingFavoriteId(string externalId)
    {
        using SqliteConnection conn = OpenConnection();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT MAX(id) FROM pending_sync_actions WHERE action_type = $type AND target_id = $id;";
        cmd.Parameters.AddWithValue("$type", (int)PendingActionType.SetFavorite);
        cmd.Parameters.AddWithValue("$id", externalId);
        return cmd.ExecuteScalar() as long?;
    }

    public void RetryPendingSyncAction(long actionId)
    {
        const int RETRY_LIMIT = 5;
        using SqliteConnection conn = OpenConnection();
        using SqliteTransaction tx = conn.BeginTransaction();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE pending_sync_actions SET retry_count = retry_count + 1 WHERE id = $id;
            DELETE FROM pending_sync_actions WHERE id = $id AND retry_count >= $limit;
            """;
        cmd.Parameters.AddWithValue("$id", actionId);
        cmd.Parameters.AddWithValue("$limit", RETRY_LIMIT);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public void CompletePendingSyncAction(long actionId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM pending_sync_actions WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", actionId);
        cmd.ExecuteNonQuery();
    }

    public List<(long Id, TelemetryEventDto Event)> PeekTelemetryOutbox(int limit = 200)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, subsonic_id, event_type, listened_ratio, created_unix
            FROM telemetry_outbox ORDER BY id ASC LIMIT $lim;
            """;
        cmd.Parameters.AddWithValue("$lim", limit);

        var list = new List<(long, TelemetryEventDto)>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add((
                r.GetInt64(0),
                new TelemetryEventDto(
                    r.GetString(1),
                    (ListenEventType)r.GetInt32(2),
                    r.GetFloat(3),
                    r.GetInt64(4))));
        }
        return list;
    }

    public void DeleteTelemetryOutboxUpTo(long maxInclusiveId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM telemetry_outbox WHERE id <= $id;";
        cmd.Parameters.AddWithValue("$id", maxInclusiveId);
        cmd.ExecuteNonQuery();
    }

    public void UpsertYouTubeDownload(YouTubeDownloadRecord rec)
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();
        UpsertYouTubeDownload(conn, tx, rec);
        tx.Commit();
    }

    public bool SaveCompletedYouTubeDownload(TrackDescriptor track, YouTubeDownloadRecord record, int? jobId = null)
    {
        using SqliteConnection conn = OpenConnection();
        using SqliteTransaction tx = conn.BeginTransaction();
        if (jobId is int id && !RemoveYouTubeJob(conn, tx, id))
        {
            return false;
        }

        UpsertTracks(conn, tx, [track], preserveLocalPaths: false, preserveEngagement: true);
        UpsertYouTubeDownload(conn, tx, record, preserveProgress: true);
        tx.Commit();
        return true;
    }

    public IReadOnlyCollection<string> GetPublishedYouTubePaths()
    {
        using SqliteConnection conn = OpenConnection();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT audio_path FROM youtube_downloads
            UNION SELECT video_path FROM youtube_downloads WHERE video_path IS NOT NULL;
            """;
        using SqliteDataReader reader = cmd.ExecuteReader();
        HashSet<string> paths = new(StringComparer.Ordinal);
        while (reader.Read())
        {
            paths.Add(reader.GetString(0));
        }
        return paths;
    }

    private static void UpsertYouTubeDownload(
        SqliteConnection conn, SqliteTransaction tx, YouTubeDownloadRecord rec, bool preserveProgress = false)
    {
        using (SqliteCommand cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            string progressConflictSql = preserveProgress ? """
                title = excluded.title,
                author = excluded.author,
                duration_ms = excluded.duration_ms,
                downloaded_unix = excluded.downloaded_unix
                """ : """
                last_position_ms = excluded.last_position_ms,
                preferred_speed = excluded.preferred_speed,
                is_fully_watched = excluded.is_fully_watched,
                last_watched_unix = excluded.last_watched_unix
                """;
            cmd.CommandText = $"""
                INSERT INTO youtube_downloads (
                    track_id, video_id, title, author, duration_ms,
                    audio_path, video_path, total_bytes, last_position_ms,
                    preferred_speed, is_fully_watched, downloaded_unix, last_watched_unix
                ) VALUES (
                    $tid, $vid, $title, $auth, $dur,
                    $apath, $vpath, $bytes, $pos,
                    $spd, $watched, $dl, $lw
                )
                ON CONFLICT(track_id) DO UPDATE SET
                    audio_path = excluded.audio_path,
                    video_path = excluded.video_path,
                    total_bytes = excluded.total_bytes,
                    {progressConflictSql};
                """;
            cmd.Parameters.AddWithValue("$tid", rec.TrackId);
            cmd.Parameters.AddWithValue("$vid", rec.VideoId);
            cmd.Parameters.AddWithValue("$title", rec.Title);
            cmd.Parameters.AddWithValue("$auth", rec.Author);
            cmd.Parameters.AddWithValue("$dur", rec.DurationMs);
            cmd.Parameters.AddWithValue("$apath", rec.AudioFilePath);
            cmd.Parameters.AddWithValue("$vpath", (object?)rec.VideoFilePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$bytes", rec.TotalBytes);
            cmd.Parameters.AddWithValue("$pos", rec.LastPositionMs);
            cmd.Parameters.AddWithValue("$spd", rec.PreferredSpeed);
            cmd.Parameters.AddWithValue("$watched", rec.IsFullyWatched ? 1 : 0);
            cmd.Parameters.AddWithValue("$dl", rec.DownloadedAtUnix);
            cmd.Parameters.AddWithValue("$lw", rec.LastWatchedAtUnix);
            cmd.ExecuteNonQuery();
        }
    }

    public void UpdateYouTubeProgress(string trackId, long positionMs, long durationMs, float speed)
    {
        bool watched = durationMs > 0 && positionMs >= (long)(durationMs * 0.90);
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE youtube_downloads
            SET last_position_ms = $pos,
                preferred_speed = $spd,
                is_fully_watched = CASE WHEN $watched = 1 THEN 1 ELSE is_fully_watched END,
                last_watched_unix = $now
            WHERE track_id = $tid;
            """;
        cmd.Parameters.AddWithValue("$pos", positionMs);
        cmd.Parameters.AddWithValue("$spd", speed);
        cmd.Parameters.AddWithValue("$watched", watched ? 1 : 0);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$tid", trackId);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<YouTubeDownloadRecord> GetYouTubeDownloads()
    {
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT track_id, video_id, title, author, duration_ms, audio_path, video_path,
                   total_bytes, last_position_ms, preferred_speed, is_fully_watched,
                   downloaded_unix, last_watched_unix
            FROM youtube_downloads;
            """;
        List<YouTubeDownloadRecord> downloads = new();
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            downloads.Add(ReadYouTubeRecord(reader));
        }
        return downloads;
    }

    public YouTubeDownloadRecord? GetYouTubeDownload(string trackId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT track_id, video_id, title, author, duration_ms, audio_path, video_path,
                   total_bytes, last_position_ms, preferred_speed, is_fully_watched,
                   downloaded_unix, last_watched_unix
            FROM youtube_downloads WHERE track_id = $tid;
            """;
        cmd.Parameters.AddWithValue("$tid", trackId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadYouTubeRecord(r) : null;
    }

    public Dictionary<string, (long LastPositionMs, long DurationMs, bool IsFullyWatched)> GetAllYouTubeProgressMap()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT track_id, last_position_ms, duration_ms, is_fully_watched FROM youtube_downloads;";
        var map = new Dictionary<string, (long, long, bool)>(StringComparer.Ordinal);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            map[r.GetString(0)] = (r.GetInt64(1), r.GetInt64(2), r.GetInt32(3) != 0);
        }
        return map;
    }

    /// <summary>
    /// Selects oldest YouTube downloads to evict when storage exceeds maxQuotaBytes.
    /// Never evicts items marked as Favorite ("Понравившиеся") or referenced in any YouTube playlist.
    /// Prioritizes fully watched videos before unwatched ones.
    /// </summary>
    public IReadOnlyList<YouTubeDownloadRecord> SelectYouTubeEvictionCandidates(
        long maxQuotaBytes, string? keepTrackId = null, string? playingTrackId = null)
    {
        if (maxQuotaBytes <= 0)
            return new List<YouTubeDownloadRecord>();

        using var conn = OpenConnection();
        long currentTotal = 0;
        using (var sumCmd = conn.CreateCommand())
        {
            sumCmd.CommandText = "SELECT COALESCE(SUM(total_bytes), 0) FROM youtube_downloads;";
            if (sumCmd.ExecuteScalar() is long s)
                currentTotal = s;
        }

        if (currentTotal <= maxQuotaBytes)
            return new List<YouTubeDownloadRecord>();

        long bytesToFree = currentTotal - maxQuotaBytes;
        var evicted = new List<YouTubeDownloadRecord>();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT yd.track_id, yd.video_id, yd.title, yd.author, yd.duration_ms,
                   yd.audio_path, yd.video_path, yd.total_bytes, yd.last_position_ms,
                   yd.preferred_speed, yd.is_fully_watched, yd.downloaded_unix, yd.last_watched_unix
            FROM youtube_downloads yd
            LEFT JOIN tracks t ON t.id = yd.track_id
            WHERE COALESCE(t.is_favorite, 0) = 0
              AND NOT EXISTS (SELECT 1 FROM playlist_tracks pt WHERE pt.track_id = yd.track_id)
              AND ($keep IS NULL OR yd.track_id <> $keep)
              AND ($playing IS NULL OR yd.track_id <> $playing)
            ORDER BY yd.is_fully_watched DESC, yd.last_watched_unix ASC;
            """;
        cmd.Parameters.AddWithValue("$keep", (object?)keepTrackId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$playing", (object?)playingTrackId ?? DBNull.Value);

        long accumulated = 0;
        using var r = cmd.ExecuteReader();
        while (r.Read() && accumulated < bytesToFree)
        {
            var rec = ReadYouTubeRecord(r);
            evicted.Add(rec);
            accumulated += rec.TotalBytes;
        }

        return evicted;
    }

    public void RemoveYouTubeDownloadRecord(string trackId)
    {
        DeleteTrackCompletely(trackId);
    }

    public void DeleteTrackCompletely(string trackId)
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();
        using (var c1 = conn.CreateCommand())
        {
            c1.Transaction = tx;
            c1.CommandText = """
                DELETE FROM youtube_downloads WHERE track_id = $id;
                DELETE FROM playlist_tracks WHERE track_id = $id;
                DELETE FROM track_profiles WHERE track_id = $id;
                DELETE FROM user_affinity WHERE track_id = $id;
                DELETE FROM tracks WHERE id = $id;
                """;
            c1.Parameters.AddWithValue("$id", trackId);
            c1.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static TrackDescriptor ReadTrack(SqliteDataReader r) => new(
        Id: r.GetString(0),
        Section: (MediaSection)r.GetInt32(1),
        ExternalId: r.GetString(2),
        Title: r.GetString(3),
        Artist: r.GetString(4),
        Album: r.IsDBNull(5) ? null : r.GetString(5),
        Duration: TimeSpan.FromMilliseconds(r.GetInt64(6)),
        Codec: r.IsDBNull(7) ? null : r.GetString(7),
        BitrateKbps: r.IsDBNull(8) ? null : r.GetInt32(8),
        SampleRateHz: r.IsDBNull(9) ? null : r.GetInt32(9),
        BitDepth: r.IsDBNull(10) ? null : r.GetInt32(10),
        IsFavorite: r.GetInt32(11) != 0,
        PlayCount: r.GetInt32(12),
        ReplayGainTrackDb: r.IsDBNull(13) ? null : r.GetFloat(13),
        ReplayGainPeak: r.IsDBNull(14) ? null : r.GetFloat(14),
        LocalFilePath: r.IsDBNull(15) ? null : r.GetString(15),
        LocalVideoFilePath: r.IsDBNull(16) ? null : r.GetString(16),
        CoverArtIdOrUrl: r.IsDBNull(17) ? null : r.GetString(17),
        FileSizeBytes: r.GetInt64(18),
        UpdatedAtUnix: r.GetInt64(19));

    private static YouTubeDownloadRecord ReadYouTubeRecord(SqliteDataReader r) => new(
        TrackId: r.GetString(0),
        VideoId: r.GetString(1),
        Title: r.GetString(2),
        Author: r.GetString(3),
        DurationMs: r.GetInt64(4),
        AudioFilePath: r.GetString(5),
        VideoFilePath: r.IsDBNull(6) ? null : r.GetString(6),
        TotalBytes: r.GetInt64(7),
        LastPositionMs: r.GetInt64(8),
        PreferredSpeed: r.GetFloat(9),
        IsFullyWatched: r.GetInt32(10) != 0,
        DownloadedAtUnix: r.GetInt64(11),
        LastWatchedAtUnix: r.GetInt64(12));

    public void Dispose()
    {
        // Connections are pooled by Microsoft.Data.Sqlite; nothing persistent held open.
    }
}
