using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.OS;
using Android.Util;
using AndroidX.Media3.Common;
using AndroidX.Media3.Database;
using AndroidX.Media3.DataSource;
using AndroidX.Media3.DataSource.Cache;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Source;
using AndroidX.Media3.Session;
using Exon.Android.Audio;
using Exon.Android.Diagnostics;
using Exon.Android.Sections.Navidrome;
using Exon.Android.UI;
using Exon.Core.Domain;
using Exon.Core.SmartQueue;
using Exon.Core.Storage;
using Exon.Core.Subsonic;
using Google.Common.Util.Concurrent;

namespace Exon.Android.Playback;

/// <summary>
/// Thread-safe, crash-proof Media3 ExoPlayer controller:
/// - Connects via Media3 MediaController so ExonMediaSessionService automatically posts and maintains
///   the system notification shade player (SeekBar, Cover Art, Title, Transport Controls) in background.
/// - Enforces strict MainLooper access on all IExoPlayer operations.
/// - Recovers gracefully in OnPlayerError (auto-fallback from hardware offload to standard PCM).
/// - Disables C.TrackTypeVideo on screen-off / background without touching audio sink on music tracks.
/// </summary>
public sealed class ExonPlaybackController : Java.Lang.Object, IPlayerListener
{
    private const long StreamCacheBytes = 512L * 1024L * 1024L;
    private const int Media3PlayerStateIdle = 1;
    private const int Media3TransitionReasonAuto = 1;

    private readonly Context _context;
    private readonly ExonClientDatabase _db;
    private readonly OpenSubsonicClient _subsonic;
    private readonly NavidromeSyncService _navidromeSync;
    private readonly LocalWaveformExtractor _waveformExtractor;
    private readonly CoverArtLoader _coverArtLoader;
    private readonly SmartQueueSelector _smartSelector;
    private readonly Handler _mainHandler;
    private readonly Action _youtubeCheckpointAction;

    private readonly SimpleCache _streamCache;
    private readonly CacheDataSource.Factory _cachedDataSourceFactory;
    private readonly DefaultDataSource.Factory _localDataSourceFactory;
    private readonly IExoPlayer _player;
    private readonly ScreenPowerReceiver _screenReceiver;
    private IListenableFuture? _mediaControllerFuture;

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
    private bool _disableAudioOffloadFallback;

    public event Action? StateChanged;
    public event Action? FavoriteChanged;
    public event Action<TrackDescriptor?, TrackAudioProfile?>? CurrentTrackChanged;
    public event Action<string>? PlaybackErrorOccurred;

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
            RunOnMainLooper(() =>
            {
                ApplyReplayGainForCurrentTrack();
                StateChanged?.Invoke();
            });
        }
    }

    public ExonPlaybackController(
        Context context,
        ExonClientDatabase db,
        OpenSubsonicClient subsonic,
        NavidromeSyncService navidromeSync,
        LocalWaveformExtractor waveformExtractor,
        CoverArtLoader coverArtLoader,
        SmartQueueSelector smartSelector)
    {
        _context = context;
        _db = db;
        _subsonic = subsonic;
        _navidromeSync = navidromeSync;
        _waveformExtractor = waveformExtractor;
        _coverArtLoader = coverArtLoader;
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
            .SetUserAgent("Exon/1.1 (.NET 10 Android)");

        _localDataSourceFactory = new DefaultDataSource.Factory(context, httpFactory!);
        _cachedDataSourceFactory = new CacheDataSource.Factory()
            .SetCache(_streamCache)
            .SetUpstreamDataSourceFactory(_localDataSourceFactory)
            .SetFlags(CacheDataSource.FlagIgnoreCacheOnError)!;

        var audioAttrs = new AudioAttributes.Builder()
            .SetUsage(C.UsageMedia)!
            .SetContentType(C.AudioContentTypeMusic)!
            .Build()!;

        _player = new ExoPlayerBuilder(context)
            .SetMediaSourceFactory(new DefaultMediaSourceFactory(_cachedDataSourceFactory))!
            .SetAudioAttributes(audioAttrs, true)!
            .SetHandleAudioBecomingNoisy(true)!
            .SetWakeMode(C.WakeModeNetwork)!
            .Build()!;

        _player.AddListener(this);

        _screenReceiver = new ScreenPowerReceiver(this);
        var filter = new IntentFilter();
        filter.AddAction(Intent.ActionScreenOff);
        filter.AddAction(Intent.ActionScreenOn);

        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            context.RegisterReceiver(_screenReceiver, filter, ReceiverFlags.NotExported);
        else
            context.RegisterReceiver(_screenReceiver, filter);

        RestoreSectionState(MediaSection.Navidrome, autoPlay: false);
    }

    /// <summary>
    /// Binds Media3 MediaController to ExonMediaSessionService so Android automatically displays
    /// the persistent MediaStyle notification (with Seekbar, Title, Cover Art, and Controls) in background.
    /// </summary>
    public void EnsureMediaSessionControllerConnected()
    {
        RunOnMainLooper(() =>
        {
            if (_mediaControllerFuture is not null)
                return;

            try
            {
                var comp = new ComponentName(_context, Java.Lang.Class.FromType(typeof(ExonMediaSessionService)));
                var token = new SessionToken(_context, comp);
                _mediaControllerFuture = new AndroidX.Media3.Session.MediaController.Builder(_context, token).BuildAsync();
            }
            catch (Exception ex)
            {
                Log.Warn("ExonPlayback", $"MediaController bind warning: {ex.Message}");
            }
        });
    }

    public (long PositionMs, long DurationMs, bool IsPlaying) GetLiveProgress()
    {
        TrackDescriptor? track = _currentTrack;
        if (track is null)
        {
            return (0L, 0L, false);
        }

        long trackDuration = (long)track.Duration.TotalMilliseconds;
        if (Looper.MyLooper() != Looper.MainLooper)
        {
            return (0L, Math.Max(0L, trackDuration), false);
        }

        long playerDuration = _player.Duration;
        long duration = playerDuration > 0 ? playerDuration : Math.Max(0L, trackDuration);
        return (Math.Max(0L, _player.CurrentPosition), duration, _player.IsPlaying);
    }

    public void SwitchSection(MediaSection targetSection)
    {
        RunOnMainLooper(() =>
        {
            if (_activeSection == targetSection)
                return;

            PersistCurrentSectionState();
            _player.Pause();
            RestoreSectionState(targetSection, autoPlay: false);
        });
    }

    public void PlayFromList(
        MediaSection section,
        IReadOnlyList<TrackDescriptor> pool,
        int startIndex,
        bool enableSmartOrder,
        long? overrideStartPositionMs = null)
    {
        if (pool.Count == 0)
            return;

        RunOnMainLooper(() =>
        {
            EnsureMediaSessionControllerConnected();

            // Persist outgoing YouTube position before switching!
            if (_activeSection == MediaSection.YouTube && _currentTrack is not null)
            {
                long prevPos = Math.Max(0L, _player.CurrentPosition);
                long prevDur = Math.Max(_player.Duration, (long)_currentTrack.Duration.TotalMilliseconds);
                _db.UpdateYouTubeProgress(_currentTrack.Id, prevPos, prevDur, _playbackSpeed);
            }

            if (_activeSection != section)
                PersistCurrentSectionState();

            var outgoingTrack = _activeSection == section ? _currentTrack : null;
            bool wasSmartAndPlaying = _activeSection == section && _isSmartOrderEnabled && outgoingTrack is not null;

            _activeSection = section;
            _isSmartOrderEnabled = enableSmartOrder;
            _pendingManualSelectionFlag = true;

            int safeIndex = Math.Clamp(startIndex, 0, pool.Count - 1);
            var anchor = pool[safeIndex];

            _activeQueue.Clear();
            if (enableSmartOrder)
            {
                var profiles = _db.GetProfilesForSection(section);
                var affinities = _db.GetAllAffinities();
                profiles.TryGetValue(anchor.Id, out var anchorProf);

                if (wasSmartAndPlaying && outgoingTrack is not null && outgoingTrack.Id != anchor.Id)
                {
                    profiles.TryGetValue(outgoingTrack.Id, out var prevProf);
                    // Previous track is completed cleanly; newly chosen track gets dominant anchor priority
                    int newPlays = _db.RecordListenOutcome(outgoingTrack, ListenEventType.CompletedPlay, 1.0f);
                    UpdateQueueTrackPlayCount(outgoingTrack.Id, newPlays);
                    _smartSelector.SeedFromManualPick(anchor, anchorProf, outgoingTrack, prevProf);
                }
                else
                {
                    _smartSelector.SeedFromAnchorTrack(anchor, anchorProf);
                }

                _activeQueue.Add(anchor);
                var orderedNext = _smartSelector.SelectNextTracks(
                    pool,
                    profiles,
                    affinities,
                    anchor,
                    count: Math.Min(35, Math.Max(0, pool.Count - 1)));
                _activeQueue.AddRange(orderedNext);
            }
            else
            {
                for (int i = safeIndex; i < pool.Count; i++)
                    _activeQueue.Add(pool[i]);
                for (int i = 0; i < safeIndex; i++)
                    _activeQueue.Add(pool[i]);
            }

            long initialPosMs = overrideStartPositionMs ?? 0L;
            if (section == MediaSection.YouTube)
            {
                var ytRec = _db.GetYouTubeDownload(anchor.Id);
                if (ytRec is not null)
                {
                    if (!overrideStartPositionMs.HasValue && ytRec.LastPositionMs > 3_000 && ytRec.LastPositionMs < ytRec.DurationMs - 5_000)
                        initialPosMs = ytRec.LastPositionMs;
                    _playbackSpeed = Math.Clamp(ytRec.PreferredSpeed, 0.5f, 2.5f);
                }
                if (overrideStartPositionMs is > 0)
                {
                    _db.UpdateYouTubeProgress(anchor.Id, initialPosMs, (long)anchor.Duration.TotalMilliseconds, _playbackSpeed);
                }
            }
            else
            {
                _playbackSpeed = 1.0f;
            }

            LoadActiveQueueIntoExoPlayer(startIndex: 0, startPositionMs: initialPosMs, playWhenReady: true);
            PersistCurrentSectionState();
        });
    }

    public int GetCurrentQueueIndex()
    {
        if (_activeQueue.Count == 0) return -1;
        int idx = _currentTrack is not null ? _activeQueue.FindIndex(t => t.Id == _currentTrack.Id) : -1;
        if (idx >= 0) return idx;
        if (Looper.MyLooper() == Looper.MainLooper)
            return Math.Clamp(_player.CurrentMediaItemIndex, 0, _activeQueue.Count - 1);
        return 0;
    }

    public void JumpToQueueIndex(int index)
    {
        RunOnMainLooper(() =>
        {
            if (index < 0 || index >= _activeQueue.Count)
                return;

            var target = _activeQueue[index];
            var outgoing = _currentTrack;

            if (_activeSection == MediaSection.YouTube && outgoing is not null)
            {
                long outPos = Math.Max(0L, _player.CurrentPosition);
                long outDur = Math.Max(_player.Duration, (long)outgoing.Duration.TotalMilliseconds);
                _db.UpdateYouTubeProgress(outgoing.Id, outPos, outDur, _playbackSpeed);
            }

            if (_isSmartOrderEnabled && outgoing is not null && outgoing.Id != target.Id)
            {
                var profiles = _db.GetProfilesForSection(_activeSection);
                profiles.TryGetValue(outgoing.Id, out var prevProf);
                profiles.TryGetValue(target.Id, out var targetProf);
                int newPlays = _db.RecordListenOutcome(outgoing, ListenEventType.CompletedPlay, 1.0f);
                UpdateQueueTrackPlayCount(outgoing.Id, newPlays);
                _smartSelector.SeedFromManualPick(target, targetProf, outgoing, prevProf);
            }

            long resumePosMs = 0L;
            if (_activeSection == MediaSection.YouTube)
            {
                var ytRec = _db.GetYouTubeDownload(target.Id);
                if (ytRec is not null)
                {
                    if (ytRec.LastPositionMs > 3_000 && ytRec.LastPositionMs < ytRec.DurationMs - 5_000)
                        resumePosMs = ytRec.LastPositionMs;
                    _playbackSpeed = Math.Clamp(ytRec.PreferredSpeed, 0.5f, 2.5f);
                    _player.PlaybackParameters = new PlaybackParameters(_playbackSpeed, 1.0f);
                }
            }

            _pendingManualSelectionFlag = true;
            _currentTrack = target;
            _player.SeekTo(index, resumePosMs);
            _player.PlayWhenReady = true;
            if (_player.PlaybackState == Media3PlayerStateIdle)
                _player.Prepare();
            _player.Play();

            if (_isSmartOrderEnabled)
            {
                RerankUpcomingSmartItems();
            }

            PersistCurrentSectionState();
            StateChanged?.Invoke();
        });
    }

    public void AddToQueue(TrackDescriptor track, bool playNext = false)
    {
        RunOnMainLooper(() =>
        {
            if (track.Section != _activeSection)
                return;

            if (_activeQueue.Count == 0)
            {
                PlayFromList(_activeSection, new[] { track }, 0, enableSmartOrder: _isSmartOrderEnabled);
                return;
            }

            int insertIdx = playNext
                ? Math.Clamp(GetCurrentQueueIndex() + 1, 0, _activeQueue.Count)
                : _activeQueue.Count;

            _activeQueue.Insert(insertIdx, track);
            _player.AddMediaSource(insertIdx, BuildMediaSource(track));
            _smartSelector.RecordCustomInfluence(
                playNext ? "+ Следующим" : "+ В очередь",
                track.Title,
                track.Artist,
                playNext ? "Вставлен сразу после текущего" : "Добавлен в конец очереди");
            PersistCurrentSectionState();
            StateChanged?.Invoke();
        });
    }

    public void RemoveFromQueue(int index)
    {
        RunOnMainLooper(() =>
        {
            if (index < 0 || index >= _activeQueue.Count)
                return;

            var removed = _activeQueue[index];
            int curIdx = GetCurrentQueueIndex();
            bool removingCurrent = index == curIdx;

            _activeQueue.RemoveAt(index);
            if (index < _player.MediaItemCount)
                _player.RemoveMediaItem(index);

            if (_activeQueue.Count == 0)
            {
                _currentTrack = null;
                _player.Stop();
                CurrentTrackChanged?.Invoke(null, null);
            }
            else if (removingCurrent)
            {
                int nextIdx = Math.Clamp(_player.CurrentMediaItemIndex, 0, _activeQueue.Count - 1);
                _currentTrack = _activeQueue[nextIdx];
                _ = LoadTrackExtrasSafeAsync(_currentTrack, nextIdx);
            }

            _smartSelector.RecordCustomInfluence("− Из очереди", removed.Title, removed.Artist, "Удалён из очереди вручную");
            PersistCurrentSectionState();
            StateChanged?.Invoke();
        });
    }

    public void RemoveTrackByIdFromQueue(string trackId)
    {
        RunOnMainLooper(() =>
        {
            for (int i = _activeQueue.Count - 1; i >= 0; i--)
            {
                if (_activeQueue[i].Id == trackId)
                    RemoveFromQueue(i);
            }
        });
    }

    public void FlushPersistState()
    {
        RunOnMainLooper(PersistCurrentSectionState);
    }

    /// <summary>
    /// Handles newly completed YouTube downloads:
    /// - If nothing is currently playing (or handoff from browser is active), starts playing immediately at saved/handoff position.
    /// - If a downloaded YouTube track is ALREADY playing, does NOT interrupt playback and appends to queue instead.
    /// </summary>
    public bool PlayOrAppendDownloadedYouTubeTrack(TrackDescriptor track, long? handoffStartMs = null)
    {
        bool startedPlayback = false;
        RunOnMainLooper(() =>
        {
            bool isCurrentlyPlaying = _player.IsPlaying;
            bool isPlayingYouTube = isCurrentlyPlaying && _activeSection == MediaSection.YouTube;

            if (isPlayingYouTube && !handoffStartMs.HasValue)
            {
                if (!_activeQueue.Any(t => t.Id == track.Id))
                    AddToQueue(track, playNext: false);
                return;
            }

            if (!isCurrentlyPlaying || handoffStartMs.HasValue)
            {
                var ytList = _db.GetTracks(MediaSection.YouTube);
                int idx = ytList.FindIndex(t => t.Id == track.Id);
                if (idx < 0)
                {
                    ytList.Insert(0, track);
                    idx = 0;
                }
                PlayFromList(MediaSection.YouTube, ytList, idx, enableSmartOrder: false, overrideStartPositionMs: handoffStartMs);
                startedPlayback = true;
            }
        });
        return startedPlayback;
    }

    public void RefreshTrackInActiveQueue(string trackId)
    {
        RunOnMainLooper(() =>
        {
            TrackDescriptor? updatedTrack = _db.GetTrackById(trackId);
            if (updatedTrack is null)
            {
                return;
            }

            for (int i = 0; i < _activeQueue.Count; i++)
            {
                if (_activeQueue[i].Id == trackId)
                {
                    _activeQueue[i] = updatedTrack;
                }
            }

            if (_currentTrack?.Id == trackId)
            {
                _currentTrack = updatedTrack;
            }

            StateChanged?.Invoke();
        });
    }

    public void ToggleSmartOrder()
    {
        RunOnMainLooper(() =>
        {
            _isSmartOrderEnabled = !_isSmartOrderEnabled;
            if (_isSmartOrderEnabled && _currentTrack is not null)
            {
                ReplenishSmartQueueTail();
            }
            PersistCurrentSectionState();
            StateChanged?.Invoke();
        });
    }

    public void CycleRepeatMode()
    {
        RunOnMainLooper(() =>
        {
            _repeatMode = _repeatMode switch
            {
                RepeatMode.Off => RepeatMode.All,
                RepeatMode.All => RepeatMode.One,
                _ => RepeatMode.Off
            };

            _player.RepeatMode = _repeatMode switch
            {
                RepeatMode.All => 2, // androidx.media3.common.Player.REPEAT_MODE_ALL
                RepeatMode.One => 1, // androidx.media3.common.Player.REPEAT_MODE_ONE
                _ => 0               // androidx.media3.common.Player.REPEAT_MODE_OFF
            };

            PersistCurrentSectionState();
            StateChanged?.Invoke();
        });
    }

    public (TrackDescriptor? Previous, TrackDescriptor? Next) GetAdjacentQueueTracks()
    {
        if (_activeQueue.Count <= 1)
            return (null, null);

        int idx = _currentTrack is not null ? _activeQueue.FindIndex(t => t.Id == _currentTrack.Id) : -1;
        if (idx < 0)
            idx = Math.Clamp(_player.CurrentMediaItemIndex, 0, _activeQueue.Count - 1);

        var prev = idx > 0 ? _activeQueue[idx - 1] : (_repeatMode == RepeatMode.All ? _activeQueue[^1] : null);
        var next = idx + 1 < _activeQueue.Count ? _activeQueue[idx + 1] : (_repeatMode == RepeatMode.All ? _activeQueue[0] : null);
        return (prev, next);
    }

    public void SetPlaybackSpeed(float speed)
    {
        RunOnMainLooper(() =>
        {
            _playbackSpeed = Math.Clamp(speed, 0.5f, 2.5f);
            _player.PlaybackParameters = new PlaybackParameters(_playbackSpeed, 1.0f);
            ApplyVideoRendererVisibilityOnly();

            if (_activeSection == MediaSection.YouTube && _currentTrack is not null)
            {
                _db.UpdateYouTubeProgress(_currentTrack.Id, _player.CurrentPosition, _player.Duration, _playbackSpeed);
            }

            PersistCurrentSectionState();
            StateChanged?.Invoke();
        });
    }

    public void TogglePlayPause()
    {
        RunOnMainLooper(() =>
        {
            EnsureMediaSessionControllerConnected();
            if (_player.IsPlaying)
            {
                _player.Pause();
                PersistCurrentSectionState();
            }
            else
            {
                if (_player.PlaybackState == Media3PlayerStateIdle && _activeQueue.Count > 0)
                    _player.Prepare();
                _player.Play();
            }
            StateChanged?.Invoke();
        });
    }

    public void SeekTo(long positionMs)
    {
        RunOnMainLooper(() =>
        {
            long target = Math.Max(0L, positionMs);
            _player.SeekTo(target);
            if (_activeSection == MediaSection.YouTube && _currentTrack is not null)
            {
                _db.UpdateYouTubeProgress(_currentTrack.Id, target, _player.Duration, _playbackSpeed);
            }
            StateChanged?.Invoke();
        });
    }

    public void SkipNext()
    {
        RunOnMainLooper(() =>
        {
            if (_activeSection == MediaSection.YouTube && _currentTrack is not null)
            {
                _db.UpdateYouTubeProgress(_currentTrack.Id, Math.Max(0L, _player.CurrentPosition), _player.Duration, _playbackSpeed);
            }

            _pendingManualSelectionFlag = false;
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
        });
    }

    public void SkipPrevious()
    {
        RunOnMainLooper(() =>
        {
            if (_player.CurrentPosition > 4_000)
            {
                _player.SeekTo(0);
                if (_activeSection == MediaSection.YouTube && _currentTrack is not null)
                    _db.UpdateYouTubeProgress(_currentTrack.Id, 0L, _player.Duration, _playbackSpeed);
                return;
            }

            if (_activeSection == MediaSection.YouTube && _currentTrack is not null)
            {
                _db.UpdateYouTubeProgress(_currentTrack.Id, Math.Max(0L, _player.CurrentPosition), _player.Duration, _playbackSpeed);
            }

            _pendingManualSelectionFlag = true;
            if (_player.HasPreviousMediaItem)
                _player.SeekToPreviousMediaItem();
            else
                _player.SeekTo(0);
        });
    }

    public Task ToggleCurrentFavoriteAsync(CancellationToken ct = default)
    {
        TrackDescriptor? track = _currentTrack;
        return track is null ? Task.CompletedTask : ToggleFavoriteForTrackAsync(track, ct);
    }

    public async Task ToggleFavoriteForTrackAsync(TrackDescriptor track, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        bool isFavorite;
        try
        {
            TrackDescriptor? storedTrack = _db.GetTrackById(track.Id);
            if (storedTrack is null)
            {
                return;
            }

            isFavorite = !storedTrack.IsFavorite;
            _db.SetTrackFavorite(track.Id, isFavorite);
        }
        catch (Exception ex)
        {
            ExonLog.Error("Playback", $"Could not save favorite for track {track.Id}.", ex);
            RunOnMainLooper(() => PlaybackErrorOccurred?.Invoke("Не удалось сохранить отметку «Нравится»."));
            return;
        }

        RunOnMainLooper(() =>
        {
            for (int i = 0; i < _activeQueue.Count; i++)
            {
                if (_activeQueue[i].Id == track.Id)
                {
                    _activeQueue[i] = _activeQueue[i] with { IsFavorite = isFavorite };
                }
            }

            if (_currentTrack?.Id == track.Id)
            {
                _currentTrack = _currentTrack with { IsFavorite = isFavorite };
            }

            StateChanged?.Invoke();
            FavoriteChanged?.Invoke();
        });

        if (track.Section == MediaSection.Navidrome)
        {
            try
            {
                await _navidromeSync.SyncFavoriteAsync(track.ExternalId, isFavorite, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                ExonLog.Error("Playback", $"Could not queue favorite sync for track {track.Id}.", ex);
            }
        }
    }

    /// <summary>
    /// Disables C.TrackTypeVideo when minimized or screen-off ONLY when playing a YouTube video.
    /// Never reconfigures audio sink on lock/unlock during music playback!
    /// </summary>
    public void SetVideoSurfaceVisible(bool isVisibleOrInPip)
    {
        RunOnMainLooper(() =>
        {
            if (_isVideoSurfaceVisible == isVisibleOrInPip)
                return;

            _isVideoSurfaceVisible = isVisibleOrInPip;
            ApplyVideoRendererVisibilityOnly();
        });
    }

    private void OnScreenPowerChanged(bool isScreenOn)
    {
        RunOnMainLooper(() =>
        {
            _isScreenOn = isScreenOn;
            ApplyVideoRendererVisibilityOnly();
            if (!isScreenOn)
                PersistCurrentSectionState();
        });
    }

    private void ApplyVideoRendererVisibilityOnly()
    {
        if (_activeSection != MediaSection.YouTube || _currentTrack is not { HasLocalVideo: true })
            return;

        bool shouldDecodeVideo = _isVideoSurfaceVisible && _isScreenOn;
        try
        {
            var nextParams = _player.TrackSelectionParameters!
                .BuildUpon()!
                .SetTrackTypeDisabled(C.TrackTypeVideo, !shouldDecodeVideo)!
                .Build()!;
            _player.TrackSelectionParameters = nextParams;
        }
        catch (Exception ex)
        {
            Log.Warn("ExonPlayback", $"Video track toggle warning: {ex.Message}");
        }
    }

    private void ApplyInitialAudioOffloadMode()
    {
        bool enableOffload = !_disableAudioOffloadFallback
            && _activeSection != MediaSection.YouTube
            && Math.Abs(_playbackSpeed - 1.0f) < 0.01f;

        try
        {
            var offloadPrefs = new TrackSelectionParameters.AudioOffloadPreferences.Builder()
                .SetAudioOffloadMode(enableOffload
                    ? TrackSelectionParameters.AudioOffloadPreferences.AudioOffloadModeEnabled
                    : TrackSelectionParameters.AudioOffloadPreferences.AudioOffloadModeDisabled)!
                .SetIsGaplessSupportRequired(false)! // Avoid OEM HAL crashes on strict gapless offload hardware checks
                .SetIsSpeedChangeSupportRequired(false)!
                .Build()!;

            bool disableVideo = _activeSection != MediaSection.YouTube
                || _currentTrack is not { HasLocalVideo: true }
                || !_isVideoSurfaceVisible
                || !_isScreenOn;

            _player.TrackSelectionParameters = _player.TrackSelectionParameters!
                .BuildUpon()!
                .SetTrackTypeDisabled(C.TrackTypeVideo, disableVideo)!
                .SetAudioOffloadPreferences(offloadPrefs)!
                .Build()!;
        }
        catch (Exception ex)
        {
            Log.Warn("ExonPlayback", $"Audio offload config fallback: {ex.Message}");
        }
    }

    public void OnPlayerError(PlaybackException? error)
    {
        if (error is null)
            return;

        ExonLog.Error("Playback", $"ExoPlayer playback error ({error.ErrorCode}): {error.Message}", error);

        // Automatic self-healing recovery if OEM hardware AudioOffload rejected a FLAC/Hi-Res stream
        if (!_disableAudioOffloadFallback)
        {
            _disableAudioOffloadFallback = true;
            long resumePos = Math.Max(0L, _player.CurrentPosition);
            ApplyInitialAudioOffloadMode();
            _player.SeekTo(_player.CurrentMediaItemIndex, resumePos);
            _player.Prepare();
            _player.Play();
            return;
        }

        PlaybackErrorOccurred?.Invoke($"Ошибка воспроизведения: {error.Message}");
        if (_player.HasNextMediaItem)
        {
            _player.SeekToNextMediaItem();
            _player.Prepare();
            _player.Play();
        }
    }

    public void OnMediaItemTransition(MediaItem? mediaItem, int reason)
    {
        try
        {
            long nowRealtime = SystemClock.ElapsedRealtime();
            long listenedMs = _trackStartedRealtimeMs > 0 ? Math.Max(0L, nowRealtime - _trackStartedRealtimeMs) : 0L;

            if (_currentTrack is not null && listenedMs > 500)
            {
                var prevTrack = _currentTrack;
                var prevProfile = _db.GetTrackProfile(prevTrack.Id);
                bool wasNaturalCompletion = reason == Media3TransitionReasonAuto;
                TimeSpan effectiveListened = wasNaturalCompletion
                    ? prevTrack.Duration
                    : TimeSpan.FromMilliseconds(listenedMs);

                var eventType = _smartSelector.RecordTransition(
                    prevTrack,
                    prevProfile,
                    effectiveListened,
                    isManualUserSelectionOfSpecificTrack: _pendingManualSelectionFlag);

                float ratio = prevTrack.Duration.TotalMilliseconds > 0
                    ? (float)(effectiveListened.TotalMilliseconds / prevTrack.Duration.TotalMilliseconds)
                    : 1f;

                int newPlayCount = _db.RecordListenOutcome(prevTrack, eventType, ratio);
                UpdateQueueTrackPlayCount(prevTrack.Id, newPlayCount);

                if (prevTrack.Section == MediaSection.YouTube && wasNaturalCompletion)
                {
                    long fullDurMs = Math.Max((long)prevTrack.Duration.TotalMilliseconds, 1L);
                    _db.UpdateYouTubeProgress(prevTrack.Id, fullDurMs, fullDurMs, _playbackSpeed);
                }

                if (eventType == ListenEventType.CompletedPlay && prevTrack.Section == MediaSection.Navidrome)
                {
                    string subId = prevTrack.ExternalId;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await _subsonic.ScrobbleAsync(subId, DateTimeOffset.UtcNow, submission: true).ConfigureAwait(false);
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

                if (eventType == ListenEventType.EarlySkip && _isSmartOrderEnabled)
                {
                    RerankUpcomingSmartItems();
                }
            }

            _pendingManualSelectionFlag = false;
            _trackStartedRealtimeMs = nowRealtime;

            int idx = _player.CurrentMediaItemIndex;
            _currentTrack = idx >= 0 && idx < _activeQueue.Count ? _activeQueue[idx] : null;

            if (_activeSection == MediaSection.YouTube && _currentTrack is not null)
            {
                var ytRec = _db.GetYouTubeDownload(_currentTrack.Id);
                if (ytRec is not null)
                {
                    if (ytRec.PreferredSpeed > 0.4f && Math.Abs(ytRec.PreferredSpeed - _playbackSpeed) > 0.01f)
                    {
                        _playbackSpeed = Math.Clamp(ytRec.PreferredSpeed, 0.5f, 2.5f);
                        _player.PlaybackParameters = new PlaybackParameters(_playbackSpeed, 1.0f);
                    }

                    long durMs = ytRec.DurationMs > 0 ? ytRec.DurationMs : (long)_currentTrack.Duration.TotalMilliseconds;
                    if (ytRec.LastPositionMs > 3_000 &&
                        (durMs <= 0 || ytRec.LastPositionMs < durMs - 5_000) &&
                        _player.CurrentPosition < 2_500)
                    {
                        _player.SeekTo(ytRec.LastPositionMs);
                    }
                }
            }

            ApplyReplayGainForCurrentTrack();
            ApplyVideoRendererVisibilityOnly();

            if (_isSmartOrderEnabled && idx >= _activeQueue.Count - 3)
            {
                ReplenishSmartQueueTail();
            }

            _ = LoadTrackExtrasSafeAsync(_currentTrack, idx);
            ScheduleYouTubeCheckpoint();
            PersistCurrentSectionState();
            StateChanged?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Error("ExonPlayback", $"Transition handler guarded error: {ex.Message}");
        }
    }

    public void OnIsPlayingChanged(bool isPlaying)
    {
        if (!isPlaying)
            PersistCurrentSectionState();

        ScheduleYouTubeCheckpoint();
        StateChanged?.Invoke();
    }

    private async Task LoadTrackExtrasSafeAsync(TrackDescriptor? track, int mediaIndex)
    {
        try
        {
            if (track is null)
            {
                RunOnMainLooper(() => CurrentTrackChanged?.Invoke(null, null));
                return;
            }

            var profile = _db.GetTrackProfile(track.Id);
            RunOnMainLooper(() => CurrentTrackChanged?.Invoke(track, profile));

            // 1. Fetch & inject cover art bytes into active MediaItem so Android System Notification shows album cover!
            byte[]? artBytes = await _coverArtLoader.GetOrFetchRawBytesAsync(track, CancellationToken.None)
                .ConfigureAwait(false);
            if (artBytes is { Length: > 64 })
            {
                RunOnMainLooper(() =>
                {
                    try
                    {
                        if (_currentTrack?.Id == track.Id &&
                            mediaIndex >= 0 &&
                            mediaIndex < _player.MediaItemCount)
                        {
                            var curItem = _player.GetMediaItemAt(mediaIndex);
                            var enrichedMeta = BuildMediaMetadata(track, artBytes);
                            var updatedItem = curItem.BuildUpon()!.SetMediaMetadata(enrichedMeta)!.Build()!;
                            _player.ReplaceMediaItem(mediaIndex, updatedItem);
                        }
                    }
                    catch { }
                });
            }

            // 2. Lazy hardware waveform extraction for local/YouTube tracks
            if (profile is null && !string.IsNullOrWhiteSpace(track.LocalFilePath))
            {
                var extracted = await _waveformExtractor.GetOrExtractAsync(track, CancellationToken.None)
                    .ConfigureAwait(false);
                if (extracted is not null)
                {
                    RunOnMainLooper(() =>
                    {
                        if (_currentTrack?.Id == track.Id)
                            CurrentTrackChanged?.Invoke(_currentTrack, extracted);
                    });
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("ExonPlayback", $"LoadTrackExtrasSafe warning: {ex.Message}");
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

        ApplyInitialAudioOffloadMode();
        _player.RepeatMode = _repeatMode switch
        {
            RepeatMode.All => 2, // androidx.media3.common.Player.REPEAT_MODE_ALL
            RepeatMode.One => 1, // androidx.media3.common.Player.REPEAT_MODE_ONE
            _ => 0               // androidx.media3.common.Player.REPEAT_MODE_OFF
        };
        _player.PlaybackParameters = new PlaybackParameters(_playbackSpeed, 1.0f);
        _player.SetMediaSources(sources, startIndex, Math.Max(0L, startPositionMs));
        ApplyReplayGainForCurrentTrack();
        _player.PlayWhenReady = playWhenReady;
        _player.Prepare();

        _ = LoadTrackExtrasSafeAsync(_currentTrack, startIndex);
        ScheduleYouTubeCheckpoint();
        StateChanged?.Invoke();
    }

    private MediaMetadata BuildMediaMetadata(TrackDescriptor track, byte[]? artworkBytes = null)
    {
        var builder = new MediaMetadata.Builder()
            .SetTitle(track.Title)!
            .SetArtist(track.Artist)!
            .SetAlbumTitle(track.Album ?? track.Section.ToString())!;

        if (artworkBytes is { Length: > 64 })
        {
            builder.SetArtworkData(artworkBytes, Java.Lang.Integer.ValueOf(MediaMetadata.PictureTypeFrontCover));
        }
        else if (!string.IsNullOrWhiteSpace(track.CoverArtIdOrUrl))
        {
            global::Android.Net.Uri? artUri = null;
            if (track.CoverArtIdOrUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                artUri = global::Android.Net.Uri.Parse(track.CoverArtIdOrUrl);
            else if (track.Section == MediaSection.Navidrome && _subsonic.Credentials is not null)
                artUri = global::Android.Net.Uri.Parse(_subsonic.BuildCoverArtUri(track.CoverArtIdOrUrl).ToString());

            if (artUri is not null)
                builder.SetArtworkUri(artUri);
        }

        return builder.Build()!;
    }

    private IMediaSource BuildMediaSource(TrackDescriptor track)
    {
        var metadata = BuildMediaMetadata(track);

        // 1. YouTube split video + audio local files -> MergingMediaSource
        if (track.Section == MediaSection.YouTube &&
            track.LocalVideoFilePath != track.LocalFilePath &&
            !string.IsNullOrWhiteSpace(track.LocalVideoFilePath) &&
            File.Exists(track.LocalVideoFilePath) &&
            !string.IsNullOrWhiteSpace(track.LocalFilePath) &&
            File.Exists(track.LocalFilePath))
        {
            var localFactory = new ProgressiveMediaSource.Factory(_localDataSourceFactory);
            var videoItem = new MediaItem.Builder()
                .SetMediaId(track.Id)!
                .SetUri(global::Android.Net.Uri.FromFile(new Java.IO.File(track.LocalVideoFilePath)))!
                .SetMediaMetadata(metadata)!
                .Build()!;
            var audioItem = new MediaItem.Builder()
                .SetMediaId($"{track.Id}:audio")!
                .SetUri(global::Android.Net.Uri.FromFile(new Java.IO.File(track.LocalFilePath)))!
                .Build()!;

            return new MergingMediaSource(
                localFactory.CreateMediaSource(videoItem),
                localFactory.CreateMediaSource(audioItem));
        }

        // 2. Local or offline-downloaded file
        if (!string.IsNullOrWhiteSpace(track.LocalFilePath) && File.Exists(track.LocalFilePath))
        {
            var localItem = new MediaItem.Builder()
                .SetMediaId(track.Id)!
                .SetUri(global::Android.Net.Uri.FromFile(new Java.IO.File(track.LocalFilePath)))!
                .SetMediaMetadata(metadata)!
                .Build()!;
            return new ProgressiveMediaSource.Factory(_localDataSourceFactory).CreateMediaSource(localItem);
        }

        // 3. Navidrome lossless Direct Play stream
        Uri streamUri = _subsonic.BuildStreamUri(track.ExternalId, maxBitRateKbps: 0, format: "raw");
        var netItem = new MediaItem.Builder()
            .SetMediaId(track.Id)!
            .SetUri(global::Android.Net.Uri.Parse(streamUri.ToString()))!
            .SetCustomCacheKey(track.Id)!
            .SetMediaMetadata(metadata)!
            .Build()!;

        return new ProgressiveMediaSource.Factory(_cachedDataSourceFactory).CreateMediaSource(netItem);
    }

    private void PersistCurrentSectionState()
    {
        try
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
        catch { }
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
        long startPosMs = saved.PositionMs;
        if (section == MediaSection.YouTube && idx >= 0)
        {
            var ytRec = _db.GetYouTubeDownload(_activeQueue[idx].Id);
            if (ytRec is not null)
            {
                if (ytRec.PreferredSpeed > 0.4f && Math.Abs(_playbackSpeed - 1.0f) < 0.01f)
                    _playbackSpeed = Math.Clamp(ytRec.PreferredSpeed, 0.5f, 2.5f);

                long durMs = ytRec.DurationMs > 0 ? ytRec.DurationMs : (long)_activeQueue[idx].Duration.TotalMilliseconds;
                if (ytRec.LastPositionMs > startPosMs && (durMs <= 0 || ytRec.LastPositionMs < durMs - 5_000))
                    startPosMs = ytRec.LastPositionMs;
            }
        }
        LoadActiveQueueIntoExoPlayer(idx >= 0 ? idx : 0, startPosMs, playWhenReady: autoPlay);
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

    private void RunOnMainLooper(Action action)
    {
        if (Looper.MyLooper() == Looper.MainLooper)
            action();
        else
            _mainHandler.Post(action);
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
