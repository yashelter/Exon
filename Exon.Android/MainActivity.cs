using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Provider;
using Android.Util;
using Android.Views;
using Android.Views.Animations;
using RepeatMode = Exon.Core.Domain.RepeatMode;
using Android.Views.InputMethods;
using Android.Animation;
using Google.Android.Material.TextField;
using Google.Android.Material.Dialog;
using Google.Android.Material.BottomSheet;
using Google.Android.Material.ProgressIndicator;
using Android.Widget;
using AndroidX.AppCompat.App;
using AndroidX.Core.View;
using AndroidX.RecyclerView.Widget;
using AndroidX.SwipeRefreshLayout.Widget;
using Exon.Android.Diagnostics;
using Exon.Android.Playback;
using Exon.Android.Sections.Navidrome;
using Exon.Android.Sections.YouTube;
using Exon.Android.UI.Controls;
using Exon.Android.UI.Obsidian;
using Exon.Core.Domain;

namespace Exon.Android;

[Activity(
    Label = "@string/app_name",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.Orientation)]
public sealed partial class MainActivity : AppCompatActivity
{
    private const long PLAYBACK_PROGRESS_INTERVAL_MS = 450;

    private enum SubTab
    {
        Library = 0,
        Favorites = 1,
        Playlists = 2,
        YouTubeBrowser = 3
    }

    private ExonServiceContainer _svc = null!;
    private SpringDriver _springs = null!;
    private SpringFloat _sheetSpring = null!;
    private SpringFloat _miniSwipeSpring = null!;

    private SubTab _currentSubTab = SubTab.Library;
    private PlaylistSummary? _openedPlaylist;
    private string _searchFilter = string.Empty;
    private bool _searchOpen;
    private bool _isSettingsTabActive;
    private bool _isFullPlayerExpanded;
    private bool _isStarted;
    private string? _pendingBrowserHandoffVideoId;
    private long _pendingBrowserHandoffPosMs;

    private int _topInsetPx;
    private int _bottomInsetPx;
    private float _sheetDragStartVal;
    private GradientDrawable _sheetBackground = null!;
    private GradientDrawable _libraryBackground = null!;
    private LinearLayout _playerColumns = null!;
    private ScrollView _playerScroll = null!;
    private LinearLayout _playerDetails = null!;
    private SpringFloat _coverScale = null!;
    private FrameLayout _fpBtnPrev = null!;
    private FrameLayout _fpBtnNext = null!;
    private FrameLayout _miniNext = null!;
    private FrameLayout _quickAction = null!;
    private ImageView _quickIcon = null!;
    private FrameLayout _btnUpload = null!;
    private global::AndroidX.Activity.Result.ActivityResultLauncher _audioPickerLauncher = null!;
    private TextView _downloadBadge = null!;
    private ValueAnimator? _searchAnimation;
    private const string STATE_TAB = "tab";
    private const string STATE_PLAYLIST = "playlist";
    private const string STATE_SEARCH = "search";
    private const string STATE_SETTINGS = "settings";
    private const string STATE_PLAYER = "player";
    private const string STATE_QUEUE = "queue";
    private const string STATE_FILTER = "filter";
    private const string STATE_SORT = "sort";

    private readonly Handler _uiHandler = new(Looper.MainLooper!);
    private Action? _hideToastAction;
    private Action? _playbackProgressTick;
    private Action? _onLogChangedHandler;
    private Action<string>? _onPlaybackErrorHandler;
    private Action<TrackDescriptor?, TrackAudioProfile?>? _onCurrentTrackChangedHandler;
    private Action<string>? _onNavSyncStatusHandler;
    private Action? _onNavDownloadStateHandler;

    // Layer 1: Obsidian Library Shell
    private FrameLayout _rootFrame = null!;
    private FrameLayout _libraryShell = null!;
    private View _libraryDimOverlay = null!;
    private LinearLayout _topHeader = null!;
    private View _hdrKickerDot = null!;
    private TextView _hdrKicker = null!;
    private TextView _hdrTitle = null!;
    private FrameLayout _btnSearch = null!;
    private ImageView _icSearch = null!;
    private LinearLayout _searchDrawer = null!;
    private EditText _searchBox = null!;
    private ObsidianSettingsView _settingsView = null!;

    private SlidingTabStripView _tabStrip = null!;

    // ViewPager2-style continuous Tab Pager + 4 real pages
    private FrameLayout _pagerHost = null!;
    private ObsidianTabPagerLayout _tabPager = null!;
    private TextView _edgePeekLeft = null!;
    private TextView _edgePeekRight = null!;

    private LinearLayout _page0Container = null!;
    private LinearLayout _ytDownloadQueueCard = null!;
    private SwipeRefreshLayout _page0Refresh = null!;
    private RecyclerView _page0Recycler = null!;
    private TrackListAdapter _page0Adapter = null!;

    private SwipeRefreshLayout _page1Refresh = null!;
    private RecyclerView _page1Recycler = null!;
    private TrackListAdapter _page1Adapter = null!;

    private LinearLayout _page2Container = null!;
    private LinearLayout _playlistToolbar = null!;
    private FrameLayout _btnPlaylistBack = null!;
    private TextView _playlistToolbarTitle = null!;
    private TextView _playlistToolbarSub = null!;
    private TextView _btnPlaylistAction = null!;
    private RecyclerView _page2Recycler = null!;
    private TrackListAdapter _page2Adapter = null!;

    private YouTubeEmbeddedBrowserView _ytBrowserView = null!;

    // Floating Toast
    private TextView _toastPill = null!;

    // Floating Mini-Player + Bottom Section Nav
    private LinearLayout _bottomDock = null!;
    private FrameLayout _miniPlayerCard = null!;
    private LinearLayout _miniSwipeInner = null!;
    private TextView _miniHintLeft = null!;
    private TextView _miniHintRight = null!;
    private ImageView _miniCoverImage = null!;
    private TextView _miniTitle = null!;
    private TextView _miniSubtitle = null!;
    private FrameLayout _miniPlayBtn = null!;
    private ImageView _miniPlayIcon = null!;
    private View _miniProgressFill = null!;
    private ObsidianBottomNavBar _bottomNav = null!;

    // Layer 2: Continuous-Drag Full Player Sheet + Queue Sub-Panel
    private FullPlayerSheetContainer _fullPlayerSheet = null!;
    private AmbientGlowView _ambientGlow = null!;
    private LinearLayout _fullPlayerContent = null!;
    private ObsidianQueueView _queueOverlay = null!;
    private LinearLayout _fpTopBarDragZone = null!;
    private TextView _fpSectionLabel = null!;
    private TextView _fpBtnSpeed = null!;
    private ArtworkCarouselView _artworkCarousel = null!;
    private TextView _fpTitle = null!;
    private TextView _fpArtist = null!;
    private FrameLayout _fpBtnFav = null!;
    private ImageView _fpFavIcon = null!;
    private LinearLayout _fpBadgesRow = null!;
    private FrameLayout _waveformHost = null!;
    private WaveformSeekBarView _waveformView = null!;
    private TextView _scrubBubble = null!;
    private TextView _lblTimeCurrent = null!;
    private TextView _lblTimeTotal = null!;
    private FrameLayout _fpBtnSmart = null!;
    private ImageView _fpSmartIcon = null!;
    private FrameLayout _fpBtnPlay = null!;
    private ImageView _fpPlayIcon = null!;
    private FrameLayout _fpBtnRepeat = null!;
    private ImageView _fpRepeatIcon = null!;
    private TextView _fpBtnDownload = null!;
    private TextView _fpBtnRg = null!;
    private TextView _fpBtnVideo = null!;
    private TextView _fpBtnQueue = null!;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _svc = ExonApp.Services;
        _springs = new SpringDriver();

        ConfigureEdgeToEdge();
        _audioPickerLauncher = RegisterForActivityResult(
            new global::AndroidX.Activity.Result.Contract.ActivityResultContracts.StartActivityForResult(),
            new AudioPickerCallback(this))!;
        BuildObsidianLayout();
        OnBackPressedDispatcher.AddCallback(this, new MainBackPressedCallback(this));
        ApplySystemInsetsListener();
        WireServiceEvents();
        RequestStartupPermissionsIfNeeded();
        _svc.Playback.EnsureMediaSessionControllerConnected();

        _playbackProgressTick = OnPlaybackProgressTick;
        if (savedInstanceState is not null)
        {
            _currentSubTab = (SubTab)savedInstanceState.GetInt(STATE_TAB);
            _isSettingsTabActive = savedInstanceState.GetBoolean(STATE_SETTINGS);
            _filterIndex = savedInstanceState.GetInt(STATE_FILTER);
            _sort = (SortMode)savedInstanceState.GetInt(STATE_SORT);
            if (savedInstanceState.GetString(STATE_PLAYLIST) is { } playlistId)
            {
                _openedPlaylist = _svc.Database.GetPlaylistDetail(playlistId)?.Summary;
            }
            if (savedInstanceState.GetString(STATE_SEARCH) is { } query)
            {
                _searchBox.Text = query;
                ToggleSearchDrawer(true);
            }
            if (savedInstanceState.GetBoolean(STATE_PLAYER))
            {
                SetFullPlayerExpanded(true);
                if (savedInstanceState.GetBoolean(STATE_QUEUE))
                {
                    ShowQueueOverlay(true);
                }
            }
        }
        _waveformView.SetWaveform(_svc.Playback.CurrentTrackProfile?.WaveformPeaks);
        RefreshAllUi(rebuildPages: true);
        HandleLaunchIntent(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Intent = intent;
        HandleLaunchIntent(intent);
    }

    private void HandleLaunchIntent(Intent? intent)
    {
        if (intent?.GetBooleanExtra(YouTubeDownloadScheduler.EXTRA_OPEN_YOUTUBE_DOWNLOADS, false) != true)
        {
            return;
        }
        intent.RemoveExtra(YouTubeDownloadScheduler.EXTRA_OPEN_YOUTUBE_DOWNLOADS);
        OpenSectionOrSettingsTab(ObsidianBottomNavBar.TabYouTube);
        _tabPager.AnimateToPage((int)SubTab.Library);
        _downloadsExpanded = true;
        RefreshYouTubeDownloadQueueUi();
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        outState.PutInt(STATE_TAB, (int)_currentSubTab);
        outState.PutInt(STATE_FILTER, _filterIndex);
        outState.PutInt(STATE_SORT, (int)_sort);
        outState.PutString(STATE_PLAYLIST, _openedPlaylist?.Id);
        outState.PutString(STATE_SEARCH, _searchOpen ? _searchFilter : null);
        outState.PutBoolean(STATE_SETTINGS, _isSettingsTabActive);
        outState.PutBoolean(STATE_PLAYER, _isFullPlayerExpanded);
        outState.PutBoolean(STATE_QUEUE, _queueOverlay.Visibility == ViewStates.Visible);
    }

    protected override void OnStart()
    {
        base.OnStart();
        _isStarted = true;
        bool ytBrowserActive = !_isSettingsTabActive
            && _svc.Playback.ActiveSection == MediaSection.YouTube
            && _currentSubTab == SubTab.YouTubeBrowser
            && !_isFullPlayerExpanded;
        _ytBrowserView.SetTabVisible(ytBrowserActive);
        _waveformView.SetHostActive(_isFullPlayerExpanded && _queueOverlay.Visibility != ViewStates.Visible);
        SchedulePlaybackProgressTick();
        _settingsView.RefreshState();
        _bottomNav.SetHasErrorsBadge(ExonLog.GetErrorCount() > 0);
        RefreshYouTubeDownloadQueueUi();
        RefreshAllUi(rebuildPages: false);
    }

    protected override void OnPause()
    {
        _svc.Playback.FlushPersistState();
        _ytBrowserView.SetTabVisible(false);
        base.OnPause();
    }

    protected override void OnUserLeaveHint()
    {
        base.OnUserLeaveHint();
        _svc.Playback.FlushPersistState();

        // Minimize while watching YouTube in the embedded browser ->
        // seamlessly hand off to native background ExoPlayer (using cached audio or auto-downloading Opus)
        if (!_isFullPlayerExpanded &&
            !_isSettingsTabActive &&
            _svc.Playback.ActiveSection == MediaSection.YouTube &&
            _currentSubTab == SubTab.YouTubeBrowser &&
            _ytBrowserView.IsVideoPageOpen &&
            !_svc.Playback.GetLiveProgress().IsPlaying)
        {
            _ytBrowserView.CaptureActiveVideoForHandoff((url, videoId, posMs) =>
            {
                RunOnUiThread(() =>
                {
                    try
                    {
                        string trackId = TrackDescriptor.MakeId(MediaSection.YouTube, videoId);
                        TrackDescriptor? existing = _svc.Database.GetTrackById(trackId);
                        if (System.IO.File.Exists(existing?.LocalFilePath))
                        {
                            ExonLog.Info("YouTube", $"Handing off cached video {videoId} at {posMs} ms");
                            _svc.Playback.PlayOrAppendDownloadedYouTubeTrack(existing, handoffStartMs: posMs);
                            return;
                        }

                        _pendingBrowserHandoffVideoId = videoId;
                        _pendingBrowserHandoffPosMs = posMs;
                        ExonLog.Info("YouTube", $"Queueing background audio for {videoId} at {posMs} ms");
                        _svc.YouTubeDownloads.Enqueue(url, YouTubeDownloadQuality.AudioOnlyOpus, _ytBrowserView.CurrentVideoTitle, updateQuality: false);
                    }
                    catch (Exception ex)
                    {
                        ExonLog.Warn("YouTube", $"Background browser handoff failed: {ex.Message}");
                    }
                });
            });
        }
    }

    protected override void OnStop()
    {
        _isStarted = false;
        _svc.Playback.FlushPersistState();
        _ytBrowserView.SetTabVisible(false);
        if (_playbackProgressTick is not null)
        {
            _uiHandler.RemoveCallbacks(_playbackProgressTick);
        }

        _waveformView.SetHostActive(false);
        base.OnStop();
    }

    protected override async void OnPostResume()
    {
        base.OnPostResume();
        if (_isStarted)
        {
            RefreshChromeForActiveTab();
        }
        _svc.YouTubeDownloads.ReschedulePending();
        RefreshYouTubeDownloadQueueUi();
        await _svc.AppUpdates.CheckAsync(automatic: true, System.Threading.CancellationToken.None);
    }

    protected override void OnDestroy()
    {
        _listRequest?.Cancel();
        _listRequest?.Dispose();
        _uiHandler.RemoveCallbacksAndMessages(null);
        _searchAnimation?.Cancel();
        _svc.Playback.FlushPersistState();
        _svc.Playback.StateChanged -= OnPlaybackStateChanged;
        _svc.Playback.FavoriteChanged -= OnPlaybackFavoriteChanged;
        if (_onPlaybackErrorHandler is not null)
            _svc.Playback.PlaybackErrorOccurred -= _onPlaybackErrorHandler;
        if (_onCurrentTrackChangedHandler is not null)
            _svc.Playback.CurrentTrackChanged -= _onCurrentTrackChangedHandler;
        if (_onNavSyncStatusHandler is not null)
            _svc.Navidrome.SyncStatusChanged -= _onNavSyncStatusHandler;
        if (_onNavDownloadStateHandler is not null)
            _svc.Navidrome.DownloadStateChanged -= _onNavDownloadStateHandler;
        _svc.AppUpdates.StateChanged -= OnAppUpdateStateChanged;
        _svc.YouTube.StatusChanged -= OnYouTubeDownloadStatus;
        _svc.YouTubeDownloads.Finished -= OnYouTubeDownloadStatus;
        _svc.YouTubeDownloads.QueueChanged -= OnYouTubeDownloadQueueChanged;
        _svc.YouTubeDownloads.TrackCompleted -= OnYouTubeTrackCompleted;
        if (_onLogChangedHandler is not null)
            ExonLog.EntriesChanged -= _onLogChangedHandler;
        _ytBrowserView.DestroyWebView();
        _springs.StopAll();
        base.OnDestroy();
    }

    private bool HandleBackNavigation()
    {
        if (_queueOverlay.Visibility == ViewStates.Visible)
        {
            ShowQueueOverlay(false);
            return true;
        }

        if (_isFullPlayerExpanded || _sheetSpring.Value > 0.15f)
        {
            SetFullPlayerExpanded(false);
            return true;
        }

        if (_isSettingsTabActive)
        {
            OpenSectionOrSettingsTab(SectionToNavTab(_svc.Playback.ActiveSection));
            return true;
        }

        if (_searchOpen)
        {
            ToggleSearchDrawer(false);
            return true;
        }

        if (_svc.Playback.ActiveSection == MediaSection.YouTube &&
            _currentSubTab == SubTab.YouTubeBrowser &&
            _ytBrowserView.CanNavigateBack)
        {
            _ytBrowserView.NavigateBack();
            return true;
        }

        if (_openedPlaylist is not null)
        {
            _openedPlaylist = null;
            RefreshListContent();
            return true;
        }

        if (_svc.Playback.GetLiveProgress().IsPlaying)
        {
            MoveTaskToBack(true);
            return true;
        }

        return false;
    }

    private sealed class MainBackPressedCallback(MainActivity activity)
        : global::AndroidX.Activity.OnBackPressedCallback(true)
    {
        public override void HandleOnBackPressed()
        {
            if (activity.HandleBackNavigation())
                return;

            Enabled = false;
            activity.OnBackPressedDispatcher.OnBackPressed();
            Enabled = true;
        }
    }

    private void ConfigureEdgeToEdge()
    {
        if (Window is null) return;
        AndroidX.Activity.EdgeToEdge.Enable(this);
        var controller = WindowCompat.GetInsetsController(Window, Window.DecorView);
        if (controller is not null)
        {
            controller.AppearanceLightStatusBars = false;
            controller.AppearanceLightNavigationBars = false;
        }
    }

    private void ApplySystemInsetsListener()
    {
        ViewCompat.SetOnApplyWindowInsetsListener(_rootFrame, new InsetsListener((topPx, bottomPx) =>
        {
            _topInsetPx = Math.Max(topPx, Dp(28));
            _bottomInsetPx = Math.Max(bottomPx, Dp(12));
            ApplySafeAreaPaddings();
        }));
        ViewCompat.RequestApplyInsets(_rootFrame);
    }

    private void ApplySafeAreaPaddings()
    {
        // Top header strictly below camera punch-hole + status bar (+10dp breathing room)
        _topHeader.SetPadding(Dp(16), _topInsetPx + Dp(6), Dp(11), Dp(6));

        // Bottom dock clears gesture navigation bar cleanly
        _bottomDock.SetPadding(Dp(10), Dp(8), Dp(10), _bottomInsetPx + Dp(8));

        // Lists & Settings scroll cleanly behind floating mini-player + bottom nav
        int listBottomPad = Dp(136) + _bottomInsetPx;
        _page0Recycler.SetPadding(0, Dp(2), 0, listBottomPad);
        _page1Recycler.SetPadding(0, Dp(2), 0, listBottomPad);
        _page2Recycler.SetPadding(0, Dp(2), 0, listBottomPad);
        _ytBrowserView.SetPadding(0, 0, 0, Dp(126) + _bottomInsetPx);
        _settingsView.SetPadding(0, 0, 0, listBottomPad);

        // Full Player top bar clears camera cutout and bottom strip clears gesture bar
        _fullPlayerContent.SetPadding(Dp(14), _topInsetPx + Dp(4), Dp(14), _bottomInsetPx + Dp(6));
        _queueOverlay.ApplySafeAreaPadding(_topInsetPx, _bottomInsetPx);

        // Toast pill floats cleanly above mini-player
        if (_toastPill.LayoutParameters is FrameLayout.LayoutParams tlp)
        {
            tlp.BottomMargin = Dp(142) + _bottomInsetPx;
            _toastPill.LayoutParameters = tlp;
        }
    }

    private void BuildObsidianLayout()
    {
        _rootFrame = new FrameLayout(this);
        _rootFrame.SetBackgroundColor(Color.Black);

        _sheetSpring = _springs.Create(0f, stiffness: 310f, damping: 28f, ApplySheetProgress);
        _miniSwipeSpring = _springs.Create(0f, stiffness: 360f, damping: 30f, ApplyMiniSwipeVisual);

        _sheetBackground = ObsidianColors.RoundedRect(ObsidianColors.Panel, Dp(26));
        _libraryBackground = ObsidianColors.RoundedRect(ObsidianColors.BgCanvas, 0f);

        // ════════════════════════════════════════════════════════════════════
        // LAYER 1: OBSIDIAN LIBRARY SHELL
        // ════════════════════════════════════════════════════════════════════
        _libraryShell = new FrameLayout(this)
        {
            Background = _libraryBackground,
            ClipToOutline = true
        };

        var mainCol = new LinearLayout(this) { Orientation = Orientation.Vertical };

        // 1. Safe Top Header (Section Kicker + Title + Search Circle Button)
        _topHeader = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        _topHeader.SetGravity(GravityFlags.CenterVertical);

        var titleCol = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var kickerRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        kickerRow.SetGravity(GravityFlags.CenterVertical);

        _hdrKickerDot = new View(this);
        _hdrKickerDot.Background = ObsidianColors.Circle(ObsidianColors.AccentNavidrome);

        _hdrKicker = new TextView(this)
        {
            Text = "МУЗЫКА · OPENSUBSONIC",
            TextSize = 10f,
            Typeface = Typeface.DefaultBold
        };
        _hdrKicker.SetSingleLine(true);
        _hdrKicker.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
        _hdrKicker.SetTextColor(ObsidianColors.AccentNavidrome);

        kickerRow.AddView(_hdrKickerDot, new LinearLayout.LayoutParams(Dp(6), Dp(6)) { RightMargin = Dp(6) });
        kickerRow.AddView(_hdrKicker);

        _hdrTitle = new TextView(this)
        {
            Text = "Navidrome",
            TextSize = 22f,
            Typeface = Typeface.DefaultBold
        };
        _hdrTitle.SetTextColor(ObsidianColors.TextPrimary);

        titleCol.AddView(kickerRow);
        titleCol.AddView(_hdrTitle);

        int searchTouchPx;
        (_btnSearch, _icSearch, searchTouchPx) = ObsidianUiFactory.CreateCircleIconButton(
            this,
            Resource.Drawable.ic_search,
            visualSizeDp: 38,
            iconSizeDp: 17,
            contentDescription: GetString(Resource.String.open_search));
        _btnSearch.Click += (_, _) => ToggleSearchDrawer(!_searchOpen);

        _topHeader.AddView(titleCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        _downloadBadge = MakePillButton("Загрузки", "Очередь загрузок");
        _downloadBadge.Click += (_, _) =>
        {
            if (_currentSubTab != SubTab.Library)
            {
                _tabPager.AnimateToPage(0);
                _downloadsExpanded = true;
            }
            else
            {
                _downloadsExpanded = !_downloadsExpanded;
            }
            RefreshYouTubeDownloadQueueUi();
        };
        _topHeader.AddView(_downloadBadge);
        int uploadTouchSize;
        (_btnUpload, _, uploadTouchSize) = ObsidianUiFactory.CreateCircleIconButton(
            this,
            Resource.Drawable.ic_upload,
            38,
            18,
            contentDescription: GetString(Resource.String.upload_to_navidrome));
        _btnUpload.Click += (_, _) => LaunchAudioFilePicker();
        _topHeader.AddView(_btnUpload, new LinearLayout.LayoutParams(uploadTouchSize, uploadTouchSize));
        int actionSize;
        (_quickAction, _quickIcon, actionSize) = ObsidianUiFactory.CreateCircleIconButton(this, Resource.Drawable.ic_refresh, 38, 18);
        _quickAction.Click += async (_, _) =>
        {
            if (_isSettingsTabActive)
            {
                await _svc.AppUpdates.CheckAsync(automatic: false, CancellationToken.None);
                ShowToast(_svc.AppUpdates.State.Status);
            }
            else if (_svc.Playback.ActiveSection == MediaSection.YouTube)
            {
                ShowPasteYouTubeUrlDialog();
            }
            else
            {
                TriggerNavidromeSyncFromSettings();
            }
        };
        _topHeader.AddView(_quickAction, new LinearLayout.LayoutParams(actionSize, actionSize));
        _topHeader.AddView(_btnSearch, new LinearLayout.LayoutParams(searchTouchPx, searchTouchPx));
        mainCol.AddView(_topHeader, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // 2. Expandable Search Drawer
        _searchDrawer = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            Visibility = ViewStates.Gone
        };
        _searchDrawer.SetGravity(GravityFlags.CenterVertical);
        _searchDrawer.SetPadding(Dp(12), Dp(2), Dp(12), Dp(2));
        _searchDrawer.Background = ObsidianColors.RoundedRect(
            ObsidianColors.BgChip,
            Dp(11),
            ObsidianColors.BorderSubtle,
            Math.Max(1, Dp(1)));

        var sIcon = new ImageView(this);
        sIcon.SetImageResource(Resource.Drawable.ic_search);
        sIcon.SetColorFilter(ObsidianColors.TextMuted, PorterDuff.Mode.SrcIn);

        _searchBox = new EditText(this)
        {
            Hint = "Поиск в разделе...",
            TextSize = 13f
        };
        _searchBox.SetSingleLine(true);
        _searchBox.SetBackgroundColor(Color.Transparent);
        _searchBox.SetTextColor(ObsidianColors.TextPrimary);
        _searchBox.SetHintTextColor(ObsidianColors.TextDim);
        _searchBox.TextChanged += (_, e) =>
        {
            _searchFilter = e.Text?.ToString() ?? string.Empty;
            RefreshListContent(debounce: true);
        };

        _searchDrawer.AddView(sIcon, new LinearLayout.LayoutParams(Dp(16), Dp(16)) { RightMargin = Dp(8) });
        _searchDrawer.AddView(_searchBox, new LinearLayout.LayoutParams(0, Dp(36), 1f));
        (FrameLayout clear, _, int clearSize) = ObsidianUiFactory.CreateCircleIconButton(this, Resource.Drawable.ic_close,
            30, 16, contentDescription: GetString(Resource.String.clear_search));
        clear.Click += (_, _) => _searchBox.Text = string.Empty;
        _searchDrawer.AddView(clear, new LinearLayout.LayoutParams(clearSize, clearSize));
        mainCol.AddView(_searchDrawer, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            LeftMargin = Dp(16),
            RightMargin = Dp(16),
            BottomMargin = Dp(8)
        });

        // 3. Gliding Pill Sub-Tab Strip (1:1 synced with Tab Pager)
        _tabStrip = new SlidingTabStripView(this);
        _tabStrip.TabTapped += idx => _tabPager.AnimateToPage(idx);
        _tabStrip.DragScrubStarted += () => _tabPager.BeginExternalScrub();
        _tabStrip.DragScrubDelta += dx => _tabPager.ApplyExternalScrubPixelDelta(dx);
        _tabStrip.DragScrubEnded += vx => _tabPager.FinishExternalScrub(vx);
        mainCol.AddView(_tabStrip, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(36))
        {
            LeftMargin = Dp(16),
            RightMargin = Dp(16),
            BottomMargin = Dp(8)
        });

        // 4. Continuous 1:1 Horizontal Tab Pager + Edge Section-Switch Peek Pills
        _pagerHost = new FrameLayout(this);
        _tabPager = new ObsidianTabPagerLayout(this, _springs);
        _tabPager.PageScrolled += OnPagerScrolled;
        _tabPager.PageSettled += OnPagerSettled;
        _tabPager.EdgeSectionShiftRequested += ShiftSection;
        _tabPager.ShouldYieldHorizontalToChild = ev =>
            _currentSubTab == SubTab.YouTubeBrowser ||
            IsTouchInsideView(_filterStrip, ev) && _currentSubTab == SubTab.Library ||
            IsSwipeableRow(ev);

        BuildPagerPages();

        _edgePeekLeft = MakeEdgePeekPill();
        _edgePeekRight = MakeEdgePeekPill();

        _pagerHost.AddView(_tabPager, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        _pagerHost.AddView(_edgePeekLeft, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Start | GravityFlags.CenterVertical)
        {
            LeftMargin = Dp(12)
        });
        _pagerHost.AddView(_edgePeekRight, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.End | GravityFlags.CenterVertical)
        {
            RightMargin = Dp(12)
        });

        mainCol.AddView(_pagerHost, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        // 4b. Unified Obsidian Settings Tab (hidden unless 3rd bottom tab is active)
        _settingsView = new ObsidianSettingsView(this, _svc) { Visibility = ViewStates.Gone };
        _settingsView.ConfigureNavidromeClicked += ShowNavidromeServerDialog;
        _settingsView.SyncNavidromeClicked += TriggerNavidromeSyncFromSettings;
        _settingsView.ForceDownloadNavidromeListClicked += OnForceDownloadNavidromeListClicked;
        _settingsView.RequestPermissionsClicked += RequestAllRuntimePermissions;
        _settingsView.OpenAppPermissionsSettingsClicked += OpenAppPermissionsSettings;
        _settingsView.PasteYouTubeUrlClicked += ShowPasteYouTubeUrlDialog;
        _settingsView.ConfigureYouTubeQuotaClicked += ShowYouTubeQuotaPickerDialog;
        _settingsView.UpdateYtDlpClicked += TriggerYtDlpSelfUpdate;
        _settingsView.UpdateApplicationClicked += async () => await _svc.AppUpdates.HandleActionAsync(System.Threading.CancellationToken.None);
        _settingsView.SpeedPickerClicked += ShowPlaybackSpeedDialog;
        _settingsView.YouTubeAccountClicked += signedIn =>
        {
            if (signedIn)
            {
                _ytBrowserView.SignOut(_settingsView.RefreshState);
                return;
            }
            OpenSectionOrSettingsTab(ObsidianBottomNavBar.TabYouTube);
            _tabPager.AnimateToPage((int)SubTab.YouTubeBrowser);
            _ytBrowserView.SignIn();
        };
        _settingsView.ToastRequested += ShowToast;
        mainCol.AddView(_settingsView, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        _libraryShell.AddView(mainCol, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // 5. Floating Status Toast Pill
        _toastPill = new TextView(this)
        {
            TextSize = 12f,
            Typeface = Typeface.DefaultBold,
            Alpha = 0f,
            Visibility = ViewStates.Gone
        };
        _toastPill.SetMaxLines(2);
        _toastPill.SetTextColor(ObsidianColors.TextPrimary);
        _toastPill.SetPadding(Dp(14), Dp(10), Dp(14), Dp(10));
        _toastPill.Elevation = Dp(24);
        _rootFrame.AddView(_toastPill, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom)
        {
            LeftMargin = Dp(16),
            RightMargin = Dp(16),
            BottomMargin = Dp(146)
        });

        // 6. Floating Mini-Player + Obsidian 3-Tab Bottom Navigation Bar
        BuildBottomDock(_libraryShell);

        // Library dim veil for Full Player sheet transition
        _libraryDimOverlay = new View(this) { Alpha = 0f };
        _libraryDimOverlay.SetBackgroundColor(Color.Black);
        _libraryShell.AddView(_libraryDimOverlay, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        _rootFrame.AddView(_libraryShell, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // ════════════════════════════════════════════════════════════════════
        // LAYER 2: CONTINUOUS-DRAG FULL PLAYER SHEET
        // ════════════════════════════════════════════════════════════════════
        BuildFullPlayerSheet(_rootFrame);

        SetContentView(_rootFrame);
        ApplySafeAreaPaddings();
    }

    private void BuildPagerPages()
    {
        // Page 0: All Tracks / Downloaded (+ live YouTube Download Queue card above list)
        _page0Container = new LinearLayout(this) { Orientation = Orientation.Vertical };
        BuildFilters();
        _ytDownloadQueueCard = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _ytDownloadQueueCard.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        _ytDownloadQueueCard.Background = ObsidianColors.RoundedRect(
            ObsidianColors.BgSurface,
            Dp(14),
            ObsidianColors.WithAlpha(ObsidianColors.AccentYouTube, 95),
            Math.Max(1, Dp(1)));
        _ytDownloadQueueCard.LayoutTransition = new LayoutTransition();
        _downloadsScroll = new ScrollView(this) { Visibility = ViewStates.Gone };
        _downloadsScroll.AddView(_ytDownloadQueueCard);
        _page0Container.AddView(_downloadsScroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(100))
        {
            LeftMargin = Dp(14),
            RightMargin = Dp(14),
            BottomMargin = Dp(4)
        });

        (_page0Refresh, _page0Recycler, _page0Adapter) = CreateTrackListPage(includeHeroCard: true);
        _page0Container.AddView(_page0Refresh, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        // Page 1: Favorites
        (_page1Refresh, _page1Recycler, _page1Adapter) = CreateTrackListPage(includeHeroCard: false);

        // Page 2: Playlists + Drill-down Header
        _page2Container = new LinearLayout(this) { Orientation = Orientation.Vertical };

        _playlistToolbar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        _playlistToolbar.SetGravity(GravityFlags.CenterVertical);
        _playlistToolbar.SetPadding(Dp(8), 0, Dp(8), 0);
        _playlistToolbar.Background = ObsidianColors.RoundedRect(
            ObsidianColors.BgChip,
            Dp(14),
            ObsidianColors.BorderSubtle,
            Math.Max(1, Dp(1)));

        int plBackTouchPx;
        (_btnPlaylistBack, _, plBackTouchPx) = ObsidianUiFactory.CreateCircleIconButton(
            this,
            Resource.Drawable.ic_chevron_left,
            visualSizeDp: 32,
            iconSizeDp: 16,
            contentDescription: "Назад к списку плейлистов");
        _btnPlaylistBack.Click += (_, _) => { _openedPlaylist = null; RefreshListContent(); };

        var plTextCol = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _playlistToolbarTitle = new TextView(this) { TextSize = 13.5f, Typeface = Typeface.DefaultBold };
        _playlistToolbarTitle.SetSingleLine(true);
        _playlistToolbarTitle.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
        _playlistToolbarTitle.SetTextColor(ObsidianColors.TextPrimary);

        _playlistToolbarSub = new TextView(this) { TextSize = 11f };
        _playlistToolbarSub.SetSingleLine(true);
        _playlistToolbarSub.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
        _playlistToolbarSub.SetTextColor(ObsidianColors.TextMuted);

        plTextCol.AddView(_playlistToolbarTitle);
        plTextCol.AddView(_playlistToolbarSub);

        _btnPlaylistAction = MakeFilterChip("+ Плейлист", "Создать плейлист");
        _btnPlaylistAction.Click += (_, _) => OnPlaylistToolbarActionClicked();

        _playlistToolbar.AddView(_btnPlaylistBack, new LinearLayout.LayoutParams(plBackTouchPx, plBackTouchPx) { RightMargin = Dp(4) });
        _playlistToolbar.AddView(plTextCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = Dp(8) });
        _playlistToolbar.AddView(_btnPlaylistAction, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(48)));

        _page2Container.AddView(_playlistToolbar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            LeftMargin = Dp(14),
            RightMargin = Dp(14),
            BottomMargin = Dp(6)
        });

        SwipeRefreshLayout playlistRefresh;
        (playlistRefresh, _page2Recycler, _page2Adapter) = CreateTrackListPage(includeHeroCard: false);
        _page2Container.AddView(playlistRefresh, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        // Page 3: Embedded YouTube Browser (only attached when in YouTube section)
        _ytBrowserView = new YouTubeEmbeddedBrowserView(this, (url, quality) =>
        {
            EnqueueYouTubeDownload(url, quality, _ytBrowserView.CurrentVideoTitle);
        }, _svc.Database, track => OnTrackRowClicked(new[] { track }, 0));
    }

    private (SwipeRefreshLayout Refresh, RecyclerView Recycler, TrackListAdapter Adapter) CreateTrackListPage(bool includeHeroCard)
    {
        var swipeRefresh = new SwipeRefreshLayout(this);
        swipeRefresh.SetColorSchemeColors(
            ObsidianColors.AccentNavidrome.ToArgb(),
            ObsidianColors.AccentYouTube.ToArgb());
        swipeRefresh.SetProgressBackgroundColorSchemeColor(ObsidianColors.BgElevated.ToArgb());
        swipeRefresh.Refresh += async (_, _) =>
        {
            await TriggerPullToRefreshAsync();
            swipeRefresh.Refreshing = false;
        };

        var rv = new RecyclerView(this);
        rv.SetClipToPadding(false);
        rv.SetLayoutManager(new LinearLayoutManager(this));
        var adapter = new TrackListAdapter(
            this,
            _svc,
            includeHeroCard: includeHeroCard,
            onHeroClicked: OnPrimarySectionActionClicked,
            onTrackClicked: OnTrackRowClicked,
            onTrackFavClicked: tr => _ = _svc.Playback.ToggleFavoriteForTrackAsync(tr),
            onTrackLongClicked: ShowTrackContextMenu,
            onPlaylistClicked: pl => { _openedPlaylist = pl; RefreshListContent(); },
            onPlaylistLongClicked: ShowPlaylistContextMenu);
        rv.SetAdapter(adapter);
        rv.SetItemAnimator(new DefaultItemAnimator());
        new ItemTouchHelper(new TrackSwipeCallback(this, adapter, TriggerForceSingleTrackDownload))
            .AttachToRecyclerView(rv);

        swipeRefresh.AddView(rv, new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        return (swipeRefresh, rv, adapter);
    }

    private void BuildBottomDock(FrameLayout parent)
    {
        _bottomDock = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var dockBg = new GradientDrawable(
            GradientDrawable.Orientation.TopBottom,
            new[]
            {
                Color.Transparent.ToArgb(),
                ObsidianColors.ScrimDark.ToArgb(),
                ObsidianColors.BgCanvas.ToArgb()
            });
        _bottomDock.Background = dockBg;

        // Floating Mini-Player Card
        _miniPlayerCard = new FrameLayout(this)
        {
            Background = ObsidianColors.RoundedRect(
                ObsidianColors.BgElevated,
                Dp(16),
                ObsidianColors.BorderSubtle,
                Math.Max(1, Dp(1))),
            ClipToOutline = true,
            Elevation = Dp(8),
            Clickable = true
        };

        _miniHintLeft = MakeMiniHintPill("← Пред.");
        _miniHintRight = MakeMiniHintPill("След. →");
        _miniPlayerCard.AddView(_miniHintLeft, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Start | GravityFlags.CenterVertical) { LeftMargin = Dp(10) });
        _miniPlayerCard.AddView(_miniHintRight, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.End | GravityFlags.CenterVertical) { RightMargin = Dp(10) });

        _miniSwipeInner = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        _miniSwipeInner.SetGravity(GravityFlags.CenterVertical);
        _miniSwipeInner.SetPadding(Dp(10), Dp(4), Dp(4), Dp(5));

        _miniCoverImage = new ImageView(this)
        {
            Background = ObsidianColors.RoundedRect(ObsidianColors.BgSurface, Dp(9)),
            ClipToOutline = true
        };
        _miniCoverImage.SetScaleType(ImageView.ScaleType.CenterCrop);

        var miniTextCol = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _miniTitle = new TextView(this) { Text = GetString(Resource.String.empty_queue), TextSize = 13.5f, Typeface = Typeface.DefaultBold };
        _miniTitle.SetSingleLine(true);
        _miniTitle.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
        _miniTitle.SetTextColor(ObsidianColors.TextPrimary);

        _miniSubtitle = new TextView(this) { Text = GetString(Resource.String.mini_hint), TextSize = 11f };
        _miniSubtitle.SetSingleLine(true);
        _miniSubtitle.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
        _miniSubtitle.SetTextColor(ObsidianColors.TextMuted);

        miniTextCol.AddView(_miniTitle);
        miniTextCol.AddView(_miniSubtitle);

        int miniPlayTouchPx;
        (_miniPlayBtn, _miniPlayIcon, miniPlayTouchPx) = ObsidianUiFactory.CreateCircleIconButton(
            this,
            Resource.Drawable.ic_play,
            visualSizeDp: 36,
            iconSizeDp: 16,
            fill: ObsidianColors.AccentNavidrome,
            iconTint: ObsidianColors.BgCanvas,
            contentDescription: "Воспроизвести или поставить на паузу");
        _miniPlayBtn.Click += (_, _) => _svc.Playback.TogglePlayPause();

        _miniSwipeInner.AddView(_miniCoverImage, new LinearLayout.LayoutParams(Dp(42), Dp(42)) { RightMargin = Dp(10) });
        _miniSwipeInner.AddView(miniTextCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = Dp(4) });
        _miniSwipeInner.AddView(_miniPlayBtn, new LinearLayout.LayoutParams(miniPlayTouchPx, miniPlayTouchPx));
        int nextSize;
        (_miniNext, _, nextSize) = ObsidianUiFactory.CreateCircleIconButton(this, Resource.Drawable.ic_skip_next,
            36, 18, contentDescription: GetString(Resource.String.next_track));
        _miniNext.Click += (_, _) => _svc.Playback.SkipNext();
        ObsidianUiFactory.AttachSpringPress(_miniPlayBtn);
        _miniSwipeInner.AddView(_miniNext, new LinearLayout.LayoutParams(nextSize, nextSize));
        _miniPlayerCard.AddView(_miniSwipeInner, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // Razor-thin 2.5dp live progress track along bottom of mini-player
        var progTrack = new FrameLayout(this);
        progTrack.SetBackgroundColor(ObsidianColors.TintLight);
        _miniProgressFill = new View(this) { PivotX = 0f, ScaleX = 0f };
        _miniProgressFill.SetBackgroundColor(ObsidianColors.AccentNavidrome);
        progTrack.AddView(_miniProgressFill, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        _miniPlayerCard.AddView(progTrack, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(2.5f), GravityFlags.Bottom)
        {
            LeftMargin = Dp(10),
            RightMargin = Dp(10)
        });

        AttachMiniPlayerInteractiveTouch(_miniPlayerCard);

        // Obsidian 3-Tab Bottom Navigation Bar (Navidrome | YouTube | Настройки)
        _bottomNav = new ObsidianBottomNavBar(this, _springs);
        _bottomNav.TabSelected += OpenSectionOrSettingsTab;

        _bottomDock.AddView(_miniPlayerCard, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = Dp(6)
        });
        _bottomDock.AddView(_bottomNav, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        parent.AddView(_bottomDock, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom));
    }

    private void BuildFullPlayerSheet(FrameLayout rootFrame)
    {
        _fullPlayerSheet = new FullPlayerSheetContainer(this)
        {
            Background = _sheetBackground,
            ClipToOutline = true,
            Visibility = ViewStates.Invisible,
            Clickable = true,
            Elevation = Dp(16)
        };
        _fullPlayerSheet.ShouldIgnoreTouch = ev =>
            _queueOverlay.Visibility == ViewStates.Visible ||
            ((_playerScroll.CanScrollVertically(-1) || _playerScroll.CanScrollVertically(1)) && IsTouchInsideView(_playerScroll, ev)) ||
            IsTouchInsideView(_waveformView, ev) ||
            IsTouchInsideView(_artworkCarousel, ev);
        _fullPlayerSheet.DragStarted = () =>
        {
            _sheetDragStartVal = _sheetSpring.Value;
            _sheetSpring.BeginDrag();
        };
        _fullPlayerSheet.DragTotalDeltaY = totalDyRawPx =>
        {
            float h = MathF.Max(Dp(420), _rootFrame.Height * 0.88f);
            _sheetSpring.DragTo(Math.Clamp(_sheetDragStartVal - (totalDyRawPx / h), 0f, 1f));
        };
        _fullPlayerSheet.DragEndedWithVelocityY = FinishSheetDragWithVelocity;

        _ambientGlow = new AmbientGlowView(this);
        _fullPlayerSheet.AddView(_ambientGlow, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        _fullPlayerContent = new LinearLayout(this) { Orientation = Orientation.Vertical };

        _fullPlayerContent.SetClipChildren(false);
        _fullPlayerContent.SetClipToPadding(false);

        // 1. Top Drag Handle + Collapse + Section + Speed
        _fpTopBarDragZone = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var handle = new View(this) { Background = ObsidianColors.RoundedRect(ObsidianColors.TintStrong, Dp(2)) };
        _fpTopBarDragZone.AddView(handle, new LinearLayout.LayoutParams(Dp(38), Dp(4))
        {
            Gravity = GravityFlags.CenterHorizontal,
            BottomMargin = Dp(10)
        });

        var topRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        topRow.SetGravity(GravityFlags.CenterVertical);

        var (btnCollapse, _, collapseTouchPx) = ObsidianUiFactory.CreateCircleIconButton(
            this,
            Resource.Drawable.ic_chevron_down,
            visualSizeDp: 36,
            iconSizeDp: 18,
            contentDescription: "Свернуть плеер");
        btnCollapse.Click += (_, _) => SetFullPlayerExpanded(false);

        var sourceCol = new LinearLayout(this) { Orientation = Orientation.Vertical };
        sourceCol.SetGravity(GravityFlags.CenterHorizontal);
        var lblPlayFrom = new TextView(this) { Text = GetString(Resource.String.play_from), TextSize = 9.5f, Typeface = Typeface.DefaultBold, Gravity = GravityFlags.Center };
        lblPlayFrom.SetTextColor(ObsidianColors.TextMuted);
        _fpSectionLabel = new TextView(this) { Text = "Navidrome", TextSize = 12.5f, Typeface = Typeface.DefaultBold, Gravity = GravityFlags.Center };
        _fpSectionLabel.SetTextColor(ObsidianColors.TextPrimary);
        sourceCol.AddView(lblPlayFrom);
        sourceCol.AddView(_fpSectionLabel);

        _fpBtnSpeed = MakePillButton("1.0x", GetString(Resource.String.speed));
        _fpBtnSpeed.Click += (_, _) => ShowPlaybackSpeedDialog();

        topRow.AddView(btnCollapse, new LinearLayout.LayoutParams(collapseTouchPx, collapseTouchPx));
        topRow.AddView(sourceCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        topRow.AddView(_fpBtnSpeed, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(48)) { RightMargin = Dp(6) });
        (FrameLayout timer, _, int timerSize) = ObsidianUiFactory.CreateCircleIconButton(this,
            Resource.Drawable.ic_sleep_timer, 36, 18, contentDescription: GetString(Resource.String.sleep_timer));
        timer.Click += (_, _) =>
        {
            int[] minutes = [15, 30, 45, 60];
            string[] labels = [.. minutes.Select(m => $"{m} мин"), "До конца трека", "Выключить"];
            ObsidianUiFactory.ShowChoices(this, GetString(Resource.String.sleep_timer), labels, index =>
            {
                TimeSpan? delay = index < minutes.Length ? TimeSpan.FromMinutes(minutes[index])
                    : index == minutes.Length ? TimeSpan.Zero : null;
                _svc.Playback.SetSleepTimer(delay);
                ShowToast($"Таймер сна · {labels[index]}");
            });
        };
        topRow.AddView(timer, new LinearLayout.LayoutParams(timerSize, timerSize));
        (FrameLayout menu, _, int menuSize) = ObsidianUiFactory.CreateCircleIconButton(this,
            Resource.Drawable.ic_more, 36, 20, contentDescription: "Действия с треком");
        menu.Click += (_, _) =>
        {
            if (_svc.Playback.CurrentTrack is { } track)
            {
                ShowTrackContextMenu(track);
            }
        };
        topRow.AddView(menu, new LinearLayout.LayoutParams(menuSize, menuSize));
        _fpTopBarDragZone.AddView(topRow);

        _fullPlayerContent.AddView(_fpTopBarDragZone, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        _playerColumns = new LinearLayout(this);
        _playerColumns.SetClipChildren(false);
        _playerColumns.SetClipToPadding(false);
        _fullPlayerContent.AddView(_playerColumns, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));
        _playerScroll = new ScrollView(this) { VerticalScrollBarEnabled = false };
        _playerDetails = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _playerDetails.SetClipChildren(false);
        _playerScroll.AddView(_playerDetails);
        _coverScale = _springs.Create(1f, onChanged: value => ScaleCover(value, _sheetSpring.Value));

        // 2. Swipeable artwork carousel
        _artworkCarousel = new ArtworkCarouselView(this, _springs);
        _artworkCarousel.CanSwipeNext = () => _svc.Playback.CanSkipNext();
        _artworkCarousel.CanSwipePrevious = () => _svc.Playback.CanSkipPrevious();
        _artworkCarousel.SwipeNextRequested += () => _svc.Playback.SkipNext();
        _artworkCarousel.SwipePreviousRequested += () => _svc.Playback.SkipPrevious();
        _artworkCarousel.DoubleTapRequested += () =>
        {
            bool willPlay = !_svc.Playback.GetLiveProgress().IsPlaying;
            _svc.Playback.TogglePlayPause();
            _artworkCarousel.ShowBurstFeedback(willPlay ? Resource.Drawable.ic_play : Resource.Drawable.ic_pause, Color.White);
        };
        _artworkCarousel.LongPressRequested += () =>
        {
            var cur = _svc.Playback.CurrentTrack;
            if (cur is not null)
            {
                bool willFav = !cur.IsFavorite;
                _ = _svc.Playback.ToggleCurrentFavoriteAsync();
                _artworkCarousel.ShowBurstFeedback(
                    willFav ? Resource.Drawable.ic_heart_filled : Resource.Drawable.ic_heart_outline,
                    willFav ? ObsidianColors.HeartRose : Color.White);
            }
        };
        _artworkCarousel.VerticalDragStarted = () =>
        {
            _sheetDragStartVal = _sheetSpring.Value;
            _sheetSpring.BeginDrag();
        };
        _artworkCarousel.VerticalDragTotalDelta = totalDyRawPx =>
        {
            float h = MathF.Max(Dp(420), _rootFrame.Height * 0.88f);
            _sheetSpring.DragTo(Math.Clamp(_sheetDragStartVal - (totalDyRawPx / h), 0f, 1f));
        };
        _artworkCarousel.VerticalDragEnded = FinishSheetDragWithVelocity;

        _playerColumns.AddView(_artworkCarousel);
        _playerColumns.AddView(_playerScroll);
        ApplyPlayerOrientation();

        // 3. Metadata Row + Favorite Heart + Telemetry Pills
        var metaRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        metaRow.SetGravity(GravityFlags.CenterVertical);

        var metaCol = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _fpTitle = new TextView(this) { Text = GetString(Resource.String.empty_player), TextSize = 19.5f, Typeface = Typeface.DefaultBold };
        _fpTitle.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
        _fpTitle.SetTextColor(ObsidianColors.TextPrimary);
        _fpTitle.SetMaxLines(2);

        _fpArtist = new TextView(this) { TextSize = 13.5f };
        _fpArtist.SetSingleLine(true);
        _fpArtist.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
        _fpArtist.SetTextColor(ObsidianColors.TextMuted);

        metaCol.AddView(_fpTitle);
        metaCol.AddView(_fpArtist);

        int favTouchPx;
        (_fpBtnFav, _fpFavIcon, favTouchPx) = ObsidianUiFactory.CreateCircleIconButton(
            this,
            Resource.Drawable.ic_heart_outline,
            visualSizeDp: 40,
            iconSizeDp: 20,
            contentDescription: "Добавить в избранное");
        _fpBtnFav.Click += (_, _) => _ = _svc.Playback.ToggleCurrentFavoriteAsync();

        metaRow.AddView(metaCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = Dp(6) });
        metaRow.AddView(_fpBtnFav, new LinearLayout.LayoutParams(favTouchPx, favTouchPx));
        _playerDetails.AddView(metaRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        _fpBadgesRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        _fpBadgesRow.SetPadding(0, Dp(8), 0, Dp(6));
        HorizontalScrollView badges = new(this) { HorizontalScrollBarEnabled = false };
        badges.AddView(_fpBadgesRow);
        _playerDetails.AddView(badges, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // 4. 160-bar Loudness Waveform + Floating Scrub Time Bubble
        _waveformHost = new FrameLayout(this);
        _waveformHost.SetClipChildren(false);
        _waveformHost.SetClipToPadding(false);
        _waveformView = new WaveformSeekBarView(this);
        _waveformView.BindPositionProvider(() => _svc.Playback.GetLiveProgress());
        _waveformView.UserSeekRequested += posMs => _svc.Playback.SeekTo(posMs);
        _waveformView.ScrubFractionChanged += (previewMs, frac, scrubbing) =>
        {
            if (scrubbing)
            {
                string t = FormatDuration(TimeSpan.FromMilliseconds(previewMs));
                _lblTimeCurrent.Text = t;
                _scrubBubble.Text = t;
                if (_scrubBubble.Visibility != ViewStates.Visible)
                {
                    _scrubBubble.Visibility = ViewStates.Visible;
                    _scrubBubble.Alpha = 0f;
                    _scrubBubble.ScaleX = _scrubBubble.ScaleY = 0.75f;
                    _scrubBubble.Animate()!.Alpha(1f).ScaleX(1f).ScaleY(1f)
                        .SetInterpolator(new OvershootInterpolator()).SetDuration(120).Start();
                }
                int bubbleW = _scrubBubble.Width;
                if (bubbleW <= 0)
                {
                    _scrubBubble.Measure(0, 0);
                    bubbleW = _scrubBubble.MeasuredWidth;
                }
                float x = Math.Clamp((_waveformView.Width * frac) - (bubbleW * 0.5f), 0f, MathF.Max(0f, _waveformView.Width - bubbleW));
                _scrubBubble.TranslationX = x;
            }
            else
            {
                _scrubBubble.Visibility = ViewStates.Gone;
            }
        };

        _scrubBubble = new TextView(this)
        {
            Text = "0:00",
            TextSize = 11f,
            Typeface = Typeface.DefaultBold,
            Visibility = ViewStates.Gone,
            Background = ObsidianColors.RoundedRect(Color.White, Dp(7)),
            Elevation = Dp(6)
        };
        _scrubBubble.SetTextColor(ObsidianColors.BgCanvas);
        _scrubBubble.SetPadding(Dp(8), Dp(3), Dp(8), Dp(3));

        _waveformHost.AddView(_waveformView, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(68)) { TopMargin = Dp(24) });
        _waveformHost.AddView(_scrubBubble, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Top | GravityFlags.Start));
        _playerDetails.AddView(_waveformHost, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(92)));

        var timeRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        _lblTimeCurrent = new TextView(this) { Text = "0:00", TextSize = 11.5f };
        _lblTimeCurrent.SetTextColor(ObsidianColors.TextMuted);
        _lblTimeTotal = new TextView(this) { Text = "0:00", TextSize = 11.5f, Gravity = GravityFlags.Right };
        _lblTimeTotal.SetTextColor(ObsidianColors.TextMuted);
        timeRow.AddView(_lblTimeCurrent, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        timeRow.AddView(_lblTimeTotal, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        _playerDetails.AddView(timeRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(8) });

        // 5. Transport Row: [Smart] [⏮] [▶/⏸ Big White Circle] [⏭] [🔁 Repeat]
        var transportRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        transportRow.SetGravity(GravityFlags.CenterVertical);

        (_fpBtnSmart, _fpSmartIcon) = MakeFlatTransportBtn(Resource.Drawable.ic_sparkles, Dp(20), "Переключить умную очередь");
        _fpBtnSmart.Click += (_, _) =>
        {
            _svc.Playback.ToggleSmartOrder();
            ShowToast(_svc.Playback.IsSmartOrderEnabled ? "Умная очередь включена" : "Обычный порядок очереди");
        };

        (_fpBtnPrev, _) = MakeFlatTransportBtn(Resource.Drawable.ic_skip_prev, Dp(24), GetString(Resource.String.previous_track));
        _fpBtnPrev.Click += (_, _) => _svc.Playback.SkipPrevious();

        _fpBtnPlay = new FrameLayout(this)
        {
            Clickable = true,
            Focusable = true,
            ContentDescription = "Воспроизвести или поставить на паузу",
            Background = ObsidianUiFactory.WithRipple(ObsidianColors.Circle(Color.White), ObsidianColors.Shadow),
            Elevation = Dp(8)
        };
        _fpPlayIcon = new ImageView(this) { ImportantForAccessibility = ImportantForAccessibility.No };
        _fpPlayIcon.SetImageResource(Resource.Drawable.ic_play);
        _fpPlayIcon.SetColorFilter(ObsidianColors.BgCanvas, PorterDuff.Mode.SrcIn);
        _fpBtnPlay.AddView(_fpPlayIcon, new FrameLayout.LayoutParams(Dp(24), Dp(24), GravityFlags.Center));
        _fpBtnPlay.Click += (_, _) => _svc.Playback.TogglePlayPause();

        (_fpBtnNext, _) = MakeFlatTransportBtn(Resource.Drawable.ic_skip_next, Dp(24), GetString(Resource.String.next_track));
        _fpBtnNext.Click += (_, _) => _svc.Playback.SkipNext();

        (_fpBtnRepeat, _fpRepeatIcon) = MakeFlatTransportBtn(Resource.Drawable.ic_repeat, Dp(20), "Режим повтора");
        _fpBtnRepeat.Click += (_, _) =>
        {
            _svc.Playback.CycleRepeatMode();
            string msg = _svc.Playback.RepeatMode switch
            {
                RepeatMode.All => "Повтор: вся очередь",
                RepeatMode.One => "Повтор: один трек",
                _ => "Повтор: выкл"
            };
            ShowToast(msg);
        };

        transportRow.AddView(_fpBtnSmart, new LinearLayout.LayoutParams(Dp(48), Dp(48)));
        transportRow.AddView(new Space(this), new LinearLayout.LayoutParams(0, 1, 1f));
        transportRow.AddView(_fpBtnPrev, new LinearLayout.LayoutParams(Dp(48), Dp(48)));
        transportRow.AddView(new Space(this), new LinearLayout.LayoutParams(0, 1, 1f));
        transportRow.AddView(_fpBtnPlay, new LinearLayout.LayoutParams(Dp(62), Dp(62)));
        transportRow.AddView(new Space(this), new LinearLayout.LayoutParams(0, 1, 1f));
        transportRow.AddView(_fpBtnNext, new LinearLayout.LayoutParams(Dp(48), Dp(48)));
        transportRow.AddView(new Space(this), new LinearLayout.LayoutParams(0, 1, 1f));
        transportRow.AddView(_fpBtnRepeat, new LinearLayout.LayoutParams(Dp(48), Dp(48)));
        _playerDetails.AddView(transportRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(8) });

        // 6. Footer Utility Strip (Offline Download | ReplayGain | Video/Audio | Queue)
        var divider = new View(this);
        divider.SetBackgroundColor(ObsidianColors.TintSoft);
        _playerDetails.AddView(divider, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Math.Max(1, Dp(1))) { BottomMargin = Dp(4) });

        var footerRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        footerRow.SetGravity(GravityFlags.CenterVertical);

        _fpBtnDownload = MakePillButton("Скачать", "Скачать трек офлайн");
        _fpBtnDownload.Click += (_, _) =>
        {
            if (_svc.Playback.CurrentTrack is { } cur)
                TriggerForceSingleTrackDownload(cur);
        };

        _fpBtnRg = MakePillButton("RG вкл", "Переключить ReplayGain");
        _fpBtnRg.Click += (_, _) =>
        {
            _svc.Playback.IsReplayGainEnabled = !_svc.Playback.IsReplayGainEnabled;
            ShowToast(_svc.Playback.IsReplayGainEnabled ? "ReplayGain: ВКЛ" : "ReplayGain: ВЫКЛ");
        };

        _fpBtnVideo = MakePillButton("Смотреть видео", "Открыть видеоплеер");
        _fpBtnVideo.Visibility = ViewStates.Gone;
        _fpBtnVideo.Click += (_, _) => OpenVideoPlayer();

        _fpBtnQueue = MakePillButton(GetString(Resource.String.queue), "Открыть очередь воспроизведения");
        _fpBtnQueue.Click += (_, _) => ShowQueueOverlay(true);

        footerRow.AddView(_fpBtnDownload, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(48)) { RightMargin = Dp(6) });
        footerRow.AddView(_fpBtnRg, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(48)) { RightMargin = Dp(6) });
        footerRow.AddView(_fpBtnVideo, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(48)) { RightMargin = Dp(6) });
        footerRow.AddView(new Space(this), new LinearLayout.LayoutParams(0, 1, 1f));
        footerRow.AddView(_fpBtnQueue, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(48)));
        HorizontalScrollView footer = new(this) { HorizontalScrollBarEnabled = false, FillViewport = true };
        footer.AddView(footerRow);
        _playerDetails.AddView(footer, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        _fullPlayerSheet.AddView(_fullPlayerContent, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // 7. Interactive Queue Sub-Panel Overlay (Order + Add/Remove + Smart Queue Coefficients & Influence)
        _queueOverlay = new ObsidianQueueView(this, _svc)
        {
            Visibility = ViewStates.Gone,
            Alpha = 0f
        };
        ObsidianUiFactory.AttachSpringPress(_fpBtnPlay);
        ObsidianUiFactory.AttachSpringPress(_fpBtnFav, pulse: true);
        _queueOverlay.MoveRequested += _svc.Playback.MoveQueueItem;
        _queueOverlay.CloseRequested += () => ShowQueueOverlay(false);
        _queueOverlay.AddTrackRequested += ShowAddTrackToQueueDialog;
        _queueOverlay.QueueItemClicked += pos =>
        {
            _svc.Playback.JumpToQueueIndex(pos);
            BindCurrentAndNeighborArtwork(_svc.Playback.CurrentTrack);
            _queueOverlay.RefreshQueue();
        };
        _queueOverlay.QueueItemRemoveClicked += pos =>
        {
            _svc.Playback.RemoveFromQueue(pos);
            _queueOverlay.RefreshQueue();
        };
        _fullPlayerSheet.AddView(_queueOverlay, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        rootFrame.AddView(_fullPlayerSheet, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        _rootFrame.Post(() => ApplySheetProgress(_sheetSpring.Value));
    }

    // ── 1:1 Interactive Sheet & Mini-Player Touch Controllers (Screen-Space RawX/RawY) ──
    public override void OnConfigurationChanged(global::Android.Content.Res.Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        ApplyPlayerOrientation();
        ViewCompat.RequestApplyInsets(_rootFrame);
        _rootFrame.Post(() => ApplySheetProgress(_sheetSpring.Value));
    }

    private void ApplyPlayerOrientation()
    {
        bool wide = Resources?.Configuration?.Orientation == global::Android.Content.Res.Orientation.Landscape;
        _playerColumns.Orientation = wide ? Orientation.Horizontal : Orientation.Vertical;
        int fill = ViewGroup.LayoutParams.MatchParent;
        _artworkCarousel.LayoutParameters = wide ? new LinearLayout.LayoutParams(0, fill, 0.9f) { RightMargin = Dp(12) }
            : new LinearLayout.LayoutParams(fill, 0, 1f);
        _playerScroll.LayoutParameters = wide ? new LinearLayout.LayoutParams(0, fill, 1f)
            : new LinearLayout.LayoutParams(fill, ViewGroup.LayoutParams.WrapContent);
    }

    private void ScaleCover(float scale, float progress)
    {
        _artworkCarousel.ScaleX = _artworkCarousel.ScaleY = scale * (0.88f + 0.12f * progress);
    }

    private void AttachMiniPlayerInteractiveTouch(View miniCard)
    {
        int touchSlop = ViewConfiguration.Get(this)?.ScaledTouchSlop ?? Dp(8);
        float downRawX = 0f, downRawY = 0f, prevRawX = 0f, prevRawY = 0f, startSheet = 0f;
        float emaVx = 0f, emaVy = 0f;
        long prevTimeMs = 0;
        int axis = 0; // 0 none, 1 vertical (sheet), 2 horizontal (track skip)

        miniCard.Touch += (_, e) =>
        {
            var ev = e.Event;
            if (ev is null) return;

            if (ev.ActionMasked == MotionEventActions.Down && IsTouchInsideView(_miniPlayBtn, ev))
            {
                e.Handled = false;
                return;
            }

            switch (ev.ActionMasked)
            {
                case MotionEventActions.Down:
                    miniCard.Animate()!.ScaleX(0.97f).ScaleY(0.97f).SetDuration(90).Start();
                    downRawX = prevRawX = ev.RawX;
                    downRawY = prevRawY = ev.RawY;
                    prevTimeMs = ev.EventTime;
                    emaVx = 0f;
                    emaVy = 0f;
                    startSheet = _sheetSpring.Value;
                    axis = 0;
                    e.Handled = true;
                    break;

                case MotionEventActions.Move:
                    float dtSec = Math.Clamp((ev.EventTime - prevTimeMs) / 1000f, 0.004f, 0.08f);
                    emaVx = (emaVx * 0.55f) + (((ev.RawX - prevRawX) / dtSec) * 0.45f);
                    emaVy = (emaVy * 0.55f) + (((ev.RawY - prevRawY) / dtSec) * 0.45f);
                    prevRawX = ev.RawX;
                    prevRawY = ev.RawY;
                    prevTimeMs = ev.EventTime;

                    float dx = ev.RawX - downRawX;
                    float dy = ev.RawY - downRawY;
                    if (axis == 0 && (MathF.Abs(dx) > touchSlop || MathF.Abs(dy) > touchSlop))
                    {
                        if (MathF.Abs(dy) >= MathF.Abs(dx) && dy < 0)
                        {
                            axis = 1;
                            downRawY = ev.RawY;
                            startSheet = _sheetSpring.Value;
                            _sheetSpring.BeginDrag();
                            _fullPlayerSheet.Visibility = ViewStates.Visible;
                        }
                        else if (MathF.Abs(dx) > MathF.Abs(dy))
                        {
                            axis = 2;
                            downRawX = ev.RawX;
                            _miniSwipeSpring.BeginDrag();
                        }
                    }

                    if (axis == 1)
                    {
                        float h = MathF.Max(Dp(420), _rootFrame.Height * 0.88f);
                        _sheetSpring.DragTo(Math.Clamp(startSheet - ((ev.RawY - downRawY) / h), 0f, 1f));
                    }
                    else if (axis == 2)
                    {
                        _miniSwipeSpring.DragTo(Math.Clamp((ev.RawX - downRawX) / Dp(125), -1f, 1f));
                    }
                    e.Handled = true;
                    break;

                case MotionEventActions.Up:
                case MotionEventActions.Cancel:
                    miniCard.Animate()!.ScaleX(1f).ScaleY(1f).SetDuration(200).SetInterpolator(new OvershootInterpolator()).Start();
                    if (axis == 1)
                    {
                        FinishSheetDragWithVelocity(emaVy);
                    }
                    else if (axis == 2)
                    {
                        float v = _miniSwipeSpring.Value;
                        if (v < -0.38f || emaVx < -450f * Density)
                            _svc.Playback.SkipNext();
                        else if (v > 0.38f || emaVx > 450f * Density)
                            _svc.Playback.SkipPrevious();
                        _miniSwipeSpring.AnimateTo(0f, emaVx / Dp(240));
                    }
                    else if (ev.ActionMasked == MotionEventActions.Up)
                    {
                        OpenCurrentPlayer();
                    }

                    axis = 0;
                    e.Handled = true;
                    break;
            }
        };
    }

    private void FinishSheetDragWithVelocity(float vyPxPerSec)
    {
        float velThresh = 420f * Density;
        bool shouldOpen = (_sheetSpring.Value > 0.35f && vyPxPerSec < velThresh) || vyPxPerSec < -velThresh;
        float h = MathF.Max(Dp(420), _rootFrame.Height * 0.88f);
        SetFullPlayerExpanded(shouldOpen, -vyPxPerSec / h);
    }

    private void SetFullPlayerExpanded(bool expanded, float initialVelocity = 0f)
    {
        _isFullPlayerExpanded = expanded;
        if (expanded)
            _fullPlayerSheet.Visibility = ViewStates.Visible;
        else if (_queueOverlay.Visibility == ViewStates.Visible)
            ShowQueueOverlay(false);

        _sheetSpring.AnimateTo(expanded ? 1f : 0f, initialVelocity, onSettled: () =>
        {
            if (!_isFullPlayerExpanded && _sheetSpring.Value <= 0.01f)
                _fullPlayerSheet.Visibility = ViewStates.Invisible;
        });

        bool ytBrowserActive = !expanded
            && !_isSettingsTabActive
            && _svc.Playback.ActiveSection == MediaSection.YouTube
            && _currentSubTab == SubTab.YouTubeBrowser;
        _ytBrowserView.SetTabVisible(ytBrowserActive);

        _waveformView.SetHostActive(expanded);
        RefreshPlayerControls();
        SchedulePlaybackProgressTick();
    }

    private void ShowQueueOverlay(bool visible)
    {
        _waveformView.SetHostActive(!visible && _isFullPlayerExpanded && _isStarted);
        if (visible)
        {
            _queueOverlay.RefreshQueue();
            _queueOverlay.ScrollToCurrentTrack();
            _queueOverlay.Visibility = ViewStates.Visible;
            _queueOverlay.TranslationY = Dp(40);
            _queueOverlay.Alpha = 0f;
            _queueOverlay.Animate()!.Alpha(1f).TranslationY(0f).SetDuration(200).Start();
        }
        else if (_queueOverlay.Visibility == ViewStates.Visible)
        {
            _queueOverlay.Animate()!.Alpha(0f).TranslationY(Dp(36)).SetDuration(170)
                .WithEndAction(new Java.Lang.Runnable(() => _queueOverlay.Visibility = ViewStates.Gone))
                .Start();
        }
    }

    private void ApplySheetProgress(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        int h = _rootFrame.Height > 0 ? _rootFrame.Height : (Resources?.DisplayMetrics?.HeightPixels ?? 2200);

        if (t > 0.005f && _fullPlayerSheet.Visibility != ViewStates.Visible)
            _fullPlayerSheet.Visibility = ViewStates.Visible;

        _fullPlayerSheet.TranslationY = (1f - t) * h;

        _sheetBackground.SetCornerRadius(Dp(26) * (1f - t));
        _libraryBackground.SetCornerRadius(Dp(18) * t);
        ScaleCover(_coverScale.Value, t);
        _playerDetails.TranslationY = Dp(16) * (1f - t);

        // Smooth predictive depth effect on underlying library (pure GPU transform properties only!)
        float libScale = 1f - (t * 0.05f);
        _libraryShell.PivotX = _libraryShell.Width * 0.5f;
        _libraryShell.PivotY = 0f;
        _libraryShell.ScaleX = libScale;
        _libraryShell.ScaleY = libScale;
        _libraryShell.TranslationY = t * Dp(8);
        _libraryDimOverlay.Alpha = t * 0.60f;

        // Bottom dock smoothly recedes
        _bottomDock.TranslationY = t * Dp(72);
        _bottomDock.Alpha = Math.Clamp(1f - (t * 2.4f), 0f, 1f);
    }

    private void ApplyMiniSwipeVisual(float norm)
    {
        _miniSwipeInner.TranslationX = norm * Dp(84);
        _miniSwipeInner.Alpha = 1f - MathF.Abs(norm) * 0.45f;
        _miniHintLeft.Alpha = norm > 0.15f ? Math.Clamp((norm - 0.15f) * 2.2f, 0f, 1f) : 0f;
        _miniHintRight.Alpha = norm < -0.15f ? Math.Clamp((-norm - 0.15f) * 2.2f, 0f, 1f) : 0f;
    }

    private void OnPagerScrolled(float continuousPos)
    {
        _tabStrip.SetScrollPosition(continuousPos);

        // Edge overscroll peek pills to signal section switch (Navidrome <-> YouTube)
        MediaSection[] order = { MediaSection.Navidrome, MediaSection.YouTube };
        int secIdx = Array.IndexOf(order, _svc.Playback.ActiveSection);
        if (secIdx < 0) secIdx = 0;
        int maxPage = Math.Max(0, _tabPager.PageCount - 1);

        if (continuousPos < -0.05f)
        {
            float p = Math.Clamp((-continuousPos - 0.05f) / 0.22f, 0f, 1f);
            var prevSec = order[(secIdx - 1 + order.Length) % order.Length];
            _edgePeekLeft.Text = $"← {GetSectionDisplayName(prevSec)}";
            _edgePeekLeft.SetTextColor(ObsidianColors.ForSection(prevSec));
            _edgePeekLeft.Alpha = p;
            _edgePeekLeft.TranslationX = (-Dp(16)) + (p * Dp(16));
        }
        else
        {
            _edgePeekLeft.Alpha = 0f;
        }

        if (continuousPos > maxPage + 0.05f)
        {
            float p = Math.Clamp((continuousPos - maxPage - 0.05f) / 0.22f, 0f, 1f);
            var nextSec = order[(secIdx + 1) % order.Length];
            _edgePeekRight.Text = $"{GetSectionDisplayName(nextSec)} →";
            _edgePeekRight.SetTextColor(ObsidianColors.ForSection(nextSec));
            _edgePeekRight.Alpha = p;
            _edgePeekRight.TranslationX = Dp(16) - (p * Dp(16));
        }
        else
        {
            _edgePeekRight.Alpha = 0f;
        }
    }

    private void OnPagerSettled(int pageIndex)
    {
        var nextTab = (SubTab)Math.Clamp(pageIndex, 0, _svc.Playback.ActiveSection == MediaSection.YouTube ? 3 : 2);
        if (_currentSubTab != nextTab)
        {
            _currentSubTab = nextTab;
            _openedPlaylist = null;
            RefreshChromeForActiveTab();
            RefreshListContent();
        }
    }

    // ── Service Events & State Refresh ───────────────────────────────────────
    private void WireServiceEvents()
    {
        _svc.AppUpdates.StateChanged += OnAppUpdateStateChanged;
        _svc.Playback.StateChanged += OnPlaybackStateChanged;
        _svc.Playback.FavoriteChanged += OnPlaybackFavoriteChanged;
        _onPlaybackErrorHandler = err => RunOnUiThread(() => ShowToast(err));
        _svc.Playback.PlaybackErrorOccurred += _onPlaybackErrorHandler;

        _onCurrentTrackChangedHandler = (track, profile) => RunOnUiThread(() =>
        {
            _waveformView.SetWaveform(profile?.WaveformPeaks);
            BindCurrentAndNeighborArtwork(track);
            RefreshPlayerControls();
            RefreshListContent();
        });
        _svc.Playback.CurrentTrackChanged += _onCurrentTrackChangedHandler;

        _onNavSyncStatusHandler = msg => RunOnUiThread(() => ShowToast(msg));
        _svc.Navidrome.SyncStatusChanged += _onNavSyncStatusHandler;

        _onNavDownloadStateHandler = () => RunOnUiThread(() =>
        {
            RefreshListContent();
            RefreshPlayerControls();
            if (_isSettingsTabActive)
            {
                _settingsView.RefreshState();
            }
        });
        _svc.Navidrome.DownloadStateChanged += _onNavDownloadStateHandler;
        _svc.YouTube.StatusChanged += OnYouTubeDownloadStatus;
        _svc.YouTubeDownloads.Finished += OnYouTubeDownloadStatus;
        _svc.YouTubeDownloads.QueueChanged += OnYouTubeDownloadQueueChanged;
        _svc.YouTubeDownloads.TrackCompleted += OnYouTubeTrackCompleted;

        _onLogChangedHandler = () => RunOnUiThread(() =>
        {
            _bottomNav.SetHasErrorsBadge(ExonLog.GetErrorCount() > 0);
            if (_isSettingsTabActive)
                _settingsView.RefreshLogs();
        });
        ExonLog.EntriesChanged += _onLogChangedHandler;
    }

    private void OnPlaybackStateChanged() => RunOnUiThread(() =>
    {
        (TrackDescriptor? previous, TrackDescriptor? next) = _svc.Playback.GetAdjacentQueueTracks();
        if (_boundArtwork != (previous?.Id, _svc.Playback.CurrentTrack?.Id, next?.Id))
        {
            BindCurrentAndNeighborArtwork(_svc.Playback.CurrentTrack);
        }
        RefreshPlayerControls();
        SchedulePlaybackProgressTick();
    });

    private void OnPlaybackFavoriteChanged() => RunOnUiThread(() => RefreshListContent());

    private void OnAppUpdateStateChanged() => RunOnUiThread(() => _settingsView.RefreshAppUpdate());

    private void OnYouTubeDownloadStatus(string message) => RunOnUiThread(() =>
    {
        ShowToast(message);
        RefreshListContent();
        RefreshYouTubeDownloadQueueUi();
        if (_isSettingsTabActive)
        {
            _settingsView.RefreshState();
        }
    });

    private void OnYouTubeDownloadQueueChanged() => RunOnUiThread(() =>
    {
        RefreshYouTubeDownloadQueueUi();
    });

    private void OnYouTubeTrackCompleted(TrackDescriptor track) => RunOnUiThread(() =>
    {
        _ytBrowserView.RefreshOfflineStatus();
        long? handoffStart = null;
        if (!string.IsNullOrEmpty(_pendingBrowserHandoffVideoId) &&
            string.Equals(_pendingBrowserHandoffVideoId, track.ExternalId, StringComparison.OrdinalIgnoreCase))
        {
            handoffStart = _pendingBrowserHandoffPosMs;
            _pendingBrowserHandoffVideoId = null;
            _pendingBrowserHandoffPosMs = 0;
        }

        bool started = _svc.Playback.PlayOrAppendDownloadedYouTubeTrack(track, handoffStart);
        RefreshListContent();
        RefreshYouTubeDownloadQueueUi();
        RefreshPlayerControls();

        if (handoffStart.HasValue)
        {
            ShowToast($"Продолжено в фоне: {track.Title}");
        }
        else if (started)
        {
            ShowToast($"Запущено после загрузки: {track.Title}");
        }
    });

    private (string? Previous, string? Current, string? Next) _boundArtwork;

    private void BindCurrentAndNeighborArtwork(TrackDescriptor? current)
    {
        var fallbackColor = ObsidianColors.ForSection(_svc.Playback.ActiveSection);
        _ambientGlow.SetGlowColor(fallbackColor);

        (TrackDescriptor? prev, TrackDescriptor? next) = _svc.Playback.GetAdjacentQueueTracks();
        _boundArtwork = (prev?.Id, current?.Id, next?.Id);
        _artworkCarousel.SetTracks(prev?.Id, current?.Id, next?.Id);
        _svc.CoverArt.BindToImageView(_miniCoverImage, current, Dp(56));
        _svc.CoverArt.BindToImageView(_artworkCarousel.CurrentCoverImage, current, Dp(340), dominant =>
        {
            _ambientGlow.SetGlowColor(dominant);
        });

        _svc.CoverArt.BindToImageView(_artworkCarousel.PrevCoverImage, prev, Dp(260));
        _svc.CoverArt.BindToImageView(_artworkCarousel.NextCoverImage, next, Dp(260));
    }

    private void ShiftSection(int delta)
    {
        MediaSection[] order = { MediaSection.Navidrome, MediaSection.YouTube };
        int idx = Array.IndexOf(order, _svc.Playback.ActiveSection);
        if (idx < 0) idx = 0;
        var next = order[(idx + delta + order.Length) % order.Length];
        SwitchSectionUi(next);
        ShowToast($"Раздел: {GetSectionDisplayName(next)}");
    }

    private void OpenSectionOrSettingsTab(int navTab)
    {
        if (navTab == ObsidianBottomNavBar.TabSettings)
        {
            _isSettingsTabActive = true;
            if (_searchOpen) ToggleSearchDrawer(false);
            _ytBrowserView.SetTabVisible(false);
            _bottomNav.SetActiveTab(ObsidianBottomNavBar.TabSettings, animate: true);
            ApplySettingsVisibility();
            AnimatePage(_settingsView);
            _settingsView.RefreshState();
            return;
        }

        var target = navTab switch
        {
            ObsidianBottomNavBar.TabYouTube => MediaSection.YouTube,
            _ => MediaSection.Navidrome
        };

        bool wasSettings = _isSettingsTabActive;
        _isSettingsTabActive = false;

        if (_svc.Playback.ActiveSection != target)
        {
            SwitchSectionUi(target);
        }
        else if (wasSettings)
        {
            RefreshAllUi(rebuildPages: false);
            AnimatePage(_pagerHost);
        }
    }

    private static int SectionToNavTab(MediaSection sec) => sec switch
    {
        MediaSection.YouTube => ObsidianBottomNavBar.TabYouTube,
        _ => ObsidianBottomNavBar.TabNavidrome
    };

    private void ApplySettingsVisibility()
    {
        bool youtube = !_isSettingsTabActive && _svc.Playback.ActiveSection == MediaSection.YouTube;
        _btnUpload.Visibility = !_isSettingsTabActive && _svc.Playback.ActiveSection == MediaSection.Navidrome
            ? ViewStates.Visible
            : ViewStates.Gone;
        _quickIcon.SetImageResource(youtube ? Resource.Drawable.ic_add : Resource.Drawable.ic_refresh);
        _quickAction.ContentDescription = youtube ? "Скачать по ссылке" :
            _isSettingsTabActive ? "Проверить обновления" : "Синхронизировать";
        if (!youtube)
        {
            _downloadBadge.Visibility = ViewStates.Gone;
        }
        if (_isSettingsTabActive)
        {
            Color settingsAccent = ObsidianColors.TextSecondary;
            _hdrKickerDot.Background = ObsidianColors.Circle(settingsAccent);
            _hdrKicker.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
        _hdrKicker.SetTextColor(settingsAccent);
            _hdrKicker.Text = $"EXON · {_svc.AppUpdates.CurrentVersion}";
            _hdrTitle.Text = GetString(Resource.String.settings);
            _btnSearch.Visibility = ViewStates.Gone;
            _searchDrawer.Visibility = ViewStates.Gone;
            _tabStrip.Visibility = ViewStates.Gone;
            _pagerHost.Visibility = ViewStates.Gone;
            _settingsView.Visibility = ViewStates.Visible;
        }
        else
        {
            _btnSearch.Visibility = ViewStates.Visible;
            _searchDrawer.Visibility = _searchOpen ? ViewStates.Visible : ViewStates.Gone;
            _tabStrip.Visibility = ViewStates.Visible;
            _pagerHost.Visibility = ViewStates.Visible;
            _settingsView.Visibility = ViewStates.Gone;
        }
    }

    private void SwitchSectionUi(MediaSection target)
    {
        _isSettingsTabActive = false;
        if (_svc.Playback.ActiveSection == target)
        {
            RefreshAllUi(rebuildPages: false);
            return;
        }

        _openedPlaylist = null;
        if (target != MediaSection.YouTube && _currentSubTab == SubTab.YouTubeBrowser)
            _currentSubTab = SubTab.Library;

        _filterIndex = 0;
        _svc.Playback.SwitchSection(target);
        RefreshAllUi(rebuildPages: true);
    }

    private void RefreshAllUi(bool rebuildPages)
    {
        var sec = _svc.Playback.ActiveSection;
        Color accent = ObsidianColors.ForSection(sec);

        if (!_isSettingsTabActive)
        {
            _hdrKickerDot.Background = ObsidianColors.Circle(accent);
            _hdrKicker.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
        _hdrKicker.SetTextColor(accent);
            _hdrKicker.Text = sec switch
            {
                MediaSection.Navidrome => "МУЗЫКА · OPENSUBSONIC",
                MediaSection.YouTube => $"ЛИМИТ {_svc.YouTube.GetQuotaLimitGb()} ГБ",
                _ => "EXON"
            };
            _hdrTitle.Text = GetSectionDisplayName(sec);
            _bottomNav.SetActiveTab(SectionToNavTab(sec), animate: true);
        }
        else
        {
            _bottomNav.SetActiveTab(ObsidianBottomNavBar.TabSettings, animate: true);
        }

        ApplySettingsVisibility();

        string[] tabTitles = sec == MediaSection.YouTube
            ? new[] { "Скачанное", GetString(Resource.String.favorites), GetString(Resource.String.playlists), "Браузер" }
            : new[] { "Треки", GetString(Resource.String.favorites), GetString(Resource.String.playlists) };

        int tabIdx = Math.Clamp((int)_currentSubTab, 0, tabTitles.Length - 1);
        _currentSubTab = (SubTab)tabIdx;

        if (rebuildPages || _tabPager.PageCount != tabTitles.Length)
        {
            var pages = new List<View> { _page0Container, _page1Refresh, _page2Container };
            if (sec == MediaSection.YouTube)
                pages.Add(_ytBrowserView);
            _tabPager.SetPages(pages, tabIdx);
        }

        _tabStrip.SetTabs(tabTitles, tabIdx, accent);
        _waveformView.SetAccentColor(accent);
        _miniProgressFill.SetBackgroundColor(accent);
        _miniPlayBtn.Background = ObsidianUiFactory.WithRipple(new InsetDrawable(ObsidianColors.Circle(accent), Dp(6)));

        RefreshChromeForActiveTab();
        RefreshYouTubeDownloadQueueUi();
        RefreshListContent();
        BindCurrentAndNeighborArtwork(_svc.Playback.CurrentTrack);
        RefreshPlayerControls();
    }

    private void RefreshChromeForActiveTab()
    {
        var sec = _svc.Playback.ActiveSection;
        bool inYtBrowser = !_isSettingsTabActive && sec == MediaSection.YouTube && _currentSubTab == SubTab.YouTubeBrowser;
        _ytBrowserView.SetTabVisible(inYtBrowser && !_isFullPlayerExpanded);
    }

    private void RefreshPlayerControls()
    {
        var cur = _svc.Playback.CurrentTrack;
        (long posMs, long durMs, bool isPlaying) = _svc.Playback.GetLiveProgress();
        var sec = _svc.Playback.ActiveSection;
        Color accent = ObsidianColors.ForSection(sec);

        _coverScale.AnimateTo(isPlaying ? 1f : 0.93f);
        _fpRepeatIcon.SetImageResource(_svc.Playback.RepeatMode == RepeatMode.One ?
            Resource.Drawable.ic_repeat_one : Resource.Drawable.ic_repeat);
        _fpBtnSmart.Visibility = sec == MediaSection.Navidrome ? ViewStates.Visible : ViewStates.Invisible;
        _fpBtnQueue.Text = $"Очередь ({_svc.Playback.ActiveQueue.Count})";
        if (_queueOverlay.Visibility == ViewStates.Visible)
            _queueOverlay.RefreshQueue();

        UpdatePlaybackProgress(posMs, durMs);
        _waveformView.SetProgressState(posMs, durMs, isPlaying);

        if (cur is null)
        {
            _miniTitle.Text = $"{GetSectionDisplayName(sec)}: очередь пуста";
            _miniSubtitle.Text = GetString(Resource.String.play_hint);
            _miniPlayIcon.SetImageResource(Resource.Drawable.ic_play);
            _fpTitle.Text = GetString(Resource.String.empty_queue);
            _fpArtist.Text = string.Empty;
            _fpBadgesRow.RemoveAllViews();
            _fpBtnVideo.Visibility = ViewStates.Gone;
            _fpBtnDownload.Visibility = ViewStates.Gone;
            _fpBtnFav.Enabled = false;
            _fpFavIcon.SetImageResource(Resource.Drawable.ic_heart_outline);
            _fpFavIcon.SetColorFilter(ObsidianColors.TextPrimary, PorterDuff.Mode.SrcIn);
            return;
        }

        bool hasVideo = sec == MediaSection.YouTube && cur.HasLocalVideo;

        bool isDownloading = _svc.Navidrome.IsTrackDownloading(cur.Id);
        string dlText = isDownloading
            ? "Качается..."
            : (cur.IsDownloadedLocally ? "Офлайн" : "Поток");

        _miniTitle.Text = cur.Title;
        _miniSubtitle.Text = $"{cur.Artist} · {dlText} · {cur.PlayCount} просл.";
        _miniPlayIcon.SetImageResource(isPlaying ? Resource.Drawable.ic_pause : Resource.Drawable.ic_play);

        _fpSectionLabel.Text = GetSectionDisplayName(sec);
        _fpTitle.Text = cur.Title;
        _fpArtist.Text = string.IsNullOrWhiteSpace(cur.Album) ? cur.Artist : $"{cur.Artist} — {cur.Album}";

        _fpBtnFav.Enabled = true;
        _fpBtnFav.ContentDescription = cur.IsFavorite ? "Убрать из понравившихся" : "Добавить в понравившиеся";
        _fpFavIcon.SetImageResource(cur.IsFavorite ? Resource.Drawable.ic_heart_filled : Resource.Drawable.ic_heart_outline);
        _fpFavIcon.SetColorFilter(cur.IsFavorite ? ObsidianColors.HeartRose : ObsidianColors.TextPrimary, PorterDuff.Mode.SrcIn);

        RebuildFullPlayerBadges(cur, dlText, accent);

        _fpPlayIcon.SetImageResource(isPlaying ? Resource.Drawable.ic_pause : Resource.Drawable.ic_play);

        bool smart = _svc.Playback.IsSmartOrderEnabled;
        _fpSmartIcon.SetColorFilter(smart ? accent : ObsidianColors.TextMuted, PorterDuff.Mode.SrcIn);
        _fpBtnSmart.Background = ObsidianUiFactory.WithRipple(smart
            ? ObsidianColors.Circle(ObsidianColors.WithAlpha(accent, 42))
            : null);

        bool rep = _svc.Playback.RepeatMode != RepeatMode.Off;
        _fpRepeatIcon.SetColorFilter(rep ? accent : ObsidianColors.TextMuted, PorterDuff.Mode.SrcIn);
        _fpBtnRepeat.Background = ObsidianUiFactory.WithRipple(rep
            ? ObsidianColors.Circle(ObsidianColors.WithAlpha(accent, 42))
            : null);

        _fpBtnSpeed.Text = $"{_svc.Playback.PlaybackSpeed:0.##}x";

        _fpBtnDownload.Visibility = sec == MediaSection.Navidrome ? ViewStates.Visible : ViewStates.Gone;
        _fpBtnDownload.Enabled = !isDownloading;
        _fpBtnDownload.Text = isDownloading ? "Качается..." : cur.IsDownloadedLocally ? "В памяти" : "Скачать";
        StylePillButton(_fpBtnDownload, cur.IsDownloadedLocally, accent);

        _fpBtnRg.Text = _svc.Playback.IsReplayGainEnabled ? "RG вкл" : "RG выкл";
        StylePillButton(_fpBtnRg, _svc.Playback.IsReplayGainEnabled, accent);

        _fpBtnVideo.Visibility = hasVideo ? ViewStates.Visible : ViewStates.Gone;
        StylePillButton(_fpBtnVideo, false, accent);
    }

    private void RebuildFullPlayerBadges(TrackDescriptor cur, string dlText, Color accent)
    {
        _fpBadgesRow.RemoveAllViews();
        AddTelemetryPill(cur.QualityBadge, accent, ObsidianColors.WithAlpha(accent, 42));
        AddTelemetryPill(
            dlText,
            cur.IsDownloadedLocally ? ObsidianColors.OfflineGreenText : ObsidianColors.TextMuted,
            cur.IsDownloadedLocally ? ObsidianColors.OfflineGreenBg : ObsidianColors.TintSoft);
        AddTelemetryPill($"Прослушано · {cur.PlayCount}", ObsidianColors.TextMuted, ObsidianColors.TintSoft);
        if (cur.ReplayGainTrackDb.HasValue && _svc.Playback.IsReplayGainEnabled)
            AddTelemetryPill($"RG {cur.ReplayGainTrackDb.Value:+0.0;-0.0} dB", ObsidianColors.TextMuted, ObsidianColors.TintSoft);
    }

    private void AddTelemetryPill(string text, Color fg, Color bg)
    {
        var tv = new TextView(this)
        {
            Text = text,
            TextSize = 10f,
            Typeface = Typeface.DefaultBold
        };
        tv.SetSingleLine(true);
        tv.SetTextColor(fg);
        tv.SetPadding(Dp(7), Dp(3), Dp(7), Dp(3));
        tv.Background = ObsidianColors.RoundedRect(bg, Dp(6));
        _fpBadgesRow.AddView(tv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = Dp(6) });
    }

    private void UpdateMiniProgressBar(long posMs, long durMs)
    {
        float fraction = durMs > 0 ? Math.Clamp((float)posMs / durMs, 0f, 1f) : 0f;
        _miniProgressFill.Animate()!.ScaleX(fraction).SetDuration(PLAYBACK_PROGRESS_INTERVAL_MS).Start();
    }

    private static void SetTransportEnabled(View view, bool enabled)
    {
        view.Enabled = enabled;
        view.Alpha = enabled ? 1f : 0.35f;
    }

    private void SchedulePlaybackProgressTick()
    {
        if (_playbackProgressTick is null)
        {
            return;
        }

        _uiHandler.RemoveCallbacks(_playbackProgressTick);
        if (ShouldTickPlaybackProgress(_svc.Playback.GetLiveProgress().IsPlaying))
        {
            _uiHandler.PostDelayed(_playbackProgressTick, PLAYBACK_PROGRESS_INTERVAL_MS);
        }
    }

    private bool ShouldTickPlaybackProgress(bool isPlaying) =>
        _isStarted && _svc.Playback.CurrentTrack is not null && (_isFullPlayerExpanded || isPlaying);

    private void OnPlaybackProgressTick()
    {
        (long posMs, long durMs, bool isPlaying) = _svc.Playback.GetLiveProgress();
        UpdatePlaybackProgress(posMs, durMs);
        if (ShouldTickPlaybackProgress(isPlaying))
        {
            _uiHandler.PostDelayed(_playbackProgressTick!, PLAYBACK_PROGRESS_INTERVAL_MS);
        }
    }

    private void UpdatePlaybackProgress(long positionMs, long durationMs)
    {
        if (_scrubBubble.Visibility != ViewStates.Visible)
        {
            string elapsed = FormatDuration(TimeSpan.FromMilliseconds(positionMs));
            if (_lblTimeCurrent.Text != elapsed)
            {
                _lblTimeCurrent.Text = elapsed;
            }
        }

        string total = FormatDuration(TimeSpan.FromMilliseconds(durationMs));
        if (_lblTimeTotal.Text != total)
        {
            _lblTimeTotal.Text = total;
        }

        SetTransportEnabled(_fpBtnPrev, _svc.Playback.CanSkipPrevious());
        SetTransportEnabled(_fpBtnNext, _svc.Playback.CanSkipNext());
        SetTransportEnabled(_miniNext, _fpBtnNext.Enabled);
        UpdateMiniProgressBar(positionMs, durationMs);
    }

    private void OpenCurrentPlayer()
    {
        if (_svc.Playback.CurrentTrack is { Section: MediaSection.YouTube, HasLocalVideo: true })
        {
            OpenVideoPlayer();
            return;
        }

        SetFullPlayerExpanded(true);
    }

    private void OpenVideoPlayer()
    {
        if (!System.IO.File.Exists(_svc.Playback.CurrentTrack?.LocalVideoFilePath))
        {
            ShowToast("Видеофайл отсутствует. Скачайте ролик заново.");
            return;
        }

        using Intent intent = new(this, typeof(VideoPlayerActivity));
        intent.AddFlags(ActivityFlags.NoUserAction);
        StartActivity(intent);
    }

    private void ToggleSearchDrawer(bool open)
    {
        _searchOpen = open;
        _searchAnimation?.Cancel();
        float from = _searchDrawer.Visibility == ViewStates.Visible ? _searchDrawer.Alpha : 0f;
        _searchDrawer.Visibility = ViewStates.Visible;
        _searchAnimation = ValueAnimator.OfFloat(from, open ? 1f : 0f)!;
        _searchAnimation.SetDuration(200);
        _searchAnimation.SetInterpolator(new AccelerateDecelerateInterpolator());
        _searchAnimation.Update += (_, e) =>
        {
            float value = (float)e.Animation!.AnimatedValue!;
            _searchDrawer.Alpha = value;
            ViewGroup.LayoutParams layout = _searchDrawer.LayoutParameters!;
            layout.Height = (int)(Dp(52) * value);
            _searchDrawer.LayoutParameters = layout;
        };
        _searchAnimation.AnimationEnd += (_, _) =>
        {
            if (!_searchOpen)
            {
                _searchDrawer.Visibility = ViewStates.Gone;
            }
        };
        _searchAnimation.Start();
        Color accent = ObsidianColors.ForSection(_svc.Playback.ActiveSection);
        _btnSearch.Background = ObsidianUiFactory.WithRipple(new InsetDrawable(ObsidianColors.Circle(
            open ? ObsidianColors.WithAlpha(accent, 50) : ObsidianColors.TintFaint,
            open ? ObsidianColors.WithAlpha(accent, 110) : ObsidianColors.BorderSubtle,
            Math.Max(1, Dp(1))), Dp(5)));
        _icSearch.SetColorFilter(open ? accent : ObsidianColors.TextPrimary, PorterDuff.Mode.SrcIn);

        if (open)
        {
            _searchBox.RequestFocus();
            _searchBox.Post(() =>
            {
                if (_searchOpen)
                {
                    (GetSystemService(InputMethodService) as InputMethodManager)?.ShowSoftInput(_searchBox, ShowFlags.Implicit);
                }
            });
        }
        else
        {
            (GetSystemService(InputMethodService) as InputMethodManager)?.HideSoftInputFromWindow(_searchBox.WindowToken, HideSoftInputFlags.None);
            _searchBox.ClearFocus();
            _searchBox.Text = string.Empty;
            _searchFilter = string.Empty;
            RefreshListContent();
        }
    }

    // ── User Actions & Dialogs (100% Feature Parity) ─────────────────────────
    private async Task TriggerPullToRefreshAsync()
    {
        try
        {
            if (_svc.Playback.ActiveSection == MediaSection.Navidrome)
            {
                if (_svc.Navidrome.IsConfigured)
                    await _svc.Navidrome.SyncAllAsync();
                else
                    ShowNavidromeServerDialog();
            }
            RefreshAllUi(false);
        }
        catch (Exception ex)
        {
            ExonLog.Error("Sync", $"Library refresh failed: {ex.Message}", ex);
            ShowToast($"Ошибка обновления: {ex.Message}");
        }
    }

    private void TriggerNavidromeSyncFromSettings()
    {
        if (!_svc.Navidrome.IsConfigured)
        {
            ShowNavidromeServerDialog();
            return;
        }

        ShowToast("Синхронизация Navidrome...");
        _ = Task.Run(async () =>
        {
            try
            {
                await _svc.Navidrome.SyncAllAsync();
                RunOnUiThread(() =>
                {
                    RefreshAllUi(false);
                    _settingsView.RefreshState();
                });
            }
            catch (Exception ex)
            {
                ExonLog.Error("Navidrome", $"Sync failed: {ex.Message}", ex);
                RunOnUiThread(() => ShowToast($"Ошибка Navidrome: {ex.Message}"));
            }
        });
    }

    private void TriggerYtDlpSelfUpdate()
    {
        ShowToast("Обновление экстрактора yt-dlp...");
        _ = Task.Run(async () =>
        {
            try
            {
                await _svc.YouTube.SelfUpdateYtDlpBinaryAsync();
                RunOnUiThread(() => _settingsView.RefreshState());
            }
            catch (Exception ex)
            {
                ExonLog.Error("YouTube", $"yt-dlp update failed: {ex.Message}", ex);
                RunOnUiThread(() => ShowToast($"Ошибка yt-dlp: {ex.Message}"));
            }
        });
    }

    private void OnTrackRowClicked(IReadOnlyList<TrackDescriptor> displayedTracks, int index)
    {
        bool useSmart = _svc.Playback.ActiveSection == MediaSection.Navidrome && _svc.Playback.IsSmartOrderEnabled;
        TrackDescriptor cur = displayedTracks[index];
        if (cur.Section != _svc.Playback.ActiveSection)
        {
            return;
        }
        _svc.Playback.PlayFromList(cur.Section, displayedTracks, index, enableSmartOrder: useSmart,
            expectVideoSurface: cur.HasLocalVideo);

        if (_svc.Playback.ActiveSection == MediaSection.YouTube && cur.HasLocalVideo)
        {
            OpenVideoPlayer();
        }
    }

    private void OnPrimarySectionActionClicked()
    {
        var sec = _svc.Playback.ActiveSection;
        if (sec == MediaSection.YouTube)
        {
            _tabPager.AnimateToPage((int)SubTab.YouTubeBrowser);
            return;
        }

        IReadOnlyList<TrackDescriptor> pool = _page0Adapter.Tracks;
        if (pool.Count == 0)
        {
            ShowToast("В списке пока нет треков");
            return;
        }

        int startIdx = Random.Shared.Next(pool.Count);
        _svc.Playback.PlayFromList(sec, pool, startIdx, enableSmartOrder: true);
        ShowToast("Запущена Умная волна");
        SetFullPlayerExpanded(true);
    }

    private void OnPlaylistToolbarActionClicked()
    {
        var sec = _svc.Playback.ActiveSection;
        if (_openedPlaylist is null)
        {
            ShowCreatePlaylistDialog(sec);
            return;
        }

        if (sec == MediaSection.Navidrome)
        {
            var detail = _svc.Database.GetPlaylistDetail(_openedPlaylist.Id);
            if (detail is not null)
            {
                _ = Task.Run(async () =>
                {
                    await _svc.Navidrome.DownloadTrackBatchOfflineAsync(detail.Tracks, forceRedownload: false);
                    RunOnUiThread(() => RefreshAllUi(false));
                });
            }
        }
        else
        {
            var detail = _svc.Database.GetPlaylistDetail(_openedPlaylist.Id);
            if (detail is { Tracks.Count: > 0 })
            {
                _svc.Playback.PlayFromList(sec, detail.Tracks, 0, enableSmartOrder: false);
                OpenCurrentPlayer();
            }
        }
    }

    private void TriggerForceSingleTrackDownload(TrackDescriptor track)
    {
        if (track.Section == MediaSection.Navidrome)
        {
            if (!_svc.Navidrome.IsConfigured)
            {
                ShowNavidromeServerDialog();
                return;
            }

            if (_svc.Navidrome.IsTrackDownloading(track.Id))
            {
                ShowToast($"Трек уже скачивается: {track.Title}");
                return;
            }

            bool force = track.IsDownloadedLocally;
            ShowToast($"Скачивание: {track.Title}");
            _ = Task.Run(async () =>
            {
                try
                {
                    await _svc.Navidrome.DownloadTrackOfflineAsync(track, forceRedownload: force);
                }
                catch (Exception ex)
                {
                    ExonLog.Error("Navidrome", $"Offline download failed for track {track.Id} ({track.Title}).", ex);
                    RunOnUiThread(() => ShowToast($"Не удалось скачать «{track.Title}». Подробности в журнале ошибок."));
                }
            });
            return;
        }

        if (track.Section == MediaSection.YouTube && track.HasLocalVideo)
        {
            _svc.YouTube.StripVideoKeepAudioOnly(track.Id);
            ShowToast($"Оставлена только аудиодорожка: {track.Title}");
            RefreshListContent();
        }
    }

    private async void OnForceDownloadNavidromeListClicked()
    {
        IReadOnlyList<TrackDescriptor> tracks = await Task.Run(() => _svc.Database.GetTracks(MediaSection.Navidrome));
        if (IsDestroyed)
        {
            return;
        }
        if (tracks.Count == 0)
        {
            ShowToast("Список треков Navidrome пуст — сначала синхронизируй сервер");
            return;
        }

        int missing = tracks.Count(t => !System.IO.File.Exists(t.LocalFilePath));
        string[] choices = missing > 0
            ? new[]
            {
                $"Докачать не скачанные ({missing} шт.)",
                $"Принудительно перекачать все ({tracks.Count} шт.)"
            }
            : new[]
            {
                $"Принудительно перекачать все ({tracks.Count} шт.)"
            };

        ObsidianUiFactory.ShowChoices(this, GetString(Resource.String.download_title), choices, index =>
            {
                bool forceAll = missing == 0 || index == 1;
                _ = Task.Run(async () =>
                {
                    await _svc.Navidrome.DownloadTrackBatchOfflineAsync(tracks, forceRedownload: forceAll);
                    RunOnUiThread(() =>
                    {
                        RefreshAllUi(false);
                        _settingsView.RefreshState();
                    });
                });
            });
    }

    private void ShowAddTrackToQueueDialog()
    {
        MediaSection section = _svc.Playback.ActiveSection;
        BottomSheetDialog sheet = new(this);
        LinearLayout body = new(this) { Orientation = Orientation.Vertical };
        body.SetPadding(Dp(12), Dp(16), Dp(12), Dp(12));
        EditText search = AddInput(body, "Поиск трека");
        RecyclerView list = new(this);
        list.SetLayoutManager(new LinearLayoutManager(this));
        TrackListAdapter adapter = new(this, _svc, false, () => { }, (tracks, position) =>
        {
            TrackDescriptor track = tracks[position];
            sheet.Dismiss();
            ObsidianUiFactory.ShowChoices(this, track.Title, ["Поставить следующим", "В конец очереди"], index =>
            {
                _svc.Playback.AddToQueue(track, index == 0);
                _queueOverlay.RefreshQueue();
            });
        }, track => _ = _svc.Playback.ToggleFavoriteForTrackAsync(track), ShowTrackContextMenu, _ => { }, _ => { });
        list.SetAdapter(adapter);
        body.AddView(list, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(350)));
        sheet.SetContentView(body);
        CancellationTokenSource? request = null;
        async Task SearchAsync(string query, CancellationToken cancellationToken)
        {
            try
            {
                if (query.Length > 0)
                {
                    await Task.Delay(SEARCH_DELAY_MS, cancellationToken);
                }
                IReadOnlyList<TrackDescriptor> tracks = await Task.Run(
                    () => _svc.Database.GetTracks(section, searchQuery: query, cancellationToken: cancellationToken), cancellationToken);
                await adapter.BindAsync(section, tracks, null, null, false, null,
                    "Треки не найдены", null, cancellationToken);
            }
            catch (System.OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                ExonLog.Error("Queue", "Could not list tracks.", ex);
                ShowToast("Не удалось загрузить список треков");
            }
        }
        void Search()
        {
            request?.Cancel();
            request?.Dispose();
            request = new CancellationTokenSource();
            _ = SearchAsync(search.Text ?? string.Empty, request.Token);
        }
        search.TextChanged += (_, _) => Search();
        sheet.DismissEvent += (_, _) =>
        {
            request?.Cancel();
            request?.Dispose();
        };
        sheet.Show();
        Search();
    }

    private EditText AddInput(LinearLayout parent, string hint, string? value = null, bool password = false)
    {
        TextInputLayout field = new(this) { Hint = hint };
        TextInputEditText input = new(this) { Text = value };
        input.SetSingleLine(true);
        if (password)
        {
            input.InputType = global::Android.Text.InputTypes.ClassText | global::Android.Text.InputTypes.TextVariationPassword;
            input.SaveEnabled = false;
            field.EndIconMode = TextInputLayout.EndIconPasswordToggle;
            if (_svc.Navidrome.IsConfigured)
            {
                field.HelperText = GetString(Resource.String.keep_password);
            }
        }
        field.AddView(input);
        parent.AddView(field, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(6) });
        return input;
    }

    private void ShowNavidromeServerDialog()
    {
        var layout = new LinearLayout(this) { Orientation = Orientation.Vertical };
        layout.SetPadding(Dp(20), Dp(12), Dp(20), Dp(8));

        EditText urlBox = AddInput(layout, "Адрес Navidrome (HTTPS)", _svc.Database.GetSetting("nav_url"));
        EditText userBox = AddInput(layout, "Логин Navidrome", _svc.Database.GetSetting("nav_user"));
        EditText passBox = AddInput(layout, "Пароль Navidrome", password: true);
        EditText compBox = AddInput(layout, "URL Companion (по умолчанию /exon)", _svc.Database.GetSetting("companion_url"));
        ScrollView scroll = new(this);
        scroll.AddView(layout);
        new MaterialAlertDialogBuilder(this)
            .SetTitle(GetString(Resource.String.server_title))!
            .SetView(scroll)!
            .SetPositiveButton("Сохранить и обновить", (_, _) =>
            {
                string u = urlBox.Text ?? string.Empty;
                string usr = userBox.Text ?? string.Empty;
                string pwd = passBox.Text ?? string.Empty;
                string? cmp = compBox.Text;

                _ = Task.Run(async () =>
                {
                    try
                    {
                        RunOnUiThread(() => ShowToast("Проверка подключения к Navidrome..."));
                        bool ok = await _svc.Navidrome.SaveAndVerifyCredentialsAsync(u, usr, pwd, cmp);
                        if (!ok)
                        {
                            RunOnUiThread(() => ShowToast("Ошибка авторизации Navidrome!"));
                            return;
                        }
                        await _svc.Navidrome.SyncAllAsync();
                        RunOnUiThread(() =>
                        {
                            RefreshAllUi(false);
                            _settingsView.RefreshState();
                        });
                    }
                    catch (Exception ex)
                    {
                        ExonLog.Error("Navidrome", $"Connection or authentication failed: {ex.Message}", ex);
                        RunOnUiThread(() => ShowToast($"Ошибка сети: {ex.Message}"));
                    }
                });
            })!
            .SetNeutralButton("Синхронизировать", (_, _) =>
            {
                if (_svc.Navidrome.IsConfigured)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await _svc.Navidrome.SyncAllAsync();
                            RunOnUiThread(() => RefreshAllUi(false));
                        }
                        catch (Exception ex)
                        {
                            RunOnUiThread(() => ShowToast($"Ошибка: {ex.Message}"));
                        }
                    });
                }
            })!
            .SetNegativeButton(GetString(Resource.String.cancel), (_, _) => { })!
            .Show();
    }

    private void RequestStartupPermissionsIfNeeded()
    {
        var missing = new List<string>();
        if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
            CheckSelfPermission(Manifest.Permission.PostNotifications) != Permission.Granted)
            missing.Add(Manifest.Permission.PostNotifications);

        if (missing.Count > 0)
        {
            ExonLog.Info("Permissions", $"Requesting permissions: {string.Join(", ", missing)}");
            RequestPermissions(missing.ToArray(), 2002);
        }
    }

    private void RequestAllRuntimePermissions()
    {
        var missing = new List<string>();
        if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
            CheckSelfPermission(Manifest.Permission.PostNotifications) != Permission.Granted)
            missing.Add(Manifest.Permission.PostNotifications);

        if (missing.Count > 0)
        {
            ExonLog.Info("Permissions", $"Requesting permissions: {string.Join(", ", missing)}");
            RequestPermissions(missing.ToArray(), 2002);
        }
        else
        {
            ShowToast("Все необходимые разрешения уже выданы");
            _settingsView.RefreshState();
        }
    }

    private void OpenAppPermissionsSettings()
    {
        try
        {
            var intent = new Intent(Settings.ActionApplicationDetailsSettings);
            intent.SetData(global::Android.Net.Uri.FromParts("package", PackageName, null));
            StartActivity(intent);
        }
        catch (Exception ex)
        {
            ExonLog.Error("Permissions", $"Could not open application settings: {ex.Message}", ex);
            ShowToast("Не удалось открыть настройки Android");
        }
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        for (int i = 0; i < Math.Min(permissions.Length, grantResults.Length); i++)
        {
            ExonLog.Info("Permissions", $"{permissions[i]} -> {grantResults[i]}");
        }

        _settingsView.RefreshState();
    }

    private void ShowPasteYouTubeUrlDialog()
    {
        ClipboardManager? clipboard = GetSystemService(ClipboardService) as ClipboardManager;
        ClipData? clip = clipboard?.PrimaryClip;
        string? text = clip is { ItemCount: > 0 } ? clip.GetItemAt(0)?.Text : null;
        string? candidate = YouTubeDownloadService.TryExtractVideoId(text) is null ? null : text;
        LinearLayout layout = new(this) { Orientation = Orientation.Vertical };
        layout.SetPadding(Dp(16), Dp(12), Dp(16), 0);
        EditText input = AddInput(layout, "Ссылка на YouTube", candidate);
        input.SetSelectAllOnFocus(true);
        new MaterialAlertDialogBuilder(this)
            .SetTitle(GetString(Resource.String.youtube_download_title))!
            .SetView(layout)!
            .SetPositiveButton("Видео до 1080p", (_, _) => EnqueueYouTubeDownload(input.Text ?? "", YouTubeDownloadQuality.Video1080p))!
            .SetNeutralButton("Только аудио", (_, _) => EnqueueYouTubeDownload(input.Text ?? "", YouTubeDownloadQuality.AudioOnlyOpus))!
            .SetNegativeButton("До 720p", (_, _) => EnqueueYouTubeDownload(input.Text ?? "", YouTubeDownloadQuality.Video720p))!
            .Show();
    }

    private void ShowYouTubeQuotaPickerDialog()
    {
        int[] quotas = { 2, 5, 10, 20, 50 };
        ObsidianUiFactory.ShowChoices(this, GetString(Resource.String.quota), quotas.Select(q => $"{q} ГБ").ToArray(), index =>
            {
                _svc.YouTube.SetQuotaLimitGb(quotas[index]);
                RefreshAllUi(false);
                _settingsView.RefreshState();
            });
    }

    private void EnqueueYouTubeDownload(string url, YouTubeDownloadQuality quality, string? title = null)
    {
        try
        {
            bool queued = _svc.YouTubeDownloads.Enqueue(url, quality, title);
            ShowToast(queued ? "Загрузка YouTube добавлена в очередь." : "Ролик уже в очереди загрузок.");
            RefreshYouTubeDownloadQueueUi();
        }
        catch (ArgumentException ex)
        {
            ShowToast(ex.Message);
        }
        catch (Exception ex)
        {
            ExonLog.Error("YouTube", $"Could not schedule download ({quality}).", ex);
            ShowToast("Ошибка YouTube — детали в Настройки → Логи");
        }
    }

    private void ShowCreatePlaylistDialog(MediaSection section)
    {
        LinearLayout layout = new(this) { Orientation = Orientation.Vertical };
        layout.SetPadding(Dp(16), Dp(12), Dp(16), 0);
        EditText input = AddInput(layout, "Название нового плейлиста");
        new MaterialAlertDialogBuilder(this)
            .SetTitle($"Новый плейлист ({GetSectionDisplayName(section)})")!
            .SetView(layout)!
            .SetPositiveButton("Создать", (_, _) =>
            {
                string name = input.Text?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(name)) return;
                _ = Task.Run(async () =>
                {
                    switch (section)
                    {
                        case MediaSection.Navidrome: await _svc.Navidrome.CreatePlaylistAsync(name); break;
                        case MediaSection.YouTube: _svc.YouTube.CreateYouTubePlaylist(name); break;
                    }
                    RunOnUiThread(() => RefreshAllUi(false));
                });
            })!
            .SetNegativeButton(GetString(Resource.String.cancel), (_, _) => { })!
            .Show();
    }

    private void ShowTrackContextMenu(TrackDescriptor track)
    {
        List<(string Label, int Icon, Action Run)> actions =
        [
            ("Поставить следующим", Resource.Drawable.ic_skip_next, () => _svc.Playback.AddToQueue(track, true)),
            ("В конец очереди", Resource.Drawable.ic_queue, () => _svc.Playback.AddToQueue(track)),
            (track.IsFavorite ? "Убрать из избранного" : "В избранное", Resource.Drawable.ic_heart_outline,
                () => _ = _svc.Playback.ToggleFavoriteForTrackAsync(track)),
            (GetString(Resource.String.add_to_playlist), Resource.Drawable.ic_playlist, () => ShowAddToPlaylistPicker(track)),
            ("О треке", Resource.Drawable.ic_music_note, () =>
            {
                string details = $"{track.Artist} · {track.Album}\n{track.QualityBadge} · {FormatDuration(track.Duration)}";
                if (track.FileSizeBytes > 0)
                {
                    details += $"\n{track.FileSizeBytes / 1048576d:0.0} МБ";
                }
                new MaterialAlertDialogBuilder(this).SetTitle(track.Title)!.SetMessage(details)!
                    .SetPositiveButton(GetString(Resource.String.close), (_, _) => { })!.Show();
            }),
            ("Перейти к исполнителю", Resource.Drawable.ic_search, () => ShowRelatedTracks(track.Artist)),
            ("Поделиться", Resource.Drawable.ic_link, () =>
            {
                string shareText = track.Section == MediaSection.YouTube
                    ? $"https://youtu.be/{track.ExternalId}" : $"{track.Artist} — {track.Title}";
                Intent send = new(Intent.ActionSend);
                send.SetType("text/plain");
                send.PutExtra(Intent.ExtraText, shareText);
                StartActivity(Intent.CreateChooser(send, "Поделиться треком"));
            })
        ];
        if (!string.IsNullOrWhiteSpace(track.Album))
        {
            actions.Add(("Перейти к альбому", Resource.Drawable.ic_music_note, () => ShowRelatedTracks(track.Album)));
        }
        if (track.Section == MediaSection.Navidrome)
        {
            actions.Add((track.IsDownloadedLocally ? "Перекачать файл" : "Скачать офлайн",
                Resource.Drawable.ic_download, () => TriggerForceSingleTrackDownload(track)));
            actions.Add(("Удалить трек с устройства и сервера", Resource.Drawable.ic_trash, () => ConfirmDeleteNavidromeTrack(track)));
        }
        else
        {
            if (_svc.Navidrome.IsConfigured && !string.IsNullOrWhiteSpace(track.LocalFilePath) && File.Exists(track.LocalFilePath))
            {
                actions.Add(("Отправить в Navidrome", Resource.Drawable.ic_upload, () => UploadYouTubeTrackToNavidrome(track)));
            }
            if (track.HasLocalVideo)
            {
                actions.Add(("Оставить только звук", Resource.Drawable.ic_headphones, () =>
                {
                    _svc.YouTube.StripVideoKeepAudioOnly(track.Id);
                    _ytBrowserView.RefreshOfflineStatus();
                    RefreshAllUi(false);
                }));
            }
            actions.Add(("Удалить с устройства", Resource.Drawable.ic_trash, () => ConfirmDeleteYouTubeTrack(track)));
        }
        ImageView cover = new(this)
        {
            Background = ObsidianColors.RoundedRect(ObsidianColors.BgElevated, Dp(8)),
            ClipToOutline = true
        };
        _svc.CoverArt.BindToImageView(cover, track, Dp(64));
        ObsidianUiFactory.ShowChoices(this, track.Title, actions.Select(a => a.Label).ToArray(), index => actions[index].Run(),
            cover: cover, icons: actions.Select(a => a.Icon).ToArray());
    }

    private void ShowRelatedTracks(string query)
    {
        SetFullPlayerExpanded(false);
        OpenSectionOrSettingsTab(SectionToNavTab(_svc.Playback.ActiveSection));
        _tabPager.AnimateToPage(0);
        _filterIndex = 0;
        ToggleSearchDrawer(true);
        _searchBox.Text = query;
    }

    private void ConfirmDeleteNavidromeTrack(TrackDescriptor track)
    {
        new MaterialAlertDialogBuilder(this)
            .SetTitle(GetString(Resource.String.delete_track))!
            .SetMessage($"«{track.Title}» будет удалён одновременно с телефона и с сервера Navidrome.")!
            .SetPositiveButton(GetString(Resource.String.delete), (_, _) =>
            {
                ShowToast($"Удаление: {track.Title}...");
                _ = Task.Run(async () =>
                {
                    string msg = await _svc.Navidrome.DeleteTrackLocallyAndOnServerAsync(track);
                    RunOnUiThread(() =>
                    {
                        ShowToast(msg);
                        RefreshAllUi(false);
                        _settingsView.RefreshState();
                    });
                });
            })!
            .SetNegativeButton(GetString(Resource.String.cancel), (_, _) => { })!
            .Show();
    }

    private void ConfirmDeleteYouTubeTrack(TrackDescriptor track)
    {
        new MaterialAlertDialogBuilder(this)
            .SetTitle(GetString(Resource.String.delete_video))!
            .SetMessage($"Удалить «{track.Title}» с устройства?")!
            .SetPositiveButton(GetString(Resource.String.delete), (_, _) =>
            {
                _svc.YouTube.DeleteYouTubeItem(track.Id);
                _ytBrowserView.RefreshOfflineStatus();
                ShowToast($"Удалено: {track.Title}");
                RefreshAllUi(false);
                _settingsView.RefreshState();
            })!
            .SetNegativeButton(GetString(Resource.String.cancel), (_, _) => { })!
            .Show();
    }

    private async void ShowAddToPlaylistPicker(TrackDescriptor track)
    {
        IReadOnlyList<PlaylistSummary> playlists = await Task.Run(() => _svc.Database.GetPlaylists(track.Section));
        if (IsDestroyed)
        {
            return;
        }
        if (playlists.Count == 0)
        {
            ShowToast("Сначала создай плейлист во вкладке «Плейлисты»");
            return;
        }

        ObsidianUiFactory.ShowChoices(this, GetString(Resource.String.add_to_playlist), playlists.Select(p => p.Name).ToArray(), index =>
            {
                var chosen = playlists[index];
                _ = Task.Run(async () =>
                {
                    if (track.Section == MediaSection.Navidrome)
                    {
                        await _svc.Navidrome.AddTrackToPlaylistAsync(chosen, track);
                    }
                    else
                    {
                        var detail = _svc.Database.GetPlaylistDetail(chosen.Id);
                        var ids = detail?.Tracks.Select(t => t.Id).ToList() ?? new List<string>();
                        ids.Add(track.Id);
                        _svc.Database.SavePlaylist(chosen, ids);
                    }
                    RunOnUiThread(() => ShowToast($"Добавлено в «{chosen.Name}»"));
                });
            });
    }

    private void ShowPlaylistContextMenu(PlaylistSummary playlist)
    {
        var actions = new List<(string Label, Action Run)>();
        if (playlist.Section == MediaSection.Navidrome)
        {
            actions.Add(("Скачать весь плейлист офлайн", () =>
            {
                _ = Task.Run(async () =>
                {
                    var detail = _svc.Database.GetPlaylistDetail(playlist.Id);
                    if (detail is not null)
                    {
                        await _svc.Navidrome.DownloadTrackBatchOfflineAsync(detail.Tracks, forceRedownload: false);
                        RunOnUiThread(() => RefreshAllUi(false));
                    }
                });
            }));
        }

        actions.Add(("Удалить плейлист", () =>
        {
            _ = Task.Run(async () =>
            {
                if (playlist.Section == MediaSection.Navidrome)
                    await _svc.Navidrome.DeletePlaylistAsync(playlist);
                else
                    _svc.Database.DeletePlaylist(playlist.Id);
                RunOnUiThread(() => RefreshAllUi(false));
            });
        }));

        ObsidianUiFactory.ShowChoices(this, playlist.Name, actions.Select(a => a.Label).ToArray(),
            index => actions[index].Run(), icons: playlist.Section == MediaSection.Navidrome
                ? [Resource.Drawable.ic_download, Resource.Drawable.ic_trash] : [Resource.Drawable.ic_trash]);
    }

    private void ShowPlaybackSpeedDialog()
    {
        float[] speeds = { 0.5f, 0.75f, 1.0f, 1.25f, 1.5f, 1.75f, 2.0f, 2.5f };
        string[] labels = speeds.Select(s => MathF.Abs(s - 1f) < 0.01f ? "1.0x (Обычная · DSP Offload)" : $"{s:0.##}x").ToArray();

        ObsidianUiFactory.ShowChoices(this, GetString(Resource.String.speed), labels, index => _svc.Playback.SetPlaybackSpeed(speeds[index]));
    }

    private void ShowToast(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        Color accent = ObsidianColors.ForSection(_svc.Playback.ActiveSection);
        _toastPill.Text = message;
        _toastPill.Background = ObsidianColors.RoundedRect(
            ObsidianColors.Menu,
            Dp(12),
            ObsidianColors.WithAlpha(accent, 110),
            Math.Max(1, Dp(1)));
        _toastPill.Visibility = ViewStates.Visible;
        _toastPill.TranslationY = Dp(12);
        _toastPill.Animate()!.Alpha(1f).TranslationY(0f).SetDuration(190).Start();

        if (_hideToastAction is not null)
            _uiHandler.RemoveCallbacks(_hideToastAction);
        _hideToastAction = () =>
        {
            _toastPill.Animate()!.Alpha(0f).TranslationY(Dp(10)).SetDuration(200)
                .WithEndAction(new Java.Lang.Runnable(() => _toastPill.Visibility = ViewStates.Gone))
                .Start();
        };
        _uiHandler.PostDelayed(_hideToastAction, 2400L);
    }

    // ── Small UI Factory Helpers ─────────────────────────────────────────────
    private (FrameLayout Host, ImageView Icon) MakeFlatTransportBtn(int drawableRes, int iconSizePx, string contentDescription)
    {
        var host = new FrameLayout(this)
        {
            Clickable = true,
            Focusable = true,
            ContentDescription = contentDescription,
            Background = ObsidianUiFactory.WithRipple(null)
        };
        host.SetMinimumWidth(Dp(48));
        host.SetMinimumHeight(Dp(48));
        var iv = new ImageView(this) { ImportantForAccessibility = ImportantForAccessibility.No };
        iv.SetImageResource(drawableRes);
        iv.SetColorFilter(ObsidianColors.TextPrimary, PorterDuff.Mode.SrcIn);
        iv.SetScaleType(ImageView.ScaleType.FitCenter);
        host.AddView(iv, new FrameLayout.LayoutParams(iconSizePx, iconSizePx, GravityFlags.Center));
        return (host, iv);
    }

    private TextView MakeFilterChip(string text, string contentDescription) =>
        ObsidianUiFactory.CreatePillButton(this, text, textSizeSp: 11f, horizontalPaddingDp: 10,
            contentDescription: contentDescription, visualHeightDp: 30);

    private void StyleFilterChip(TextView chip, bool active, Color accent, bool elevated = false)
    {
        if (active)
        {
            ObsidianUiFactory.StylePill(
                chip,
                ObsidianColors.WithAlpha(accent, 46),
                accent,
                cornerRadiusDp: 8f,
                stroke: ObsidianColors.WithAlpha(accent, 115),
                strokeWidthPx: Math.Max(1, Dp(1)));
        }
        else
        {
            ObsidianUiFactory.StylePill(
                chip,
                elevated ? ObsidianColors.TintSoft : ObsidianColors.BgChip,
                elevated ? ObsidianColors.TextPrimary : ObsidianColors.TextMuted,
                cornerRadiusDp: 8f,
                stroke: ObsidianColors.BorderSubtle,
                strokeWidthPx: Math.Max(1, Dp(1)));
        }
    }

    private TextView MakePillButton(string text, string contentDescription)
    {
        var tv = ObsidianUiFactory.CreatePillButton(this, text, textSizeSp: 11f, horizontalPaddingDp: 11,
            contentDescription: contentDescription, visualHeightDp: 30);
        StylePillButton(tv, false, ObsidianColors.AccentNavidrome);
        return tv;
    }

    private void StylePillButton(TextView pill, bool active, Color accent)
    {
        ObsidianUiFactory.StylePill(
            pill,
            active ? ObsidianColors.WithAlpha(accent, 52) : ObsidianColors.TintSubtle,
            active ? accent : ObsidianColors.TextPrimary,
            cornerRadiusDp: 15f,
            stroke: active ? ObsidianColors.WithAlpha(accent, 120) : ObsidianColors.BorderSubtle,
            strokeWidthPx: Math.Max(1, Dp(1)));
    }

    private TextView MakeEdgePeekPill()
    {
        var tv = new TextView(this)
        {
            TextSize = 11.5f,
            Typeface = Typeface.DefaultBold,
            Alpha = 0f,
            Elevation = Dp(8)
        };
        tv.SetPadding(Dp(12), Dp(8), Dp(12), Dp(8));
        tv.Background = ObsidianColors.RoundedRect(
            ObsidianColors.FloatingPanel,
            Dp(18),
            ObsidianColors.BorderSubtle,
            Math.Max(1, Dp(1)));
        return tv;
    }

    private TextView MakeMiniHintPill(string text)
    {
        var tv = new TextView(this)
        {
            Text = text,
            TextSize = 10.5f,
            Typeface = Typeface.DefaultBold,
            Alpha = 0f
        };
        tv.SetTextColor(ObsidianColors.TextPrimary);
        tv.SetPadding(Dp(8), Dp(3), Dp(8), Dp(3));
        tv.Background = ObsidianColors.RoundedRect(ObsidianColors.Scrim, Dp(12));
        return tv;
    }

    private static bool IsTouchInsideView(View v, MotionEvent ev)
    {
        int[] loc = new int[2];
        v.GetLocationOnScreen(loc);
        return ev.RawX >= loc[0] && ev.RawX <= loc[0] + v.Width &&
               ev.RawY >= loc[1] && ev.RawY <= loc[1] + v.Height;
    }

    private static string GetSectionDisplayName(MediaSection sec) => sec switch
    {
        MediaSection.Navidrome => "Navidrome",
        MediaSection.YouTube => "YouTube",
        _ => sec.ToString()
    };

    private float Density => ObsidianUiFactory.GetDensity(this);
    private int Dp(float value) => ObsidianUiFactory.Dp(this, value);

    internal static string FormatDuration(TimeSpan ts)
        => ts.TotalHours >= 1.0
            ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{(int)ts.TotalMinutes}:{ts.Seconds:00}";

    private sealed class InsetsListener : Java.Lang.Object, IOnApplyWindowInsetsListener
    {
        private readonly Action<int, int> _onInsets;
        public InsetsListener(Action<int, int> onInsets) => _onInsets = onInsets;

        public WindowInsetsCompat? OnApplyWindowInsets(View? v, WindowInsetsCompat? insets)
        {
            if (insets is not null)
            {
                var topBars = insets.GetInsets(WindowInsetsCompat.Type.StatusBars() | WindowInsetsCompat.Type.DisplayCutout());
                var navBars = insets.GetInsets(WindowInsetsCompat.Type.NavigationBars());
                _onInsets(topBars?.Top ?? 0, navBars?.Bottom ?? 0);
            }
            return insets;
        }
    }

    private void LaunchAudioFilePicker()
    {
        if (!_svc.Navidrome.IsConfigured)
        {
            ShowToast(GetString(Resource.String.upload_navidrome_not_configured));
            return;
        }

        using Intent intent = new(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("audio/*");
        intent.PutExtra(Intent.ExtraAllowMultiple, true);
        intent.PutExtra(Intent.ExtraMimeTypes, new[] { "audio/*", "application/ogg" });
        _audioPickerLauncher.Launch(Intent.CreateChooser(intent, GetString(Resource.String.upload_select_audio)));
    }

    private void OnAudioFilesPicked(Intent? data)
    {
        List<global::Android.Net.Uri> uris = AudioUploadHelper.ExtractPickerUris(data);
        if (uris.Count == 0)
            return;

        ShowToast($"Подготовка загрузки ({uris.Count})...");
        _ = Task.Run(async () =>
        {
            try
            {
                List<StagedAudioUpload> staged = await AudioUploadHelper
                    .StageUrisToCacheAsync(this, uris, CancellationToken.None)
                    .ConfigureAwait(false);
                if (staged.Count == 0)
                {
                    RunOnUiThread(() => ShowToast("Не удалось прочитать выбранные аудиофайлы"));
                    return;
                }

                var (uploaded, _, summary) = await _svc.Navidrome
                    .UploadStagedBatchAsync(staged, CancellationToken.None)
                    .ConfigureAwait(false);
                RunOnUiThread(() =>
                {
                    ShowToast(summary);
                    if (uploaded > 0)
                        RefreshAllUi(false);
                });
            }
            catch (Exception ex)
            {
                ExonLog.Error("Navidrome", "Audio file upload failed.", ex);
                RunOnUiThread(() => ShowToast($"Ошибка загрузки: {ex.Message}"));
            }
        });
    }

    private void UploadYouTubeTrackToNavidrome(TrackDescriptor track)
    {
        ShowToast($"Отправка в Navidrome: {track.Title}...");
        _ = Task.Run(async () =>
        {
            string msg = await _svc.Navidrome
                .UploadYouTubeTrackToNavidromeAsync(track, CancellationToken.None)
                .ConfigureAwait(false);
            RunOnUiThread(() =>
            {
                ShowToast(msg);
                RefreshAllUi(false);
            });
        });
    }

    private sealed class AudioPickerCallback(MainActivity activity)
        : Java.Lang.Object, global::AndroidX.Activity.Result.IActivityResultCallback
    {
        public void OnActivityResult(Java.Lang.Object? result)
        {
            if (result is global::AndroidX.Activity.Result.ActivityResult ar && ar.ResultCode == (int)Result.Ok)
            {
                activity.OnAudioFilesPicked(ar.Data);
            }
        }
    }

}
