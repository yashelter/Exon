using System;
using System.Collections.Generic;

namespace Exon.Core.Domain;

/// <summary>
/// Strictly isolated functional sections of the Exon client.
/// Queues, playlists, favorites, and playback positions never bleed across sections.
/// </summary>
public enum MediaSection : byte
{
    Navidrome = 1,
    LocalStorage = 2,
    YouTube = 3
}

public enum RepeatMode : byte
{
    Off = 0,
    All = 1,
    One = 2
}

public enum ListenEventType : byte
{
    CompletedPlay = 1,
    EarlySkip = 2,
    ManualSwitch = 3
}

public enum PendingActionType : byte
{
    SetFavorite = 1,
    ScrobblePlay = 2,
    CreatePlaylist = 3,
    UpdatePlaylist = 4,
    DeletePlaylist = 5
}

public sealed record TrackDescriptor(
    string Id,
    MediaSection Section,
    string ExternalId,
    string Title,
    string Artist,
    string? Album,
    TimeSpan Duration,
    string? Codec,
    int? BitrateKbps,
    int? SampleRateHz,
    int? BitDepth,
    bool IsFavorite,
    int PlayCount,
    float? ReplayGainTrackDb,
    float? ReplayGainPeak,
    string? LocalFilePath,
    string? LocalVideoFilePath = null,
    string? CoverArtIdOrUrl = null,
    long FileSizeBytes = 0,
    long UpdatedAtUnix = 0)
{
    public bool IsDownloadedLocally => !string.IsNullOrWhiteSpace(LocalFilePath);

    public bool HasLocalVideo => !string.IsNullOrWhiteSpace(LocalVideoFilePath);

    public string QualityBadge
    {
        get
        {
            var codecUpper = string.IsNullOrWhiteSpace(Codec) ? "AUDIO" : Codec.ToUpperInvariant();
            if (BitDepth is > 0 && SampleRateHz is > 0)
            {
                var khz = SampleRateHz.Value / 1000.0;
                return $"{codecUpper} • {BitDepth}/{khz:0.#}kHz";
            }

            if (BitrateKbps is > 0)
            {
                return $"{codecUpper} • {BitrateKbps} kbps";
            }

            return codecUpper;
        }
    }

    public static string MakeId(MediaSection section, string externalId) => section switch
    {
        MediaSection.Navidrome => $"nav:{externalId}",
        MediaSection.LocalStorage => $"loc:{externalId}",
        MediaSection.YouTube => $"yt:{externalId}",
        _ => throw new ArgumentOutOfRangeException(nameof(section), section, null)
    };
}

public sealed record PlaylistSummary(
    string Id,
    MediaSection Section,
    string ExternalId,
    string Name,
    int TrackCount,
    TimeSpan TotalDuration,
    bool IsOfflinePinned,
    long UpdatedAtUnix);

public sealed record PlaylistDetail(
    PlaylistSummary Summary,
    IReadOnlyList<TrackDescriptor> Tracks);

public sealed record SectionPlaybackState(
    MediaSection Section,
    IReadOnlyList<string> QueueTrackIds,
    int CurrentIndex,
    string? CurrentTrackId,
    long PositionMs,
    float PlaybackSpeed,
    bool IsSmartOrderEnabled,
    RepeatMode RepeatMode,
    long UpdatedAtUnix)
{
    public static SectionPlaybackState CreateEmpty(MediaSection section) => new(
        Section: section,
        QueueTrackIds: Array.Empty<string>(),
        CurrentIndex: -1,
        CurrentTrackId: null,
        PositionMs: 0,
        PlaybackSpeed: 1.0f,
        IsSmartOrderEnabled: section == MediaSection.Navidrome,
        RepeatMode: RepeatMode.Off,
        UpdatedAtUnix: DateTimeOffset.UtcNow.ToUnixTimeSeconds());
}

public sealed record UserTrackAffinity(
    string TrackId,
    int CompletedPlays,
    int EarlySkips,
    float EmaCompletionRatio,
    long LastPlayedUnix);

public sealed record PendingSyncAction(
    long Id,
    PendingActionType ActionType,
    string TargetId,
    string PayloadJson,
    long CreatedAtUnix,
    int RetryCount);

public sealed record YouTubeDownloadRecord(
    string TrackId,
    string VideoId,
    string Title,
    string Author,
    long DurationMs,
    string AudioFilePath,
    string? VideoFilePath,
    long TotalBytes,
    long LastPositionMs,
    float PreferredSpeed,
    bool IsFullyWatched,
    long DownloadedAtUnix,
    long LastWatchedAtUnix);
