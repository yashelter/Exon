using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Exon.Core.Companion;
using Exon.Core.Domain;
using Exon.Core.Subsonic;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Exon.Core.Tests;

public sealed class CompanionIntegrationTests : IAsyncLifetime
{
    private readonly string _tempDbPath = Path.Combine(Path.GetTempPath(), $"companion_int_{Guid.NewGuid():N}.db");
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public async Task InitializeAsync()
    {
        _app = CompanionAppFactory.Create(
            new[] { "--urls", "http://127.0.0.1:0" },
            new Dictionary<string, string?>
            {
                ["EXON_DB_PATH"] = _tempDbPath,
                ["EXON_DELETE_ALLOWED_USERS"] = "admin, user2",
                ["EXON_MUSIC_DIR"] = string.Empty,
                ["NAVIDROME_AUTH_MODE"] = "AcceptAllForTesting",
                ["EXON_ADMIN_KEY"] = "secret-gpu-indexer-key"
            });

        await _app.StartAsync();
        var server = _app.Services.GetRequiredService<IServer>();
        var addresses = server.Features.Get<IServerAddressesFeature>()!.Addresses;
        _baseUrl = addresses.First().TrimEnd('/');
    }

    [Fact]
    public async Task CompanionApi_EndToEnd_IndexerUpload_BrotliDeltaDownload_AndTelemetrySync()
    {
        using var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.Brotli | DecompressionMethods.GZip
        };
        using var http = new HttpClient(handler);

        var creds = new SubsonicCredentials("https://music.example.com", "yashelter", "pass123");

        // 0. Verify unauthorized admin key is rejected
        var badIndexer = new CompanionApiClient(http);
        badIndexer.Configure(creds, customCompanionBaseUrl: _baseUrl, adminApiKey: "wrong-key");
        var wf = new byte[TrackAudioProfile.WaveformBarCount];
        Array.Fill(wf, (byte)180);
        var emb = new Half[TrackAudioProfile.EmbeddingDimensions];
        emb[0] = (Half)1.0f;
        var profile1 = new TrackAudioProfile(wf, emb, 126f, 0.78f, -7.1f, 0.99f);
        var profile2 = new TrackAudioProfile(wf, emb, 95f, 0.45f, -4.5f, 0.92f);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            badIndexer.UploadProfilesBatchAsync(new[] { ("sub-101", "path:a.flac", profile1) }));

        // 1. Valid admin key uploads 2 profiles
        var indexerClient = new CompanionApiClient(http);
        indexerClient.Configure(creds, customCompanionBaseUrl: _baseUrl, adminApiKey: "secret-gpu-indexer-key");

        var up1 = await indexerClient.UploadProfilesBatchAsync(new[]
        {
            ("sub-101", "path:electronic/song1.flac", profile1),
            ("sub-102", "path:ambient/song2.flac", profile2)
        });
        Assert.Equal(2, up1.UpsertedCount);
        Assert.Equal(2L, up1.LatestVersion);

        // 2. Android client fetches binary delta over real Kestrel HTTP + Brotli
        var mobileClient = new CompanionApiClient(http);
        mobileClient.Configure(creds, customCompanionBaseUrl: _baseUrl);

        var (vAfter1, delta1) = await mobileClient.FetchProfilesDeltaAsync(sinceVersion: 0);
        Assert.Equal(2L, vAfter1);
        Assert.Equal(2, delta1.Count);
        Assert.Equal("sub-101", delta1[0].SubsonicId);
        Assert.Equal(-7.1f, delta1[0].Profile.ReplayGainDb, precision: 2);

        // 3. Incremental delta sinceVersion=2 returns ONLY newly added track
        var up2 = await indexerClient.UploadProfilesBatchAsync(new[]
        {
            ("sub-103", "path:rock/song3.flac", profile1)
        });
        Assert.Equal(3L, up2.LatestVersion);

        var (vAfter2, delta2) = await mobileClient.FetchProfilesDeltaAsync(sinceVersion: 2);
        Assert.Equal(3L, vAfter2);
        Assert.Single(delta2);
        Assert.Equal("sub-103", delta2[0].SubsonicId);

        // 4. Telemetry batch + aggregated affinities
        await mobileClient.PushTelemetryBatchAsync(new[]
        {
            new TelemetryEventDto("sub-101", ListenEventType.CompletedPlay, 0.98f, 1_700_000_000L),
            new TelemetryEventDto("sub-101", ListenEventType.CompletedPlay, 1.00f, 1_700_000_500L),
            new TelemetryEventDto("sub-102", ListenEventType.EarlySkip, 0.05f, 1_700_000_900L)
        });

        var affinities = await mobileClient.FetchServerAffinitiesAsync();
        Assert.Equal(2, affinities.Count);
        Assert.Contains(affinities, a => a.TrackId == "nav:sub-101" && a.CompletedPlays == 2 && a.EarlySkips == 0);
        Assert.Contains(affinities, a => a.TrackId == "nav:sub-102" && a.CompletedPlays == 0 && a.EarlySkips == 1);
    }

    [Fact]
    public async Task TrackDeleteRequiresAllowlistedNavidromeUserAsync()
    {
        using HttpClient http = new();
        CompanionApiClient client = new(http);
        client.Configure(new SubsonicCredentials(_baseUrl, "guest", "pass"), _baseUrl);
        HttpRequestException denied = await Assert.ThrowsAsync<HttpRequestException>(() => client.DeleteTrackAsync("test"));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        client.Configure(new SubsonicCredentials(_baseUrl, "user2", "pass"), _baseUrl);
        TrackDeleteResultDto permitted = await client.DeleteTrackAsync("test");
        Assert.False(permitted.DeletedFileOnServer);
    }

    [Fact]
    public async Task SyncRejectsOversizePayloadAndExcessRequestsAsync()
    {
        using HttpClient http = new() { BaseAddress = new Uri(_baseUrl) };
        using ByteArrayContent content = new(new byte[300_000]);
        using HttpResponseMessage large = await http.PostAsync("/api/v1/telemetry/batch", content);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, large.StatusCode);
        for (int index = 0; index < 60; index++)
        {
            using HttpResponseMessage ignored = await http.GetAsync("/api/v1/profiles/delta");
        }
        using HttpResponseMessage limit = await http.GetAsync("/api/v1/profiles/delta");
        Assert.Equal(HttpStatusCode.TooManyRequests, limit.StatusCode);
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_tempDbPath))
            File.Delete(_tempDbPath);
    }
}
