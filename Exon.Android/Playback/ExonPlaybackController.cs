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
    private const int PLAYLIST_CHANGED = 3;
    private const int ENDED = 4;
    private const string LAST_SECTION = "playback_section";
    private readonly TaskScheduler _worker = new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler;
    private readonly HashSet<string> _pinned = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TrackAudioProfile> _profiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, YouTubeDownloadRecord> _downloads = new(StringComparer.Ordinal);
    private readonly Action _sleepAction;
    private bool _endOfTrackSleep;
    private bool _isPrevious;
    private bool _loading;
    private bool _disposed;
    private float _preamp;
    private global::Android.Media.Audiofx.LoudnessEnhancer? _enhancer;
    private int _audioSession;
    public TrackAudioProfile? CurrentTrackProfile => _currentTrack is null ? null : _profiles.GetValueOrDefault(_currentTrack.Id);
    public long StreamCacheBytesUsed => _streamCache.CacheSpace;
    public float ReplayGainPreampDb
    {
        get => _preamp;
        set
        {
            _preamp = value;
            Schedule(() => _db.SetSetting("replay_gain_preamp", value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            ApplyReplayGainForCurrentTrack();
        }
    }

    private void Schedule(Action operation)
    {
        _ = Task.Factory.StartNew(() =>
        {
            try
            {
                operation();
            }
            catch (Exception ex)
            {
                ExonLog.Error("Playback", "Background playback operation failed.", ex);
            }
        }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, _worker);
    }

    public void ClearStreamCache()
    {
        foreach (string key in _streamCache.Keys!)
        {
            _streamCache.RemoveResource(key);
        }
    }

    public void SetSleepTimer(TimeSpan? delay)
    {
        _mainHandler.RemoveCallbacks(_sleepAction);
        _endOfTrackSleep = delay == TimeSpan.Zero;
        if (delay > TimeSpan.Zero)
        {
            _mainHandler.PostDelayed(_sleepAction, (long)delay.Value.TotalMilliseconds);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _mainHandler.RemoveCallbacksAndMessages(null);
            _context.UnregisterReceiver(_screenReceiver);
            _player.RemoveListener(this);
            if (_mediaControllerFuture is not null)
            {
                AndroidX.Media3.Session.MediaController.ReleaseFuture(_mediaControllerFuture);
            }
            _enhancer?.Release();
            _player.Release();
            _streamCache.Release();
        }
        base.Dispose(disposing);
    }

    private List<TrackDescriptor>? _sourcePool;
    private MediaSection _activeSection = MediaSection.Navidrome;
    private TrackDescriptor? _currentTrack;
    private int _currentQueueIndex = -1;
    private long _accumulatedPlayMs;
    private long _playSegmentStartRealtimeMs;
    private int _queueGeneration;
    private int _consecutiveErrors;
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
        float.TryParse(db.GetSetting("replay_gain_preamp"), System.Globalization.CultureInfo.InvariantCulture, out _preamp);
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
            .SetAllowCrossProtocolRedirects(true)!
            .SetConnectTimeoutMs(15_000)!
            .SetReadTimeoutMs(30_000)!
            .SetUserAgent("Exon/1.1 (.NET 10 Android)")!;

        _localDataSourceFactory = new DefaultDataSource.Factory(context, httpFactory);
        _cachedDataSourceFactory = new CacheDataSource.Factory()
            .SetCache(_streamCache)!
            .SetUpstreamDataSourceFactory(_localDataSourceFactory)!
            .SetFlags(CacheDataSource.FlagIgnoreCacheOnError)!;

        var audioAttrs = new AudioAttributes.Builder()
            .SetUsage(C.UsageMedia)!
            .SetContentType(C.AudioContentTypeMusic)!
            .Build()!;

        _player = new ExoPlayerBuilder(context)
            .SetMediaSourceFactory(new PlaybackSourceFactory(this))!
            .SetAudioAttributes(audioAttrs, true)!
            .SetHandleAudioBecomingNoisy(true)!
            .SetWakeMode(C.WakeModeNetwork)!
            .Build()!;

        _sleepAction = () =>
        {
            _player.Pause();
            PersistCurrentSectionState();
        };
        _player.AddListener(this);

        _screenReceiver = new ScreenPowerReceiver(this);
        var filter = new IntentFilter();
        filter.AddAction(Intent.ActionScreenOff);
        filter.AddAction(Intent.ActionScreenOn);

        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            context.RegisterReceiver(_screenReceiver, filter, ReceiverFlags.NotExported);
        else
            context.RegisterReceiver(_screenReceiver, filter);

        Schedule(() =>
        {
            IReadOnlyList<YouTubeDownloadRecord> records = _db.GetYouTubeDownloads();
            RunOnMainLooper(() =>
            {
                foreach (YouTubeDownloadRecord record in records)
                {
                    _downloads.TryAdd(record.TrackId, record);
                }
            });
        });
        RestoreSectionState(_db.GetSetting(LAST_SECTION) == nameof(MediaSection.YouTube) ? MediaSection.YouTube : MediaSection.Navidrome, autoPlay: false);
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
        bool playing = _player.PlayWhenReady && _player.PlaybackState != Media3PlayerStateIdle && _player.PlaybackState != 4;
        return (Math.Max(0L, _player.CurrentPosition), duration, playing);
    }

    public bool CanSkipNext()
    {
        if (_activeQueue.Count == 0)
            return false;
        if (Looper.MyLooper() == Looper.MainLooper && _player.HasNextMediaItem)
            return true;
        int idx = GetCurrentQueueIndex();
        if (idx >= 0 && idx + 1 < _activeQueue.Count)
            return true;
        return _isSmartOrderEnabled || (_repeatMode == RepeatMode.All && _activeQueue.Count > 1);
    }

    public bool CanSkipPrevious()
    {
        if (_activeQueue.Count == 0)
            return false;
        int idx = GetCurrentQueueIndex();
        return _player.CurrentPosition > 4_000 || idx > 0 || (_repeatMode == RepeatMode.All && _activeQueue.Count > 1);
    }

    public bool WillSkipPreviousChangeTrack()
    {
        if (Looper.MyLooper() == Looper.MainLooper && _player.CurrentPosition > 4_000)
            return false;
        return CanSkipPrevious();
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
        long? overrideStartPositionMs = null,
        bool expectVideoSurface = false)
    {
        if (pool.Count == 0)
            return;

        RunOnMainLooper(() =>
        {
            EnsureMediaSessionControllerConnected();

            if (section == MediaSection.YouTube && !File.Exists(pool[Math.Clamp(startIndex, 0, pool.Count - 1)].LocalFilePath))
            {
                PlaybackErrorOccurred?.Invoke("Файл YouTube отсутствует. Скачайте его заново.");
                return;
            }
            if (_activeSection == MediaSection.YouTube && _currentTrack is not null)
            {
                long prevPos = Math.Max(0L, _player.CurrentPosition);
                long prevDur = Math.Max(_player.Duration, (long)_currentTrack.Duration.TotalMilliseconds);
                SaveProgress(_currentTrack.Id, prevPos, prevDur, _playbackSpeed);
            }

            if (_activeSection != section)
                PersistCurrentSectionState();

            var outgoingTrack = _activeSection == section ? _currentTrack : null;
            bool wasSmartAndPlaying = _activeSection == section && _isSmartOrderEnabled && outgoingTrack is not null;

            _activeSection = section;
            _loading = false;
            _pinned.Clear();
            _profiles.Clear();
            _isVideoSurfaceVisible = expectVideoSurface || _isVideoSurfaceVisible;
            _isSmartOrderEnabled = enableSmartOrder && section == MediaSection.Navidrome;
            _pendingManualSelectionFlag = false;
            _isPrevious = false;
            _queueGeneration++;

            int safeIndex = Math.Clamp(startIndex, 0, pool.Count - 1);
            TrackDescriptor anchor = pool[safeIndex];

            if (outgoingTrack is not null && outgoingTrack.Id != anchor.Id)
            {
                RecordOutgoingTrackOutcome(outgoingTrack, wasNaturalCompletion: false, isManualSelection: true);
            }

            _currentTrack = null;
            _currentQueueIndex = -1;
            _activeQueue.Clear();
            if (_isSmartOrderEnabled)
            {
                _sourcePool = pool.Count <= 1 ? null : new List<TrackDescriptor>(pool);
                _activeQueue.Add(anchor);
                TrackDescriptor? previous = wasSmartAndPlaying && outgoingTrack?.Id != anchor.Id ? outgoingTrack : null;
                Schedule(() =>
                {
                    TrackAudioProfile? profile = _db.GetTrackProfile(anchor.Id);
                    if (previous is not null)
                    {
                        _smartSelector.SeedFromManualPick(anchor, profile, previous, _db.GetTrackProfile(previous.Id));
                    }
                    else
                    {
                        _smartSelector.SeedFromAnchorTrack(anchor, profile);
                    }
                });
                ReplenishSmartQueueTail(count: 35);
            }
            else
            {
                _sourcePool = null;
                for (int i = safeIndex; i < pool.Count; i++)
                    _activeQueue.Add(pool[i]);
                for (int i = 0; i < safeIndex; i++)
                    _activeQueue.Add(pool[i]);
            }

            _activeQueue.RemoveAll(track => !IsPlayable(track));
            long initialPosMs = overrideStartPositionMs ?? 0L;
            if (section == MediaSection.YouTube)
            {
                YouTubeDownloadRecord? ytRec = _downloads.GetValueOrDefault(anchor.Id);
                if (ytRec is not null)
                {
                    if (!overrideStartPositionMs.HasValue && ytRec.LastPositionMs > 3_000 && ytRec.LastPositionMs < ytRec.DurationMs - 5_000)
                        initialPosMs = ytRec.LastPositionMs;
                    _playbackSpeed = Math.Clamp(ytRec.PreferredSpeed, 0.5f, 2.5f);
                }
                if (overrideStartPositionMs is > 0)
                {
                    SaveProgress(anchor.Id, initialPosMs, (long)anchor.Duration.TotalMilliseconds, _playbackSpeed);
                }
            }
            else
            {
                _playbackSpeed = 1.0f;
            }

            LoadActiveQueueIntoExoPlayer(startIndex: 0, startPositionMs: initialPosMs, playWhenReady: true);
            CompleteResumption();
            PersistCurrentSectionState();
        });
    }

    public int GetCurrentQueueIndex()
    {
        if (_activeQueue.Count == 0) return -1;
        if (Looper.MyLooper() == Looper.MainLooper)
        {
            int pIdx = _player.CurrentMediaItemIndex;
            if (pIdx >= 0 && pIdx < _activeQueue.Count && (_currentTrack is null || _activeQueue[pIdx].Id == _currentTrack.Id))
            {
                _currentQueueIndex = pIdx;
                return pIdx;
            }
        }
        if (_currentQueueIndex >= 0 && _currentQueueIndex < _activeQueue.Count &&
            (_currentTrack is null || _activeQueue[_currentQueueIndex].Id == _currentTrack.Id))
        {
            return _currentQueueIndex;
        }
        int idx = _currentTrack is not null ? _activeQueue.FindIndex(t => t.Id == _currentTrack.Id) : 0;
        return idx >= 0 ? idx : 0;
    }

    public void JumpToQueueIndex(int index)
    {
        RunOnMainLooper(() =>
        {
            if (index < 0 || index >= _activeQueue.Count)
                return;

            var target = _activeQueue[index];
            var outgoing = _currentTrack;
            int curIdx = GetCurrentQueueIndex();

            if (_activeSection == MediaSection.YouTube && outgoing is not null)
            {
                long outPos = Math.Max(0L, _player.CurrentPosition);
                long outDur = Math.Max(_player.Duration, (long)outgoing.Duration.TotalMilliseconds);
                SaveProgress(outgoing.Id, outPos, outDur, _playbackSpeed);
            }

            long resumePosMs = 0L;
            if (_activeSection == MediaSection.YouTube)
            {
                YouTubeDownloadRecord? ytRec = _downloads.GetValueOrDefault(target.Id);
                if (ytRec is not null)
                {
                    if (ytRec.LastPositionMs > 3_000 && ytRec.LastPositionMs < ytRec.DurationMs - 5_000)
                        resumePosMs = ytRec.LastPositionMs;
                    _playbackSpeed = Math.Clamp(ytRec.PreferredSpeed, 0.5f, 2.5f);
                    _player.PlaybackParameters = new PlaybackParameters(_playbackSpeed, 1.0f);
                }
            }

            if (index != curIdx)
                _pendingManualSelectionFlag = true;

            _player.SeekTo(index, resumePosMs);
            _player.PlayWhenReady = true;
            if (_player.PlaybackState == Media3PlayerStateIdle)
                _player.Prepare();
            _player.Play();

            PersistCurrentSectionState();
            StateChanged?.Invoke();
        });
    }

    public void AddToQueue(TrackDescriptor track, bool playNext = false)
    {
        RunOnMainLooper(() =>
        {
            if (track.Section != _activeSection || !IsPlayable(track))
                return;

            if (_activeQueue.Count == 0)
            {
                PlayFromList(_activeSection, new[] { track }, 0, enableSmartOrder: _isSmartOrderEnabled);
                return;
            }

            int insertIdx = playNext
                ? Math.Clamp(GetCurrentQueueIndex() + 1, 0, _activeQueue.Count)
                : _activeQueue.Count;

            _queueGeneration++;
            _pinned.Add(track.Id);
            _activeQueue.Insert(insertIdx, track);
            if (insertIdx <= _currentQueueIndex)
                _currentQueueIndex++;
            _player.AddMediaSource(insertIdx, BuildMediaSource(track));
            Schedule(() => _smartSelector.RecordCustomInfluence(
                playNext ? "+ Следующим" : "+ В очередь",
                track.Title,
                track.Artist,
                playNext ? "Вставлен сразу после текущего" : "Добавлен в конец очереди"));
            PersistCurrentSectionState();
            StateChanged?.Invoke();
        });
    }

    public void MoveQueueItem(int from, int to)
    {
        if (from == to || from < 0 || to < 0 || from >= _activeQueue.Count || to >= _activeQueue.Count)
        {
            return;
        }
        _queueGeneration++;
        TrackDescriptor track = _activeQueue[from];
        _pinned.Add(track.Id);
        _activeQueue.RemoveAt(from);
        _activeQueue.Insert(to, track);
        _player.MoveMediaItem(from, to);
        _currentQueueIndex = _player.CurrentMediaItemIndex;
        PersistCurrentSectionState();
        StateChanged?.Invoke();
    }

    public void ClearQueue()
    {
        _queueGeneration++;
        _pinned.Clear();
        _activeQueue.Clear();
        _sourcePool = null;
        LoadActiveQueueIntoExoPlayer(0, 0, false);
        PersistCurrentSectionState();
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

            _queueGeneration++;
            _activeQueue.RemoveAt(index);
            if (index < _player.MediaItemCount)
                _player.RemoveMediaItem(index);

            if (_activeQueue.Count == 0)
            {
                _currentTrack = null;
                _currentQueueIndex = -1;
                ResetCurrentTrackPlayTimer(false);
                _player.Stop();
                CurrentTrackChanged?.Invoke(null, null);
            }
            else if (removingCurrent)
            {
                int nextIdx = Math.Clamp(_player.CurrentMediaItemIndex, 0, _activeQueue.Count - 1);
                _currentQueueIndex = nextIdx;
                _currentTrack = _activeQueue[nextIdx];
                ResetCurrentTrackPlayTimer(_player.IsPlaying);
                _ = LoadTrackExtrasSafeAsync(_currentTrack, nextIdx);
            }
            else if (index < _currentQueueIndex)
            {
                _currentQueueIndex--;
            }

            Schedule(() => _smartSelector.RecordCustomInfluence("− Из очереди", removed.Title, removed.Artist, "Удалён из очереди вручную"));
            PersistCurrentSectionState();
            StateChanged?.Invoke();
        });
    }

    public void RemoveTrackByIdFromQueue(string trackId)
    {
        RunOnMainLooper(() =>
        {
            Schedule(() => _streamCache.RemoveResource(trackId));
            _sourcePool?.RemoveAll(track => track.Id == trackId);
            _profiles.Remove(trackId);
            _downloads.Remove(trackId);
            for (int i = _activeQueue.Count - 1; i >= 0; i--)
            {
                if (_activeQueue[i].Id == trackId)
                    RemoveFromQueue(i);
            }
        });
    }

    public void FlushPersistState()
    {
        RunOnMainLooper(() => PersistCurrentSectionState());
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
                int generation = ++_queueGeneration;
                Schedule(() =>
                {
                    List<TrackDescriptor> tracks = _db.GetTracks(MediaSection.YouTube).ToList();
                    int index = tracks.FindIndex(item => item.Id == track.Id);
                    if (index < 0)
                    {
                        return;
                    }
                    RunOnMainLooper(() =>
                    {
                        if (generation == _queueGeneration)
                        {
                            PlayFromList(MediaSection.YouTube, tracks, index, enableSmartOrder: false, overrideStartPositionMs: handoffStartMs);
                        }
                    });
                });
                startedPlayback = true;
            }
        });
        return startedPlayback;
    }

    public void RefreshTrackInActiveQueue(string trackId)
    {
        Schedule(() =>
        {
            TrackDescriptor? track = _db.GetTrackById(trackId);
            if (track is null)
            {
                return;
            }
            YouTubeDownloadRecord? download = track.Section == MediaSection.YouTube ? _db.GetYouTubeDownload(trackId) : null;
            RunOnMainLooper(() =>
            {
                if (download is not null)
                {
                    _downloads[trackId] = download;
                }
                ApplyUpdatedTrack(track);
            });
        });
    }

    private void ApplyUpdatedTrack(TrackDescriptor updatedTrack)
    {
        string trackId = updatedTrack.Id;
        UpdateSourcePool(updatedTrack);
        int curIdx = GetCurrentQueueIndex();
        if (!File.Exists(updatedTrack.LocalFilePath))
        {
            Schedule(() => _streamCache.RemoveResource(trackId));
            if (updatedTrack.Section == MediaSection.YouTube)
            {
                RemoveTrackByIdFromQueue(trackId);
                return;
            }
        }

        for (int i = 0; i < _activeQueue.Count; i++)
        {
            if (_activeQueue[i].Id != trackId)
            {
                continue;
            }

            _activeQueue[i] = updatedTrack;
            if (i == curIdx)
            {
                _currentTrack = updatedTrack;
            }
            if (i < _player.MediaItemCount && (i != curIdx || !_player.PlayWhenReady || updatedTrack.Section == MediaSection.YouTube))
            {
                long pos = _player.CurrentPosition;
                _player.ReplaceMediaItem(i, BuildMediaSource(updatedTrack).MediaItem!);
                if (i == curIdx)
                {
                    _player.SeekTo(i, pos);
                    ApplyInitialAudioOffloadMode();
                    _ = LoadTrackExtrasSafeAsync(updatedTrack, i);
                }
            }
        }
        StateChanged?.Invoke();
    }

    private void UpdateSourcePool(TrackDescriptor updated)
    {
        if (_sourcePool is null)
        {
            return;
        }
        for (int i = 0; i < _sourcePool.Count; i++)
        {
            if (_sourcePool[i].Id == updated.Id)
            {
                _sourcePool[i] = updated;
            }
        }
    }

    public void ToggleSmartOrder()
    {
        RunOnMainLooper(() =>
        {
            if (_activeSection != MediaSection.Navidrome)
            {
                return;
            }
            _isSmartOrderEnabled = !_isSmartOrderEnabled;
            _queueGeneration++;
            if (_isSmartOrderEnabled && _currentTrack is not null)
            {
                RerankUpcomingSmartItems();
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

        int idx = GetCurrentQueueIndex();
        if (idx < 0 || idx >= _activeQueue.Count)
            return (null, null);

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
            ApplyInitialAudioOffloadMode();

            if (_activeSection == MediaSection.YouTube && _currentTrack is not null)
            {
                SaveProgress(_currentTrack.Id, _player.CurrentPosition, _player.Duration, _playbackSpeed);
            }

            PersistCurrentSectionState();
            StateChanged?.Invoke();
        });
    }

    public void SetTemporarySpeedBoost(float? speed)
    {
        _player.PlaybackParameters = new PlaybackParameters(speed ?? _playbackSpeed, 1f);
    }

    public void TogglePlayPause()
    {
        RunOnMainLooper(() =>
        {
            EnsureMediaSessionControllerConnected();
            if (_player.PlaybackState == ENDED && _activeQueue.Count > 0)
            {
                _player.SeekTo(0);
                _player.Prepare();
                _player.Play();
            }
            else if (_player.PlayWhenReady)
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
                SaveProgress(_currentTrack.Id, target, _player.Duration, _playbackSpeed);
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
                SaveProgress(_currentTrack.Id, Math.Max(0L, _player.CurrentPosition), _player.Duration, _playbackSpeed);
            }

            _pendingManualSelectionFlag = false;
            if (_player.HasNextMediaItem)
            {
                _player.SeekToNextMediaItem();
            }
            else if (_isSmartOrderEnabled)
            {
                ReplenishSmartQueueTail(advanceAfterAppend: true);
            }
        });
    }

    public void SkipPrevious(bool restartAfterThreshold = true)
    {
        RunOnMainLooper(() =>
        {
            if (restartAfterThreshold && _player.CurrentPosition > 4_000)
            {
                _player.SeekTo(0);
                if (_activeSection == MediaSection.YouTube && _currentTrack is not null)
                    SaveProgress(_currentTrack.Id, 0L, _player.Duration, _playbackSpeed);
                return;
            }

            if (_activeSection == MediaSection.YouTube && _currentTrack is not null)
            {
                SaveProgress(_currentTrack.Id, Math.Max(0L, _player.CurrentPosition), _player.Duration, _playbackSpeed);
            }

            _pendingManualSelectionFlag = false;
            _isPrevious = _player.HasPreviousMediaItem;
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
            TrackDescriptor? storedTrack = await Task.Factory.StartNew(() => _db.GetTrackById(track.Id), ct, TaskCreationOptions.None, _worker);
            if (storedTrack is null)
            {
                return;
            }

            isFavorite = !storedTrack.IsFavorite;
            await Task.Factory.StartNew(() => _db.SetTrackFavorite(track.Id, isFavorite), ct, TaskCreationOptions.None, _worker);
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

            UpdateSourcePool(track with { IsFavorite = isFavorite });
            if (_isSmartOrderEnabled && track.Section == _activeSection)
            {
                RerankUpcomingSmartItems();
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

        // Automatic self-healing recovery ONLY when an audio decoder/sink/offload error occurs (4000..5999)
        bool isAudioDecoderOrSinkError = error.ErrorCode >= 4000 && error.ErrorCode < 6000;
        if (!_disableAudioOffloadFallback && isAudioDecoderOrSinkError)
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
        _consecutiveErrors++;
        if (_consecutiveErrors < 3 && _player.HasNextMediaItem)
        {
            _player.SeekToNextMediaItem();
            _player.Prepare();
            _player.Play();
        }
        else if (_consecutiveErrors >= 3)
        {
            _player.Pause();
            StateChanged?.Invoke();
        }
    }

    public void OnPlayWhenReadyChanged(bool playWhenReady, int reason)
    {
        StateChanged?.Invoke();
    }

    public void OnPlaybackStateChanged(int playbackState)
    {
        if (playbackState == ENDED && !_player.HasNextMediaItem)
        {
            _endOfTrackSleep = false;
            _player.PlayWhenReady = false;
        }
        StateChanged?.Invoke();
    }

    public void OnMediaItemTransition(MediaItem? mediaItem, int reason)
    {
        try
        {
            _consecutiveErrors = 0;
            if (reason == PLAYLIST_CHANGED || mediaItem is null)
            {
                return;
            }
            _queueGeneration++;
            bool wasNaturalCompletion = reason == Media3TransitionReasonAuto;
            bool previous = _isPrevious;
            _isPrevious = false;
            if (_endOfTrackSleep && (wasNaturalCompletion || reason == 0))
            {
                _endOfTrackSleep = false;
                _player.Pause();
            }
            bool wasManual = _pendingManualSelectionFlag;
            _pendingManualSelectionFlag = false;

            TrackDescriptor? prevTrack = _currentTrack;
            if (prevTrack is not null)
            {
                RecordOutgoingTrackOutcome(prevTrack, wasNaturalCompletion, isManualSelection: wasManual || previous);

                if (prevTrack.Section == MediaSection.YouTube && wasNaturalCompletion)
                {
                    long fullDurMs = Math.Max((long)prevTrack.Duration.TotalMilliseconds, 1L);
                    SaveProgress(prevTrack.Id, fullDurMs, fullDurMs, _playbackSpeed);
                }

            }

            int idx = _player.CurrentMediaItemIndex;
            _currentQueueIndex = idx >= 0 && idx < _activeQueue.Count ? idx : -1;
            _currentTrack = _currentQueueIndex >= 0 ? _activeQueue[_currentQueueIndex] : null;
            ResetCurrentTrackPlayTimer(_player.IsPlaying);

            if (wasManual && _isSmartOrderEnabled && _currentTrack is not null)
            {
                TrackDescriptor picked = _currentTrack;
                Schedule(() => _smartSelector.SeedFromManualPick(picked, _db.GetTrackProfile(picked.Id), null, null));
                RerankUpcomingSmartItems();
            }
            SetTemporarySpeedBoost(null);

            if (_activeSection == MediaSection.YouTube && _currentTrack is not null)
            {
                YouTubeDownloadRecord? ytRec = _downloads.GetValueOrDefault(_currentTrack.Id);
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
            TrimQueueHistoryIfNeeded();

            if (!wasManual && !previous && _isSmartOrderEnabled && _currentQueueIndex >= _activeQueue.Count - 3)
            {
                ReplenishSmartQueueTail();
            }

            PreloadNextProfile();
            _ = LoadTrackExtrasSafeAsync(_currentTrack, _currentQueueIndex);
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
        if (isPlaying)
        {
            _consecutiveErrors = 0;
            if (_playSegmentStartRealtimeMs == 0)
                _playSegmentStartRealtimeMs = SystemClock.ElapsedRealtime();
        }
        else
        {
            if (_playSegmentStartRealtimeMs > 0)
            {
                _accumulatedPlayMs += Math.Max(0L, SystemClock.ElapsedRealtime() - _playSegmentStartRealtimeMs);
                _playSegmentStartRealtimeMs = 0;
            }
            PersistCurrentSectionState();
        }

        ScheduleYouTubeCheckpoint();
        StateChanged?.Invoke();
    }

    private long GetCurrentTrackListenedMs()
    {
        long total = _accumulatedPlayMs;
        if (_playSegmentStartRealtimeMs > 0)
            total += Math.Max(0L, SystemClock.ElapsedRealtime() - _playSegmentStartRealtimeMs);
        return total;
    }

    private void ResetCurrentTrackPlayTimer(bool isCurrentlyPlaying)
    {
        _accumulatedPlayMs = 0;
        _playSegmentStartRealtimeMs = isCurrentlyPlaying ? SystemClock.ElapsedRealtime() : 0L;
    }

    private void RecordOutgoingTrackOutcome(
        TrackDescriptor outgoingTrack,
        bool wasNaturalCompletion,
        bool isManualSelection)
    {
        long listenedMs = GetCurrentTrackListenedMs();
        if (!wasNaturalCompletion && listenedMs <= 500)
        {
            return;
        }

        int generation = _queueGeneration;
        Schedule(() =>
        {
            var prevProfile = _db.GetTrackProfile(outgoingTrack.Id);
            TimeSpan effectiveListened = wasNaturalCompletion
                ? outgoingTrack.Duration
                : TimeSpan.FromMilliseconds(listenedMs);

            var eventType = _smartSelector.RecordTransition(
                outgoingTrack,
                prevProfile,
                effectiveListened,
                isManualUserSelectionOfSpecificTrack: isManualSelection);

            float ratio = outgoingTrack.Duration.TotalMilliseconds > 0
                ? (float)(effectiveListened.TotalMilliseconds / outgoingTrack.Duration.TotalMilliseconds)
                : 1f;

            int newPlayCount = _db.RecordListenOutcome(outgoingTrack, eventType, ratio);
            RunOnMainLooper(() =>
            {
                UpdateQueueTrackPlayCount(outgoingTrack.Id, newPlayCount);
                if (generation == _queueGeneration && eventType == ListenEventType.EarlySkip && _isSmartOrderEnabled)
                {
                    RerankUpcomingSmartItems();
                }
            });

            if (eventType == ListenEventType.CompletedPlay && outgoingTrack.Section == MediaSection.Navidrome)
            {
                string subId = outgoingTrack.ExternalId;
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

        });
    }

    private void PreloadNextProfile()
    {
        TrackDescriptor? next = GetAdjacentQueueTracks().Next;
        if (next is null || _profiles.ContainsKey(next.Id))
        {
            return;
        }
        Schedule(() =>
        {
            if (_db.GetTrackProfile(next.Id) is TrackAudioProfile profile)
            {
                RunOnMainLooper(() =>
                {
                    if (_activeQueue.Any(track => track.Id == next.Id))
                    {
                        _profiles[next.Id] = profile;
                    }
                });
            }
        });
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

            var profile = await Task.Run(() => _db.GetTrackProfile(track.Id)).ConfigureAwait(false);
            RunOnMainLooper(() =>
            {
                if (_currentTrack?.Id == track.Id)
                {
                    if (profile is not null)
                    {
                        _profiles[track.Id] = profile;
                        ApplyReplayGainForCurrentTrack();
                    }
                    CurrentTrackChanged?.Invoke(_currentTrack, profile);
                }
            });

            // 1. Fetch & inject cover art bytes into active MediaItem so Android System Notification shows album cover!
            byte[]? artBytes = await _coverArtLoader.GetOrFetchRawBytesAsync(track, CancellationToken.None)
                .ConfigureAwait(false);
            if (artBytes is { Length: > 64 })
            {
                RunOnMainLooper(() =>
                {
                    int index = _player.CurrentMediaItemIndex;
                    if (_currentTrack?.Id != track.Id || index < 0 || index >= _player.MediaItemCount)
                    {
                        return;
                    }
                    MediaItem? item = _player.GetMediaItemAt(index);
                    if (item?.MediaId == track.Id && item.MediaMetadata?.ArtworkData is not { Count: > 0 })
                    {
                        MediaItem enriched = item.BuildUpon()!.SetMediaMetadata(BuildMediaMetadata(_currentTrack, artBytes))!.Build()!;
                        _player.ReplaceMediaItem(index, enriched);
                    }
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
                        {
                            _profiles[track.Id] = extracted;
                            ApplyReplayGainForCurrentTrack();
                            CurrentTrackChanged?.Invoke(_currentTrack, extracted);
                        }
                    });
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("ExonPlayback", $"LoadTrackExtrasSafe warning: {ex.Message}");
        }
    }

    public void OnAudioSessionIdChanged(int audioSessionId)
    {
        ApplyReplayGainForCurrentTrack();
    }

    private void ApplyReplayGainForCurrentTrack()
    {
        if (_currentTrack is null || _activeSection == MediaSection.YouTube)
        {
            _enhancer?.SetEnabled(false);
            _player.Volume = 1.0f;
            return;
        }

        float? rgDb = _currentTrack.ReplayGainTrackDb;
        float? rgPeak = _currentTrack.ReplayGainPeak;

        if (rgDb is null)
        {
            TrackAudioProfile? prof = CurrentTrackProfile;
            if (prof is not null && prof.ReplayGainDb != 0f)
            {
                rgDb = prof.ReplayGainDb;
                rgPeak = prof.ReplayGainPeak;
            }
        }

        _player.Volume = ReplayGainCalculator.CalculateLinearVolume(
            rgDb,
            rgPeak,
            preampDb: _preamp,
            enableReplayGain: _isReplayGainEnabled);
        float boost = _isReplayGainEnabled && rgDb.HasValue ? rgDb.Value + _preamp : 0f;
        if (rgPeak is > 0f)
        {
            boost = Math.Min(boost, -20f * MathF.Log10(rgPeak.Value));
        }
        try
        {
            if (boost > 0 && _player.AudioSessionId > 0)
            {
                if (_audioSession != _player.AudioSessionId || _enhancer is null)
                {
                    _enhancer?.Release();
                    _audioSession = _player.AudioSessionId;
                    _enhancer = new global::Android.Media.Audiofx.LoudnessEnhancer(_audioSession);
                }
                _enhancer.SetTargetGain((int)(boost * 100));
                _enhancer.SetEnabled(true);
            }
            else
            {
                _enhancer?.SetEnabled(false);
            }
        }
        catch (Java.Lang.RuntimeException ex)
        {
            ExonLog.Warn("Playback", "Loudness enhancement unavailable.", ex);
            _enhancer?.Release();
            _enhancer = null;
        }
    }

    private void TrimQueueHistoryIfNeeded()
    {
        if (_activeQueue.Count <= 70 || _currentQueueIndex <= 25)
            return;

        int trimCount = _currentQueueIndex - 20;
        if (trimCount <= 0 || trimCount >= _activeQueue.Count)
            return;

        _activeQueue.RemoveRange(0, trimCount);
        if (trimCount <= _player.MediaItemCount)
            _player.RemoveMediaItems(0, trimCount);
        _currentQueueIndex -= trimCount;
    }

    private void ReplenishSmartQueueTail(bool advanceAfterAppend = false, int count = 12)
    {
        SelectTail(_activeQueue.Count, count, advanceAfterAppend);
    }

    private void RerankUpcomingSmartItems()
    {
        int current = GetCurrentQueueIndex();
        if (current >= 0)
        {
            SelectTail(Math.Min(_activeQueue.Count, current + 2), 15, false);
        }
    }

    private void SelectTail(int start, int count, bool advance)
    {
        if (start == 0)
        {
            return;
        }

        int generation = ++_queueGeneration;
        MediaSection section = _activeSection;
        TrackDescriptor anchor = _activeQueue[start - 1];
        List<TrackDescriptor>? snapshot = _sourcePool?.ToList();
        List<TrackDescriptor> pinned = _activeQueue.Skip(start).Where(track => _pinned.Contains(track.Id)).ToList();
        HashSet<string> excluded = _activeQueue.Take(start).Concat(pinned).Select(track => track.Id).ToHashSet(StringComparer.Ordinal);

        Schedule(() =>
        {
            IReadOnlyList<TrackDescriptor> pool = snapshot ?? _db.GetTracks(section);
            Dictionary<string, TrackAudioProfile> profiles = _db.GetProfilesForSection(section);
            IReadOnlyList<TrackDescriptor> selected = _smartSelector.SelectNextTracks(
                pool, profiles, _db.GetAllAffinities(), anchor, count: count, excludedTrackIds: excluded);
            RunOnMainLooper(() =>
            {
                if (generation != _queueGeneration || section != _activeSection || !_isSmartOrderEnabled)
                {
                    return;
                }
                if (selected.Count > 0)
                {
                    if (start < _activeQueue.Count)
                    {
                        _player.RemoveMediaItems(start, _player.MediaItemCount);
                        _activeQueue.RemoveRange(start, _activeQueue.Count - start);
                    }
                    if (_sourcePool is not null)
                    {
                        Dictionary<string, TrackDescriptor> latest = new(StringComparer.Ordinal);
                        foreach (TrackDescriptor track in _sourcePool)
                        {
                            latest[track.Id] = track;
                        }
                        selected = selected.Where(track => latest.ContainsKey(track.Id)).Select(track => latest[track.Id]).ToList();
                    }
                    _activeQueue.AddRange(selected);
                    _activeQueue.AddRange(pinned);
                    _player.AddMediaSources(_activeQueue.Skip(start).Select(BuildMediaSource).ToList());
                }
                foreach (TrackDescriptor track in _activeQueue)
                {
                    if (profiles.TryGetValue(track.Id, out TrackAudioProfile? profile))
                    {
                        _profiles[track.Id] = profile;
                    }
                }
                ApplyReplayGainForCurrentTrack();
                if (advance && _player.HasNextMediaItem)
                {
                    _player.SeekToNextMediaItem();
                    _player.Play();
                }
                PersistCurrentSectionState();
                StateChanged?.Invoke();
            });
        });
    }

    private void LoadActiveQueueIntoExoPlayer(int startIndex, long startPositionMs, bool playWhenReady)
    {
        _loading = true;
        _player.Stop();
        _player.ClearMediaItems();
        _loading = false;

        if (_activeQueue.Count == 0)
        {
            _currentTrack = null;
            _currentQueueIndex = -1;
            ResetCurrentTrackPlayTimer(false);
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
        _currentQueueIndex = startIndex;
        _currentTrack = _activeQueue[startIndex];
        ResetCurrentTrackPlayTimer(false);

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
        if (playWhenReady)
            _player.Prepare();

        PreloadNextProfile();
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

    private sealed class PlaybackSourceFactory(ExonPlaybackController owner) : Java.Lang.Object, IMediaSourceMediaSourceIFactory
    {
        private readonly DefaultMediaSourceFactory _fallback = new(owner._cachedDataSourceFactory);

        public IMediaSource CreateMediaSource(MediaItem? item)
        {
            ArgumentNullException.ThrowIfNull(item);
            TrackDescriptor? track = owner._activeQueue.FirstOrDefault(track => track.Id == item.MediaId);
            if (track is { Section: MediaSection.YouTube } && IsPlayable(track))
            {
                return owner.BuildMediaSource(track, item.MediaMetadata!);
            }
            return _fallback.CreateMediaSource(item)!;
        }

        public int[] GetSupportedTypes() => _fallback.GetSupportedTypes()!;
        public IMediaSourceMediaSourceIFactory SetDrmSessionManagerProvider(AndroidX.Media3.ExoPlayer.Drm.IDrmSessionManagerProvider? provider)
        {
            _fallback.SetDrmSessionManagerProvider(provider);
            return this;
        }
        public IMediaSourceMediaSourceIFactory SetLoadErrorHandlingPolicy(AndroidX.Media3.ExoPlayer.Upstream.ILoadErrorHandlingPolicy? policy)
        {
            _fallback.SetLoadErrorHandlingPolicy(policy);
            return this;
        }
    }

    private static bool IsPlayable(TrackDescriptor track) =>
        track.Section != MediaSection.YouTube || File.Exists(track.LocalFilePath);

    private IMediaSource BuildMediaSource(TrackDescriptor track) => BuildMediaSource(track, BuildMediaMetadata(track));

    private IMediaSource BuildMediaSource(TrackDescriptor track, MediaMetadata metadata)
    {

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
                localFactory.CreateMediaSource(videoItem)!,
                localFactory.CreateMediaSource(audioItem)!);
        }

        // 2. Local or offline-downloaded file
        if (!string.IsNullOrWhiteSpace(track.LocalFilePath) && File.Exists(track.LocalFilePath))
        {
            var localItem = new MediaItem.Builder()
                .SetMediaId(track.Id)!
                .SetUri(global::Android.Net.Uri.FromFile(new Java.IO.File(track.LocalFilePath)))!
                .SetMediaMetadata(metadata)!
                .Build()!;
            return new ProgressiveMediaSource.Factory(_localDataSourceFactory).CreateMediaSource(localItem)!;
        }

        // 3. Navidrome lossless Direct Play stream
        if (track.Section == MediaSection.YouTube)
        {
            throw new FileNotFoundException("Файл YouTube отсутствует.");
        }
        Uri streamUri = _subsonic.BuildStreamUri(track.ExternalId, maxBitRateKbps: 0, format: "raw");
        var netItem = new MediaItem.Builder()
            .SetMediaId(track.Id)!
            .SetUri(global::Android.Net.Uri.Parse(streamUri.ToString()))!
            .SetCustomCacheKey(track.Id)!
            .SetMediaMetadata(metadata)!
            .Build()!;

        return new ProgressiveMediaSource.Factory(_cachedDataSourceFactory).CreateMediaSource(netItem)!;
    }

    private void PersistCurrentSectionState()
    {
        if (_loading || _disposed)
        {
            return;
        }
        int curIdx = GetCurrentQueueIndex();
        long posMs = Math.Max(0L, _player.CurrentPosition);

        if (_activeSection == MediaSection.YouTube && _currentTrack is not null)
        {
            SaveProgress(_currentTrack.Id, posMs, _player.Duration, _playbackSpeed);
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

        Schedule(() =>
        {
            _db.SaveSectionPlaybackState(state);
            _db.SetSetting(LAST_SECTION, state.Section.ToString());
        });
    }

    private void RestoreSectionState(MediaSection section, bool autoPlay)
    {
        _activeSection = section;
        _isSmartOrderEnabled = section == MediaSection.Navidrome;
        _sourcePool = null;
        _pinned.Clear();
        _profiles.Clear();
        _activeQueue.Clear();
        _currentTrack = null;
        _currentQueueIndex = -1;
        _loading = true;
        _player.ClearMediaItems();
        int generation = ++_queueGeneration;
        Schedule(() =>
        {
            SectionPlaybackState saved = _db.GetSectionPlaybackState(section);
            Dictionary<string, TrackDescriptor> tracks = saved.QueueTrackIds.Count == 0
                ? new() : _db.GetTracks(section).ToDictionary(track => track.Id, StringComparer.Ordinal);
            List<TrackDescriptor> queue = saved.QueueTrackIds.Where(tracks.ContainsKey)
                .Select(id => tracks[id]).Where(IsPlayable).ToList();
            int idx = queue.Count == 0 ? -1 : Math.Clamp(saved.CurrentIndex, 0, queue.Count - 1);
            if (idx >= 0 && queue[idx].Id != saved.CurrentTrackId)
            {
                int found = queue.FindIndex(track => track.Id == saved.CurrentTrackId);
                if (found >= 0)
                {
                    idx = found;
                }
            }

            Dictionary<string, TrackAudioProfile> profiles = new();
            _smartSelector.ResetSession();
            foreach (TrackDescriptor track in queue.Skip(Math.Max(0, idx - 1)).Take(3))
            {
                if (_db.GetTrackProfile(track.Id) is TrackAudioProfile profile)
                {
                    profiles[track.Id] = profile;
                }
            }
            if (idx >= 0 && section == MediaSection.Navidrome)
            {
                _smartSelector.HydrateFromHistory(queue.Take(idx + 1), profiles, queue[idx]);
            }
            YouTubeDownloadRecord? video = idx >= 0 && section == MediaSection.YouTube ? _db.GetYouTubeDownload(queue[idx].Id) : null;
            RunOnMainLooper(() =>
            {
                if (generation != _queueGeneration)
                {
                    return;
                }
                _loading = false;
                _isSmartOrderEnabled = section == MediaSection.Navidrome && saved.IsSmartOrderEnabled;
                _playbackSpeed = Math.Clamp(video?.PreferredSpeed ?? saved.PlaybackSpeed, 0.5f, 2.5f);
                _repeatMode = saved.RepeatMode;
                _activeQueue.AddRange(queue);
                foreach ((string id, TrackAudioProfile profile) in profiles)
                {
                    _profiles[id] = profile;
                }
                long position = idx >= 0 && queue[idx].Id == saved.CurrentTrackId ? saved.PositionMs : 0;
                if (video is not null && video.LastPositionMs < video.DurationMs - 5_000)
                {
                    position = video.LastPositionMs;
                }
                LoadActiveQueueIntoExoPlayer(Math.Max(idx, 0), position, autoPlay);
                CompleteResumption();
                Schedule(() => _db.SetSetting(LAST_SECTION, section.ToString()));
            });
        });
    }

    private event Action? Restored;

    private void CompleteResumption()
    {
        Action? callbacks = Restored;
        Restored = null;
        callbacks?.Invoke();
    }

    public void ResumeWhenReady(Action<MediaSession.MediaItemsWithStartPosition?> callback)
    {
        if (_loading)
        {
            Restored += () => ResumeWhenReady(callback);
            return;
        }
        for (int i = _activeQueue.Count - 1; i >= 0; i--)
        {
            if (!IsPlayable(_activeQueue[i]))
            {
                RemoveFromQueue(i);
            }
        }
        if (_activeQueue.Count == 0)
        {
            callback(null);
            return;
        }
        List<MediaItem> items = _activeQueue.Select(track => BuildMediaSource(track).MediaItem!).ToList();
        callback(new MediaSession.MediaItemsWithStartPosition(items, GetCurrentQueueIndex(), _player.CurrentPosition));
    }

    public void SetSessionItems(IList<MediaItem> items, int index, long position)
    {
        if (items.Count == _activeQueue.Count && items.Select(item => item.MediaId).SequenceEqual(_activeQueue.Select(track => track.Id)))
        {
            LoadActiveQueueIntoExoPlayer(index, position, _player.PlayWhenReady);
        }
    }

    private void SaveProgress(string id, long position, long duration, float speed)
    {
        if (_downloads.TryGetValue(id, out YouTubeDownloadRecord? record))
        {
            _downloads[id] = record with { LastPositionMs = position, PreferredSpeed = speed };
        }
        Schedule(() => _db.UpdateYouTubeProgress(id, position, duration, speed));
    }

    private void UpdateQueueTrackPlayCount(string trackId, int newPlayCount)
    {
        for (int i = 0; i < _activeQueue.Count; i++)
        {
            if (_activeQueue[i].Id == trackId)
            {
                _activeQueue[i] = _activeQueue[i] with { PlayCount = newPlayCount };
                UpdateSourcePool(_activeQueue[i]);
            }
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
            SaveProgress(_currentTrack.Id, _player.CurrentPosition, _player.Duration, _playbackSpeed);
        }
        ScheduleYouTubeCheckpoint();
    }

    private void RunOnMainLooper(Action action)
    {
        if (_disposed)
        {
            return;
        }
        if (Looper.MyLooper() == Looper.MainLooper)
        {
            action();
        }
        else
        {
            _mainHandler.Post(() =>
            {
                if (!_disposed)
                {
                    action();
                }
            });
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
