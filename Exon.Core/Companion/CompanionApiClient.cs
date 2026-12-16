using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Exon.Core.Domain;
using Exon.Core.Subsonic;

namespace Exon.Core.Companion;

public sealed record ProfileUpsertItemDto(
    string SubsonicId,
    string MatchFingerprint,
    string ProfileBase64);

public sealed record ProfileBatchUpsertRequest(
    IReadOnlyList<ProfileUpsertItemDto> Items);

public sealed record ProfileBatchUpsertResponse(
    int UpsertedCount,
    long LatestVersion);

public sealed record TelemetryEventDto(
    string SubsonicId,
    ListenEventType EventType,
    float ListenedRatio,
    long TimestampUnix);

public sealed record TelemetryBatchRequest(
    IReadOnlyList<TelemetryEventDto> Events);

public sealed record CompanionHealthDto(
    string Status,
    long IndexedProfileCount,
    long LatestVersion);

public sealed record TrackDeleteResultDto(
    bool DeletedFileOnServer,
    bool TriggeredNavidromeScan,
    string Message);

public sealed record TrackUploadResultDto(
    string SavedFileName,
    long BytesWritten,
    bool TriggeredNavidromeScan,
    string Message);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ProfileBatchUpsertRequest))]
[JsonSerializable(typeof(ProfileBatchUpsertResponse))]
[JsonSerializable(typeof(TelemetryBatchRequest))]
[JsonSerializable(typeof(CompanionHealthDto))]
[JsonSerializable(typeof(TrackDeleteResultDto))]
[JsonSerializable(typeof(TrackUploadResultDto))]
[JsonSerializable(typeof(List<UserTrackAffinity>))]
public partial class CompanionJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Client for Exon.Companion API mounted behind Caddy (e.g. https://domain.tld/exon).
/// Reuses existing Navidrome Subsonic credentials for transparent authentication.
/// </summary>
public sealed class CompanionApiClient
{
    private readonly HttpClient _http;
    private static readonly TimeSpan TOKEN_LIFETIME = TimeSpan.FromMinutes(10);
    private readonly object _authLock = new();
    private (string Salt, string Token) _session;
    private DateTimeOffset _expiresAt;
    private SubsonicCredentials? _credentials;
    private string? _companionBaseUrl;
    private string? _adminApiKey;

    public CompanionApiClient(HttpClient httpClient)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    public void Configure(SubsonicCredentials credentials, string? customCompanionBaseUrl = null, string? adminApiKey = null)
    {
        lock (_authLock)
        {
            _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
            _companionBaseUrl = string.IsNullOrWhiteSpace(customCompanionBaseUrl)
                ? $"{credentials.NormalizedBaseUrl}/exon"
                : customCompanionBaseUrl.Trim().TrimEnd('/');
            _adminApiKey = adminApiKey;
            _expiresAt = default;
        }
    }

    public async Task<CompanionHealthDto?> GetHealthAsync(CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Get, "/api/v1/health", includeAdminKey: false);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return null;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync(stream, CompanionJsonContext.Default.CompanionHealthDto, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads all new/updated 432-byte track profiles since the given monotonic version in one binary request.
    /// </summary>
    public async Task<(long LatestVersion, List<(string SubsonicId, string MatchFingerprint, long Version, TrackAudioProfile Profile)> Items)>
        FetchProfilesDeltaAsync(long sinceVersion, CancellationToken ct = default)
    {
        string path = $"/api/v1/profiles/delta?sinceVersion={sinceVersion.ToString(CultureInfo.InvariantCulture)}";
        using var req = CreateRequest(HttpMethod.Get, path, includeAdminKey: false);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        await using var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        await netStream.CopyToAsync(ms, ct).ConfigureAwait(false);
        ms.Position = 0;
        return TrackAudioProfile.ReadDeltaBatch(ms);
    }

    public async Task<ProfileBatchUpsertResponse> UploadProfilesBatchAsync(
        IReadOnlyList<(string SubsonicId, string MatchFingerprint, TrackAudioProfile Profile)> batch,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(batch);

        var items = new List<ProfileUpsertItemDto>(batch.Count);
        foreach (var entry in batch)
        {
            items.Add(new ProfileUpsertItemDto(
                entry.SubsonicId,
                entry.MatchFingerprint,
                Convert.ToBase64String(entry.Profile.ToBytes())));
        }

        string json = JsonSerializer.Serialize(
            new ProfileBatchUpsertRequest(items),
            CompanionJsonContext.Default.ProfileBatchUpsertRequest);

        using var req = CreateRequest(HttpMethod.Put, "/api/v1/admin/profiles", includeAdminKey: true);
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return (await JsonSerializer.DeserializeAsync(
            stream,
            CompanionJsonContext.Default.ProfileBatchUpsertResponse,
            ct).ConfigureAwait(false))!;
    }

    public async Task PushTelemetryBatchAsync(IReadOnlyList<TelemetryEventDto> events, CancellationToken ct = default)
    {
        if (events is null || events.Count == 0)
            return;

        string json = JsonSerializer.Serialize(
            new TelemetryBatchRequest(events),
            CompanionJsonContext.Default.TelemetryBatchRequest);

        using var req = CreateRequest(HttpMethod.Post, "/api/v1/telemetry/batch", includeAdminKey: false);
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<List<UserTrackAffinity>> FetchServerAffinitiesAsync(CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Get, "/api/v1/telemetry/affinities", includeAdminKey: false);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return (await JsonSerializer.DeserializeAsync(
            stream,
            CompanionJsonContext.Default.ListUserTrackAffinity,
            ct).ConfigureAwait(false)) ?? new List<UserTrackAffinity>();
    }

    public async Task<TrackDeleteResultDto> DeleteTrackAsync(string subsonicId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subsonicId);
        string encoded = Uri.EscapeDataString(subsonicId);
        using var req = CreateRequest(HttpMethod.Delete, $"/api/v1/tracks/{encoded}", includeAdminKey: false);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return (await JsonSerializer.DeserializeAsync(
            stream,
            CompanionJsonContext.Default.TrackDeleteResultDto,
            ct).ConfigureAwait(false))
            ?? new TrackDeleteResultDto(false, false, "Deleted from companion.");
    }

    public async Task<TrackUploadResultDto> UploadTrackAsync(
        string fileName,
        Stream audioStream,
        bool triggerScan = true,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(audioStream);

        string relativePath = $"/api/v1/tracks/upload?filename={Uri.EscapeDataString(fileName)}&scan={(triggerScan ? "true" : "false")}";
        using var req = CreateRequest(HttpMethod.Post, relativePath, includeAdminKey: false);
        using var content = new StreamContent(audioStream, bufferSize: 65_536);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        req.Content = content;

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return (await JsonSerializer.DeserializeAsync(
            stream,
            CompanionJsonContext.Default.TrackUploadResultDto,
            ct).ConfigureAwait(false))
            ?? new TrackUploadResultDto(fileName, 0L, triggerScan, "Uploaded.");
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativePath, bool includeAdminKey)
    {
        lock (_authLock)
        {
            if (_credentials is null || string.IsNullOrWhiteSpace(_companionBaseUrl))
            {
                throw new InvalidOperationException("CompanionApiClient is not configured.");
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (now >= _expiresAt)
            {
                _session = _credentials.CreateAuthToken();
                _expiresAt = now + TOKEN_LIFETIME;
            }

            HttpRequestMessage req = new(method, $"{_companionBaseUrl}{relativePath}");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
            req.Headers.Add("X-Subsonic-User", _credentials.Username);
            req.Headers.Add("X-Subsonic-Token", _session.Token);
            req.Headers.Add("X-Subsonic-Salt", _session.Salt);

            if (includeAdminKey && !string.IsNullOrWhiteSpace(_adminApiKey))
            {
                req.Headers.Add("X-Exon-Admin-Key", _adminApiKey);
            }

            return req;
        }
    }
}
