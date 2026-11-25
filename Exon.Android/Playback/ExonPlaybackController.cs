using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Android.Content;
using Android.OS;
using AndroidX.Media3.Common;
using AndroidX.Media3.Database;
using AndroidX.Media3.DataSource;
using AndroidX.Media3.DataSource.Cache;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Source;
using Exon.Android.Audio;
using Exon.Android.Sections.Navidrome;
using Exon.Core.Domain;
using Exon.Core.SmartQueue;
using Exon.Core.Storage;
using Exon.Core.Subsonic;

namespace Exon.Android.Playback;

/// <summary>
/// Battery-first Media3 ExoPlayer controller:
/// - Hardware Audio Offload at 1.0x speed (main CPU sleeps while audio DSP decodes)
/// - 512 MB Burst Read-Ahead CacheDataSource so cellular/Wi-Fi radios return to idle quickly
/// - Bit-clean linear ReplayGain volume scaling with peak protection
/// - Gapless multi-item queue + MergingMediaSource for split video+audio YouTube files (zero FFmpeg)
/// - Automatic C.TrackTypeVideo disable on screen-off / background (outside PiP)
/// - Strict 3-section queue, speed, and millisecond position isolation
/// </summary>
public sealed class ExonPlaybackController : Java.Lang.Object, IPlayerListener
{
    private const long StreamCacheBytes = 512L * 1024L * 1024L; // 512 MB burst ring buffer
    private const int Media3PlayerStateIdle = 1;               // androidx.media3.common.Player.STATE_IDLE
    private const int Media3TransitionReasonAuto = 1;          // androidx.media3.common.Player.MEDIA_ITEM_TRANSITION_REASON_AUTO

    private readonly Context _context;
    private readonly ExonClientDatabase _db;
    private readonly OpenSubsonicClient _subsonic;
    private readonly NavidromeSyncService _navidromeSync;
    private readonly LocalWaveformExtractor _waveformExtractor;
    private readonly SmartQueueSelector _smartSelector;
    private readonly Handler _mainHandler;
    private readonly Action _youtubeCheckpointAction;

    private readonly SimpleCache _streamCache;
    private readonly CacheDataSource.Factory _cachedDataSourceFactory;
    private readonly DefaultDataSource.Factory _localDataSourceFactory;
    private readonly IExoPlayer _player;
    private readonly ScreenPowerReceiver _screenReceiver;

    private readonly List<TrackDescriptor> _activeQueue = new();
    private MediaSection _activeSection = MediaSection.Navidrome;
    private TrackDescriptor? _currentTrack;
    private long _trackStartedRealtimeMs;
    private bool _pendingManualSelectionFlag;
    private bool _isSmartOrderEnabled = true;
    private float _playbackSpeed = 1.0f;
    private RepeatMode _repeatMode = RepeatMode.Off;
    private bool _isReplayGainEnabled = true;
    private bool _isVideoSurfaceVisible;
    private bool _isScreenOn = true;

    public event Action? StateChanged;
    public event Action<TrackDescriptor?, TrackAudioProfile?>? CurrentTrackChanged;

    public IExoPlayer Player => _player;
    public MediaSection ActiveSection => _activeSection;
    public IReadOnlyList<TrackDescriptor> ActiveQueue => _activeQueue;
    public TrackDescriptor? CurrentTrack => _currentTrack;
    public bool IsSmartOrderEnabled => _isSmartOrderEnabled;
    public float PlaybackSpeed => _playbackSpeed;
    public RepeatMode RepeatMode => _repeatMode;
    public bool IsReplayGainEnabled
    {
        get => _isReplayGainEnabled;
        set
        {
            _isReplayGainEnabled = value;
            ApplyReplayGainForCurrentTrack();
            StateChanged?.Invoke();
        }
    }

    public ExonPlaybackController(
        Context context,
        ExonClientDatabase db,
        OpenSubsonicClient subsonic,
        NavidromeSyncService navidromeSync,
        LocalWaveformExtractor waveformExtractor,
        SmartQueueSelector smartSelector)
    {
        _context = context;
        _db = db;
        _subsonic = subsonic;
        _navidromeSync = navidromeSync;
        _waveformExtractor = waveformExtractor;
        _smartSelector = smartSelector;
        _mainHandler = new Handler(Looper.MainLooper!);
        _youtubeCheckpointAction = OnYouTubePositionCheckpoint;

        string cacheDir = Path.Combine(
            context.CacheDir?.AbsolutePath ?? Path.GetTempPath(),
            "exon_stream_burst_cache");
        Directory.CreateDirectory(cacheDir);

        var dbProvider = new StandaloneDatabaseProvider(context);
        var evictor = new LeastRecentlyUsedCacheEvictor(StreamCacheBytes);
        _streamCache = new SimpleCache(new Java.IO.File(cacheDir), evictor, dbProvider);

        var httpFactory = new DefaultHttpDataSource.Factory()
            .SetAllowCrossProtocolRedirects(true)
            .SetConnectTimeoutMs(15_000)
            .SetReadTimeoutMs(30_000)
            .SetUserAgent("Exon/1.0 (.NET 10 Android)");

        _localDataSourceFactory = new DefaultDataSource.Factory(context, httpFactory);
        _cachedDataSourceFactory = new CacheDataSource.Factory()
            .SetCache(_streamCache)
            .SetUpstreamDataSourceFactory(_localDataSourceFactory)
            .SetFlags(CacheDataSource.FlagIgnoreCacheOnError);

        var audioAttrs = new AudioAttributes.Builder()
            .SetUsage(C.UsageMedia)
            .SetContentType(C.AudioContentTypeMusic)
            .Build();

        _player = new ExoPlayerBuilder(context)
            .SetMediaSourceFactory(new DefaultMediaSourceFactory(_cachedDataSourceFactory))
            .SetAudioAttributes(audioAttrs, true)
            .SetHandleAudioBecomingNoisy(true) // Auto-pause when Bluetooth/wired headphones disconnect
            .SetWakeMode(C.WakeModeNetwork)
            .Build();

        _player.AddListener(this);

        _screenReceiver = new ScreenPowerReceiver(this);
        var filter = new IntentFilter();
        filter.AddAction(Intent.ActionScreenOff);
        filter.AddAction(Intent.ActionScreenOn);
        context.RegisterReceiver(_screenReceiver, filter);

        ApplyBatteryTrackSelectionPolicy();
        RestoreSectionState(MediaSection.Navidrome, autoPlay: false);
    }

    public (long PositionMs, long DurationMs, bool IsPlaying) GetLiveProgress()
    {
        long dur = Math.Max(_player.Duration, (long)(_currentTrack?.Duration.TotalMilliseconds ?? 1));
        long pos = Math.Max(0L, _player.CurrentPosition);
        return (pos, Math.Max(1L, dur), _player.IsPlaying);
    }

    /// <summary>
    /// Switches strictly between Navidrome, LocalStorage, and YouTube,
    /// persisting the outgoing section's exact queue and millisecond position and restoring the target section.
    /// </summary>
    public void SwitchSection(MediaSection targetSection)
    {
        if (_activeSection == targetSection)
            return;

        PersistCurrentSectionState();
        _player.Pause();
        RestoreSectionState(targetSection, autoPlay: false);
    }

    public void PlayFromList(
        MediaSection section,
        IReadOnlyList<TrackDescriptor> pool,
        int startIndex,
        bool enableSmartOrder)
    {
        if (pool.Count == 0)
            return;

        if (_activeSection != section)
            PersistCurrentSectionState();

        _activeSection = section;
        _isSmartOrderEnabled = enableSmartOrder;
        _pendingManualSelectionFlag = true;

        startIndex = Math.Clamp(startIndex, 0, pool.Count - 1);
        var anchor = pool[startIndex];

        _activeQueue.Clear();
        if (enableSmartOrder)
        {
            var profiles = _db.GetProfilesForSection(section);
            var affinities = _db.GetAllAffinities();
            profiles.TryGetValue(anchor.Id, out var anchorProf);
            _smartSelector.SeedFromAnchorTrack(anchor, anchorProf);

            _activeQueue.Add(anchor);
            var orderedNext = _smartSelector.SelectNextTracks(pool, profiles, affinities, anchor, count: Math.Min(35, pool.Count - 1));
            _activeQueue.AddRange(orderedNext);
        }
        else
        {
            for (int i = startIndex; i < pool.Count; i++)
                _activeQueue.Add(pool[i]);
            for (int i = 0; i < startIndex; i++)
                _activeQueue.Add(pool[i]);
        }

        long initialPosMs = 0L;
        if (section == MediaSection.YouTube)
        {
            var ytRec = _db.GetYouTubeDownload(anchor.Id);
            if (ytRec is not null)
            {
                if (ytRec.LastPositionMs > 3_000 && ytRec.LastPositionMs < ytRec.DurationMs - 5_000)
                    initialPosMs = ytRec.LastPositionMs;
                _playbackSpeed = Math.Clamp(ytRec.PreferredSpeed, 0.5f, 2.5f);
            }
        }
        else
        {
            _playbackSpeed = 1.0f;
        }

        StartMediaServiceIfNeeded();
        LoadActiveQueueIntoExoPlayer(startIndex: 0, startPositionMs: initialPosMs, playWhenReady: true);
        PersistCurrentSectionState();
    }

    public void ToggleSmartOrder()
    {
        _isSmartOrderEnabled = !_isSmartOrderEnabled;
        if (_isSmartOrderEnabled && _currentTrack is not null)
        {
            ReplenishSmartQueueTail();
        }
        PersistCurrentSectionState();
        StateChanged?.Invoke();
    }

    public void SetPlaybackSpeed(float speed)
    {
        _playbackSpeed = Math.Clamp(speed, 0.5f, 2.5f);
        _player.PlaybackParameters = new PlaybackParameters(_playbackSpeed, 1.0f);
        ApplyBatteryTrackSelectionPolicy();

        if (_activeSection == MediaSection.YouTube && _currentTrack is not null)
        {
            _db.UpdateYouTubeProgress(_currentTrack.Id, _player.CurrentPosition, _player.Duration, _playbackSpeed);
        }

        PersistCurrentSectionState();
        StateChanged?.Invoke();
    }

    public void TogglePlayPause()
    {
        if (_player.IsPlaying)
        {
            _player.Pause();
            PersistCurrentSectionState();
        }
        else
        {
            StartMediaServiceIfNeeded();
            if (_player.PlaybackState == Media3PlayerStateIdle && _activeQueue.Count > 0)
                _player.Prepare();
            _player.Play();
        }
        StateChanged?.Invoke();
    }

    public void SeekTo(long positionMs)
    {
        _player.SeekTo(Math.Max(0L, positionMs));
        if (_activeSection == MediaSection.YouTube && _currentTrack is not null)
        {
            _db.UpdateYouTubeProgress(_currentTrack.Id, positionMs, _player.Duration, _playbackSpeed);
        }
    }

    public void SkipNext()
    {
        _pendingManualSelectionFlag = false; // User pressed Next -> counts as EarlySkip if within < 20s!
        if (_player.HasNextMediaItem)
        {
            _player.SeekToNextMediaItem();
        }
        else if (_isSmartOrderEnabled)
        {
            ReplenishSmartQueueTail();
            if (_player.HasNextMediaItem)
                _player.SeekToNextMediaItem();
        }
    }

    public void SkipPrevious()
    {
        if (_player.CurrentPosition > 4_000)
        {
            _player.SeekTo(0);
            return;
        }

        _pendingManualSelectionFlag = true;
        if (_player.HasPreviousMediaItem)
            _player.SeekToPreviousMediaItem();
        else
            _player.SeekTo(0);
    }

    public async System.Threading.Tasks.Task ToggleCurrentFavoriteAsync()
    {
        if (_currentTrack is null)
            return;

        await ToggleFavoriteForTrackAsync(_currentTrack);
    }

    public async System.Threading.Tasks.Task ToggleFavoriteForTrackAsync(TrackDescriptor track)
    {
        bool nextFav = !track.IsFavorite;
        if (track.Section == MediaSection.Navidrome)
        {
            await _navidromeSync.ToggleFavoriteAsync(track);
        }
        else
        {
            _db.SetTrackFavorite(track.Id, nextFav);
        }

        for (int i = 0; i < _activeQueue.Count; i++)
        {
            if (_activeQueue[i].Id == track.Id)
                _activeQueue[i] = _activeQueue[i] with { IsFavorite = nextFav };
        }

        if (_currentTrack?.Id == track.Id)
        {
            _currentTrack = _currentTrack with { IsFavorite = nextFav };
            ExonMediaSessionService.NotifyFavoriteStateChanged(_currentTrack.IsFavorite);
        }

        StateChanged?.Invoke();
    }

    /// <summary>
    /// Called by MainActivity on Start/Stop/PiP transitions.
    /// Disables C.TrackTypeVideo immediately when video is not visible so 0% battery is spent decoding hidden video frames.
    /// </summary>
    public void SetVideoSurfaceVisible(bool isVisibleOrInPip)
    {
        if (_isVideoSurfaceVisible == isVisibleOrInPip)
            return;

        _isVideoSurfaceVisible = isVisibleOrInPip;
        ApplyBatteryTrackSelectionPolicy();
    }

    private void OnScreenPowerChanged(bool isScreenOn)
    {
        _isScreenOn = isScreenOn;
        ApplyBatteryTrackSelectionPolicy();
        if (!isScreenOn)
            PersistCurrentSectionState();
    }

    private void ApplyBatteryTrackSelectionPolicy()
    {
        bool shouldDecodeVideo = _activeSection == MediaSection.YouTube
            && _currentTrack is { HasLocalVideo: true }
            && _isVideoSurfaceVisible
            && _isScreenOn;

        bool canUseHardwareAudioOffload = Math.Abs(_playbackSpeed - 1.0f) < 0.01f && !shouldDecodeVideo;

        var offloadPrefs = new TrackSelectionParameters.AudioOffloadPreferences.Builder()
            .SetAudioOffloadMode(canUseHardwareAudioOffload
                ? TrackSelectionParameters.AudioOffloadPreferences.AudioOffloadModeEnabled
                : TrackSelectionParameters.AudioOffloadPreferences.AudioOffloadModeDisabled)
            .SetIsGaplessSupportRequired(true)
            .SetIsSpeedChangeSupportRequired(false)
            .Build();

        var updatedParams = _player.TrackSelectionParameters
            .BuildUpon()
            .SetTrackTypeDisabled(C.TrackTypeVideo, !shouldDecodeVideo)
            .SetAudioOffloadPreferences(offloadPrefs)
            .Build();

        _player.TrackSelectionParameters = updatedParams;
    }

    public void OnMediaItemTransition(MediaItem? mediaItem, int reason)
    {
        long nowRealtime = SystemClock.ElapsedRealtime();
        long listenedMs = _trackStartedRealtimeMs > 0 ? Math.Max(0L, nowRealtime - _trackStartedRealtimeMs) : 0L;

        // Evaluate listen vs early-skip on the outgoing track
        if (_currentTrack is not null && listenedMs > 500)
        {
            var prevProfile = _db.GetTrackProfile(_currentTrack.Id);
            bool wasNaturalCompletion = reason == Media3TransitionReasonAuto;
            TimeSpan effectiveListened = wasNaturalCompletion
                ? _currentTrack.Duration
                : TimeSpan.FromMilliseconds(listenedMs);

            var eventType = _smartSelector.RecordTransition(
                _currentTrack,
                prevProfile,
                effectiveListened,
                isManualUserSelectionOfSpecificTrack: _pendingManualSelectionFlag);

            float ratio = _currentTrack.Duration.TotalMilliseconds > 0
                ? (float)(effectiveListened.TotalMilliseconds / _currentTrack.Duration.TotalMilliseconds)
                : 1f;

            int newPlayCount = _db.RecordListenOutcome(_currentTrack, eventType, ratio);
            UpdateQueueTrackPlayCount(_currentTrack.Id, newPlayCount);

            if (eventType == ListenEventType.CompletedPlay && _currentTrack.Section == MediaSection.Navidrome)
            {
                string subId = _currentTrack.ExternalId;
                _ = System.Threading.Tasks.Task.Run(async () =>
                {
                    try
                    {
                        await _subsonic.ScrobbleAsync(subId, DateTimeOffset.UtcNow, submission: true);
                    }
                    catch
                    {
                        _db.EnqueuePendingSyncAction(
                            PendingActionType.ScrobblePlay,
                            subId,
                            DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
                    }
                });
            }

            // If user early-skipped in Smart Order mode, immediately re-rank upcoming unplayed items!
            if (eventType == ListenEventType.EarlySkip && _isSmartOrderEnabled)
            {
                RerankUpcomingSmartItems();
            }
        }

        _pendingManualSelectionFlag = false;
        _trackStartedRealtimeMs = nowRealtime;

        int idx = _player.CurrentMediaItemIndex;
        _currentTrack = idx >= 0 && idx < _activeQueue.Count ? _activeQueue[idx] : null;

        ApplyReplayGainForCurrentTrack();
        ApplyBatteryTrackSelectionPolicy();
        ExonMediaSessionService.NotifyFavoriteStateChanged(_currentTrack?.IsFavorite ?? false);

        if (_isSmartOrderEnabled && idx >= _activeQueue.Count - 3)
        {
            ReplenishSmartQueueTail();
        }

        NotifyCurrentTrackAndWaveformAsync(_currentTrack);
        ScheduleYouTubeCheckpoint();
        PersistCurrentSectionState();
        StateChanged?.Invoke();
    }

    public void OnIsPlayingChanged(bool isPlaying)
    {
        if (!isPlaying)
        {
            PersistCurrentSectionState();
        }
        ScheduleYouTubeCheckpoint();
        StateChanged?.Invoke();
    }

    private async void NotifyCurrentTrackAndWaveformAsync(TrackDescriptor? track)
    {
        if (track is null)
        {
            CurrentTrackChanged?.Invoke(null, null);
            return;
        }

        var profile = _db.GetTrackProfile(track.Id);
        CurrentTrackChanged?.Invoke(track, profile);

        if (profile is null && !string.IsNullOrWhiteSpace(track.LocalFilePath))
        {
            var extracted = await _waveformExtractor.GetOrExtractAsync(track, CancellationToken.None);
            if (extracted is not null && _currentTrack?.Id == track.Id)
            {
                _mainHandler.Post(() => CurrentTrackChanged?.Invoke(_currentTrack, extracted));
            }
        }
    }

    private void ApplyReplayGainForCurrentTrack()
    {
        if (_currentTrack is null || _activeSection == MediaSection.YouTube)
        {
            _player.Volume = 1.0f;
            return;
        }

        float? rgDb = _currentTrack.ReplayGainTrackDb;
        float? rgPeak = _currentTrack.ReplayGainPeak;

        if (rgDb is null)
        {
            var prof = _db.GetTrackProfile(_currentTrack.Id);
            if (prof is not null && prof.ReplayGainDb != 0f)
            {
                rgDb = prof.ReplayGainDb;
                rgPeak = prof.ReplayGainPeak;
            }
        }

        _player.Volume = ReplayGainCalculator.CalculateLinearVolume(
            rgDb,
            rgPeak,
            preampDb: 0f,
            enableReplayGain: _isReplayGainEnabled);
    }

    private void ReplenishSmartQueueTail()
    {
        var pool = _db.GetTracks(_activeSection);
        if (pool.Count <= 1)
            return;

        var profiles = _db.GetProfilesForSection(_activeSection);
        var affinities = _db.GetAllAffinities();
        var nextBatch = _smartSelector.SelectNextTracks(pool, profiles, affinities, _currentTrack, count: 12);

        foreach (var item in nextBatch)
        {
            if (_activeQueue.Count > 0 && _activeQueue[^1].Id == item.Id)
                continue;

            _activeQueue.Add(item);
            _player.AddMediaSource(BuildMediaSource(item));
        }
    }

    private void RerankUpcomingSmartItems()
    {
        int curIdx = _player.CurrentMediaItemIndex;
        if (curIdx < 0 || curIdx >= _activeQueue.Count - 1)
            return;

        var pool = _db.GetTracks(_activeSection);
        var profiles = _db.GetProfilesForSection(_activeSection);
        var affinities = _db.GetAllAffinities();
        var anchor = _activeQueue[curIdx];

        var freshTail = _smartSelector.SelectNextTracks(pool, profiles, affinities, anchor, count: 15);
        if (freshTail.Count == 0)
            return;

        // Trim old upcoming tail and replace seamlessly without interrupting current track!
        int removeFrom = curIdx + 1;
        if (removeFrom < _activeQueue.Count)
        {
            _player.RemoveMediaItems(removeFrom, _activeQueue.Count);
            _activeQueue.RemoveRange(removeFrom, _activeQueue.Count - removeFrom);
        }

        foreach (var t in freshTail)
        {
            _activeQueue.Add(t);
            _player.AddMediaSource(BuildMediaSource(t));
        }
    }

    private void LoadActiveQueueIntoExoPlayer(int startIndex, long startPositionMs, bool playWhenReady)
    {
        _player.Stop();
        _player.ClearMediaItems();

        if (_activeQueue.Count == 0)
        {
            _currentTrack = null;
            CurrentTrackChanged?.Invoke(null, null);
            StateChanged?.Invoke();
            return;
        }

        var sources = new List<IMediaSource>(_activeQueue.Count);
        foreach (var track in _activeQueue)
        {
            sources.Add(BuildMediaSource(track));
        }

        startIndex = Math.Clamp(startIndex, 0, sources.Count - 1);
        _currentTrack = _activeQueue[startIndex];
        _trackStartedRealtimeMs = SystemClock.ElapsedRealtime();

        _player.PlaybackParameters = new PlaybackParameters(_playbackSpeed, 1.0f);
        _player.SetMediaSources(sources, startIndex, Math.Max(0L, startPositionMs));
        ApplyReplayGainForCurrentTrack();
        ApplyBatteryTrackSelectionPolicy();
        _player.PlayWhenReady = playWhenReady;
        _player.Prepare();

        ExonMediaSessionService.NotifyFavoriteStateChanged(_currentTrack.IsFavorite);
        NotifyCurrentTrackAndWaveformAsync(_currentTrack);
        ScheduleYouTubeCheckpoint();
        StateChanged?.Invoke();
    }

    private IMediaSource BuildMediaSource(TrackDescriptor track)
    {
        var metadataBuilder = new MediaMetadata.Builder()
            .SetTitle(track.Title)
            .SetArtist(track.Artist)
            .SetAlbumTitle(track.Album ?? track.Section.ToString());

        if (!string.IsNullOrWhiteSpace(track.CoverArtIdOrUrl))
        {
            global::Android.Net.Uri? artUri = null;
            if (track.CoverArtIdOrUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                artUri = global::Android.Net.Uri.Parse(track.CoverArtIdOrUrl);
            else if (track.Section == MediaSection.Navidrome && _subsonic.Credentials is not null)
                artUri = global::Android.Net.Uri.Parse(_subsonic.BuildCoverArtUri(track.CoverArtIdOrUrl).ToString());

            if (artUri is not null)
                metadataBuilder.SetArtworkUri(artUri);
        }

        var metadata = metadataBuilder.Build();

        // 1. YouTube split video + audio local files -> MergingMediaSource (0% FFmpeg battery cost!)
        if (track.Section == MediaSection.YouTube &&
            !string.IsNullOrWhiteSpace(track.LocalVideoFilePath) &&
            File.Exists(track.LocalVideoFilePath) &&
            !string.IsNullOrWhiteSpace(track.LocalFilePath) &&
            File.Exists(track.LocalFilePath))
        {
            var localFactory = new ProgressiveMediaSource.Factory(_localDataSourceFactory);
            var videoItem = new MediaItem.Builder()
                .SetMediaId(track.Id)
                .SetUri(global::Android.Net.Uri.FromFile(new Java.IO.File(track.LocalVideoFilePath)))
                .SetMediaMetadata(metadata)
                .Build();
            var audioItem = new MediaItem.Builder()
                .SetMediaId($"{track.Id}:audio")
                .SetUri(global::Android.Net.Uri.FromFile(new Java.IO.File(track.LocalFilePath)))
                .Build();

            return new MergingMediaSource(
                localFactory.CreateMediaSource(videoItem),
                localFactory.CreateMediaSource(audioItem));
        }

        // 2. Local or offline-downloaded file -> direct local ProgressiveMediaSource (zero network radio wakeup!)
        if (!string.IsNullOrWhiteSpace(track.LocalFilePath) && File.Exists(track.LocalFilePath))
        {
            var localItem = new MediaItem.Builder()
                .SetMediaId(track.Id)
                .SetUri(global::Android.Net.Uri.FromFile(new Java.IO.File(track.LocalFilePath)))
                .SetMediaMetadata(metadata)
                .Build();
            return new ProgressiveMediaSource.Factory(_localDataSourceFactory).CreateMediaSource(localItem);
        }

        // 3. Navidrome lossless Direct Play stream -> Burst Read-Ahead CacheDataSource
        Uri streamUri = _subsonic.BuildStreamUri(track.ExternalId, maxBitRateKbps: 0, format: "raw");
        var netItem = new MediaItem.Builder()
            .SetMediaId(track.Id)
            .SetUri(global::Android.Net.Uri.Parse(streamUri.ToString()))
            .SetCustomCacheKey(track.Id) // Stable cache key independent of random Subsonic salt!
            .SetMediaMetadata(metadata)
            .Build();

        return new ProgressiveMediaSource.Factory(_cachedDataSourceFactory).CreateMediaSource(netItem);
    }

    private void PersistCurrentSectionState()
    {
        int curIdx = _player.CurrentMediaItemIndex;
        long posMs = Math.Max(0L, _player.CurrentPosition);

        if (_activeSection == MediaSection.YouTube && _currentTrack is not null)
        {
            _db.UpdateYouTubeProgress(_currentTrack.Id, posMs, _player.Duration, _playbackSpeed);
        }

        var state = new SectionPlaybackState(
            Section: _activeSection,
            QueueTrackIds: _activeQueue.Select(t => t.Id).ToList(),
            CurrentIndex: curIdx,
            CurrentTrackId: _currentTrack?.Id,
            PositionMs: posMs,
            PlaybackSpeed: _playbackSpeed,
            IsSmartOrderEnabled: _isSmartOrderEnabled,
            RepeatMode: _repeatMode,
            UpdatedAtUnix: DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        _db.SaveSectionPlaybackState(state);
    }

    private void RestoreSectionState(MediaSection section, bool autoPlay)
    {
        _activeSection = section;
        var saved = _db.GetSectionPlaybackState(section);
        _isSmartOrderEnabled = saved.IsSmartOrderEnabled;
        _playbackSpeed = Math.Clamp(saved.PlaybackSpeed <= 0f ? 1.0f : saved.PlaybackSpeed, 0.5f, 2.5f);
        _repeatMode = saved.RepeatMode;

        _activeQueue.Clear();
        if (saved.QueueTrackIds.Count > 0)
        {
            var byId = _db.GetTracks(section).ToDictionary(t => t.Id, StringComparer.Ordinal);
            foreach (var id in saved.QueueTrackIds)
            {
                if (byId.TryGetValue(id, out var tr))
                    _activeQueue.Add(tr);
            }
        }

        int idx = _activeQueue.Count > 0 ? Math.Clamp(saved.CurrentIndex, 0, _activeQueue.Count - 1) : -1;
        LoadActiveQueueIntoExoPlayer(idx >= 0 ? idx : 0, saved.PositionMs, playWhenReady: autoPlay);
    }

    private void UpdateQueueTrackPlayCount(string trackId, int newPlayCount)
    {
        for (int i = 0; i < _activeQueue.Count; i++)
        {
            if (_activeQueue[i].Id == trackId)
                _activeQueue[i] = _activeQueue[i] with { PlayCount = newPlayCount };
        }
    }

    private void ScheduleYouTubeCheckpoint()
    {
        _mainHandler.RemoveCallbacks(_youtubeCheckpointAction);
        if (_activeSection == MediaSection.YouTube && _player.IsPlaying && _currentTrack is not null)
        {
            _mainHandler.PostDelayed(_youtubeCheckpointAction, 5_000L);
        }
    }

    private void OnYouTubePositionCheckpoint()
    {
        if (_activeSection == MediaSection.YouTube && _currentTrack is not null)
        {
            _db.UpdateYouTubeProgress(_currentTrack.Id, _player.CurrentPosition, _player.Duration, _playbackSpeed);
        }
        ScheduleYouTubeCheckpoint();
    }

    private void StartMediaServiceIfNeeded()
    {
        try
        {
            var intent = new Intent(_context, typeof(ExonMediaSessionService));
            _context.StartForegroundService(intent);
        }
        catch
        {
            // Ignore when started in restricted test context
        }
    }

    private sealed class ScreenPowerReceiver : BroadcastReceiver
    {
        private readonly ExonPlaybackController _owner;
        public ScreenPowerReceiver(ExonPlaybackController owner) => _owner = owner;

        public override void OnReceive(Context? context, Intent? intent)
        {
            string? action = intent?.Action;
            if (action == Intent.ActionScreenOff)
                _owner.OnScreenPowerChanged(false);
            else if (action == Intent.ActionScreenOn)
                _owner.OnScreenPowerChanged(true);
        }
    }
}
