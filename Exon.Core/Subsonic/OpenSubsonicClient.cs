using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Exon.Core.Domain;

namespace Exon.Core.Subsonic;

public sealed record SubsonicCredentials(
    string ServerBaseUrl,
    string Username,
    string Password)
{
    public string NormalizedBaseUrl => ServerBaseUrl.Trim().TrimEnd('/');

    public (string Salt, string Token) CreateAuthToken(string? fixedSalt = null)
    {
        string salt = fixedSalt ?? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        byte[] bytes = Encoding.UTF8.GetBytes(Password + salt);
        string token = Convert.ToHexStringLower(MD5.HashData(bytes));
        return (salt, token);
    }
}

/// <summary>
/// AOT/Trimming-friendly OpenSubsonic client for Navidrome.
/// Defaults to Direct Play lossless streaming (maxBitRate=0, format=raw).
/// </summary>
public sealed class OpenSubsonicClient
{
    public const string ApiVersion = "1.16.1";
    public const string ClientName = "Exon";

    private readonly HttpClient _http;
    private SubsonicCredentials? _credentials;
    private string? _sessionSalt;

    public OpenSubsonicClient(HttpClient httpClient, SubsonicCredentials? credentials = null)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _credentials = credentials;
        if (credentials is not null)
            _sessionSalt = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
    }

    public SubsonicCredentials? Credentials => _credentials;

    public void Configure(SubsonicCredentials credentials)
    {
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _sessionSalt = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
    }

    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        var envelope = await GetEnvelopeAsync("ping.view", null, ct).ConfigureAwait(false);
        return string.Equals(envelope?.Status, "ok", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<List<TrackDescriptor>> FetchFullLibraryAsync(CancellationToken ct = default)
    {
        var all = new List<TrackDescriptor>(1024);
        const int pageSize = 500;
        int offset = 0;

        while (true)
        {
            var query = new Dictionary<string, string>
            {
                ["query"] = string.Empty,
                ["artistCount"] = "0",
                ["albumCount"] = "0",
                ["songCount"] = pageSize.ToString(CultureInfo.InvariantCulture),
                ["songOffset"] = offset.ToString(CultureInfo.InvariantCulture)
            };

            var env = await GetEnvelopeAsync("search3.view", query, ct).ConfigureAwait(false);
            var songs = env?.SearchResult3?.Song;
            if (songs is null || songs.Count == 0)
                break;

            foreach (var s in songs)
            {
                all.Add(MapSong(s));
            }

            if (songs.Count < pageSize)
                break;

            offset += songs.Count;
        }

        return all;
    }

    /// <summary>
    /// Retrieves the dedicated "Понравившиеся" (Starred) track list from Navidrome.
    /// </summary>
    public async Task<List<TrackDescriptor>> GetFavoritesAsync(CancellationToken ct = default)
    {
        var env = await GetEnvelopeAsync("getStarred2.view", null, ct).ConfigureAwait(false);
        var songs = env?.Starred2?.Song;
        if (songs is null || songs.Count == 0)
            return new List<TrackDescriptor>();

        var result = new List<TrackDescriptor>(songs.Count);
        foreach (var s in songs)
        {
            result.Add(MapSong(s) with { IsFavorite = true });
        }
        return result;
    }

    public async Task SetFavoriteAsync(string subsonicSongId, bool isFavorite, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subsonicSongId);
        string endpoint = isFavorite ? "star.view" : "unstar.view";
        await GetEnvelopeAsync(endpoint, new Dictionary<string, string> { ["id"] = subsonicSongId }, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Increments Navidrome's server-side playCount (submission=true) or updates "Now Playing" (submission=false).
    /// </summary>
    public async Task ScrobbleAsync(
        string subsonicSongId,
        DateTimeOffset playedAtUtc,
        bool submission = true,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subsonicSongId);
        var query = new Dictionary<string, string>
        {
            ["id"] = subsonicSongId,
            ["time"] = playedAtUtc.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            ["submission"] = submission ? "true" : "false"
        };
        await GetEnvelopeAsync("scrobble.view", query, ct).ConfigureAwait(false);
    }

    public async Task<List<PlaylistSummary>> GetPlaylistsAsync(CancellationToken ct = default)
    {
        var env = await GetEnvelopeAsync("getPlaylists.view", null, ct).ConfigureAwait(false);
        var playlists = env?.Playlists?.Playlist;
        if (playlists is null || playlists.Count == 0)
            return new List<PlaylistSummary>();

        var list = new List<PlaylistSummary>(playlists.Count);
        foreach (var p in playlists)
        {
            list.Add(MapPlaylistSummary(p));
        }
        return list;
    }

    public async Task<PlaylistDetail?> GetPlaylistAsync(string subsonicPlaylistId, CancellationToken ct = default)
    {
        var env = await GetEnvelopeAsync(
            "getPlaylist.view",
            new Dictionary<string, string> { ["id"] = subsonicPlaylistId },
            ct).ConfigureAwait(false);

        var pl = env?.Playlist;
        if (pl is null)
            return null;

        var tracks = new List<TrackDescriptor>(pl.Entry?.Count ?? 0);
        if (pl.Entry is not null)
        {
            foreach (var s in pl.Entry)
            {
                tracks.Add(MapSong(s));
            }
        }

        return new PlaylistDetail(MapPlaylistSummary(pl), tracks);
    }

    public async Task<PlaylistDetail?> CreatePlaylistAsync(
        string name,
        IReadOnlyList<string>? initialSubsonicSongIds = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var pairs = new List<(string Key, string Value)> { ("name", name) };
        if (initialSubsonicSongIds is not null)
        {
            foreach (var id in initialSubsonicSongIds)
                pairs.Add(("songId", id));
        }

        var env = await GetEnvelopeMultiParamAsync("createPlaylist.view", pairs, ct).ConfigureAwait(false);
        if (env?.Playlist is null)
            return null;

        var tracks = new List<TrackDescriptor>(env.Playlist.Entry?.Count ?? 0);
        if (env.Playlist.Entry is not null)
        {
            foreach (var s in env.Playlist.Entry)
                tracks.Add(MapSong(s));
        }

        return new PlaylistDetail(MapPlaylistSummary(env.Playlist), tracks);
    }

    public async Task UpdatePlaylistAsync(
        string subsonicPlaylistId,
        string? newName = null,
        IReadOnlyList<string>? songIdsToAdd = null,
        IReadOnlyList<int>? songIndexesToRemove = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subsonicPlaylistId);
        var pairs = new List<(string Key, string Value)> { ("playlistId", subsonicPlaylistId) };

        if (!string.IsNullOrWhiteSpace(newName))
            pairs.Add(("name", newName));

        if (songIdsToAdd is not null)
        {
            foreach (var id in songIdsToAdd)
                pairs.Add(("songIdToAdd", id));
        }

        if (songIndexesToRemove is not null)
        {
            foreach (var idx in songIndexesToRemove)
                pairs.Add(("songIndexToRemove", idx.ToString(CultureInfo.InvariantCulture)));
        }

        await GetEnvelopeMultiParamAsync("updatePlaylist.view", pairs, ct).ConfigureAwait(false);
    }

    public async Task DeletePlaylistAsync(string subsonicPlaylistId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subsonicPlaylistId);
        await GetEnvelopeAsync("deletePlaylist.view", new Dictionary<string, string> { ["id"] = subsonicPlaylistId }, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Builds a lossless Direct Play URI (maxBitRate=0, format=raw) so FLAC/Hi-Res streams untouched.
    /// </summary>
    public Uri BuildStreamUri(string subsonicSongId, int maxBitRateKbps = 0, string format = "raw")
    {
        var query = new List<(string, string)>
        {
            ("id", subsonicSongId),
            ("maxBitRate", maxBitRateKbps.ToString(CultureInfo.InvariantCulture)),
            ("format", maxBitRateKbps == 0 ? "raw" : format)
        };
        return BuildEndpointUri("stream.view", query, _sessionSalt);
    }

    public Uri BuildDownloadUri(string subsonicSongId)
        => BuildEndpointUri("download.view", new[] { ("id", subsonicSongId) }, _sessionSalt);

    public Uri BuildCoverArtUri(string coverArtId, int sizePx = 600)
        => BuildEndpointUri("getCoverArt.view", new[]
        {
            ("id", coverArtId),
            ("size", sizePx.ToString(CultureInfo.InvariantCulture))
        }, _sessionSalt);

    private async Task<SubsonicResponseBody?> GetEnvelopeAsync(
        string endpoint,
        IReadOnlyDictionary<string, string>? extraParams,
        CancellationToken ct)
    {
        var list = new List<(string, string)>();
        if (extraParams is not null)
        {
            foreach (var kvp in extraParams)
                list.Add((kvp.Key, kvp.Value));
        }
        return await GetEnvelopeMultiParamAsync(endpoint, list, ct).ConfigureAwait(false);
    }

    private async Task<SubsonicResponseBody?> GetEnvelopeMultiParamAsync(
        string endpoint,
        IReadOnlyList<(string Key, string Value)> extraParams,
        CancellationToken ct)
    {
        Uri uri = BuildEndpointUri(endpoint, extraParams);
        using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var root = await JsonSerializer.DeserializeAsync(
            stream,
            SubsonicJsonContext.Default.SubsonicRootDto,
            ct).ConfigureAwait(false);

        if (root?.Response is { Error: not null } errBody)
        {
            throw new InvalidOperationException(
                $"Navidrome Subsonic error {errBody.Error.Code}: {errBody.Error.Message}");
        }

        return root?.Response;
    }

    public Uri BuildEndpointUri(string endpoint, IReadOnlyList<(string Key, string Value)> extraParams)
        => BuildEndpointUri(endpoint, extraParams, fixedSalt: null);

    private Uri BuildEndpointUri(string endpoint, IReadOnlyList<(string Key, string Value)> extraParams, string? fixedSalt)
    {
        var creds = _credentials ?? throw new InvalidOperationException("Subsonic credentials are not configured.");
        var (salt, token) = creds.CreateAuthToken(fixedSalt);

        var sb = new StringBuilder(256);
        sb.Append(creds.NormalizedBaseUrl)
          .Append("/rest/")
          .Append(endpoint)
          .Append("?u=").Append(Uri.EscapeDataString(creds.Username))
          .Append("&t=").Append(token)
          .Append("&s=").Append(salt)
          .Append("&v=").Append(ApiVersion)
          .Append("&c=").Append(ClientName)
          .Append("&f=json");

        for (int i = 0; i < extraParams.Count; i++)
        {
            sb.Append('&')
              .Append(Uri.EscapeDataString(extraParams[i].Key))
              .Append('=')
              .Append(Uri.EscapeDataString(extraParams[i].Value));
        }

        return new Uri(sb.ToString());
    }

    public static string BuildMatchFingerprint(string? path, string title, string artist, int durationSec, long sizeBytes)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            string normalized = path.Replace('\\', '/').Trim().TrimStart('/').ToLowerInvariant();
            return $"path:{normalized}";
        }

        return $"meta:{artist.Trim().ToLowerInvariant()}|{title.Trim().ToLowerInvariant()}|{durationSec}|{sizeBytes}";
    }

    private static TrackDescriptor MapSong(SubsonicSongDto s)
    {
        float? rgTrack = s.ReplayGain?.TrackGain;
        float? rgPeak = s.ReplayGain?.TrackPeak;

        return new TrackDescriptor(
            Id: TrackDescriptor.MakeId(MediaSection.Navidrome, s.Id),
            Section: MediaSection.Navidrome,
            ExternalId: s.Id,
            Title: string.IsNullOrWhiteSpace(s.Title) ? "Без названия" : s.Title,
            Artist: string.IsNullOrWhiteSpace(s.Artist) ? "Неизвестный исполнитель" : s.Artist,
            Album: s.Album,
            Duration: TimeSpan.FromSeconds(Math.Max(0, s.Duration)),
            Codec: s.Suffix,
            BitrateKbps: s.BitRate,
            SampleRateHz: s.SamplingRate,
            BitDepth: s.BitDepth,
            IsFavorite: !string.IsNullOrWhiteSpace(s.Starred),
            PlayCount: s.PlayCount,
            ReplayGainTrackDb: rgTrack,
            ReplayGainPeak: rgPeak,
            LocalFilePath: null,
            LocalVideoFilePath: null,
            CoverArtIdOrUrl: s.CoverArt,
            FileSizeBytes: s.Size,
            UpdatedAtUnix: DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    private static PlaylistSummary MapPlaylistSummary(SubsonicPlaylistDto p) => new(
        Id: $"navpl:{p.Id}",
        Section: MediaSection.Navidrome,
        ExternalId: p.Id,
        Name: p.Name ?? "Плейлист",
        TrackCount: p.SongCount,
        TotalDuration: TimeSpan.FromSeconds(Math.Max(0, p.Duration)),
        IsOfflinePinned: false,
        UpdatedAtUnix: DateTimeOffset.UtcNow.ToUnixTimeSeconds());
}

public sealed class SubsonicRootDto
{
    [JsonPropertyName("subsonic-response")]
    public SubsonicResponseBody? Response { get; set; }
}

public sealed class SubsonicResponseBody
{
    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("error")]
    public SubsonicErrorDto? Error { get; set; }

    [JsonPropertyName("searchResult3")]
    public SubsonicSearchResult3Dto? SearchResult3 { get; set; }

    [JsonPropertyName("starred2")]
    public SubsonicStarred2Dto? Starred2 { get; set; }

    [JsonPropertyName("playlists")]
    public SubsonicPlaylistsContainerDto? Playlists { get; set; }

    [JsonPropertyName("playlist")]
    public SubsonicPlaylistDto? Playlist { get; set; }
}

public sealed class SubsonicErrorDto
{
    [JsonPropertyName("code")]
    public int Code { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }
}

public sealed class SubsonicSearchResult3Dto
{
    [JsonPropertyName("song")]
    public List<SubsonicSongDto>? Song { get; set; }
}

public sealed class SubsonicStarred2Dto
{
    [JsonPropertyName("song")]
    public List<SubsonicSongDto>? Song { get; set; }
}

public sealed class SubsonicPlaylistsContainerDto
{
    [JsonPropertyName("playlist")]
    public List<SubsonicPlaylistDto>? Playlist { get; set; }
}

public sealed class SubsonicPlaylistDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("songCount")]
    public int SongCount { get; set; }

    [JsonPropertyName("duration")]
    public int Duration { get; set; }

    [JsonPropertyName("entry")]
    public List<SubsonicSongDto>? Entry { get; set; }
}

public sealed class SubsonicSongDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("artist")]
    public string? Artist { get; set; }

    [JsonPropertyName("album")]
    public string? Album { get; set; }

    [JsonPropertyName("duration")]
    public int Duration { get; set; }

    [JsonPropertyName("bitRate")]
    public int? BitRate { get; set; }

    [JsonPropertyName("samplingRate")]
    public int? SamplingRate { get; set; }

    [JsonPropertyName("bitDepth")]
    public int? BitDepth { get; set; }

    [JsonPropertyName("suffix")]
    public string? Suffix { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("coverArt")]
    public string? CoverArt { get; set; }

    [JsonPropertyName("starred")]
    public string? Starred { get; set; }

    [JsonPropertyName("playCount")]
    public int PlayCount { get; set; }

    [JsonPropertyName("replayGain")]
    public SubsonicReplayGainDto? ReplayGain { get; set; }
}

public sealed class SubsonicReplayGainDto
{
    [JsonPropertyName("trackGain")]
    public float? TrackGain { get; set; }

    [JsonPropertyName("albumGain")]
    public float? AlbumGain { get; set; }

    [JsonPropertyName("trackPeak")]
    public float? TrackPeak { get; set; }

    [JsonPropertyName("albumPeak")]
    public float? AlbumPeak { get; set; }
}

[JsonSerializable(typeof(SubsonicRootDto))]
public partial class SubsonicJsonContext : JsonSerializerContext
{
}
