using System;
using System.Collections.Generic;
using Exon.Core.Companion;
using Exon.Core.Domain;
using Microsoft.Data.Sqlite;

namespace Exon.Companion.Data;

public sealed class CompanionRepository
{
    private readonly string _connectionString;
    private readonly object _writeLock = new();

    public CompanionRepository(string dbFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dbFilePath);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbFilePath,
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

            CREATE TABLE IF NOT EXISTS meta_seq (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                latest_version INTEGER NOT NULL
            );
            INSERT OR IGNORE INTO meta_seq (id, latest_version) VALUES (1, 0);

            CREATE TABLE IF NOT EXISTS track_profiles (
                subsonic_id TEXT PRIMARY KEY,
                match_fingerprint TEXT NOT NULL,
                profile_blob BLOB NOT NULL,
                version INTEGER NOT NULL,
                updated_unix INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_profiles_version ON track_profiles(version);
            CREATE INDEX IF NOT EXISTS idx_profiles_fp ON track_profiles(match_fingerprint);

            CREATE TABLE IF NOT EXISTS listen_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                username TEXT NOT NULL,
                subsonic_id TEXT NOT NULL,
                event_type INTEGER NOT NULL,
                listened_ratio REAL NOT NULL,
                created_unix INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS user_track_affinity (
                username TEXT NOT NULL,
                subsonic_id TEXT NOT NULL,
                completed_plays INTEGER NOT NULL DEFAULT 0,
                early_skips INTEGER NOT NULL DEFAULT 0,
                ema_completion REAL NOT NULL DEFAULT 0.5,
                last_played_unix INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (username, subsonic_id)
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public (long ProfileCount, long LatestVersion) GetStats()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT (SELECT COUNT(*) FROM track_profiles),
                   (SELECT latest_version FROM meta_seq WHERE id = 1);
            """;
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetInt64(0), r.GetInt64(1)) : (0L, 0L);
    }

    public string? DeleteProfile(string subsonicId)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            string? fp = null;
            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = "SELECT match_fingerprint FROM track_profiles WHERE subsonic_id = $id;";
                sel.Parameters.AddWithValue("$id", subsonicId);
                fp = sel.ExecuteScalar() as string;
            }
            using (var del = conn.CreateCommand())
            {
                del.CommandText = "DELETE FROM track_profiles WHERE subsonic_id = $id; DELETE FROM user_track_affinity WHERE subsonic_id = $id;";
                del.Parameters.AddWithValue("$id", subsonicId);
                del.ExecuteNonQuery();
            }
            return fp;
        }
    }

    public ProfileBatchUpsertResponse UpsertProfiles(IReadOnlyList<ProfileUpsertItemDto> items)
    {
        if (items.Count == 0)
        {
            var (_, curVer) = GetStats();
            return new ProfileBatchUpsertResponse(0, curVer);
        }

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            long version;
            using (var vCmd = conn.CreateCommand())
            {
                vCmd.Transaction = tx;
                vCmd.CommandText = "SELECT latest_version FROM meta_seq WHERE id = 1;";
                version = (long)(vCmd.ExecuteScalar() ?? 0L);
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO track_profiles (subsonic_id, match_fingerprint, profile_blob, version, updated_unix)
                VALUES ($id, $fp, $blob, $ver, $now)
                ON CONFLICT(subsonic_id) DO UPDATE SET
                    match_fingerprint = excluded.match_fingerprint,
                    profile_blob = excluded.profile_blob,
                    version = excluded.version,
                    updated_unix = excluded.updated_unix;
                """;

            var pId = cmd.Parameters.Add("$id", SqliteType.Text);
            var pFp = cmd.Parameters.Add("$fp", SqliteType.Text);
            var pBlob = cmd.Parameters.Add("$blob", SqliteType.Blob);
            var pVer = cmd.Parameters.Add("$ver", SqliteType.Integer);
            var pNow = cmd.Parameters.Add("$now", SqliteType.Integer);

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            int count = 0;

            foreach (var item in items)
            {
                if (string.IsNullOrWhiteSpace(item.SubsonicId) || string.IsNullOrWhiteSpace(item.ProfileBase64))
                    continue;

                byte[] raw = Convert.FromBase64String(item.ProfileBase64);
                if (raw.Length != TrackAudioProfile.BinaryPayloadBytes)
                    throw new ArgumentException($"Invalid profile byte length {raw.Length} for track '{item.SubsonicId}'.");

                version++;
                pId.Value = item.SubsonicId;
                pFp.Value = item.MatchFingerprint ?? string.Empty;
                pBlob.Value = raw;
                pVer.Value = version;
                pNow.Value = now;
                cmd.ExecuteNonQuery();
                count++;
            }

            using (var uCmd = conn.CreateCommand())
            {
                uCmd.Transaction = tx;
                uCmd.CommandText = "UPDATE meta_seq SET latest_version = $v WHERE id = 1;";
                uCmd.Parameters.AddWithValue("$v", version);
                uCmd.ExecuteNonQuery();
            }

            tx.Commit();
            return new ProfileBatchUpsertResponse(count, version);
        }
    }

    public (long LatestVersion, List<(string SubsonicId, string MatchFingerprint, long Version, TrackAudioProfile Profile)> Items)
        GetDelta(long sinceVersion)
    {
        using var conn = OpenConnection();
        long latestVersion;
        using (var vCmd = conn.CreateCommand())
        {
            vCmd.CommandText = "SELECT latest_version FROM meta_seq WHERE id = 1;";
            latestVersion = (long)(vCmd.ExecuteScalar() ?? 0L);
        }

        var list = new List<(string, string, long, TrackAudioProfile)>();
        if (sinceVersion >= latestVersion)
            return (latestVersion, list);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT subsonic_id, match_fingerprint, version, profile_blob
            FROM track_profiles
            WHERE version > $since
            ORDER BY version ASC;
            """;
        cmd.Parameters.AddWithValue("$since", sinceVersion);

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string id = r.GetString(0);
            string fp = r.GetString(1);
            long ver = r.GetInt64(2);
            byte[] blob = (byte[])r[3];
            list.Add((id, fp, ver, TrackAudioProfile.FromBytes(blob)));
        }

        return (latestVersion, list);
    }

    public void RecordTelemetry(string username, IReadOnlyList<TelemetryEventDto> events)
    {
        if (events.Count == 0)
            return;

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            using var evCmd = conn.CreateCommand();
            evCmd.Transaction = tx;
            evCmd.CommandText = """
                INSERT INTO listen_events (username, subsonic_id, event_type, listened_ratio, created_unix)
                VALUES ($u, $id, $ev, $ratio, $ts);
                """;
            var pU = evCmd.Parameters.Add("$u", SqliteType.Text);
            var pId = evCmd.Parameters.Add("$id", SqliteType.Text);
            var pEv = evCmd.Parameters.Add("$ev", SqliteType.Integer);
            var pRatio = evCmd.Parameters.Add("$ratio", SqliteType.Real);
            var pTs = evCmd.Parameters.Add("$ts", SqliteType.Integer);

            using var affCmd = conn.CreateCommand();
            affCmd.Transaction = tx;
            affCmd.CommandText = """
                INSERT INTO user_track_affinity (username, subsonic_id, completed_plays, early_skips, ema_completion, last_played_unix)
                VALUES ($u, $id, $comp, $skip, $ratio, $ts)
                ON CONFLICT(username, subsonic_id) DO UPDATE SET
                    completed_plays = user_track_affinity.completed_plays + excluded.completed_plays,
                    early_skips = user_track_affinity.early_skips + excluded.early_skips,
                    ema_completion = (0.75 * user_track_affinity.ema_completion) + (0.25 * excluded.ema_completion),
                    last_played_unix = MAX(user_track_affinity.last_played_unix, excluded.last_played_unix);
                """;
            var apU = affCmd.Parameters.Add("$u", SqliteType.Text);
            var apId = affCmd.Parameters.Add("$id", SqliteType.Text);
            var apComp = affCmd.Parameters.Add("$comp", SqliteType.Integer);
            var apSkip = affCmd.Parameters.Add("$skip", SqliteType.Integer);
            var apRatio = affCmd.Parameters.Add("$ratio", SqliteType.Real);
            var apTs = affCmd.Parameters.Add("$ts", SqliteType.Integer);

            foreach (var e in events)
            {
                if (string.IsNullOrWhiteSpace(e.SubsonicId))
                    continue;

                float clampedRatio = Math.Clamp(e.ListenedRatio, 0f, 1f);
                pU.Value = username;
                pId.Value = e.SubsonicId;
                pEv.Value = (int)e.EventType;
                pRatio.Value = clampedRatio;
                pTs.Value = e.TimestampUnix;
                evCmd.ExecuteNonQuery();

                apU.Value = username;
                apId.Value = e.SubsonicId;
                apComp.Value = e.EventType == ListenEventType.CompletedPlay ? 1 : 0;
                apSkip.Value = e.EventType == ListenEventType.EarlySkip ? 1 : 0;
                apRatio.Value = clampedRatio;
                apTs.Value = e.TimestampUnix;
                affCmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public List<UserTrackAffinity> GetUserAffinities(string username)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT subsonic_id, completed_plays, early_skips, ema_completion, last_played_unix
            FROM user_track_affinity
            WHERE username = $u;
            """;
        cmd.Parameters.AddWithValue("$u", username);

        var list = new List<UserTrackAffinity>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new UserTrackAffinity(
                TrackDescriptor.MakeId(MediaSection.Navidrome, r.GetString(0)),
                r.GetInt32(1),
                r.GetInt32(2),
                r.GetFloat(3),
                r.GetInt64(4)));
        }
        return list;
    }
}
