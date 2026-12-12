using System.Net;
using Exon.Companion.Auth;
using Exon.Core.Companion;
using Exon.Core.Domain;
using Exon.Core.Subsonic;
using Exon.Indexer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;

namespace Exon.Core.Tests;

public sealed class SubsonicClientTests
{
    private static readonly SubsonicCredentials _credentials = new("https://server.invalid", "listener", "secret");

    [Fact]
    public async Task LibraryPaginationMapsPathsAndMatchesUnambiguousFilesAsync()
    {
        using HttpClient http = new(new Handler(request =>
        {
            string? offset = QueryHelpers.ParseQuery(request.RequestUri!.Query)["songOffset"];
            Assert.Equal("/rest/search3.view", request.RequestUri.AbsolutePath);
            Assert.True(offset is "0" or "500");
            IEnumerable<string> songs = Enumerable.Range(0, offset == "0" ? 500 : 1)
                .Select(i => $$"""{"id":"{{offset}}-{{i}}","title":"Track {{i}}","size":{{1000 + i}},"path":"{{offset}}/f{{i}}.flac"}""");
            return $$$$"""{"subsonic-response":{"status":"ok","searchResult3":{"song":[{{{{string.Join(",", songs)}}}}]}}}""";
        }));
        OpenSubsonicClient client = new(http, _credentials);
        IReadOnlyList<TrackDescriptor> tracks = await client.FetchFullLibraryAsync();
        Assert.Equal(501, tracks.Count);
        ServerTrackIndex index = new(tracks);
        Assert.Equal("500-0", index.Match(@"500\F0.flac", 1000)?.ExternalId);
        Assert.Equal("0-10", index.Match("01 - Track 10.flac", 1010)?.ExternalId);
        Assert.Null(index.Match("Track 0.flac", 1000));
    }

    [Fact]
    public async Task FavoritesScrobbleAndDirectStreamUseEscapedIdsAsync()
    {
        List<Uri> calls = new();
        using HttpClient http = new(new Handler(request =>
        {
            calls.Add(request.RequestUri!);
            return """{"subsonic-response":{"status":"ok"}}""";
        }));
        const string ID = "track &1";
        OpenSubsonicClient client = new(http, _credentials);
        await client.SetFavoriteAsync(ID, true);
        await client.SetFavoriteAsync(ID, false);
        await client.ScrobbleAsync(ID, DateTimeOffset.FromUnixTimeMilliseconds(12345));
        calls.Add(client.BuildStreamUri(ID));
        Assert.All(calls, uri => Assert.Equal(ID, QueryHelpers.ParseQuery(uri.Query)["id"].ToString()));
        Assert.Equal("/rest/star.view", calls[0].AbsolutePath);
        Assert.Equal("/rest/unstar.view", calls[1].AbsolutePath);
        Assert.Equal("/rest/scrobble.view", calls[2].AbsolutePath);
        Assert.Contains("time=12345", calls[2].Query);
        Assert.Contains("submission=true", calls[2].Query);
        Assert.Equal("/rest/stream.view", calls[3].AbsolutePath);
        Assert.Contains("format=raw", calls[3].Query);
        Assert.Contains("maxBitRate=0", calls[3].Query);
    }

    [Fact]
    public async Task CompanionReusesTokenAcrossRequestsAndRotatesOnReconfigureAsync()
    {
        int pingCount = 0;
        using HttpClient nav = new(new Handler(request =>
        {
            pingCount++;
            Assert.Equal("/rest/ping.view", request.RequestUri!.AbsolutePath);
            return """{"subsonic-response":{"status":"ok"}}""";
        }));
        using MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 10 });
        IConfiguration config = new ConfigurationBuilder().Build();
        List<HttpContext> contexts = new();
        using HttpClient http = new(new Handler(request =>
        {
            DefaultHttpContext context = new();
            foreach ((string key, IEnumerable<string> values) in request.Headers)
            {
                context.Request.Headers[key] = values.First();
            }
            contexts.Add(context);
            return "[]";
        }));

        CompanionApiClient client = new(http);
        client.Configure(_credentials);
        await client.FetchServerAffinitiesAsync();
        await client.FetchServerAffinitiesAsync();
        client.Configure(_credentials with { Password = "changed" });
        await client.FetchServerAffinitiesAsync();
        foreach (HttpContext context in contexts)
        {
            NavidromeTokenValidator validator = new(nav, config, cache);
            Assert.Equal(_credentials.Username, await validator.AuthenticateSubsonicUserAsync(context, CancellationToken.None));
        }
        Assert.Equal(2, pingCount);
    }

    private sealed class Handler(Func<HttpRequestMessage, string> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respond(request))
            });
        }
    }
}
