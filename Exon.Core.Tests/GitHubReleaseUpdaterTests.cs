using System.Net;
using System.Text;
using Exon.Core.Updates;

namespace Exon.Core.Tests;

public sealed class GitHubReleaseUpdaterTests
{
    [Theory]
    [InlineData("v1.2.3", 1, 2, 3)]
    [InlineData("V1.10.0", 1, 10, 0)]
    [InlineData("1.2.3+build", 1, 2, 3)]
    public void ParseVersion_HandlesReleaseTags(string value, int major, int minor, int patch)
    {
        Assert.True(GitHubReleaseUpdater.TryParseVersion(value, out Version version));
        Assert.Equal(new Version(major, minor, patch), version);
    }

    [Fact]
    public async Task CheckAsync_PicksNewestReadyStableReleaseAsync()
    {
        const string RESPONSE = """
            [
              {"tag_name":"v3.0.0","draft":true,"assets":[]},
              {"tag_name":"v2.0.0","prerelease":true,"assets":[]},
              {"tag_name":"v1.4.0","assets":[]},
              {"tag_name":"v1.3.0","assets":[{"name":"unrelated.apk","url":"https://api.github.com/asset/1","size":20}]},
              {"tag_name":"v1.2.0","assets":[{"name":"Exon-v1.2.0-android.apk","url":"https://api.github.com/repos/yashelter/Exon/releases/assets/2","size":20}]},
              {"tag_name":"v1.1.0","assets":[{"name":"Exon-v1.1.0-android.apk","url":"https://api.github.com/repos/yashelter/Exon/releases/assets/3","size":20}]}
            ]
            """;
        using HttpClient http = new(new FakeHandler(request =>
        {
            Assert.NotEmpty(request.Headers.UserAgent);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(RESPONSE) };
        }));
        AvailableRelease? release = await new GitHubReleaseUpdater(http)
            .CheckAsync("yashelter/Exon", "1.0.0", CancellationToken.None);
        Assert.Equal("v1.2.0", release?.Tag);
    }

    [Fact]
    public async Task CheckAsync_UsesWebFallbackOnApiRateLimitAsync()
    {
        using HttpClient http = new(new FakeHandler(request =>
        {
            if (request.RequestUri!.Host == "api.github.com")
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            if (request.Method == HttpMethod.Head)
            {
                Assert.EndsWith("Exon-v1.2.0-android.apk", request.RequestUri.AbsolutePath);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[20]) };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://github.com/yashelter/Exon/releases/tag/v1.2.0")
            };
        }));

        AvailableRelease? release = await new GitHubReleaseUpdater(http)
            .CheckAsync("yashelter/Exon", "1.0.0", CancellationToken.None);
        Assert.Equal("v1.2.0", release?.Tag);
        Assert.Equal(20, release?.Asset.Size);
    }

    [Theory]
    [InlineData(4, true)]
    [InlineData(8, false)]
    public async Task DownloadAsync_PublishesOnlyCompleteAssetAsync(int expectedSize, bool success)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"exon-update-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "update.apk");
        try
        {
            await File.WriteAllTextAsync(path, "previous");
            using HttpClient http = new(new FakeHandler(request =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.ASCII.GetBytes("test")) }));
            GitHubReleaseUpdater updater = new(http);
            ReleaseAsset asset = new("Exon-v1.2.0-android.apk",
                "https://api.github.com/repos/yashelter/Exon/releases/assets/2", expectedSize);
            if (success)
            {
                await updater.DownloadAsync(asset, path, null, CancellationToken.None);
                Assert.Equal("test", await File.ReadAllTextAsync(path));
            }
            else
            {
                await Assert.ThrowsAsync<IOException>(() => updater.DownloadAsync(asset, path, null, CancellationToken.None));
                Assert.Equal("previous", await File.ReadAllTextAsync(path));
            }
            Assert.False(File.Exists(path + ".download"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
