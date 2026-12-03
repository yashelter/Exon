using Microsoft.Data.Sqlite;

namespace Exon.Core.Storage;

public sealed partial class ExonClientDatabase
{
    public int? TryCreateYouTubeJob(string videoId, int quality)
    {
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO youtube_download_jobs (video_id, quality) VALUES ($videoId, $quality)
            ON CONFLICT(video_id) DO NOTHING RETURNING id;
            """;
        command.Parameters.AddWithValue("$videoId", videoId);
        command.Parameters.AddWithValue("$quality", quality);
        return command.ExecuteScalar() is long id ? checked((int)id) : null;
    }

    public YouTubeDownloadJob? StartYouTubeJob(int id)
    {
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE youtube_download_jobs SET started = 1 WHERE id = $id RETURNING video_id, quality;
            """;
        command.Parameters.AddWithValue("$id", id);
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read() ? new YouTubeDownloadJob(id, reader.GetString(0), reader.GetInt32(1)) : null;
    }

    public IReadOnlyList<PendingYouTubeDownloadJob> GetPendingYouTubeJobs()
    {
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT id, started FROM youtube_download_jobs ORDER BY id;";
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
        command.CommandText = "SELECT id, video_id, quality, started, network_retries FROM youtube_download_jobs ORDER BY id;";
        using SqliteDataReader reader = command.ExecuteReader();
        List<YouTubeDownloadJobDetail> jobs = [];
        while (reader.Read())
        {
            jobs.Add(new YouTubeDownloadJobDetail(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetBoolean(3),
                reader.GetInt32(4)));
        }
        return jobs;
    }

    public bool HasYouTubeJob(int id)
    {
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM youtube_download_jobs WHERE id = $id;";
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
        command.CommandText = "DELETE FROM youtube_download_jobs WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteNonQuery() == 1;
    }

    public bool TryRetryYouTubeJob(int id, int maxRetries)
    {
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE youtube_download_jobs SET network_retries = network_retries + 1
            WHERE id = $id AND network_retries < $maxRetries;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$maxRetries", maxRetries);
        return command.ExecuteNonQuery() == 1;
    }
}

public sealed record YouTubeDownloadJob(int Id, string VideoId, int Quality);

public sealed record PendingYouTubeDownloadJob(int Id, bool Started);

public sealed record YouTubeDownloadJobDetail(int Id, string VideoId, int Quality, bool Started, int NetworkRetries);
