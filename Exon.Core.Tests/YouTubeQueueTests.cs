using System.Net;
using Exon.Core.Storage;
using Exon.Core.YouTube;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Exon.Core.Tests;

public sealed class YouTubeQueueTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"exon_jobs_{Guid.NewGuid():N}.db");

    [Fact]
    public void UpgradeKeepsQueuedVideoAndCanChangeQualityBeforeStart()
    {
        using (SqliteConnection connection = new($"Data Source={_path};Pooling=False"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE youtube_download_jobs (
                    id INTEGER PRIMARY KEY AUTOINCREMENT, video_id TEXT NOT NULL UNIQUE,
                    quality INTEGER NOT NULL, started INTEGER NOT NULL DEFAULT 0,
                    network_retries INTEGER NOT NULL DEFAULT 0
                );
                INSERT INTO youtube_download_jobs (video_id, quality) VALUES ('video', 1);
                """;
            command.ExecuteNonQuery();
        }

        using ExonClientDatabase database = new(_path);
        YouTubeDownloadJobDetail migrated = Assert.Single(database.GetDetailedPendingYouTubeJobs());
        Assert.Equal("video", migrated.Title);
        Assert.Equal(migrated.Id, database.TryCreateYouTubeJob("video", 3, "Название"));
        Assert.Null(database.TryCreateYouTubeJob("video", 3));
        Assert.Null(database.TryCreateYouTubeJob("video", 1, updateQuality: false));
        Assert.Equal(3, database.StartYouTubeJob(migrated.Id)?.Quality);
        Assert.Null(database.TryCreateYouTubeJob("video", 1));
        Assert.Equal("Название", Assert.Single(database.GetDetailedPendingYouTubeJobs()).Title);
    }

    [Fact]
    public void PausedDownloadsAreVisibleButDoNotBlockTheQueueAfterRestart()
    {
        using ExonClientDatabase database = new(_path);
        int first = Assert.IsType<int>(database.TryCreateYouTubeJob("first", 1));
        int second = Assert.IsType<int>(database.TryCreateYouTubeJob("second", 1));
        Assert.True(database.SetYouTubeJobPaused(first, true));
        database.SetYouTubeJobTitle(first, "Первая запись");

        using ExonClientDatabase reopened = new(_path);
        Assert.Equal(second, Assert.Single(reopened.GetPendingYouTubeJobs()).Id);
        Assert.Null(reopened.StartYouTubeJob(first));
        Assert.False(reopened.TryRetryYouTubeJob(first, 1));
        Assert.True(reopened.GetDetailedPendingYouTubeJobs()[0].IsPaused);
        Assert.Equal("Первая запись", reopened.GetDetailedPendingYouTubeJobs()[0].Title);
        Assert.True(reopened.SetYouTubeJobPaused(first, false));
        Assert.Equal(first, reopened.GetPendingYouTubeJobs()[0].Id);
    }

    [Fact]
    public void MobileSessionWinsAndHostCookiesRemainSeparate()
    {
        IReadOnlyList<Cookie> cookies = YouTubeCookieFormatter.ToNetCookies([
            ("m.youtube.com", "SID=mobile; __Host-session=m"),
            ("www.youtube.com", "SID=guest; __Host-session=w"),
            ("youtube.com", "__Host-session=root"),
            ("other.example", "other=value")
        ]);

        Assert.Equal(4, cookies.Count);
        Assert.Equal("mobile", Assert.Single(cookies, cookie => cookie.Name == "SID").Value);
        string file = YouTubeCookieFormatter.FormatNetscapeFile(cookies, DateTimeOffset.UnixEpoch);
        Assert.Contains("m.youtube.com\tFALSE\t/\tTRUE\t2592000\t__Host-session\tm\n", file);
        Assert.Contains("www.youtube.com\tFALSE\t/\tTRUE\t2592000\t__Host-session\tw\n", file);
        Assert.DoesNotContain("guest", file);
    }

    public void Dispose()
    {
        using SqliteConnection connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            ForeignKeys = true
        }.ToString());
        SqliteConnection.ClearPool(connection);
        File.Delete(_path);
    }
}
