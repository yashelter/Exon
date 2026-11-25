using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Util;
using Android.Views;
using Android.Widget;
using AndroidX.AppCompat.App;
using AndroidX.Media3.UI;
using AndroidX.RecyclerView.Widget;
using Exon.Android.Sections.YouTube;
using Exon.Android.UI.Controls;
using Exon.Core.Domain;

namespace Exon.Android;

[Activity(
    Label = "@string/app_name",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTask,
    SupportsPictureInPicture = true,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.Orientation)]
public sealed class MainActivity : AppCompatActivity
{
    private enum SubTab
    {
        AllTracks = 0,
        Favorites = 1,
        Playlists = 2
    }

    private static readonly Color BgPrimary = Color.ParseColor("#0B0F14");     // True AMOLED battery-saving dark
    private static readonly Color BgSurface = Color.ParseColor("#131A24");
    private static readonly Color BgElevated = Color.ParseColor("#1C2533");
    private static readonly Color TextPrimary = Color.ParseColor("#F1F5F9");
    private static readonly Color TextMuted = Color.ParseColor("#94A3B8");
    private static readonly Color AccentNavidrome = Color.ParseColor("#38BDF8");
    private static readonly Color AccentLocal = Color.ParseColor("#A78BFA");
    private static readonly Color AccentYouTube = Color.ParseColor("#34D399");

    private ExonServiceContainer _svc = null!;
    private SubTab _currentSubTab = SubTab.AllTracks;
    private PlaylistSummary? _openedPlaylist;
    private string _searchFilter = string.Empty;
    private bool _isFullPlayerExpanded;

    // UI Controls
    private Button _btnSecNavidrome = null!;
    private Button _btnSecLocal = null!;
    private Button _btnSecYouTube = null!;
    private Button _btnTabAll = null!;
    private Button _btnTabFavorites = null!;
    private Button _btnTabPlaylists = null!;
    private Button _btnSectionAction1 = null!;
    private Button _btnSectionAction2 = null!;
    private EditText _searchBox = null!;
    private TextView _statusBanner = null!;
    private RecyclerView _recyclerView = null!;
    private TrackOrPlaylistAdapter _adapter = null!;

    // Mini Player & Full Player Sheet
    private LinearLayout _miniPlayerBar = null!;
    private TextView _miniTitle = null!;
    private TextView _miniSubtitle = null!;
    private Button _miniPlayPauseBtn = null!;
    private Button _miniNextBtn = null!;

    private LinearLayout _fullPlayerOverlay = null!;
    private FrameLayout _videoContainer = null!;
    private PlayerView _exoPlayerView = null!;
    private TextView _fullSectionBadge = null!;
    private TextView _fullTitle = null!;
    private TextView _fullArtist = null!;
    private TextView _fullQualityAndPlays = null!;
    private WaveformSeekBarView _waveformView = null!;
    private TextView _lblTimeCurrent = null!;
    private TextView _lblTimeTotal = null!;
    private Button _btnFullFav = null!;
    private Button _btnFullSmart = null!;
    private Button _btnFullPlayPause = null!;
    private Button _btnFullSpeed = null!;
    private Button _btnFullPip = null!;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _svc = ExonApp.Services;

        BuildCompleteMaterialLayout();
        WireServiceEvents();
        RefreshAllUi();
    }

    protected override void OnStart()
    {
        base.OnStart();
        _svc.Playback.SetVideoSurfaceVisible(_isFullPlayerExpanded || IsInPictureInPictureMode);
        _waveformView.SetHostActive(_isFullPlayerExpanded && !IsInPictureInPictureMode);
    }

    protected override void OnStop()
    {
        if (!IsInPictureInPictureMode)
        {
            _svc.Playback.SetVideoSurfaceVisible(false);
            _waveformView.SetHostActive(false);
        }
        base.OnStop();
    }

    public override void OnPictureInPictureModeChanged(bool isInPictureInPictureMode, global::Android.Content.Res.Configuration? newConfig)
    {
        base.OnPictureInPictureModeChanged(isInPictureInPictureMode, newConfig);
        _svc.Playback.SetVideoSurfaceVisible(isInPictureInPictureMode || _isFullPlayerExpanded);
        _waveformView.SetHostActive(!isInPictureInPictureMode && _isFullPlayerExpanded);
    }

    public override void OnBackPressed()
    {
        if (_isFullPlayerExpanded)
        {
            SetFullPlayerExpanded(false);
            return;
        }

        if (_openedPlaylist is not null)
        {
            _openedPlaylist = null;
            RefreshListContent();
            return;
        }

        base.OnBackPressed();
    }

    private void BuildCompleteMaterialLayout()
    {
        var rootFrame = new FrameLayout(this);
        rootFrame.SetBackgroundColor(BgPrimary);

        var mainColumn = new LinearLayout(this) { Orientation = Orientation.Vertical };

        // 1. Top 3-Section Strict Switcher (Navidrome | Локальные папки | YouTube)
        var sectionRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        sectionRow.SetPadding(Dp(10), Dp(10), Dp(10), Dp(6));
        sectionRow.SetBackgroundColor(BgSurface);

        _btnSecNavidrome = MakePillButton("☁ Navidrome");
        _btnSecLocal = MakePillButton("📁 Локальные");
        _btnSecYouTube = MakePillButton("▶ YouTube");

        _btnSecNavidrome.Click += (_, _) => SwitchSectionUi(MediaSection.Navidrome);
        _btnSecLocal.Click += (_, _) => SwitchSectionUi(MediaSection.LocalStorage);
        _btnSecYouTube.Click += (_, _) => SwitchSectionUi(MediaSection.YouTube);

        sectionRow.AddView(_btnSecNavidrome, new LinearLayout.LayoutParams(0, Dp(42), 1f) { RightMargin = Dp(6) });
        sectionRow.AddView(_btnSecLocal, new LinearLayout.LayoutParams(0, Dp(42), 1f) { RightMargin = Dp(6) });
        sectionRow.AddView(_btnSecYouTube, new LinearLayout.LayoutParams(0, Dp(42), 1f));
        mainColumn.AddView(sectionRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // 2. Sub-navigation (Все треки | ♥ Понравившиеся | Плейлисты) + Section Actions
        var subTabRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        subTabRow.SetPadding(Dp(10), Dp(6), Dp(10), Dp(6));

        _btnTabAll = MakeFlatTabButton("Треки");
        _btnTabFavorites = MakeFlatTabButton("♥ Понравившиеся");
        _btnTabPlaylists = MakeFlatTabButton("Плейлисты");

        _btnTabAll.Click += (_, _) => { _openedPlaylist = null; _currentSubTab = SubTab.AllTracks; RefreshAllUi(); };
        _btnTabFavorites.Click += (_, _) => { _openedPlaylist = null; _currentSubTab = SubTab.Favorites; RefreshAllUi(); };
        _btnTabPlaylists.Click += (_, _) => { _openedPlaylist = null; _currentSubTab = SubTab.Playlists; RefreshAllUi(); };

        subTabRow.AddView(_btnTabAll, new LinearLayout.LayoutParams(0, Dp(38), 1f) { RightMargin = Dp(4) });
        subTabRow.AddView(_btnTabFavorites, new LinearLayout.LayoutParams(0, Dp(38), 1.3f) { RightMargin = Dp(4) });
        subTabRow.AddView(_btnTabPlaylists, new LinearLayout.LayoutParams(0, Dp(38), 1f));
        mainColumn.AddView(subTabRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // 3. Action Toolbar + Search
        var actionRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        actionRow.SetPadding(Dp(10), Dp(2), Dp(10), Dp(6));
        actionRow.SetGravity(GravityFlags.CenterVertical);

        _searchBox = new EditText(this)
        {
            Hint = "Поиск в разделе...",
            TextSize = 14f
        };
        _searchBox.SetSingleLine(true);
        _searchBox.SetTextColor(TextPrimary);
        _searchBox.SetHintTextColor(TextMuted);
        _searchBox.SetBackgroundDrawable(MakeRoundedRect(BgSurface, Dp(10)));
        _searchBox.SetPadding(Dp(12), Dp(8), Dp(12), Dp(8));
        _searchBox.TextChanged += (_, e) =>
        {
            _searchFilter = e.Text?.ToString() ?? string.Empty;
            RefreshListContent();
        };

        _btnSectionAction1 = MakeActionChip("✨ Умная волна");
        _btnSectionAction2 = MakeActionChip("⚙");
        _btnSectionAction1.Click += (_, _) => OnPrimarySectionActionClicked();
        _btnSectionAction2.Click += (_, _) => OnSecondarySectionActionClicked();

        actionRow.AddView(_searchBox, new LinearLayout.LayoutParams(0, Dp(40), 1f) { RightMargin = Dp(6) });
        actionRow.AddView(_btnSectionAction1, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(40)) { RightMargin = Dp(6) });
        actionRow.AddView(_btnSectionAction2, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(40)));
        mainColumn.AddView(actionRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // 4. Live Status Banner
        _statusBanner = new TextView(this)
        {
            TextSize = 12f,
            Visibility = ViewStates.Gone
        };
        _statusBanner.SetTextColor(AccentNavidrome);
        _statusBanner.SetPadding(Dp(14), Dp(4), Dp(14), Dp(6));
        mainColumn.AddView(_statusBanner, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // 5. Virtualized RecyclerView
        _recyclerView = new RecyclerView(this);
        _recyclerView.SetLayoutManager(new LinearLayoutManager(this));
        _adapter = new TrackOrPlaylistAdapter(
            this,
            onTrackClicked: OnTrackRowClicked,
            onTrackFavClicked: tr => _ = _svc.Playback.ToggleFavoriteForTrackAsync(tr),
            onTrackMenuClicked: ShowTrackContextMenu,
            onPlaylistClicked: pl => { _openedPlaylist = pl; RefreshListContent(); },
            onPlaylistMenuClicked: ShowPlaylistContextMenu);
        _recyclerView.SetAdapter(_adapter);
        mainColumn.AddView(_recyclerView, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        // 6. Persistent Bottom Mini-Player Bar
        _miniPlayerBar = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            Clickable = true
        };
        _miniPlayerBar.SetGravity(GravityFlags.CenterVertical);
        _miniPlayerBar.SetPadding(Dp(14), Dp(10), Dp(10), Dp(10));
        _miniPlayerBar.SetBackgroundColor(BgElevated);
        _miniPlayerBar.Click += (_, _) => SetFullPlayerExpanded(true);

        var miniTextCol = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _miniTitle = new TextView(this) { Text = "Очередь пуста", TextSize = 14.5f, Typeface = Typeface.DefaultBold };
        _miniTitle.SetSingleLine(true);
        _miniTitle.SetTextColor(TextPrimary);

        _miniSubtitle = new TextView(this) { Text = "Выбери трек или запусти Умную волну", TextSize = 12f };
        _miniSubtitle.SetSingleLine(true);
        _miniSubtitle.SetTextColor(TextMuted);

        miniTextCol.AddView(_miniTitle);
        miniTextCol.AddView(_miniSubtitle);

        _miniPlayPauseBtn = MakeActionChip("▶");
        _miniPlayPauseBtn.Click += (_, _) => _svc.Playback.TogglePlayPause();

        _miniNextBtn = MakeActionChip("⏭");
        _miniNextBtn.Click += (_, _) => _svc.Playback.SkipNext();

        _miniPlayerBar.AddView(miniTextCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = Dp(8) });
        _miniPlayerBar.AddView(_miniPlayPauseBtn, new LinearLayout.LayoutParams(Dp(48), Dp(40)) { RightMargin = Dp(6) });
        _miniPlayerBar.AddView(_miniNextBtn, new LinearLayout.LayoutParams(Dp(48), Dp(40)));
        mainColumn.AddView(_miniPlayerBar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        rootFrame.AddView(mainColumn, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        // 7. Full-Screen Expandable Player Overlay (with Video Surface + WaveformSeekBarView + Smart/PiP/Speed)
        BuildFullPlayerOverlay(rootFrame);

        SetContentView(rootFrame);
    }

    private void BuildFullPlayerOverlay(FrameLayout rootFrame)
    {
        _fullPlayerOverlay = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone,
            Clickable = true
        };
        _fullPlayerOverlay.SetBackgroundColor(BgPrimary);
        _fullPlayerOverlay.SetPadding(Dp(18), Dp(14), Dp(18), Dp(20));

        // Top Collapse & Section Indicator + PiP + Speed
        var topBar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        topBar.SetGravity(GravityFlags.CenterVertical);

        var btnCollapse = MakeActionChip("⌄ Свернуть");
        btnCollapse.Click += (_, _) => SetFullPlayerExpanded(false);

        _fullSectionBadge = new TextView(this) { TextSize = 13f, Gravity = GravityFlags.Center };
        _fullSectionBadge.SetTextColor(TextMuted);

        _btnFullSpeed = MakeActionChip("1.0x");
        _btnFullSpeed.Click += (_, _) => ShowPlaybackSpeedDialog();

        _btnFullPip = MakeActionChip("⧉ PiP");
        _btnFullPip.Click += (_, _) => EnterYouTubePipMode();

        topBar.AddView(btnCollapse, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(38)));
        topBar.AddView(_fullSectionBadge, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        topBar.AddView(_btnFullSpeed, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(38)) { RightMargin = Dp(6) });
        topBar.AddView(_btnFullPip, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(38)));
        _fullPlayerOverlay.AddView(topBar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // Hardware Video Surface (ExoPlayer PlayerView) - visible for YouTube videos, collapsed for pure music
        _videoContainer = new FrameLayout(this);
        _videoContainer.SetBackgroundDrawable(MakeRoundedRect(BgSurface, Dp(16)));
        _exoPlayerView = new PlayerView(this)
        {
            UseController = false,
            Player = _svc.Playback.Player
        };
        _videoContainer.AddView(_exoPlayerView, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        var videoParams = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f)
        {
            TopMargin = Dp(16),
            BottomMargin = Dp(16)
        };
        _fullPlayerOverlay.AddView(_videoContainer, videoParams);

        // Track Metadata + Quality + PlayCount
        _fullTitle = new TextView(this) { TextSize = 20f, Typeface = Typeface.DefaultBold };
        _fullTitle.SetTextColor(TextPrimary);
        _fullTitle.SetMaxLines(2);

        _fullArtist = new TextView(this) { TextSize = 15f };
        _fullArtist.SetTextColor(TextMuted);

        _fullQualityAndPlays = new TextView(this) { TextSize = 12.5f };
        _fullQualityAndPlays.SetTextColor(AccentNavidrome);
        _fullQualityAndPlays.SetPadding(0, Dp(4), 0, Dp(12));

        _fullPlayerOverlay.AddView(_fullTitle);
        _fullPlayerOverlay.AddView(_fullArtist);
        _fullPlayerOverlay.AddView(_fullQualityAndPlays);

        // Custom 160-bar Loudness WaveformSeekBarView
        _waveformView = new WaveformSeekBarView(this);
        _waveformView.BindPositionProvider(() => _svc.Playback.GetLiveProgress());
        _waveformView.UserSeekRequested += posMs => _svc.Playback.SeekTo(posMs);
        _waveformView.ScrubPreviewChanged += (previewMs, scrubbing) =>
        {
            if (scrubbing)
                _lblTimeCurrent.Text = FormatDuration(TimeSpan.FromMilliseconds(previewMs));
        };
        _fullPlayerOverlay.AddView(_waveformView, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(76)));

        // Timestamps Row
        var timeRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        _lblTimeCurrent = new TextView(this) { Text = "0:00", TextSize = 12f };
        _lblTimeCurrent.SetTextColor(TextMuted);
        _lblTimeTotal = new TextView(this) { Text = "0:00", TextSize = 12f, Gravity = GravityFlags.Right };
        _lblTimeTotal.SetTextColor(TextMuted);

        timeRow.AddView(_lblTimeCurrent, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        timeRow.AddView(_lblTimeTotal, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        _fullPlayerOverlay.AddView(timeRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = Dp(14)
        });

        // Transport Controls Row: [♥ Fav] [⏮] [⏯ Play/Pause] [⏭] [✨ Smart]
        var controlsRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        controlsRow.SetGravity(GravityFlags.Center);

        _btnFullFav = MakeActionChip("♡");
        _btnFullFav.Click += (_, _) => _ = _svc.Playback.ToggleCurrentFavoriteAsync();

        var btnPrev = MakeActionChip("⏮");
        btnPrev.Click += (_, _) => _svc.Playback.SkipPrevious();

        _btnFullPlayPause = MakePillButton("▶ Играть");
        _btnFullPlayPause.Click += (_, _) => _svc.Playback.TogglePlayPause();

        var btnNext = MakeActionChip("⏭");
        btnNext.Click += (_, _) => _svc.Playback.SkipNext();

        _btnFullSmart = MakeActionChip("✨ Умный");
        _btnFullSmart.Click += (_, _) => _svc.Playback.ToggleSmartOrder();

        controlsRow.AddView(_btnFullFav, new LinearLayout.LayoutParams(Dp(52), Dp(48)) { RightMargin = Dp(8) });
        controlsRow.AddView(btnPrev, new LinearLayout.LayoutParams(Dp(52), Dp(48)) { RightMargin = Dp(8) });
        controlsRow.AddView(_btnFullPlayPause, new LinearLayout.LayoutParams(0, Dp(54), 1f) { RightMargin = Dp(8) });
        controlsRow.AddView(btnNext, new LinearLayout.LayoutParams(Dp(52), Dp(48)) { RightMargin = Dp(8) });
        controlsRow.AddView(_btnFullSmart, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(48)));

        _fullPlayerOverlay.AddView(controlsRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        rootFrame.AddView(_fullPlayerOverlay, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
    }

    private void WireServiceEvents()
    {
        _svc.Playback.StateChanged += () => RunOnUiThread(RefreshPlayerControls);
        _svc.Playback.CurrentTrackChanged += (track, profile) => RunOnUiThread(() =>
        {
            _waveformView.SetWaveform(profile?.WaveformPeaks);
            RefreshPlayerControls();
            RefreshListContent();
        });

        _svc.Navidrome.SyncStatusChanged += msg => RunOnUiThread(() => ShowStatusBanner(msg));
        _svc.YouTube.StatusChanged += msg => RunOnUiThread(() =>
        {
            ShowStatusBanner(msg);
            RefreshListContent();
        });
    }

    private void SwitchSectionUi(MediaSection target)
    {
        _openedPlaylist = null;
        _svc.Playback.SwitchSection(target);
        RefreshAllUi();
    }

    private void SetFullPlayerExpanded(bool expanded)
    {
        _isFullPlayerExpanded = expanded;
        _fullPlayerOverlay.Visibility = expanded ? ViewStates.Visible : ViewStates.Gone;
        _svc.Playback.SetVideoSurfaceVisible(expanded || IsInPictureInPictureMode);
        _waveformView.SetHostActive(expanded && !IsInPictureInPictureMode);
        RefreshPlayerControls();
    }

    private void RefreshAllUi()
    {
        var sec = _svc.Playback.ActiveSection;
        Color accent = GetSectionAccent(sec);

        StyleSelectableButton(_btnSecNavidrome, sec == MediaSection.Navidrome, AccentNavidrome);
        StyleSelectableButton(_btnSecLocal, sec == MediaSection.LocalStorage, AccentLocal);
        StyleSelectableButton(_btnSecYouTube, sec == MediaSection.YouTube, AccentYouTube);

        StyleSelectableButton(_btnTabAll, _currentSubTab == SubTab.AllTracks, accent);
        StyleSelectableButton(_btnTabFavorites, _currentSubTab == SubTab.Favorites, accent);
        StyleSelectableButton(_btnTabPlaylists, _currentSubTab == SubTab.Playlists, accent);

        _waveformView.SetAccentColor(accent);
        _fullQualityAndPlays.SetTextColor(accent);

        // Configure contextual buttons per section & sub-tab
        if (_currentSubTab == SubTab.Playlists && _openedPlaylist is null)
        {
            _btnSectionAction1.Text = "＋ Плейлист";
        }
        else if (_currentSubTab == SubTab.Favorites && sec == MediaSection.Navidrome)
        {
            _btnSectionAction1.Text = "⬇ Всё офлайн";
        }
        else if (sec == MediaSection.YouTube)
        {
            _btnSectionAction1.Text = "🌐 Браузер YT";
        }
        else
        {
            _btnSectionAction1.Text = "✨ Умная волна";
        }

        _btnSectionAction2.Text = sec switch
        {
            MediaSection.Navidrome => "⟳ Сервер",
            MediaSection.LocalStorage => "📁 Папки",
            MediaSection.YouTube => "⚙ Кэш / URL",
            _ => "⚙"
        };

        RefreshListContent();
        RefreshPlayerControls();
    }

    private void RefreshListContent()
    {
        var sec = _svc.Playback.ActiveSection;

        if (_currentSubTab == SubTab.Playlists && _openedPlaylist is null)
        {
            var playlists = _svc.Database.GetPlaylists(sec);
            _adapter.BindPlaylists(playlists);
            return;
        }

        List<TrackDescriptor> tracks;
        if (_openedPlaylist is not null)
        {
            var detail = _svc.Database.GetPlaylistDetail(_openedPlaylist.Id);
            tracks = detail?.Tracks.ToList() ?? new List<TrackDescriptor>();
        }
        else
        {
            tracks = _svc.Database.GetTracks(
                sec,
                favoritesOnly: _currentSubTab == SubTab.Favorites,
                searchQuery: _searchFilter);
        }

        _adapter.BindTracks(tracks, _svc.Playback.CurrentTrack?.Id);
    }

    private void RefreshPlayerControls()
    {
        var cur = _svc.Playback.CurrentTrack;
        var (posMs, durMs, isPlaying) = _svc.Playback.GetLiveProgress();
        var sec = _svc.Playback.ActiveSection;

        if (cur is null)
        {
            _miniTitle.Text = $"{sec}: Очередь пуста";
            _miniSubtitle.Text = "Выбери трек для старта воспроизведения";
            _miniPlayPauseBtn.Text = "▶";
            _fullTitle.Text = "Ничего не воспроизводится";
            _fullArtist.Text = string.Empty;
            _fullQualityAndPlays.Text = string.Empty;
            return;
        }

        string offlineMark = cur.IsDownloadedLocally ? " • ✓ Офлайн" : " • Поток (Оригинал)";
        _miniTitle.Text = cur.Title;
        _miniSubtitle.Text = $"{cur.Artist} • {cur.QualityBadge} • ▶ {cur.PlayCount}";
        _miniPlayPauseBtn.Text = isPlaying ? "⏸" : "▶";

        _fullSectionBadge.Text = $"Раздел: {sec}";
        _fullTitle.Text = cur.Title;
        _fullArtist.Text = string.IsNullOrWhiteSpace(cur.Album) ? cur.Artist : $"{cur.Artist} — {cur.Album}";
        string rgText = _svc.Playback.IsReplayGainEnabled ? " • RG ON" : string.Empty;
        _fullQualityAndPlays.Text = $"{cur.QualityBadge}{offlineMark} • Прослушиваний: {cur.PlayCount}{rgText}";

        _btnFullFav.Text = cur.IsFavorite ? "♥" : "♡";
        _btnFullFav.SetTextColor(cur.IsFavorite ? Color.ParseColor("#FF4D6D") : TextPrimary);
        _btnFullPlayPause.Text = isPlaying ? "⏸ Пауза" : "▶ Играть";

        StyleSelectableButton(_btnFullSmart, _svc.Playback.IsSmartOrderEnabled, GetSectionAccent(sec));
        _btnFullSpeed.Text = $"{_svc.Playback.PlaybackSpeed:0.##}x";
        _btnFullPip.Visibility = (sec == MediaSection.YouTube && cur.HasLocalVideo) ? ViewStates.Visible : ViewStates.Gone;

        _lblTimeCurrent.Text = FormatDuration(TimeSpan.FromMilliseconds(posMs));
        _lblTimeTotal.Text = FormatDuration(TimeSpan.FromMilliseconds(durMs));
        _waveformView.SetProgressState(posMs, durMs, isPlaying);
    }

    private void OnTrackRowClicked(IReadOnlyList<TrackDescriptor> displayedTracks, int index)
    {
        bool useSmart = _svc.Playback.ActiveSection == MediaSection.Navidrome && _svc.Playback.IsSmartOrderEnabled;
        _svc.Playback.PlayFromList(_svc.Playback.ActiveSection, displayedTracks, index, enableSmartOrder: useSmart);

        if (_svc.Playback.ActiveSection == MediaSection.YouTube && displayedTracks[index].HasLocalVideo)
        {
            SetFullPlayerExpanded(true);
        }
    }

    private async void OnPrimarySectionActionClicked()
    {
        var sec = _svc.Playback.ActiveSection;

        if (_currentSubTab == SubTab.Playlists && _openedPlaylist is null)
        {
            ShowCreatePlaylistDialog(sec);
            return;
        }

        if (_currentSubTab == SubTab.Favorites && sec == MediaSection.Navidrome)
        {
            var favs = _svc.Database.GetTracks(MediaSection.Navidrome, favoritesOnly: true);
            await _svc.Navidrome.DownloadTrackBatchOfflineAsync(favs);
            RefreshListContent();
            return;
        }

        if (sec == MediaSection.YouTube)
        {
            OpenYouTubeBrowserDialog();
            return;
        }

        // Launch Smart Wave across currently displayed tracks (or full section)
        var pool = _svc.Database.GetTracks(sec, favoritesOnly: _currentSubTab == SubTab.Favorites);
        if (pool.Count == 0)
        {
            Toast.MakeText(this, "В этом разделе пока нет треков", ToastLength.Short)?.Show();
            return;
        }

        int startIdx = Random.Shared.Next(pool.Count);
        _svc.Playback.PlayFromList(sec, pool, startIdx, enableSmartOrder: true);
        SetFullPlayerExpanded(true);
    }

    private void OnSecondarySectionActionClicked()
    {
        switch (_svc.Playback.ActiveSection)
        {
            case MediaSection.Navidrome:
                ShowNavidromeServerDialog();
                break;
            case MediaSection.LocalStorage:
                EnsureAudioPermissionAndShowLocalFoldersDialog();
                break;
            case MediaSection.YouTube:
                ShowYouTubeOptionsDialog();
                break;
        }
    }

    private void ShowNavidromeServerDialog()
    {
        var layout = new LinearLayout(this) { Orientation = Orientation.Vertical };
        layout.SetPadding(Dp(20), Dp(12), Dp(20), Dp(8));

        var urlBox = new EditText(this)
        {
            Hint = "https://music.yourdomain.com",
            Text = _svc.Database.GetSetting("nav_url") ?? string.Empty
        };
        var userBox = new EditText(this)
        {
            Hint = "Логин Navidrome",
            Text = _svc.Database.GetSetting("nav_user") ?? string.Empty
        };
        var passBox = new EditText(this)
        {
            Hint = "Пароль Navidrome",
            Text = _svc.Database.GetSetting("nav_pass") ?? string.Empty,
            InputType = global::Android.Text.InputTypes.ClassText | global::Android.Text.InputTypes.TextVariationPassword
        };
        var compBox = new EditText(this)
        {
            Hint = "URL Companion (по умолч. /exon на том же домене)",
            Text = _svc.Database.GetSetting("companion_url") ?? string.Empty
        };

        layout.AddView(urlBox);
        layout.AddView(userBox);
        layout.AddView(passBox);
        layout.AddView(compBox);

        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle("Navidrome + Companion (Caddy)")
            .SetView(layout)
            .SetPositiveButton("Сохранить и синхронизировать", async (_, _) =>
            {
                try
                {
                    ShowStatusBanner("Проверка подключения к Navidrome...");
                    bool ok = await _svc.Navidrome.SaveAndVerifyCredentialsAsync(
                        urlBox.Text ?? string.Empty,
                        userBox.Text ?? string.Empty,
                        passBox.Text ?? string.Empty,
                        compBox.Text);

                    if (!ok)
                    {
                        ShowStatusBanner("Ошибка авторизации Navidrome!");
                        return;
                    }

                    await _svc.Navidrome.SyncAllAsync();
                    RefreshListContent();
                }
                catch (Exception ex)
                {
                    ShowStatusBanner($"Ошибка сети: {ex.Message}");
                }
            })
            .SetNeutralButton("Быстрый синк", async (_, _) =>
            {
                if (_svc.Navidrome.IsConfigured)
                {
                    await _svc.Navidrome.SyncAllAsync();
                    RefreshListContent();
                }
            })
            .SetNegativeButton("Отмена", (_, _) => { })
            .Show();
    }

    private void EnsureAudioPermissionAndShowLocalFoldersDialog()
    {
        string perm = OperatingSystem.IsAndroidVersionAtLeast(33)
            ? Manifest.Permission.ReadMediaAudio
            : Manifest.Permission.ReadExternalStorage;

        if (CheckSelfPermission(perm) != Permission.Granted)
        {
            RequestPermissions(new[] { perm }, 1001);
            return;
        }

        ShowLocalFoldersPickerDialog();
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == 1001 && grantResults.Length > 0 && grantResults[0] == Permission.Granted)
        {
            ShowLocalFoldersPickerDialog();
        }
    }

    private void ShowLocalFoldersPickerDialog()
    {
        var folders = _svc.LocalFolders.DiscoverAvailableAudioFolders();
        if (folders.Count == 0)
        {
            Toast.MakeText(this, "Аудиофайлы на устройстве не найдены", ToastLength.Short)?.Show();
            return;
        }

        var selected = _svc.LocalFolders.GetSelectedFolders();
        string[] labels = folders.Select(f => $"{f.FolderPath} ({f.TrackCount})").ToArray();
        bool[] checkedItems = folders.Select(f => selected.Count == 0 || selected.Contains(f.FolderPath)).ToArray();

        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle("Выбор локальных папок с музыкой")
            .SetMultiChoiceItems(labels, checkedItems, (_, e) => checkedItems[e.Which] = e.IsChecked)
            .SetPositiveButton("Сканировать выбранные", async (_, _) =>
            {
                var chosen = new List<string>();
                for (int i = 0; i < folders.Count; i++)
                {
                    if (checkedItems[i])
                        chosen.Add(folders[i].FolderPath);
                }
                _svc.LocalFolders.SetSelectedFolders(chosen);
                int count = await _svc.LocalFolders.ScanDeviceMusicAsync();
                ShowStatusBanner($"Локальные папки: найдено {count} треков");
                RefreshListContent();
            })
            .SetNegativeButton("Отмена", (_, _) => { })
            .Show();
    }

    private void OpenYouTubeBrowserDialog()
    {
        var dlg = new YouTubeWebBrowserDialog(this, (url, quality) =>
        {
            _ = RunYouTubeDownloadUiAsync(url, quality);
        });
        dlg.Show();
    }

    private void ShowYouTubeOptionsDialog()
    {
        int currentGb = _svc.YouTube.GetQuotaLimitGb();
        string[] items =
        {
            "🌐 Открыть встроенный браузер YouTube",
            "🔗 Скачать по ссылке YouTube...",
            $"💾 Лимит автоочистки кэша YouTube (сейчас: {currentGb} ГБ)",
            "🔄 Обновить локальный экстрактор yt-dlp (без пересборки APK)"
        };

        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle("Модуль YouTube (100% на телефоне)")
            .SetItems(items, async (_, e) =>
            {
                switch (e.Which)
                {
                    case 0:
                        OpenYouTubeBrowserDialog();
                        break;
                    case 1:
                        ShowPasteYouTubeUrlDialog();
                        break;
                    case 2:
                        ShowYouTubeQuotaPickerDialog();
                        break;
                    case 3:
                        try { await _svc.YouTube.SelfUpdateYtDlpBinaryAsync(); }
                        catch (Exception ex) { ShowStatusBanner($"Ошибка обновления yt-dlp: {ex.Message}"); }
                        break;
                }
            })
            .Show();
    }

    private void ShowPasteYouTubeUrlDialog()
    {
        var input = new EditText(this) { Hint = "https://youtu.be/..." };
        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle("Скачать с YouTube")
            .SetView(input)
            .SetPositiveButton("Видео 1080p", (_, _) => _ = RunYouTubeDownloadUiAsync(input.Text ?? "", YouTubeDownloadQuality.Video1080p))
            .SetNeutralButton("Только аудио (Opus)", (_, _) => _ = RunYouTubeDownloadUiAsync(input.Text ?? "", YouTubeDownloadQuality.AudioOnlyOpus))
            .SetNegativeButton("720p", (_, _) => _ = RunYouTubeDownloadUiAsync(input.Text ?? "", YouTubeDownloadQuality.Video720p))
            .Show();
    }

    private void ShowYouTubeQuotaPickerDialog()
    {
        int[] quotas = { 2, 5, 10, 20, 50 };
        string[] labels = quotas.Select(q => $"{q} ГБ (удаляются старые просмотренные вне избранного/плейлистов)").ToArray();

        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle("Лимит хранилища YouTube")
            .SetItems(labels, (_, e) =>
            {
                _svc.YouTube.SetQuotaLimitGb(quotas[e.Which]);
                RefreshListContent();
            })
            .Show();
    }

    private async Task RunYouTubeDownloadUiAsync(string url, YouTubeDownloadQuality quality)
    {
        try
        {
            await _svc.YouTube.DownloadAsync(url, quality);
            RefreshListContent();
        }
        catch (Exception ex)
        {
            ShowStatusBanner($"Ошибка загрузки YouTube: {ex.Message}");
        }
    }

    private void ShowCreatePlaylistDialog(MediaSection section)
    {
        var input = new EditText(this) { Hint = "Название нового плейлиста" };
        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle($"Новый плейлист ({section})")
            .SetView(input)
            .SetPositiveButton("Создать", async (_, _) =>
            {
                string name = input.Text?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(name))
                    return;

                switch (section)
                {
                    case MediaSection.Navidrome:
                        await _svc.Navidrome.CreatePlaylistAsync(name);
                        break;
                    case MediaSection.LocalStorage:
                        _svc.LocalFolders.CreateLocalPlaylist(name);
                        break;
                    case MediaSection.YouTube:
                        _svc.YouTube.CreateYouTubePlaylist(name);
                        break;
                }
                RefreshListContent();
            })
            .SetNegativeButton("Отмена", (_, _) => { })
            .Show();
    }

    private void ShowTrackContextMenu(TrackDescriptor track)
    {
        var actions = new List<(string Label, Action Run)>();

        actions.Add((
            track.IsFavorite ? "💔 Убрать из Понравившихся" : "♥ Добавить в Понравившиеся",
            () => _ = _svc.Playback.ToggleFavoriteForTrackAsync(track)));

        actions.Add((
            "➕ Добавить в плейлист этого раздела...",
            () => ShowAddToPlaylistPicker(track)));

        if (track.Section == MediaSection.Navidrome && !track.IsDownloadedLocally)
        {
            actions.Add((
                "⬇ Скачать оригинал офлайн (FLAC/Direct)",
                async () =>
                {
                    await _svc.Navidrome.DownloadTrackOfflineAsync(track);
                    RefreshListContent();
                }));
        }

        if (track.Section == MediaSection.YouTube)
        {
            if (track.HasLocalVideo)
            {
                actions.Add((
                    "🎵 Оставить только звук (удалить видеодорожку)",
                    () =>
                    {
                        _svc.YouTube.StripVideoKeepAudioOnly(track.Id);
                        RefreshListContent();
                    }));
            }

            actions.Add((
                "🗑 Удалить скачанный файл с устройства",
                () =>
                {
                    _svc.YouTube.DeleteYouTubeItem(track.Id);
                    RefreshListContent();
                }));
        }

        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle(track.Title)
            .SetItems(actions.Select(a => a.Label).ToArray(), (_, e) => actions[e.Which].Run())
            .Show();
    }

    private void ShowAddToPlaylistPicker(TrackDescriptor track)
    {
        var playlists = _svc.Database.GetPlaylists(track.Section);
        if (playlists.Count == 0)
        {
            Toast.MakeText(this, "Сначала создай плейлист во вкладке «Плейлисты»", ToastLength.Short)?.Show();
            return;
        }

        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle("Выбери плейлист")
            .SetItems(playlists.Select(p => p.Name).ToArray(), async (_, e) =>
            {
                var chosen = playlists[e.Which];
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
                Toast.MakeText(this, $"Добавлено в «{chosen.Name}»", ToastLength.Short)?.Show();
            })
            .Show();
    }

    private void ShowPlaylistContextMenu(PlaylistSummary playlist)
    {
        var actions = new List<(string Label, Action Run)>();
        if (playlist.Section == MediaSection.Navidrome)
        {
            actions.Add((
                "⬇ Скачать весь плейлист офлайн (Оригинал)",
                async () =>
                {
                    var detail = _svc.Database.GetPlaylistDetail(playlist.Id);
                    if (detail is not null)
                    {
                        await _svc.Navidrome.DownloadTrackBatchOfflineAsync(detail.Tracks);
                        RefreshListContent();
                    }
                }));
        }

        actions.Add((
            "🗑 Удалить плейлист",
            async () =>
            {
                if (playlist.Section == MediaSection.Navidrome)
                    await _svc.Navidrome.DeletePlaylistAsync(playlist);
                else
                    _svc.Database.DeletePlaylist(playlist.Id);
                RefreshListContent();
            }));

        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle(playlist.Name)
            .SetItems(actions.Select(a => a.Label).ToArray(), (_, e) => actions[e.Which].Run())
            .Show();
    }

    private void ShowPlaybackSpeedDialog()
    {
        float[] speeds = { 0.5f, 0.75f, 1.0f, 1.25f, 1.5f, 1.75f, 2.0f, 2.5f };
        string[] labels = speeds.Select(s => Math.Abs(s - 1.0f) < 0.01f ? "1.0x (Обычная + DSP Offload)" : $"{s:0.##}x").ToArray();

        new AndroidX.AppCompat.App.AlertDialog.Builder(this)
            .SetTitle("Скорость воспроизведения")
            .SetItems(labels, (_, e) => _svc.Playback.SetPlaybackSpeed(speeds[e.Which]))
            .Show();
    }

    private void EnterYouTubePipMode()
    {
        var pipParams = new PictureInPictureParams.Builder()
            .SetAspectRatio(new Rational(16, 9))
            .Build();
        EnterPictureInPictureMode(pipParams);
    }

    private void ShowStatusBanner(string message)
    {
        _statusBanner.Text = message;
        _statusBanner.Visibility = string.IsNullOrWhiteSpace(message) ? ViewStates.Gone : ViewStates.Visible;
    }

    private static Color GetSectionAccent(MediaSection sec) => sec switch
    {
        MediaSection.Navidrome => AccentNavidrome,
        MediaSection.LocalStorage => AccentLocal,
        MediaSection.YouTube => AccentYouTube,
        _ => AccentNavidrome
    };

    private Button MakePillButton(string text)
    {
        var b = new Button(this) { Text = text, TextSize = 13f };
        b.SetAllCaps(false);
        b.SetTextColor(TextPrimary);
        b.SetBackgroundDrawable(MakeRoundedRect(BgElevated, Dp(20)));
        return b;
    }

    private Button MakeFlatTabButton(string text)
    {
        var b = new Button(this) { Text = text, TextSize = 12.5f };
        b.SetAllCaps(false);
        b.SetTextColor(TextMuted);
        b.SetBackgroundDrawable(MakeRoundedRect(BgSurface, Dp(10)));
        return b;
    }

    private Button MakeActionChip(string text)
    {
        var b = new Button(this) { Text = text, TextSize = 12.5f };
        b.SetAllCaps(false);
        b.SetTextColor(TextPrimary);
        b.SetPadding(Dp(12), 0, Dp(12), 0);
        b.SetBackgroundDrawable(MakeRoundedRect(BgElevated, Dp(12)));
        return b;
    }

    private void StyleSelectableButton(Button button, bool selected, Color accent)
    {
        button.SetBackgroundDrawable(MakeRoundedRect(selected ? accent : BgSurface, Dp(12)));
        button.SetTextColor(selected ? BgPrimary : TextPrimary);
    }

    private GradientDrawable MakeRoundedRect(Color fill, int radiusPx)
    {
        var d = new GradientDrawable();
        d.SetShape(ShapeType.Rectangle);
        d.SetCornerRadius(radiusPx);
        d.SetColor(fill);
        return d;
    }

    private int Dp(float value)
        => (int)MathF.Round(value * (Resources?.DisplayMetrics?.Density ?? 2.75f));

    private static string FormatDuration(TimeSpan ts)
        => ts.TotalHours >= 1.0
            ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{(int)ts.TotalMinutes}:{ts.Seconds:00}";

    private sealed class TrackOrPlaylistAdapter : RecyclerView.Adapter
    {
        private readonly Context _ctx;
        private readonly Action<IReadOnlyList<TrackDescriptor>, int> _onTrackClicked;
        private readonly Action<TrackDescriptor> _onTrackFavClicked;
        private readonly Action<TrackDescriptor> _onTrackMenuClicked;
        private readonly Action<PlaylistSummary> _onPlaylistClicked;
        private readonly Action<PlaylistSummary> _onPlaylistMenuClicked;

        private List<TrackDescriptor> _tracks = new();
        private List<PlaylistSummary> _playlists = new();
        private bool _showingPlaylists;
        private string? _activeTrackId;

        public TrackOrPlaylistAdapter(
            Context ctx,
            Action<IReadOnlyList<TrackDescriptor>, int> onTrackClicked,
            Action<TrackDescriptor> onTrackFavClicked,
            Action<TrackDescriptor> onTrackMenuClicked,
            Action<PlaylistSummary> onPlaylistClicked,
            Action<PlaylistSummary> onPlaylistMenuClicked)
        {
            _ctx = ctx;
            _onTrackClicked = onTrackClicked;
            _onTrackFavClicked = onTrackFavClicked;
            _onTrackMenuClicked = onTrackMenuClicked;
            _onPlaylistClicked = onPlaylistClicked;
            _onPlaylistMenuClicked = onPlaylistMenuClicked;
        }

        public override int ItemCount => _showingPlaylists ? _playlists.Count : _tracks.Count;

        public void BindTracks(List<TrackDescriptor> tracks, string? activeTrackId)
        {
            _showingPlaylists = false;
            _tracks = tracks;
            _activeTrackId = activeTrackId;
            NotifyDataSetChanged();
        }

        public void BindPlaylists(List<PlaylistSummary> playlists)
        {
            _showingPlaylists = true;
            _playlists = playlists;
            NotifyDataSetChanged();
        }

        public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
        {
            float d = _ctx.Resources?.DisplayMetrics?.Density ?? 2.75f;
            var row = new LinearLayout(_ctx) { Orientation = Orientation.Horizontal };
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetPadding((int)(14 * d), (int)(10 * d), (int)(10 * d), (int)(10 * d));
            row.LayoutParameters = new RecyclerView.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);

            var col = new LinearLayout(_ctx) { Orientation = Orientation.Vertical };
            var title = new TextView(_ctx) { TextSize = 15f, Typeface = Typeface.DefaultBold };
            title.SetSingleLine(true);

            var sub = new TextView(_ctx) { TextSize = 12f };
            sub.SetSingleLine(true);
            sub.SetTextColor(TextMuted);

            col.AddView(title);
            col.AddView(sub);

            var favBtn = new TextView(_ctx)
            {
                TextSize = 18f,
                Gravity = GravityFlags.Center
            };
            favBtn.SetPadding((int)(10 * d), (int)(6 * d), (int)(10 * d), (int)(6 * d));

            var menuBtn = new TextView(_ctx)
            {
                Text = "⋮",
                TextSize = 20f,
                Gravity = GravityFlags.Center
            };
            menuBtn.SetTextColor(TextMuted);
            menuBtn.SetPadding((int)(12 * d), (int)(6 * d), (int)(12 * d), (int)(6 * d));

            row.AddView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            row.AddView(favBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
            row.AddView(menuBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));

            return new RowHolder(row, title, sub, favBtn, menuBtn);
        }

        public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
        {
            var h = (RowHolder)holder;

            if (_showingPlaylists)
            {
                var pl = _playlists[position];
                h.Title.Text = $"☰ {pl.Name}";
                h.Title.SetTextColor(TextPrimary);
                h.Subtitle.Text = $"Треков: {pl.TrackCount} • {FormatDuration(pl.TotalDuration)}";
                h.FavButton.Visibility = ViewStates.Gone;

                h.Root.Click -= h.RowClickHandler;
                h.RowClickHandler = (_, _) => _onPlaylistClicked(pl);
                h.Root.Click += h.RowClickHandler;

                h.MenuButton.Click -= h.MenuClickHandler;
                h.MenuClickHandler = (_, _) => _onPlaylistMenuClicked(pl);
                h.MenuButton.Click += h.MenuClickHandler;
                return;
            }

            var tr = _tracks[position];
            bool isCurrent = tr.Id == _activeTrackId;
            h.Title.Text = tr.Title;
            h.Title.SetTextColor(isCurrent ? AccentNavidrome : TextPrimary);

            string dlBadge = tr.IsDownloadedLocally ? " • ✓" : string.Empty;
            h.Subtitle.Text = $"{tr.Artist} • {tr.QualityBadge}{dlBadge} • ▶ {tr.PlayCount} • {FormatDuration(tr.Duration)}";

            h.FavButton.Visibility = ViewStates.Visible;
            h.FavButton.Text = tr.IsFavorite ? "♥" : "♡";
            h.FavButton.SetTextColor(tr.IsFavorite ? Color.ParseColor("#FF4D6D") : TextMuted);

            h.Root.Click -= h.RowClickHandler;
            int capturedPos = position;
            h.RowClickHandler = (_, _) => _onTrackClicked(_tracks, capturedPos);
            h.Root.Click += h.RowClickHandler;

            h.FavButton.Click -= h.FavClickHandler;
            h.FavClickHandler = (_, _) => _onTrackFavClicked(tr);
            h.FavButton.Click += h.FavClickHandler;

            h.MenuButton.Click -= h.MenuClickHandler;
            h.MenuClickHandler = (_, _) => _onTrackMenuClicked(tr);
            h.MenuButton.Click += h.MenuClickHandler;
        }

        private sealed class RowHolder : RecyclerView.ViewHolder
        {
            public LinearLayout Root { get; }
            public TextView Title { get; }
            public TextView Subtitle { get; }
            public TextView FavButton { get; }
            public TextView MenuButton { get; }
            public EventHandler? RowClickHandler { get; set; }
            public EventHandler? FavClickHandler { get; set; }
            public EventHandler? MenuClickHandler { get; set; }

            public RowHolder(LinearLayout root, TextView title, TextView sub, TextView fav, TextView menu)
                : base(root)
            {
                Root = root;
                Title = title;
                Subtitle = sub;
                FavButton = fav;
                MenuButton = menu;
            }
        }
    }
}
