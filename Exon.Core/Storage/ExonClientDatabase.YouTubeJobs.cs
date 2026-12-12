using Microsoft.Data.Sqlite;

namespace Exon.Core.Storage;

public sealed partial class ExonClientDatabase
{
    private static void MigrateYouTubeJobs(SqliteConnection connection)
    {
        using SqliteTransaction transaction = connection.BeginTransaction();
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT name FROM pragma_table_info('youtube_download_jobs');";
        HashSet<string> columns = [];
        using (SqliteDataReader reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                columns.Add(reader.GetString(0));
            }
        }
        if (!columns.Contains("title"))
        {
            command.CommandText = "ALTER TABLE youtube_download_jobs ADD COLUMN title TEXT;";
            command.ExecuteNonQuery();
        }
        if (!columns.Contains("paused"))
        {
            command.CommandText = "ALTER TABLE youtube_download_jobs ADD COLUMN paused INTEGER NOT NULL DEFAULT 0;";
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public int? TryCreateYouTubeJob(string videoId, int quality, string? title = null, bool updateQuality = true)
    {
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO youtube_download_jobs (video_id, quality, title) VALUES ($videoId, $quality, $title)
            ON CONFLICT(video_id) DO UPDATE SET quality = excluded.quality,
                title = COALESCE(excluded.title, title), network_retries = 0
            WHERE $updateQuality AND started = 0 AND quality <> excluded.quality
            RETURNING id;
            """;
        command.Parameters.AddWithValue("$videoId", videoId);
        command.Parameters.AddWithValue("$quality", quality);
        command.Parameters.AddWithValue("$updateQuality", updateQuality);
        command.Parameters.AddWithValue("$title", (object?)title ?? DBNull.Value);
        return command.ExecuteScalar() is long id ? checked((int)id) : null;
    }

    public void SetYouTubeJobTitle(int id, string title)
    {
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "UPDATE youtube_download_jobs SET title = $title WHERE id = $id;";
        command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    public bool SetYouTubeJobPaused(int id, bool paused)
    {
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE youtube_download_jobs SET paused = $paused, started = 0
            WHERE id = $id AND paused <> $paused;
            """;
        command.Parameters.AddWithValue("$paused", paused);
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteNonQuery() == 1;
    }

    public YouTubeDownloadJob? StartYouTubeJob(int id)
    {
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE youtube_download_jobs SET started = 1 WHERE id = $id AND paused = 0 RETURNING video_id, quality;
            """;
        command.Parameters.AddWithValue("$id", id);
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read() ? new YouTubeDownloadJob(id, reader.GetString(0), reader.GetInt32(1)) : null;
    }

    public IReadOnlyList<PendingYouTubeDownloadJob> GetPendingYouTubeJobs()
    {
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT id, started FROM youtube_download_jobs WHERE paused = 0 ORDER BY id;";
        using SqliteDataReader reader = command.ExecuteReader();
        List<PendingYouTubeDownloadJob> jobs = [];
        while (reader.Read())
        {
            jobs.Add(new PendingYouTubeDownloadJob(reader.GetInt32(0), reader.GetBoolean(1)));
        }
        return jobs;
    }

    public IReadOnlyList<YouTubeDownloadJobDetail> GetDetailedPendingYouTubeJobs()
    {
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT id, video_id, quality, started, network_retries, COALESCE(title, video_id), paused FROM youtube_download_jobs ORDER BY id;";
        using SqliteDataReader reader = command.ExecuteReader();
        List<YouTubeDownloadJobDetail> jobs = [];
        while (reader.Read())
        {
            jobs.Add(new YouTubeDownloadJobDetail(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetBoolean(3),
                reader.GetInt32(4),
                reader.GetString(5),
                reader.GetBoolean(6)));
        }
        return jobs;
    }

    public bool HasYouTubeJob(int id, bool includePaused = true)
    {
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM youtube_download_jobs WHERE id = $id AND ($includePaused OR paused = 0);";
        command.Parameters.AddWithValue("$includePaused", includePaused);
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar() is not null;
    }

    public void RemoveYouTubeJob(int id)
    {
        using SqliteConnection connection = OpenConnection();
        RemoveYouTubeJob(connection, null, id);
    }

    private static bool RemoveYouTubeJob(SqliteConnection connection, SqliteTransaction? transaction, int id)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = transaction is null
            ? "DELETE FROM youtube_download_jobs WHERE id = $id;"
            : "DELETE FROM youtube_download_jobs WHERE id = $id AND paused = 0;";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteNonQuery() == 1;
    }

    public bool TryRetryYouTubeJob(int id, int maxRetries)
    {
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE youtube_download_jobs SET network_retries = network_retries + 1
            WHERE id = $id AND paused = 0 AND network_retries < $maxRetries;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$maxRetries", maxRetries);
        return command.ExecuteNonQuery() == 1;
    }
}

public sealed record YouTubeDownloadJob(int Id, string VideoId, int Quality);

public sealed record PendingYouTubeDownloadJob(int Id, bool Started);

public sealed record YouTubeDownloadJobDetail(int Id, string VideoId, int Quality, bool Started, int NetworkRetries, string Title, bool IsPaused);
