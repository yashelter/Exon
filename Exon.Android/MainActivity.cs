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
using Android.Widget;
using AndroidX.AppCompat.App;
using AndroidX.Core.View;
using AndroidX.RecyclerView.Widget;
using AndroidX.SwipeRefreshLayout.Widget;
using Exon.Android.Diagnostics;
using Exon.Android.Playback;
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
public sealed class MainActivity : AppCompatActivity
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
    private bool _sheetCurrentlyRounded = true;
    private bool _libCurrentlyRounded;
    private GradientDrawable _sheetBgRounded = null!;
    private GradientDrawable _sheetBgFlat = null!;
    private GradientDrawable _libBgFlat = null!;
    private GradientDrawable _libBgRounded = null!;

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

        if (_svc.Playback.ActiveSection == MediaSection.LocalStorage)
            _svc.Playback.SwitchSection(MediaSection.Navidrome);

        ConfigureEdgeToEdge();
        BuildObsidianLayout();
        OnBackPressedDispatcher.AddCallback(this, new MainBackPressedCallback(this));
        ApplySystemInsetsListener();
        WireServiceEvents();
        RequestStartupPermissionsIfNeeded();
        _svc.Playback.EnsureMediaSessionControllerConnected();

        _playbackProgressTick = OnPlaybackProgressTick;
        RefreshAllUi(rebuildPages: true);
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
        _waveformView.SetHostActive(_isFullPlayerExpanded);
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
                        var existing = _svc.Database.GetTracks(MediaSection.YouTube)
                            .FirstOrDefault(t => t.Id == trackId && t.IsDownloadedLocally);
                        if (existing is not null)
                        {
                            ExonLog.Info("YouTube", $"Фоновый переход из браузера в уже скачанный трек {videoId} на {posMs} мс");
                            _svc.Playback.PlayOrAppendDownloadedYouTubeTrack(existing, handoffStartMs: posMs);
                            return;
                        }

                        _pendingBrowserHandoffVideoId = videoId;
                        _pendingBrowserHandoffPosMs = posMs;
                        ExonLog.Info("YouTube", $"Автозагрузка аудио для фонового продолжения: {videoId} ({posMs} мс)");
                        _svc.YouTubeDownloads.Enqueue(url, YouTubeDownloadQuality.AudioOnlyOpus);
                    }
                    catch (Exception ex)
                    {
                        ExonLog.Warn("YouTube", $"Фоновый handoff из браузера не запущен: {ex.Message}");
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
        WindowCompat.SetDecorFitsSystemWindows(Window, false);
        if (!OperatingSystem.IsAndroidVersionAtLeast(35))
        {
            Window.SetStatusBarColor(Color.Transparent);
            Window.SetNavigationBarColor(Color.Transparent);
        }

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
        _topHeader.SetPadding(Dp(16), _topInsetPx + Dp(10), Dp(16), Dp(8));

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
        _fullPlayerContent.SetPadding(Dp(20), _topInsetPx + Dp(8), Dp(20), _bottomInsetPx + Dp(16));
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

        _sheetBgRounded = ObsidianColors.TopRoundedRect(Color.ParseColor("#070B11"), Dp(26));
        _sheetBgFlat = ObsidianColors.TopRoundedRect(Color.ParseColor("#070B11"), 0f);
        _libBgFlat = ObsidianColors.RoundedRect(ObsidianColors.BgCanvas, 0f);
        _libBgRounded = ObsidianColors.RoundedRect(ObsidianColors.BgCanvas, Dp(18));

        // ════════════════════════════════════════════════════════════════════
        // LAYER 1: OBSIDIAN LIBRARY SHELL
        // ════════════════════════════════════════════════════════════════════
        _libraryShell = new FrameLayout(this)
        {
            Background = _libBgFlat,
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
            Text = "DIRECT PLAY · OPENSUBSONIC",
            TextSize = 10f,
            Typeface = Typeface.DefaultBold
        };
        _hdrKicker.SetSingleLine(true);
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
            contentDescription: "Поиск");
        _btnSearch.Click += (_, _) => ToggleSearchDrawer(!_searchOpen);

        _topHeader.AddView(titleCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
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
            RefreshListContent();
        };

        _searchDrawer.AddView(sIcon, new LinearLayout.LayoutParams(Dp(16), Dp(16)) { RightMargin = Dp(8) });
        _searchDrawer.AddView(_searchBox, new LinearLayout.LayoutParams(0, Dp(36), 1f));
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
        _tabPager.ShouldYieldHorizontalToChild = _ =>
            _svc.Playback.ActiveSection == MediaSection.YouTube && _currentSubTab == SubTab.YouTubeBrowser;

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
        _ytDownloadQueueCard = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone
        };
        _ytDownloadQueueCard.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        _ytDownloadQueueCard.Background = ObsidianColors.RoundedRect(
            ObsidianColors.BgSurface,
            Dp(14),
            ObsidianColors.WithAlpha(ObsidianColors.AccentYouTube, 95),
            Math.Max(1, Dp(1)));
        _page0Container.AddView(_ytDownloadQueueCard, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            LeftMargin = Dp(14),
            RightMargin = Dp(14),
            TopMargin = Dp(2),
            BottomMargin = Dp(8)
        });

        (_page0Refresh, _page0Recycler, _page0Adapter) = CreateTrackListPage(includeHeroCard: true);
        _page0Container.AddView(_page0Refresh, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        // Page 1: Favorites
        (_page1Refresh, _page1Recycler, _page1Adapter) = CreateTrackListPage(includeHeroCard: false);

        // Page 2: Playlists + Drill-down Header
        _page2Container = new LinearLayout(this) { Orientation = Orientation.Vertical };

        _playlistToolbar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        _playlistToolbar.SetGravity(GravityFlags.CenterVertical);
        _playlistToolbar.SetPadding(Dp(10), Dp(8), Dp(10), Dp(8));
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
        _playlistToolbarTitle.SetTextColor(ObsidianColors.TextPrimary);

        _playlistToolbarSub = new TextView(this) { TextSize = 11f };
        _playlistToolbarSub.SetSingleLine(true);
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

        _page2Recycler = new RecyclerView(this);
        _page2Recycler.SetClipToPadding(false);
        _page2Recycler.SetLayoutManager(new LinearLayoutManager(this));
        _page2Adapter = new TrackListAdapter(
            this,
            _svc,
            includeHeroCard: false,
            onHeroClicked: OnPrimarySectionActionClicked,
            onTrackClicked: OnTrackRowClicked,
            onTrackFavClicked: tr => _ = _svc.Playback.ToggleFavoriteForTrackAsync(tr),
            onTrackLongClicked: ShowTrackContextMenu,
            onPlaylistClicked: pl => { _openedPlaylist = pl; RefreshListContent(); },
            onPlaylistLongClicked: ShowPlaylistContextMenu);
        _page2Recycler.SetAdapter(_page2Adapter);
        _page2Container.AddView(_page2Recycler, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        // Page 3: Embedded YouTube Browser (only attached when in YouTube section)
        _ytBrowserView = new YouTubeEmbeddedBrowserView(this, (url, quality) =>
        {
            EnqueueYouTubeDownload(url, quality);
        });
    }

    private (SwipeRefreshLayout Refresh, RecyclerView Recycler, TrackListAdapter Adapter) CreateTrackListPage(bool includeHeroCard)
    {
        var swipeRefresh = new SwipeRefreshLayout(this);
        swipeRefresh.SetColorSchemeColors(
            ObsidianColors.AccentNavidrome.ToArgb(),
            ObsidianColors.AccentYouTube.ToArgb(),
            ObsidianColors.AccentLocal.ToArgb());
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
                Color.ParseColor("#E606090E").ToArgb(),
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
        _miniSwipeInner.SetPadding(Dp(10), Dp(8), Dp(10), Dp(10));

        _miniCoverImage = new ImageView(this)
        {
            Background = ObsidianColors.RoundedRect(ObsidianColors.BgSurface, Dp(9)),
            ClipToOutline = true
        };
        _miniCoverImage.SetScaleType(ImageView.ScaleType.CenterCrop);

        var miniTextCol = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _miniTitle = new TextView(this) { Text = "Очередь пуста", TextSize = 13.5f, Typeface = Typeface.DefaultBold };
        _miniTitle.SetSingleLine(true);
        _miniTitle.SetTextColor(ObsidianColors.TextPrimary);

        _miniSubtitle = new TextView(this) { Text = "Свайп вверх — плеер · ←/→ смена трека", TextSize = 11f };
        _miniSubtitle.SetSingleLine(true);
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
        _miniPlayerCard.AddView(_miniSwipeInner, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // Razor-thin 2.5dp live progress track along bottom of mini-player
        var progTrack = new FrameLayout(this);
        progTrack.SetBackgroundColor(Color.ParseColor("#1AFFFFFF"));
        _miniProgressFill = new View(this);
        _miniProgressFill.SetBackgroundColor(ObsidianColors.AccentNavidrome);
        progTrack.AddView(_miniProgressFill, new FrameLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent));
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
            Background = _sheetBgRounded,
            ClipToOutline = true,
            Visibility = ViewStates.Invisible,
            Clickable = true,
            Elevation = Dp(16)
        };
        _fullPlayerSheet.ShouldIgnoreTouch = ev =>
            _queueOverlay.Visibility == ViewStates.Visible ||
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

        // 1. Top Drag Handle + Collapse + Section + Speed
        _fpTopBarDragZone = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var handle = new View(this) { Background = ObsidianColors.RoundedRect(Color.ParseColor("#44FFFFFF"), Dp(2)) };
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
        var lblPlayFrom = new TextView(this) { Text = "ИГРАЕТ ИЗ РАЗДЕЛА", TextSize = 9.5f, Typeface = Typeface.DefaultBold, Gravity = GravityFlags.Center };
        lblPlayFrom.SetTextColor(ObsidianColors.TextMuted);
        _fpSectionLabel = new TextView(this) { Text = "Navidrome", TextSize = 12.5f, Typeface = Typeface.DefaultBold, Gravity = GravityFlags.Center };
        _fpSectionLabel.SetTextColor(ObsidianColors.TextPrimary);
        sourceCol.AddView(lblPlayFrom);
        sourceCol.AddView(_fpSectionLabel);

        _fpBtnSpeed = MakePillButton("1.0x", "Скорость воспроизведения");
        _fpBtnSpeed.Click += (_, _) => ShowPlaybackSpeedDialog();

        topRow.AddView(btnCollapse, new LinearLayout.LayoutParams(collapseTouchPx, collapseTouchPx));
        topRow.AddView(sourceCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        topRow.AddView(_fpBtnSpeed, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(48)) { RightMargin = Dp(6) });
        _fpTopBarDragZone.AddView(topRow);

        _fullPlayerContent.AddView(_fpTopBarDragZone, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // 2. Swipeable artwork carousel
        _artworkCarousel = new ArtworkCarouselView(this, _springs);
        _artworkCarousel.CanSwipeNext = () => _svc.Playback.CanSkipNext();
        _artworkCarousel.CanSwipePrevious = () => _svc.Playback.WillSkipPreviousChangeTrack();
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

        _fullPlayerContent.AddView(_artworkCarousel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f)
        {
            TopMargin = Dp(8),
            BottomMargin = Dp(8)
        });

        // 3. Metadata Row + Favorite Heart + Telemetry Pills
        var metaRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        metaRow.SetGravity(GravityFlags.CenterVertical);

        var metaCol = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _fpTitle = new TextView(this) { Text = "Ничего не играет", TextSize = 19.5f, Typeface = Typeface.DefaultBold };
        _fpTitle.SetTextColor(ObsidianColors.TextPrimary);
        _fpTitle.SetMaxLines(2);

        _fpArtist = new TextView(this) { TextSize = 13.5f };
        _fpArtist.SetSingleLine(true);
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
        _fullPlayerContent.AddView(metaRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        _fpBadgesRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        _fpBadgesRow.SetPadding(0, Dp(8), 0, Dp(6));
        _fullPlayerContent.AddView(_fpBadgesRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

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
                _scrubBubble.Visibility = ViewStates.Visible;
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
        _fullPlayerContent.AddView(_waveformHost, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(92)));

        var timeRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        _lblTimeCurrent = new TextView(this) { Text = "0:00", TextSize = 11.5f };
        _lblTimeCurrent.SetTextColor(ObsidianColors.TextMuted);
        _lblTimeTotal = new TextView(this) { Text = "0:00", TextSize = 11.5f, Gravity = GravityFlags.Right };
        _lblTimeTotal.SetTextColor(ObsidianColors.TextMuted);
        timeRow.AddView(_lblTimeCurrent, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        timeRow.AddView(_lblTimeTotal, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        _fullPlayerContent.AddView(timeRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(8) });

        // 5. Transport Row: [✨ Smart] [⏮] [▶/⏸ Big White Circle] [⏭] [🔁 Repeat]
        var transportRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        transportRow.SetGravity(GravityFlags.CenterVertical);

        (_fpBtnSmart, _fpSmartIcon) = MakeFlatTransportBtn(Resource.Drawable.ic_sparkles, Dp(20), "Переключить умную очередь");
        _fpBtnSmart.Click += (_, _) =>
        {
            _svc.Playback.ToggleSmartOrder();
            ShowToast(_svc.Playback.IsSmartOrderEnabled ? "✨ Умная очередь включена" : "Обычный порядок очереди");
        };

        var (btnPrev, _) = MakeFlatTransportBtn(Resource.Drawable.ic_skip_prev, Dp(24), "Предыдущий трек");
        btnPrev.Click += (_, _) =>
        {
            if (_svc.Playback.WillSkipPreviousChangeTrack())
                _artworkCarousel.AnimateTrackTransition(-1);
            _svc.Playback.SkipPrevious();
        };

        _fpBtnPlay = new FrameLayout(this)
        {
            Clickable = true,
            Focusable = true,
            ContentDescription = "Воспроизвести или поставить на паузу",
            Background = ObsidianUiFactory.WithRipple(ObsidianColors.Circle(Color.White), Color.ParseColor("#33000000")),
            Elevation = Dp(8)
        };
        _fpPlayIcon = new ImageView(this) { ImportantForAccessibility = ImportantForAccessibility.No };
        _fpPlayIcon.SetImageResource(Resource.Drawable.ic_play);
        _fpPlayIcon.SetColorFilter(ObsidianColors.BgCanvas, PorterDuff.Mode.SrcIn);
        _fpBtnPlay.AddView(_fpPlayIcon, new FrameLayout.LayoutParams(Dp(24), Dp(24), GravityFlags.Center));
        _fpBtnPlay.Click += (_, _) => _svc.Playback.TogglePlayPause();

        var (btnNext, _) = MakeFlatTransportBtn(Resource.Drawable.ic_skip_next, Dp(24), "Следующий трек");
        btnNext.Click += (_, _) =>
        {
            if (_svc.Playback.CanSkipNext())
                _artworkCarousel.AnimateTrackTransition(+1);
            _svc.Playback.SkipNext();
        };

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
        transportRow.AddView(btnPrev, new LinearLayout.LayoutParams(Dp(48), Dp(48)));
        transportRow.AddView(new Space(this), new LinearLayout.LayoutParams(0, 1, 1f));
        transportRow.AddView(_fpBtnPlay, new LinearLayout.LayoutParams(Dp(62), Dp(62)));
        transportRow.AddView(new Space(this), new LinearLayout.LayoutParams(0, 1, 1f));
        transportRow.AddView(btnNext, new LinearLayout.LayoutParams(Dp(48), Dp(48)));
        transportRow.AddView(new Space(this), new LinearLayout.LayoutParams(0, 1, 1f));
        transportRow.AddView(_fpBtnRepeat, new LinearLayout.LayoutParams(Dp(48), Dp(48)));
        _fullPlayerContent.AddView(transportRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(8) });

        // 6. Footer Utility Strip (Offline Download | ReplayGain | Video/Audio | Queue)
        var divider = new View(this);
        divider.SetBackgroundColor(Color.ParseColor("#14FFFFFF"));
        _fullPlayerContent.AddView(divider, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Math.Max(1, Dp(1))) { BottomMargin = Dp(4) });

        var footerRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        footerRow.SetGravity(GravityFlags.CenterVertical);

        _fpBtnDownload = MakePillButton("⬇ Скачать", "Скачать трек офлайн");
        _fpBtnDownload.Click += (_, _) =>
        {
            if (_svc.Playback.CurrentTrack is { } cur)
                TriggerForceSingleTrackDownload(cur);
        };

        _fpBtnRg = MakePillButton("RG ON", "Переключить ReplayGain");
        _fpBtnRg.Click += (_, _) =>
        {
            _svc.Playback.IsReplayGainEnabled = !_svc.Playback.IsReplayGainEnabled;
            ShowToast(_svc.Playback.IsReplayGainEnabled ? "ReplayGain: ВКЛ" : "ReplayGain: ВЫКЛ");
        };

        _fpBtnVideo = MakePillButton("Смотреть видео", "Открыть видеоплеер");
        _fpBtnVideo.Visibility = ViewStates.Gone;
        _fpBtnVideo.Click += (_, _) => OpenVideoPlayer();

        _fpBtnQueue = MakePillButton("Очередь", "Открыть очередь воспроизведения");
        _fpBtnQueue.Click += (_, _) => ShowQueueOverlay(true);

        footerRow.AddView(_fpBtnDownload, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(48)) { RightMargin = Dp(6) });
        footerRow.AddView(_fpBtnRg, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(48)) { RightMargin = Dp(6) });
        footerRow.AddView(_fpBtnVideo, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(48)) { RightMargin = Dp(6) });
        footerRow.AddView(new Space(this), new LinearLayout.LayoutParams(0, 1, 1f));
        footerRow.AddView(_fpBtnQueue, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(48)));
        _fullPlayerContent.AddView(footerRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        _fullPlayerSheet.AddView(_fullPlayerContent, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // 7. Interactive Queue Sub-Panel Overlay (Order + Add/Remove + Smart Queue Coefficients & Influence)
        _queueOverlay = new ObsidianQueueView(this, _svc)
        {
            Visibility = ViewStates.Gone,
            Alpha = 0f
        };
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

        // Zero per-frame drawable allocations: only toggle rounded vs flat corners at endpoints!
        bool wantSheetRounded = t < 0.992f;
        if (wantSheetRounded != _sheetCurrentlyRounded)
        {
            _sheetCurrentlyRounded = wantSheetRounded;
            _fullPlayerSheet.Background = wantSheetRounded ? _sheetBgRounded : _sheetBgFlat;
        }

        bool wantLibRounded = t > 0.02f;
        if (wantLibRounded != _libCurrentlyRounded)
        {
            _libCurrentlyRounded = wantLibRounded;
            _libraryShell.Background = wantLibRounded ? _libBgRounded : _libBgFlat;
        }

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
                _settingsView.RefreshState();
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
        RefreshPlayerControls();
        SchedulePlaybackProgressTick();
    });

    private void OnPlaybackFavoriteChanged() => RunOnUiThread(RefreshListContent);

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
        if (_isSettingsTabActive)
            _settingsView.RefreshState();
    });

    private void OnYouTubeTrackCompleted(TrackDescriptor track) => RunOnUiThread(() =>
    {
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
            ShowToast($"▶ Продолжено в фоне: {track.Title}");
        }
        else if (started)
        {
            ShowToast($"▶ Запущено после загрузки: {track.Title}");
        }
    });

    private void RefreshYouTubeDownloadQueueUi()
    {
        if (_svc.Playback.ActiveSection != MediaSection.YouTube || _isSettingsTabActive)
        {
            _ytDownloadQueueCard.Visibility = ViewStates.Gone;
            return;
        }

        var jobs = _svc.YouTubeDownloads.GetQueueSnapshot();
        if (jobs.Count == 0)
        {
            _ytDownloadQueueCard.Visibility = ViewStates.Gone;
            return;
        }

        _ytDownloadQueueCard.Visibility = ViewStates.Visible;
        _ytDownloadQueueCard.RemoveAllViews();

        var hdr = new TextView(this)
        {
            Text = $"⬇ ОЧЕРЕДЬ ЗАГРУЗКИ YOUTUBE ({jobs.Count})",
            TextSize = 10.5f,
            Typeface = Typeface.DefaultBold
        };
        hdr.SetTextColor(ObsidianColors.AccentYouTube);
        _ytDownloadQueueCard.AddView(hdr, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = Dp(6)
        });

        foreach (var job in jobs)
        {
            var itemCol = new LinearLayout(this) { Orientation = Orientation.Vertical };
            itemCol.SetPadding(Dp(8), Dp(6), Dp(8), Dp(6));
            itemCol.Background = ObsidianColors.RoundedRect(
                Color.ParseColor("#12FFFFFF"),
                Dp(10),
                ObsidianColors.BorderSubtle,
                Math.Max(1, Dp(1)));

            var topRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            topRow.SetGravity(GravityFlags.CenterVertical);

            string qBadge = job.Quality switch
            {
                YouTubeDownloadQuality.AudioOnlyOpus => "Opus",
                YouTubeDownloadQuality.Video720p => "720p",
                _ => "1080p"
            };
            string pctText = job.Percent.HasValue ? $" · {job.Percent.Value}%" : string.Empty;
            var titleTv = new TextView(this)
            {
                Text = $"{(job.IsActive ? "⬇ " : "⏳ ")}{job.VideoId} [{qBadge}]{pctText}",
                TextSize = 12f,
                Typeface = Typeface.DefaultBold
            };
            titleTv.SetSingleLine(true);
            titleTv.SetTextColor(ObsidianColors.TextPrimary);

            var cancelBtn = new TextView(this)
            {
                Text = "✕",
                TextSize = 12f,
                Typeface = Typeface.DefaultBold,
                Gravity = GravityFlags.Center,
                Clickable = true,
                Focusable = true,
                ContentDescription = "Отменить загрузку",
                Background = ObsidianUiFactory.WithRipple(null)
            };
            cancelBtn.SetMinimumWidth(Dp(48));
            cancelBtn.SetMinimumHeight(Dp(48));
            cancelBtn.SetTextColor(ObsidianColors.TextMuted);
            int jobId = job.JobId;
            cancelBtn.Click += (_, _) =>
            {
                _svc.YouTubeDownloads.CancelJob(jobId);
                ShowToast("Загрузка отменена");
                RefreshYouTubeDownloadQueueUi();
            };

            topRow.AddView(titleTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = Dp(6) });
            topRow.AddView(cancelBtn, new LinearLayout.LayoutParams(Dp(48), Dp(48)));

            var statusTv = new TextView(this)
            {
                Text = job.StatusText,
                TextSize = 10.5f
            };
            statusTv.SetSingleLine(true);
            statusTv.SetTextColor(ObsidianColors.TextMuted);

            var progressBar = new ProgressBar(this, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal)
            {
                Max = 100,
                Indeterminate = !job.Percent.HasValue && job.IsActive,
                Progress = job.Percent ?? 0
            };
            progressBar.ProgressTintList = global::Android.Content.Res.ColorStateList.ValueOf(ObsidianColors.AccentYouTube);
            progressBar.IndeterminateTintList = global::Android.Content.Res.ColorStateList.ValueOf(ObsidianColors.AccentYouTube);

            itemCol.AddView(topRow);
            itemCol.AddView(statusTv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(2) });
            itemCol.AddView(progressBar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(6)) { TopMargin = Dp(4) });

            _ytDownloadQueueCard.AddView(itemCol, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                BottomMargin = Dp(5)
            });
        }
    }

    private void BindCurrentAndNeighborArtwork(TrackDescriptor? current)
    {
        var fallbackColor = ObsidianColors.ForSection(_svc.Playback.ActiveSection);
        _ambientGlow.SetGlowColor(fallbackColor);

        _svc.CoverArt.BindToImageView(_miniCoverImage, current, Dp(56));
        _svc.CoverArt.BindToImageView(_artworkCarousel.CurrentCoverImage, current, Dp(340), dominant =>
        {
            _ambientGlow.SetGlowColor(dominant);
        });

        var (prev, next) = _svc.Playback.GetAdjacentQueueTracks();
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
        }
    }

    private static int SectionToNavTab(MediaSection sec) => sec switch
    {
        MediaSection.YouTube => ObsidianBottomNavBar.TabYouTube,
        _ => ObsidianBottomNavBar.TabNavidrome
    };

    private void ApplySettingsVisibility()
    {
        if (_isSettingsTabActive)
        {
            Color settingsAccent = Color.ParseColor("#CBD5E1");
            _hdrKickerDot.Background = ObsidianColors.Circle(settingsAccent);
            _hdrKicker.SetTextColor(settingsAccent);
            _hdrKicker.Text = "ОБЩИЕ ПАРАМЕТРЫ · ДИАГНОСТИКА";
            _hdrTitle.Text = "Настройки";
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
            _hdrKicker.SetTextColor(accent);
            _hdrKicker.Text = sec switch
            {
                MediaSection.Navidrome => "DIRECT PLAY · OPENSUBSONIC",
                MediaSection.YouTube => $"ФОНОВЫЙ МОДУЛЬ · ЛИМИТ {_svc.YouTube.GetQuotaLimitGb()} ГБ",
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
            ? new[] { "Скачанное", "♥ Избранное", "Плейлисты", "Браузер" }
            : new[] { "Треки", "♥ Избранное", "Плейлисты" };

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
        _miniPlayBtn.Background = ObsidianUiFactory.WithRipple(ObsidianColors.Circle(accent));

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

    private List<TrackDescriptor> QueryTracks(MediaSection sec, bool favoritesOnly)
        => _svc.Database.GetTracks(sec, favoritesOnly: favoritesOnly, searchQuery: _searchFilter);

    private void RefreshListContent()
    {
        var sec = _svc.Playback.ActiveSection;
        Color accent = ObsidianColors.ForSection(sec);
        string? activeId = _svc.Playback.CurrentTrack?.Id;
        bool isPlaying = _svc.Playback.GetLiveProgress().IsPlaying;

        var rawAll = _svc.Database.GetTracks(sec, favoritesOnly: false, searchQuery: _searchFilter);
        var rawFav = _svc.Database.GetTracks(sec, favoritesOnly: true, searchQuery: _searchFilter);
        var ytProgress = sec == MediaSection.YouTube ? _svc.Database.GetAllYouTubeProgressMap() : null;

        _page0Adapter.BindTracks(rawAll, activeId, isPlaying, sec, accent, ytProgress);
        _page1Adapter.BindTracks(rawFav, activeId, isPlaying, sec, accent, ytProgress);

        if (_openedPlaylist is not null)
        {
            var detail = _svc.Database.GetPlaylistDetail(_openedPlaylist.Id);
            var plTracks = detail?.Tracks.ToList() ?? new List<TrackDescriptor>();
            _btnPlaylistBack.Visibility = ViewStates.Visible;
            _playlistToolbarTitle.Text = _openedPlaylist.Name;
            _playlistToolbarSub.Text = $"{plTracks.Count} треков · {FormatDuration(_openedPlaylist.TotalDuration)}";
            _btnPlaylistAction.Text = sec == MediaSection.Navidrome ? "⬇ Офлайн" : "✨ Волна";
            StyleFilterChip(_btnPlaylistAction, true, accent);
            _page2Adapter.BindTracks(plTracks, activeId, isPlaying, sec, accent, ytProgress);
        }
        else
        {
            var playlists = _svc.Database.GetPlaylists(sec);
            _btnPlaylistBack.Visibility = ViewStates.Gone;
            _playlistToolbarTitle.Text = "Плейлисты";
            _playlistToolbarSub.Text = $"Изолированы в разделе {GetSectionDisplayName(sec)}";
            _btnPlaylistAction.Text = "+ Плейлист";
            StyleFilterChip(_btnPlaylistAction, true, accent);
            _page2Adapter.BindPlaylists(playlists, accent);
        }
    }

    private void RefreshPlayerControls()
    {
        var cur = _svc.Playback.CurrentTrack;
        (long posMs, long durMs, bool isPlaying) = _svc.Playback.GetLiveProgress();
        var sec = _svc.Playback.ActiveSection;
        Color accent = ObsidianColors.ForSection(sec);

        _fpBtnQueue.Text = $"Очередь ({_svc.Playback.ActiveQueue.Count})";
        if (_queueOverlay.Visibility == ViewStates.Visible)
            _queueOverlay.RefreshQueue();

        UpdatePlaybackProgress(posMs, durMs);
        _waveformView.SetProgressState(posMs, durMs, isPlaying);

        if (cur is null)
        {
            _miniTitle.Text = $"{GetSectionDisplayName(sec)}: очередь пуста";
            _miniSubtitle.Text = "Тапни трек или запусти Умную волну";
            _miniPlayIcon.SetImageResource(Resource.Drawable.ic_play);
            _fpTitle.Text = "Очередь пуста";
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
            ? "⬇ Качается..."
            : (cur.IsDownloadedLocally ? "✓ Офлайн" : "Direct Stream");

        _miniTitle.Text = cur.Title;
        _miniSubtitle.Text = $"{cur.Artist} · {dlText} · ▶ {cur.PlayCount}";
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
        _fpBtnSmart.Background = smart
            ? ObsidianColors.Circle(ObsidianColors.WithAlpha(accent, 42))
            : null;

        bool rep = _svc.Playback.RepeatMode != RepeatMode.Off;
        _fpRepeatIcon.SetColorFilter(rep ? accent : ObsidianColors.TextMuted, PorterDuff.Mode.SrcIn);
        _fpBtnRepeat.Background = rep
            ? ObsidianColors.Circle(ObsidianColors.WithAlpha(accent, 42))
            : null;

        _fpBtnSpeed.Text = $"{_svc.Playback.PlaybackSpeed:0.##}x";

        _fpBtnDownload.Visibility = sec == MediaSection.Navidrome ? ViewStates.Visible : ViewStates.Gone;
        _fpBtnDownload.Enabled = !isDownloading;
        _fpBtnDownload.Text = isDownloading ? "⬇ Качается..." : cur.IsDownloadedLocally ? "✓ В памяти" : "⬇ Скачать";
        StylePillButton(_fpBtnDownload, cur.IsDownloadedLocally, accent);

        _fpBtnRg.Text = _svc.Playback.IsReplayGainEnabled ? "RG ON" : "RG OFF";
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
            cur.IsDownloadedLocally ? ObsidianColors.OfflineGreenBg : Color.ParseColor("#14FFFFFF"));
        AddTelemetryPill($"▶ {cur.PlayCount}", ObsidianColors.TextMuted, Color.ParseColor("#14FFFFFF"));
        if (cur.ReplayGainTrackDb.HasValue && _svc.Playback.IsReplayGainEnabled)
            AddTelemetryPill($"RG {cur.ReplayGainTrackDb.Value:+0.0;-0.0} dB", ObsidianColors.TextMuted, Color.ParseColor("#14FFFFFF"));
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
        int trackW = Math.Max(0, _miniPlayerCard.Width - Dp(20));
        float frac = durMs > 0 ? Math.Clamp((float)posMs / durMs, 0f, 1f) : 0f;
        if (_miniProgressFill.LayoutParameters is FrameLayout.LayoutParams lp)
        {
            int targetW = (int)MathF.Round(trackW * frac);
            if (lp.Width != targetW)
            {
                lp.Width = targetW;
                _miniProgressFill.LayoutParameters = lp;
            }
        }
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
        _searchDrawer.Visibility = open ? ViewStates.Visible : ViewStates.Gone;
        Color accent = ObsidianColors.ForSection(_svc.Playback.ActiveSection);
        _btnSearch.Background = ObsidianColors.Circle(
            open ? ObsidianColors.WithAlpha(accent, 50) : Color.ParseColor("#0EFFFFFF"),
            open ? ObsidianColors.WithAlpha(accent, 110) : ObsidianColors.BorderSubtle,
            Math.Max(1, Dp(1)));
        _icSearch.SetColorFilter(open ? accent : ObsidianColors.TextPrimary, PorterDuff.Mode.SrcIn);

        if (open)
        {
            _searchBox.RequestFocus();
        }
        else
        {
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
            ExonLog.Error("Sync", $"Ошибка обновления раздела: {ex.Message}", ex);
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
                ExonLog.Error("Navidrome", $"Ошибка синхронизации: {ex.Message}", ex);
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
                ExonLog.Error("YouTube", $"Ошибка обновления yt-dlp: {ex.Message}", ex);
                RunOnUiThread(() => ShowToast($"Ошибка yt-dlp: {ex.Message}"));
            }
        });
    }

    private void OnTrackRowClicked(IReadOnlyList<TrackDescriptor> displayedTracks, int index)
    {
        bool useSmart = _svc.Playback.ActiveSection == MediaSection.Navidrome && _svc.Playback.IsSmartOrderEnabled;
        _svc.Playback.PlayFromList(_svc.Playback.ActiveSection, displayedTracks, index, enableSmartOrder: useSmart);

        var cur = displayedTracks[index];
        BindCurrentAndNeighborArtwork(cur);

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

        var pool = QueryTracks(sec, favoritesOnly: _currentSubTab == SubTab.Favorites);
        if (pool.Count == 0)
        {
            ShowToast("В списке пока нет треков");
            return;
        }

        int startIdx = Random.Shared.Next(pool.Count);
        _svc.Playback.PlayFromList(sec, pool, startIdx, enableSmartOrder: true);
        ShowToast("✨ Запущена Умная волна");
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
                _svc.Playback.PlayFromList(sec, detail.Tracks, Random.Shared.Next(detail.Tracks.Count), enableSmartOrder: true);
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
            ShowToast($"⬇ Скачивание: {track.Title}");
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

    private void OnForceDownloadNavidromeListClicked()
    {
        var tracks = _svc.Database.GetTracks(MediaSection.Navidrome);
        if (tracks.Count == 0)
        {
            ShowToast("Список треков Navidrome пуст — сначала синхронизируй сервер");
            return;
        }

        int missing = tracks.Count(t => !System.IO.File.Exists(t.LocalFilePath));
        string[] choices = missing > 0
            ? new[]
            {
                $"⬇ Докачать не скачанные ({missing} шт.)",
                $"⟳ Принудительно перекачать все ({tracks.Count} шт.)"
            }
            : new[]
            {
                $"⟳ Принудительно перекачать все ({tracks.Count} шт.)"
            };

        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle("Офлайн-загрузка Navidrome")!
            .SetItems(choices, (_, e) =>
            {
                bool forceAll = missing == 0 || e.Which == 1;
                _ = Task.Run(async () =>
                {
                    await _svc.Navidrome.DownloadTrackBatchOfflineAsync(tracks, forceRedownload: forceAll);
                    RunOnUiThread(() =>
                    {
                        RefreshAllUi(false);
                        _settingsView.RefreshState();
                    });
                });
            })!
            .SetNegativeButton("Отмена", (_, _) => { })!
            .Show();
    }

    private void ShowAddTrackToQueueDialog()
    {
        var sec = _svc.Playback.ActiveSection;
        var allTracks = _svc.Database.GetTracks(sec);
        if (allTracks.Count == 0)
        {
            ShowToast("Нет треков для добавления в очередь");
            return;
        }

        var container = new LinearLayout(this) { Orientation = Orientation.Vertical };
        container.SetPadding(Dp(16), Dp(8), Dp(16), Dp(4));

        var filterBox = new EditText(this) { Hint = "Поиск трека..." };
        filterBox.SetSingleLine(true);

        var listView = new ListView(this);
        var displayed = new List<TrackDescriptor>(allTracks);
        var adapter = new ArrayAdapter<string>(
            this,
            global::Android.Resource.Layout.SimpleListItem1,
            displayed.Select(t => $"{t.Title} — {t.Artist}").ToList());
        listView.Adapter = adapter;

        filterBox.TextChanged += (_, e) =>
        {
            string q = (e.Text?.ToString() ?? string.Empty).Trim();
            displayed.Clear();
            foreach (var t in allTracks)
            {
                if (string.IsNullOrEmpty(q) ||
                    t.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    t.Artist.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    displayed.Add(t);
                }
            }
            adapter.Clear();
            foreach (var t in displayed)
                adapter.Add($"{t.Title} — {t.Artist}");
            adapter.NotifyDataSetChanged();
        };

        container.AddView(filterBox, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        container.AddView(listView, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(320)));

        var dlg = new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle("Добавить трек в очередь")!
            .SetView(container)!
            .SetNegativeButton("Закрыть", (_, _) => { })!
            .Create()!;

        listView.ItemClick += (_, e) =>
        {
            if (e.Position < 0 || e.Position >= displayed.Count) return;
            var picked = displayed[e.Position];
            dlg.Dismiss();

            new AndroidX.AppCompat.App.AlertDialog.Builder(this)
                .SetTitle(picked.Title)!
                .SetItems(new[] { "➕ Поставить следующим", "➕ В конец очереди" }, (_, choice) =>
                {
                    bool playNext = choice.Which == 0;
                    _svc.Playback.AddToQueue(picked, playNext);
                    _queueOverlay.RefreshQueue();
                    ShowToast(playNext ? $"Следующим: {picked.Title}" : $"В конец очереди: {picked.Title}");
                })!
                .Show();
        };

        dlg.Show();
    }

    private void ShowNavidromeServerDialog()
    {
        var layout = new LinearLayout(this) { Orientation = Orientation.Vertical };
        layout.SetPadding(Dp(20), Dp(12), Dp(20), Dp(8));

        var urlBox = new EditText(this) { Hint = "https://music.funandchecks.ru", Text = _svc.Database.GetSetting("nav_url") ?? string.Empty };
        var userBox = new EditText(this) { Hint = "Логин Navidrome", Text = _svc.Database.GetSetting("nav_user") ?? string.Empty };
        var passBox = new EditText(this)
        {
            Hint = "Пароль Navidrome",
            Text = _svc.Database.GetSetting("nav_pass") ?? string.Empty,
            InputType = global::Android.Text.InputTypes.ClassText | global::Android.Text.InputTypes.TextVariationPassword
        };
        var compBox = new EditText(this) { Hint = "URL Companion (пусто = /exon)", Text = _svc.Database.GetSetting("companion_url") ?? string.Empty };

        layout.AddView(urlBox);
        layout.AddView(userBox);
        layout.AddView(passBox);
        layout.AddView(compBox);

        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle("Navidrome + Companion")!
            .SetView(layout)!
            .SetPositiveButton("Сохранить и синк", (_, _) =>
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
                        ExonLog.Error("Navidrome", $"Ошибка сети/авторизации: {ex.Message}", ex);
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
            .SetNegativeButton("Отмена", (_, _) => { })!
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
            ExonLog.Info("Permissions", $"Запрос системных разрешений: {string.Join(", ", missing)}");
            RequestPermissions(missing.ToArray(), 2002);
        }
    }

    private void RequestAllRuntimePermissions()
    {
        var missing = new List<string>();
        if (!OperatingSystem.IsAndroidVersionAtLeast(30) &&
            CheckSelfPermission(Manifest.Permission.WriteExternalStorage) != Permission.Granted)
            missing.Add(Manifest.Permission.WriteExternalStorage);

        if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
            CheckSelfPermission(Manifest.Permission.PostNotifications) != Permission.Granted)
            missing.Add(Manifest.Permission.PostNotifications);

        if (missing.Count > 0)
        {
            ExonLog.Info("Permissions", $"Ручной запрос разрешений: {string.Join(", ", missing)}");
            RequestPermissions(missing.ToArray(), 2002);
        }
        else
        {
            ShowToast("Все необходимые разрешения уже выданы ✓");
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
            ExonLog.Error("Permissions", $"Не удалось открыть настройки приложения: {ex.Message}", ex);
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
        var input = new EditText(this) { Hint = "https://youtu.be/..." };
        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle("Скачать с YouTube")!
            .SetView(input)!
            .SetPositiveButton("Видео до 1080p", (_, _) => EnqueueYouTubeDownload(input.Text ?? "", YouTubeDownloadQuality.Video1080p))!
            .SetNeutralButton("Только аудио", (_, _) => EnqueueYouTubeDownload(input.Text ?? "", YouTubeDownloadQuality.AudioOnlyOpus))!
            .SetNegativeButton("До 720p", (_, _) => EnqueueYouTubeDownload(input.Text ?? "", YouTubeDownloadQuality.Video720p))!
            .Show();
    }

    private void ShowYouTubeQuotaPickerDialog()
    {
        int[] quotas = { 2, 5, 10, 20, 50 };
        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle("Лимит хранилища YouTube")!
            .SetItems(quotas.Select(q => $"{q} ГБ").ToArray(), (_, e) =>
            {
                _svc.YouTube.SetQuotaLimitGb(quotas[e.Which]);
                RefreshAllUi(false);
                _settingsView.RefreshState();
            })!
            .Show();
    }

    private void EnqueueYouTubeDownload(string url, YouTubeDownloadQuality quality)
    {
        try
        {
            bool queued = _svc.YouTubeDownloads.Enqueue(url, quality);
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
        var input = new EditText(this) { Hint = "Название нового плейлиста" };
        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle($"Новый плейлист ({GetSectionDisplayName(section)})")!
            .SetView(input)!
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
            .SetNegativeButton("Отмена", (_, _) => { })!
            .Show();
    }

    private void ShowTrackContextMenu(TrackDescriptor track)
    {
        var actions = new List<(string Label, Action Run)>
        {
            ("➕ Поставить следующим в очередь", () =>
            {
                _svc.Playback.AddToQueue(track, playNext: true);
                ShowToast($"Следующим: {track.Title}");
            }),
            ("➕ Добавить в конец очереди", () =>
            {
                _svc.Playback.AddToQueue(track, playNext: false);
                ShowToast($"В конец очереди: {track.Title}");
            }),
            (track.IsFavorite ? "Убрать из Понравившихся" : "♥ В Понравившиеся",
                () => _ = _svc.Playback.ToggleFavoriteForTrackAsync(track)),
            ("Добавить в плейлист...", () => ShowAddToPlaylistPicker(track))
        };

        if (track.Section == MediaSection.Navidrome)
        {
            if (!track.IsDownloadedLocally)
                actions.Add(("⬇ Скачать офлайн (FLAC/Direct)", () => TriggerForceSingleTrackDownload(track)));
            else
                actions.Add(("⟳ Перекачать файл", () => TriggerForceSingleTrackDownload(track)));

            actions.Add(("🗑 Удалить трек (локально и в Navidrome)", () => ConfirmDeleteNavidromeTrack(track)));
        }

        if (track.Section == MediaSection.YouTube)
        {
            if (track.HasLocalVideo)
            {
                actions.Add(("Оставить только звук (удалить видео)", () =>
                {
                    _svc.YouTube.StripVideoKeepAudioOnly(track.Id);
                    RefreshAllUi(false);
                }));
            }
            actions.Add(("🗑 Удалить с устройства", () => ConfirmDeleteYouTubeTrack(track)));
        }

        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle(track.Title)!
            .SetItems(actions.Select(a => a.Label).ToArray(), (_, e) => actions[e.Which].Run())!
            .Show();
    }

    private void ConfirmDeleteNavidromeTrack(TrackDescriptor track)
    {
        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle("Удалить трек навсегда?")!
            .SetMessage($"«{track.Title}» будет удалён одновременно с телефона и с сервера Navidrome.")!
            .SetPositiveButton("Удалить", (_, _) =>
            {
                ShowToast($"Удаление: {track.Title}...");
                _ = Task.Run(async () =>
                {
                    _svc.Playback.RemoveTrackByIdFromQueue(track.Id);
                    string msg = await _svc.Navidrome.DeleteTrackLocallyAndOnServerAsync(track);
                    RunOnUiThread(() =>
                    {
                        ShowToast(msg);
                        RefreshAllUi(false);
                        _settingsView.RefreshState();
                    });
                });
            })!
            .SetNegativeButton("Отмена", (_, _) => { })!
            .Show();
    }

    private void ConfirmDeleteYouTubeTrack(TrackDescriptor track)
    {
        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle("Удалить ролик?")!
            .SetMessage($"Удалить «{track.Title}» с устройства?")!
            .SetPositiveButton("Удалить", (_, _) =>
            {
                _svc.Playback.RemoveTrackByIdFromQueue(track.Id);
                _svc.YouTube.DeleteYouTubeItem(track.Id);
                ShowToast($"Удалено: {track.Title}");
                RefreshAllUi(false);
                _settingsView.RefreshState();
            })!
            .SetNegativeButton("Отмена", (_, _) => { })!
            .Show();
    }

    private void ShowAddToPlaylistPicker(TrackDescriptor track)
    {
        var playlists = _svc.Database.GetPlaylists(track.Section);
        if (playlists.Count == 0)
        {
            ShowToast("Сначала создай плейлист во вкладке «Плейлисты»");
            return;
        }

        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle("Добавить в плейлист")!
            .SetItems(playlists.Select(p => p.Name).ToArray(), (_, e) =>
            {
                var chosen = playlists[e.Which];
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
            })!
            .Show();
    }

    private void ShowPlaylistContextMenu(PlaylistSummary playlist)
    {
        var actions = new List<(string Label, Action Run)>();
        if (playlist.Section == MediaSection.Navidrome)
        {
            actions.Add(("⬇ Скачать весь плейлист офлайн", () =>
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

        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle(playlist.Name)!
            .SetItems(actions.Select(a => a.Label).ToArray(), (_, e) => actions[e.Which].Run())!
            .Show();
    }

    private void ShowPlaybackSpeedDialog()
    {
        float[] speeds = { 0.5f, 0.75f, 1.0f, 1.25f, 1.5f, 1.75f, 2.0f, 2.5f };
        string[] labels = speeds.Select(s => MathF.Abs(s - 1f) < 0.01f ? "1.0x (Обычная · DSP Offload)" : $"{s:0.##}x").ToArray();

        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle("Скорость воспроизведения")!
            .SetItems(labels, (_, e) => _svc.Playback.SetPlaybackSpeed(speeds[e.Which]))!
            .Show();
    }

    private void ShowToast(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        Color accent = ObsidianColors.ForSection(_svc.Playback.ActiveSection);
        _toastPill.Text = message;
        _toastPill.Background = ObsidianColors.RoundedRect(
            Color.ParseColor("#F0131B28"),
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
                elevated ? Color.ParseColor("#14FFFFFF") : ObsidianColors.BgChip,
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
            active ? ObsidianColors.WithAlpha(accent, 52) : Color.ParseColor("#12FFFFFF"),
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
            Color.ParseColor("#EE0F1621"),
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
        tv.Background = ObsidianColors.RoundedRect(Color.ParseColor("#D806090E"), Dp(12));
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
        MediaSection.LocalStorage => "Локальные",
        MediaSection.YouTube => "YouTube",
        _ => sec.ToString()
    };

    private float Density => ObsidianUiFactory.GetDensity(this);
    private int Dp(float value) => ObsidianUiFactory.Dp(this, value);

    private static string FormatDuration(TimeSpan ts)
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

    // ── Obsidian Track & Playlist RecyclerView Adapter ───────────────────────
    private sealed class TrackListAdapter : RecyclerView.Adapter
    {
        private const int ViewTypeHero = 0;
        private const int ViewTypeTrack = 1;
        private const int ViewTypePlaylist = 2;

        private readonly Context _ctx;
        private readonly ExonServiceContainer _svc;
        private readonly bool _includeHeroCard;
        private readonly Action _onHeroClicked;
        private readonly Action<IReadOnlyList<TrackDescriptor>, int> _onTrackClicked;
        private readonly Action<TrackDescriptor> _onTrackFavClicked;
        private readonly Action<TrackDescriptor> _onTrackLongClicked;
        private readonly Action<PlaylistSummary> _onPlaylistClicked;
        private readonly Action<PlaylistSummary> _onPlaylistLongClicked;

        private List<TrackDescriptor> _tracks = new();
        private List<PlaylistSummary> _playlists = new();
        private Dictionary<string, (long LastPositionMs, long DurationMs, bool IsFullyWatched)>? _ytProgress;
        private bool _showingPlaylists;
        private string? _activeTrackId;
        private bool _isPlaying;
        private MediaSection _section = MediaSection.Navidrome;
        private Color _accent = ObsidianColors.AccentNavidrome;

        public TrackListAdapter(
            Context ctx,
            ExonServiceContainer svc,
            bool includeHeroCard,
            Action onHeroClicked,
            Action<IReadOnlyList<TrackDescriptor>, int> onTrackClicked,
            Action<TrackDescriptor> onTrackFavClicked,
            Action<TrackDescriptor> onTrackLongClicked,
            Action<PlaylistSummary> onPlaylistClicked,
            Action<PlaylistSummary> onPlaylistLongClicked)
        {
            _ctx = ctx;
            _svc = svc;
            _includeHeroCard = includeHeroCard;
            _onHeroClicked = onHeroClicked;
            _onTrackClicked = onTrackClicked;
            _onTrackFavClicked = onTrackFavClicked;
            _onTrackLongClicked = onTrackLongClicked;
            _onPlaylistClicked = onPlaylistClicked;
            _onPlaylistLongClicked = onPlaylistLongClicked;
        }

        private int HeroOffset => (!_showingPlaylists && _includeHeroCard) ? 1 : 0;

        public override int ItemCount => _showingPlaylists
            ? _playlists.Count
            : _tracks.Count + HeroOffset;

        public override int GetItemViewType(int position)
        {
            if (_showingPlaylists) return ViewTypePlaylist;
            if (HeroOffset == 1 && position == 0) return ViewTypeHero;
            return ViewTypeTrack;
        }

        public void BindTracks(
            List<TrackDescriptor> tracks,
            string? activeTrackId,
            bool isPlaying,
            MediaSection section,
            Color accent,
            Dictionary<string, (long LastPositionMs, long DurationMs, bool IsFullyWatched)>? ytProgress = null)
        {
            _showingPlaylists = false;
            _tracks = tracks;
            _activeTrackId = activeTrackId;
            _isPlaying = isPlaying;
            _section = section;
            _accent = accent;
            _ytProgress = ytProgress;
            NotifyDataSetChanged();
        }

        public void BindPlaylists(List<PlaylistSummary> playlists, Color accent)
        {
            _showingPlaylists = true;
            _playlists = playlists;
            _accent = accent;
            NotifyDataSetChanged();
        }

        public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
        {
            float d = _ctx.Resources?.DisplayMetrics?.Density ?? 2.75f;
            int D(float v) => (int)MathF.Round(v * d);

            if (viewType == ViewTypeHero)
            {
                var card = new LinearLayout(_ctx) { Orientation = Orientation.Horizontal, Clickable = true };
                card.SetGravity(GravityFlags.CenterVertical);
                card.SetPadding(D(14), D(13), D(14), D(13));
                card.LayoutParameters = new RecyclerView.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                {
                    LeftMargin = D(14),
                    RightMargin = D(14),
                    TopMargin = D(2),
                    BottomMargin = D(8)
                };

                var col = new LinearLayout(_ctx) { Orientation = Orientation.Vertical };
                var title = new TextView(_ctx) { TextSize = 14f, Typeface = Typeface.DefaultBold };
                title.SetTextColor(ObsidianColors.TextPrimary);
                var sub = new TextView(_ctx) { TextSize = 11.5f };
                sub.SetTextColor(ObsidianColors.TextMuted);
                col.AddView(title);
                col.AddView(sub);

                var btn = new FrameLayout(_ctx);
                var ic = new ImageView(_ctx);
                ic.SetScaleType(ImageView.ScaleType.FitCenter);
                btn.AddView(ic, new FrameLayout.LayoutParams(D(18), D(18), GravityFlags.Center));

                card.AddView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = D(10) });
                card.AddView(btn, new LinearLayout.LayoutParams(D(38), D(38)));
                card.Click += (_, _) => _onHeroClicked();

                return new HeroHolder(card, title, sub, btn, ic);
            }

            var row = new LinearLayout(_ctx) { Orientation = Orientation.Horizontal };
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetPadding(D(10), D(8), D(8), D(8));
            row.LayoutParameters = new RecyclerView.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                LeftMargin = D(10),
                RightMargin = D(10),
                BottomMargin = D(2)
            };

            var coverHost = new FrameLayout(_ctx) { ClipToOutline = true };
            var cover = new ImageView(_ctx);
            cover.SetScaleType(ImageView.ScaleType.CenterCrop);
            var fallbackIc = new ImageView(_ctx);
            fallbackIc.SetScaleType(ImageView.ScaleType.FitCenter);
            coverHost.AddView(fallbackIc, new FrameLayout.LayoutParams(D(18), D(18), GravityFlags.Center));
            coverHost.AddView(cover, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

            var textCol = new LinearLayout(_ctx) { Orientation = Orientation.Vertical };
            var titleRow = new LinearLayout(_ctx) { Orientation = Orientation.Horizontal };
            titleRow.SetGravity(GravityFlags.CenterVertical);

            var eq = new EqualizerBarsView(_ctx) { Visibility = ViewStates.Gone };
            var titleTv = new TextView(_ctx) { TextSize = 14f, Typeface = Typeface.DefaultBold };
            titleTv.SetSingleLine(true);

            titleRow.AddView(eq, new LinearLayout.LayoutParams(D(13), D(12)) { RightMargin = D(6) });
            titleRow.AddView(titleTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

            var subTv = new TextView(_ctx) { TextSize = 11.2f };
            subTv.SetSingleLine(true);
            subTv.SetTextColor(ObsidianColors.TextMuted);

            textCol.AddView(titleRow);
            textCol.AddView(subTv);

            var badge = new TextView(_ctx) { TextSize = 10f, Typeface = Typeface.DefaultBold, Gravity = GravityFlags.Center };
            badge.SetPadding(D(7), D(4), D(7), D(4));

            var favHost = new FrameLayout(_ctx) { Clickable = true };
            var favIv = new ImageView(_ctx);
            favIv.SetScaleType(ImageView.ScaleType.FitCenter);
            favHost.AddView(favIv, new FrameLayout.LayoutParams(D(17), D(17), GravityFlags.Center));

            row.AddView(coverHost, new LinearLayout.LayoutParams(D(46), D(46)) { RightMargin = D(11) });
            row.AddView(textCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = D(6) });
            row.AddView(badge, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = D(4) });
            row.AddView(favHost, new LinearLayout.LayoutParams(D(32), D(32)));

            return new RowHolder(row, coverHost, cover, fallbackIc, eq, titleTv, subTv, badge, favHost, favIv);
        }

        public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
        {
            float d = _ctx.Resources?.DisplayMetrics?.Density ?? 2.75f;
            int D(float v) => (int)MathF.Round(v * d);

            if (holder is HeroHolder hh)
            {
                var bg = new GradientDrawable(
                    GradientDrawable.Orientation.TlBr,
                    new[]
                    {
                        ObsidianColors.WithAlpha(_accent, 58).ToArgb(),
                        Color.ParseColor("#0D131E").ToArgb()
                    });
                bg.SetCornerRadius(D(16));
                bg.SetStroke(Math.Max(1, D(1)), ObsidianColors.WithAlpha(_accent, 88));
                hh.Card.Background = bg;

                hh.Title.Text = _section switch
                {
                    MediaSection.Navidrome => "Умная волна · 128D",
                    MediaSection.LocalStorage => "Волна по локальным папкам",
                    MediaSection.YouTube => "Встроенный браузер YouTube",
                    _ => "Умная волна"
                };
                hh.Sub.Text = _section switch
                {
                    MediaSection.Navidrome => "SIMD-подбор по звуку, BPM и твоим лайкам",
                    MediaSection.LocalStorage => "Локальная вейвформа и ReplayGain без сети",
                    MediaSection.YouTube => "Открой ролик и скачай 1080p или только звук",
                    _ => string.Empty
                };

                hh.Btn.Background = ObsidianColors.Circle(_accent);
                hh.Icon.SetImageResource(_section == MediaSection.YouTube ? Resource.Drawable.ic_globe : Resource.Drawable.ic_sparkles);
                hh.Icon.SetColorFilter(ObsidianColors.BgCanvas, PorterDuff.Mode.SrcIn);
                return;
            }

            var h = (RowHolder)holder;

            if (_showingPlaylists)
            {
                var pl = _playlists[position];
                h.Root.Background = ObsidianColors.RoundedRect(ObsidianColors.BgCanvas, D(13));
                h.CoverHost.Background = ObsidianColors.RoundedRect(ObsidianColors.WithAlpha(_accent, 42), D(10));
                h.Cover.SetImageBitmap(null);
                h.FallbackIcon.Visibility = ViewStates.Visible;
                h.FallbackIcon.SetImageResource(Resource.Drawable.ic_playlist);
                h.FallbackIcon.SetColorFilter(_accent, PorterDuff.Mode.SrcIn);

                h.Eq.Visibility = ViewStates.Gone;
                h.FavHost.Visibility = ViewStates.Gone;
                h.Title.Text = pl.Name;
                h.Title.SetTextColor(ObsidianColors.TextPrimary);
                h.Subtitle.Text = $"{pl.TrackCount} треков · {FormatDuration(pl.TotalDuration)}";

                h.Badge.Text = "Открыть →";
                h.Badge.SetTextColor(ObsidianColors.TextMuted);
                h.Badge.Background = ObsidianColors.RoundedRect(Color.ParseColor("#12FFFFFF"), D(7));

                h.Root.Click -= h.RowClickHandler;
                h.RowClickHandler = (_, _) => _onPlaylistClicked(pl);
                h.Root.Click += h.RowClickHandler;

                h.Root.LongClick -= h.RowLongClickHandler;
                h.RowLongClickHandler = (_, e) => { _onPlaylistLongClicked(pl); e.Handled = true; };
                h.Root.LongClick += h.RowLongClickHandler;
                return;
            }

            int trackIdx = position - HeroOffset;
            var tr = _tracks[trackIdx];
            bool isCurrent = tr.Id == _activeTrackId;
            bool isDownloading = _svc.Navidrome.IsTrackDownloading(tr.Id);

            h.Root.Background = ObsidianColors.RoundedRect(
                isCurrent ? ObsidianColors.WithAlpha(_accent, 28) : ObsidianColors.BgCanvas,
                D(13));

            h.CoverHost.Background = ObsidianColors.RoundedRect(ObsidianColors.BgElevated, D(10));
            h.FallbackIcon.Visibility = ViewStates.Visible;
            h.FallbackIcon.SetImageResource(Resource.Drawable.ic_sparkles);
            h.FallbackIcon.SetColorFilter(ObsidianColors.TextDim, PorterDuff.Mode.SrcIn);
            _svc.CoverArt.BindToImageView(h.Cover, tr, D(56));

            h.Eq.Visibility = isCurrent ? ViewStates.Visible : ViewStates.Gone;
            if (isCurrent)
                h.Eq.Configure(_accent, _isPlaying);

            h.Title.Text = tr.Title;
            h.Title.SetTextColor(isCurrent ? _accent : ObsidianColors.TextPrimary);

            string ytTimelineSuffix = string.Empty;
            if (_section == MediaSection.YouTube && _ytProgress is not null && _ytProgress.TryGetValue(tr.Id, out var prog))
            {
                if (prog.IsFullyWatched)
                    ytTimelineSuffix = " · ✓ Просмотрено";
                else if (prog.LastPositionMs > 3_000)
                    ytTimelineSuffix = $" · ⏱ {FormatDuration(TimeSpan.FromMilliseconds(prog.LastPositionMs))}";
            }
            h.Subtitle.Text = $"{tr.Artist} · {tr.QualityBadge} · ▶ {tr.PlayCount} · {FormatDuration(tr.Duration)}{ytTimelineSuffix}";

            if (isDownloading)
            {
                h.Badge.Text = "⬇ ...";
                h.Badge.SetTextColor(_accent);
                h.Badge.Background = ObsidianColors.RoundedRect(ObsidianColors.WithAlpha(_accent, 42), D(7));
            }
            else if (tr.IsDownloadedLocally)
            {
                h.Badge.Text = "✓";
                h.Badge.SetTextColor(ObsidianColors.OfflineGreenText);
                h.Badge.Background = ObsidianColors.RoundedRect(ObsidianColors.OfflineGreenBg, D(7));
            }
            else
            {
                h.Badge.Text = "Облако";
                h.Badge.SetTextColor(ObsidianColors.TextMuted);
                h.Badge.Background = ObsidianColors.RoundedRect(Color.ParseColor("#12FFFFFF"), D(7));
            }

            h.FavHost.Visibility = ViewStates.Visible;
            h.FavIcon.SetImageResource(tr.IsFavorite ? Resource.Drawable.ic_heart_filled : Resource.Drawable.ic_heart_outline);
            h.FavIcon.SetColorFilter(tr.IsFavorite ? ObsidianColors.HeartRose : ObsidianColors.TextDim, PorterDuff.Mode.SrcIn);

            h.Root.Click -= h.RowClickHandler;
            int capturedIdx = trackIdx;
            h.RowClickHandler = (_, _) => _onTrackClicked(_tracks, capturedIdx);
            h.Root.Click += h.RowClickHandler;

            h.Root.LongClick -= h.RowLongClickHandler;
            h.RowLongClickHandler = (_, e) => { _onTrackLongClicked(tr); e.Handled = true; };
            h.Root.LongClick += h.RowLongClickHandler;

            h.Badge.Click -= h.BadgeClickHandler;
            h.BadgeClickHandler = (_, _) => _onTrackLongClicked(tr);
            h.Badge.Click += h.BadgeClickHandler;

            h.FavHost.Click -= h.FavClickHandler;
            h.FavClickHandler = (_, _) => _onTrackFavClicked(tr);
            h.FavHost.Click += h.FavClickHandler;
        }

        private sealed class HeroHolder : RecyclerView.ViewHolder
        {
            public LinearLayout Card { get; }
            public TextView Title { get; }
            public TextView Sub { get; }
            public FrameLayout Btn { get; }
            public ImageView Icon { get; }

            public HeroHolder(LinearLayout card, TextView title, TextView sub, FrameLayout btn, ImageView icon)
                : base(card)
            {
                Card = card;
                Title = title;
                Sub = sub;
                Btn = btn;
                Icon = icon;
            }
        }

        private sealed class RowHolder : RecyclerView.ViewHolder
        {
            public LinearLayout Root { get; }
            public FrameLayout CoverHost { get; }
            public ImageView Cover { get; }
            public ImageView FallbackIcon { get; }
            public EqualizerBarsView Eq { get; }
            public TextView Title { get; }
            public TextView Subtitle { get; }
            public TextView Badge { get; }
            public FrameLayout FavHost { get; }
            public ImageView FavIcon { get; }
            public EventHandler? RowClickHandler { get; set; }
            public EventHandler<View.LongClickEventArgs>? RowLongClickHandler { get; set; }
            public EventHandler? BadgeClickHandler { get; set; }
            public EventHandler? FavClickHandler { get; set; }

            public RowHolder(
                LinearLayout root,
                FrameLayout coverHost,
                ImageView cover,
                ImageView fallbackIcon,
                EqualizerBarsView eq,
                TextView title,
                TextView sub,
                TextView badge,
                FrameLayout favHost,
                ImageView favIcon)
                : base(root)
            {
                Root = root;
                CoverHost = coverHost;
                Cover = cover;
                FallbackIcon = fallbackIcon;
                Eq = eq;
                Title = title;
                Subtitle = sub;
                Badge = badge;
                FavHost = favHost;
                FavIcon = favIcon;
            }
        }
    }
}
