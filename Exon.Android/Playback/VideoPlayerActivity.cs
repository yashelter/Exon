using System;
using System.Globalization;
using System.Threading;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Media;
using Android.OS;
using Android.Text;
using Android.Util;
using Android.Views;
using Android.Widget;
using AndroidX.Core.View;
using AndroidX.Media3.Common;
using AndroidX.Media3.UI;
using Exon.Android.Diagnostics;
using Exon.Android.UI.Controls;
using Exon.Android.UI.Obsidian;
using Exon.Core.Domain;
using AudioStream = Android.Media.Stream;
using Configuration = Android.Content.Res.Configuration;
using Orientation = Android.Widget.Orientation;
using ResOrientation = Android.Content.Res.Orientation;

namespace Exon.Android.Playback;

[Activity(
    Exported = false,
    LaunchMode = LaunchMode.SingleTask,
    SupportsPictureInPicture = true,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize |
        ConfigChanges.ScreenLayout | ConfigChanges.Orientation)]
public sealed class VideoPlayerActivity : AndroidX.Activity.ComponentActivity, IPlayerListener
{
    private const float MaxPipAspectRatio = 2.39f;
    private const int PipAspectPrecision = 100;
    private const long AutoHideDelayMs = 3400L;
    private const long LockOverlayHideDelayMs = 2400L;
    private const long SeekHudResetDelayMs = 800L;
    private const long MeterHudHideDelayMs = 600L;
    private const long TimeTickIntervalMs = 500L;
    private const int PlayerStateBuffering = 2; // androidx.media3.common.Player.STATE_BUFFERING

    private static readonly float[] SpeedOptions = { 0.5f, 0.75f, 1.0f, 1.25f, 1.5f, 1.75f, 2.0f, 2.5f };

    private static readonly (int Mode, string Label)[] AspectModes =
    {
        (AspectRatioFrameLayout.ResizeModeFit, "Вписать"),
        (AspectRatioFrameLayout.ResizeModeZoom, "Заполнить"),
        (AspectRatioFrameLayout.ResizeModeFill, "Растянуть")
    };

    private ExonPlaybackController _playback = null!;
    private PlayerView _video = null!;
    private VideoGestureOverlayView _gestureOverlay = null!;

    private FrameLayout _controlsLayer = null!;
    private LinearLayout _topBar = null!;
    private FrameLayout _centerCluster = null!;
    private LinearLayout _bottomPanel = null!;

    private TextView _title = null!;
    private TextView _subtitle = null!;
    private ImageView _playPauseIcon = null!;
    private View _playPauseBtnHost = null!;
    private View _prevBtnHost = null!;
    private View _nextBtnHost = null!;
    private ProgressBar _bufferingSpinner = null!;

    private WaveformSeekBarView _waveform = null!;
    private TextView _scrubBubble = null!;
    private TextView _elapsedText = null!;
    private TextView _durationText = null!;
    private HorizontalScrollView _speedStrip = null!;
    private LinearLayout _speedChipRow = null!;
    private TextView _speedChip = null!;
    private TextView _aspectChipLabel = null!;

    private FrameLayout _lockOverlay = null!;

    private FrameLayout _hudLayer = null!;
    private LinearLayout _speedBoostBadge = null!;
    private TextView _speedBoostLabel = null!;
    private LinearLayout _leftSeekHud = null!;
    private TextView _leftSeekLabel = null!;
    private LinearLayout _rightSeekHud = null!;
    private TextView _rightSeekLabel = null!;
    private LinearLayout _meterHud = null!;
    private ImageView _meterIcon = null!;
    private TextView _meterValue = null!;
    private View _meterFill = null!;
    private FrameLayout _meterTrack = null!;
    private TextView _statusToastHud = null!;

    private readonly Handler _uiHandler = new(Looper.MainLooper!);
    private Action? _autoHideAction;
    private Action? _hideLockOverlayAction;
    private Action? _hideSeekHudAction;
    private Action? _hideMeterHudAction;
    private Action? _hideToastHudAction;
    private Action? _timeTickAction;

    private readonly System.Collections.Generic.List<(float Speed, TextView Chip)> _speedChips = new();
    private CancellationTokenSource? _waveformCts;
    private string? _loadedWaveformTrackId;
    private bool _hasShownVideoTrack;
    private bool _isStarted;
    private const int ENDED = 4;
    private const int SKIP_MS = 10_000;
    private bool _scrubbing;
    private bool Playing => _playback.Player.PlayWhenReady && _playback.Player.PlaybackState != ENDED;
    private TextView _clock = null!;
    private int _lastMinute = -1;
    private bool _controlsVisible = true;
    private bool _isLocked;
    private bool _speedMenuVisible;
    private bool _showRemainingTime;
    private int _aspectIndex;

    private bool _isBoostActive;
    private float _preBoostSpeed = 1.0f;

    private int _seekBurstAccumSec;
    private int _seekBurstSide;

    private float _brightnessNorm = -1f;
    private float _volumeNorm = -1f;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _playback = ExonApp.Services.Playback;
        OnBackPressedDispatcher.AddCallback(this, new VideoBackCallback(this));

        _autoHideAction = () =>
        {
            if (_controlsVisible && Playing && !IsInPictureInPictureMode && !_isLocked)
                SetControlsVisible(false, animate: true);
        };
        _hideLockOverlayAction = () => AnimateViewVisibility(_lockOverlay, false);
        _hideSeekHudAction = () =>
        {
            _seekBurstAccumSec = 0;
            _seekBurstSide = 0;
            AnimateViewVisibility(_leftSeekHud, false);
            AnimateViewVisibility(_rightSeekHud, false);
        };
        _hideMeterHudAction = () =>
        {
            _volumeNorm = -1f;
            _brightnessNorm = -1f;
            AnimateViewVisibility(_meterHud, false);
        };
        _hideToastHudAction = () => AnimateViewVisibility(_statusToastHud, false);
        _timeTickAction = OnTimeTick;

        FrameLayout root = new(this);
        root.SetBackgroundColor(ObsidianColors.BgCanvas);

        _video = new PlayerView(this)
        {
            UseController = false,
            ResizeMode = AspectModes[0].Mode
        };
        root.AddView(_video, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        _gestureOverlay = new VideoGestureOverlayView(this);
        WireGestureOverlay();
        root.AddView(_gestureOverlay, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        BuildControlsLayer(root);
        _gestureOverlay.BottomInset = () => _controlsVisible ? _bottomPanel.Height : 0;
        BuildLockOverlay(root);
        BuildHudLayer(root);

        SetContentView(root);
        ViewCompat.SetOnApplyWindowInsetsListener(root, new CinemaInsetsListener(
            this, _topBar, _bottomPanel, _centerCluster, _lockOverlay, _hudLayer));
        UpdatePresentation(IsInPictureInPictureMode);
    }

    private void BuildControlsLayer(FrameLayout root)
    {
        _controlsLayer = new FrameLayout(this) { Clickable = false, Focusable = false };
        root.AddView(_controlsLayer, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        BuildTopBar();
        BuildCenterTransport();
        BuildBottomPanel();
    }

    private void BuildTopBar()
    {
        _topBar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        _topBar.SetGravity(GravityFlags.CenterVertical);
        _topBar.Background = new GradientDrawable(
            GradientDrawable.Orientation.TopBottom,
            new[]
            {
                Color.Argb(220, 6, 9, 14).ToArgb(),
                Color.Argb(135, 6, 9, 14).ToArgb(),
                Color.Transparent.ToArgb()
            });

        Color glassFill = Color.Argb(135, 14, 20, 30);
        Color glassStroke = ObsidianColors.BorderSubtle;
        int strokePx = ObsidianUiFactory.Dp(this, 1);

        var (backHost, _, _) = ObsidianUiFactory.CreateCircleIconButton(
            this,
            Resource.Drawable.ic_chevron_left,
            visualSizeDp: 38,
            iconSizeDp: 20,
            fill: glassFill,
            stroke: glassStroke,
            strokeWidthPx: strokePx,
            iconTint: ObsidianColors.TextPrimary,
            contentDescription: GetString(Resource.String.back));
        backHost.Click += (_, _) => Finish();
        _topBar.AddView(backHost);

        LinearLayout titleStack = new(this) { Orientation = Orientation.Vertical };
        LinearLayout.LayoutParams titleLp = new(0, ViewGroup.LayoutParams.WrapContent, 1f)
        {
            MarginStart = Dp(8),
            MarginEnd = Dp(10)
        };
        _title = new TextView(this)
        {
            TextSize = 15f,
            Ellipsize = TextUtils.TruncateAt.End
        };
        _title.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _title.SetSingleLine(true);
        _title.SetTextColor(ObsidianColors.TextPrimary);
        titleStack.AddView(_title);

        _subtitle = new TextView(this)
        {
            TextSize = 12f,
            Ellipsize = TextUtils.TruncateAt.End,
            Visibility = ViewStates.Gone
        };
        _subtitle.SetSingleLine(true);
        _subtitle.SetTextColor(ObsidianColors.TextMuted);
        titleStack.AddView(_subtitle);
        _clock = new TextView(this) { TextSize = 11f };
        _clock.SetTextColor(ObsidianColors.TextMuted);
        titleStack.AddView(_clock);
        _topBar.AddView(titleStack, titleLp);
        titleStack.ContentDescription = GetString(Resource.String.audio_tracks);
        titleStack.Click += (_, _) => ShowTracks();

        LinearLayout rightActions = new(this) { Orientation = Orientation.Horizontal };
        rightActions.SetGravity(GravityFlags.CenterVertical);

        LinearLayout audioChip = CreateFrostedChip(
            Resource.Drawable.ic_headphones,
            "Звук",
            out _,
            contentDescription: GetString(Resource.String.audio_only));
        audioChip.SetMinimumHeight(Dp(48));
        audioChip.Click += (_, _) => Finish();
        rightActions.AddView(audioChip, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            MarginEnd = Dp(6)
        });

        if (IsPipSupported())
        {
            var (pipHost, _, _) = ObsidianUiFactory.CreateCircleIconButton(
                this,
                Resource.Drawable.ic_pip,
                visualSizeDp: 38,
                iconSizeDp: 19,
                fill: glassFill,
                stroke: glassStroke,
                strokeWidthPx: strokePx,
                iconTint: ObsidianColors.TextPrimary,
                contentDescription: "Картинка в картинке");
            pipHost.Click += (_, _) => EnterPip();
            rightActions.AddView(pipHost, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
            {
                MarginEnd = Dp(2)
            });
        }

        var (lockHost, _, _) = ObsidianUiFactory.CreateCircleIconButton(
            this,
            Resource.Drawable.ic_lock,
            visualSizeDp: 38,
            iconSizeDp: 18,
            fill: glassFill,
            stroke: glassStroke,
            strokeWidthPx: strokePx,
            iconTint: ObsidianColors.TextPrimary,
            contentDescription: "Заблокировать экран");
        lockHost.Click += (_, _) => ToggleLock(true);
        rightActions.AddView(lockHost);

        _topBar.AddView(rightActions);

        _controlsLayer.AddView(_topBar, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Top));
    }

    private void BuildCenterTransport()
    {
        _centerCluster = new FrameLayout(this) { Clickable = false, Focusable = false };

        LinearLayout row = new(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.Center);

        Color secondaryFill = Color.Argb(150, 14, 20, 30);
        Color subtleStroke = Color.Argb(45, 255, 255, 255);
        int strokePx = Dp(1);

        var (prevHost, _, _) = ObsidianUiFactory.CreateCircleIconButton(
            this,
            Resource.Drawable.ic_skip_prev,
            visualSizeDp: 42,
            iconSizeDp: 20,
            fill: secondaryFill,
            stroke: subtleStroke,
            strokeWidthPx: strokePx,
            iconTint: ObsidianColors.TextPrimary,
            contentDescription: GetString(Resource.String.previous_track));
        prevHost.Click += (_, _) =>
        {
            if (!_playback.CanSkipPrevious())
                return;
            _playback.SkipPrevious();
            ScheduleAutoHide();
        };
        _prevBtnHost = prevHost;
        row.AddView(prevHost, CenterGapLp(endDp: 8));

        var (rewHost, _, _) = ObsidianUiFactory.CreateCircleIconButton(
            this,
            Resource.Drawable.ic_rewind_10,
            visualSizeDp: 46,
            iconSizeDp: 22,
            fill: secondaryFill,
            stroke: subtleStroke,
            strokeWidthPx: strokePx,
            iconTint: ObsidianColors.TextPrimary,
            contentDescription: "Назад на 10 секунд");
        rewHost.Click += (_, _) =>
        {
            SeekRelative(-10_000L, showHud: true);
            ScheduleAutoHide();
        };
        row.AddView(rewHost, CenterGapLp(endDp: 14));

        FrameLayout playWrap = new(this);
        var (playHost, playIcon, playTouchSize) = ObsidianUiFactory.CreateCircleIconButton(
            this,
            Resource.Drawable.ic_play,
            visualSizeDp: 66,
            iconSizeDp: 30,
            fill: Color.Argb(205, 14, 20, 30),
            stroke: ObsidianColors.WithAlpha(ObsidianColors.AccentYouTube, 150),
            strokeWidthPx: Dp(1.5f),
            iconTint: ObsidianColors.AccentYouTube,
            contentDescription: "Воспроизвести или пауза",
            minTouchDp: 72);
        playHost.Click += (_, _) =>
        {
            _playback.TogglePlayPause();
            UpdatePlayPauseState();
            ScheduleAutoHide();
        };
        _playPauseBtnHost = playHost;
        _playPauseIcon = playIcon;
        playWrap.AddView(playHost, new FrameLayout.LayoutParams(playTouchSize, playTouchSize, GravityFlags.Center));

        _bufferingSpinner = new ProgressBar(this)
        {
            Indeterminate = true,
            Visibility = ViewStates.Gone,
            Clickable = false
        };
        _bufferingSpinner.IndeterminateTintList = global::Android.Content.Res.ColorStateList.ValueOf(
            ObsidianColors.AccentYouTube);
        playWrap.AddView(_bufferingSpinner, new FrameLayout.LayoutParams(Dp(74), Dp(74), GravityFlags.Center));

        row.AddView(playWrap, CenterGapLp(endDp: 14));

        var (fwdHost, _, _) = ObsidianUiFactory.CreateCircleIconButton(
            this,
            Resource.Drawable.ic_forward_10,
            visualSizeDp: 46,
            iconSizeDp: 22,
            fill: secondaryFill,
            stroke: subtleStroke,
            strokeWidthPx: strokePx,
            iconTint: ObsidianColors.TextPrimary,
            contentDescription: "Вперёд на 10 секунд");
        fwdHost.Click += (_, _) =>
        {
            SeekRelative(10_000L, showHud: true);
            ScheduleAutoHide();
        };
        row.AddView(fwdHost, CenterGapLp(endDp: 8));

        var (nextHost, _, _) = ObsidianUiFactory.CreateCircleIconButton(
            this,
            Resource.Drawable.ic_skip_next,
            visualSizeDp: 42,
            iconSizeDp: 20,
            fill: secondaryFill,
            stroke: subtleStroke,
            strokeWidthPx: strokePx,
            iconTint: ObsidianColors.TextPrimary,
            contentDescription: GetString(Resource.String.next_track));
        nextHost.Click += (_, _) =>
        {
            if (!_playback.CanSkipNext())
                return;
            _playback.SkipNext();
            ScheduleAutoHide();
        };
        _nextBtnHost = nextHost;
        row.AddView(nextHost);

        _centerCluster.AddView(row, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Center));

        _controlsLayer.AddView(_centerCluster, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Center));
    }

    private void BuildBottomPanel()
    {
        _bottomPanel = new LinearLayout(this) { Orientation = Orientation.Vertical };
        _bottomPanel.SetClipChildren(false);
        _bottomPanel.SetClipToPadding(false);
        _bottomPanel.Background = new GradientDrawable(
            GradientDrawable.Orientation.TopBottom,
            new[]
            {
                Color.Transparent.ToArgb(),
                Color.Argb(150, 6, 9, 14).ToArgb(),
                Color.Argb(236, 6, 9, 14).ToArgb()
            });

        FrameLayout scrubContainer = new(this)
        {
            Visibility = ViewStates.Gone
        };
        scrubContainer.SetClipChildren(false);
        _scrubBubble = new TextView(this)
        {
            TextSize = 12f
        };
        _scrubBubble.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _scrubBubble.SetTextColor(ObsidianColors.TextPrimary);
        _scrubBubble.SetPadding(Dp(10), Dp(4), Dp(10), Dp(4));
        _scrubBubble.Background = ObsidianColors.RoundedRect(
            Color.Argb(230, 14, 20, 30),
            Dp(10),
            ObsidianColors.WithAlpha(ObsidianColors.AccentYouTube, 180),
            Dp(1));
        scrubContainer.AddView(_scrubBubble, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        _bottomPanel.AddView(scrubContainer, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = Dp(4)
        });

        _speedStrip = new HorizontalScrollView(this)
        {
            HorizontalScrollBarEnabled = false,
            Visibility = ViewStates.Gone
        };
        _speedChipRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        _speedChipRow.SetGravity(GravityFlags.CenterVertical);
        foreach (float speed in SpeedOptions)
        {
            TextView chip = new(this)
            {
                Text = FormatSpeed(speed),
                TextSize = 12f
            };
            chip.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
            chip.SetPadding(Dp(12), Dp(7), Dp(12), Dp(7));
            _speedChips.Add((speed, chip));
            chip.Click += (_, _) =>
            {
                _playback.SetPlaybackSpeed(speed);
                _speedMenuVisible = false;
                _speedStrip.Visibility = ViewStates.Gone;
                RefreshSpeedUi();
                ScheduleAutoHide();
            };
            _speedChipRow.AddView(chip, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
            {
                MarginEnd = Dp(6)
            });
        }
        _speedStrip.AddView(_speedChipRow);
        _bottomPanel.AddView(_speedStrip, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = Dp(6)
        });

        _waveform = new WaveformSeekBarView(this);
        _waveform.SetAccentColor(ObsidianColors.AccentYouTube);
        _waveform.SetUnplayedColor(Color.Argb(88, 203, 213, 225));
        _waveform.BindPositionProvider(() => _playback.GetLiveProgress());
        _waveform.UserSeekRequested += posMs =>
        {
            _playback.SeekTo(posMs);
            RefreshTimeLabels();
            ScheduleAutoHide();
        };
        _waveform.ScrubFractionChanged += (previewMs, fraction, isScrubbing) =>
        {
            _scrubbing = isScrubbing;
            _elapsedText.Text = FormatDuration(previewMs);
            if (!isScrubbing)
            {
                scrubContainer.Visibility = ViewStates.Gone;
                ScheduleAutoHide();
                return;
            }

            _uiHandler.RemoveCallbacks(_autoHideAction!);
            long durationMs = Math.Max(1L, _playback.GetLiveProgress().DurationMs);
            _scrubBubble.Text = $"{FormatDuration(previewMs)} / {FormatDuration(durationMs)}";
            if (scrubContainer.Visibility != ViewStates.Visible)
            {
                scrubContainer.Visibility = ViewStates.Visible;
                _scrubBubble.ScaleX = _scrubBubble.ScaleY = 0.8f;
                _scrubBubble.Alpha = 0;
                _scrubBubble.Animate()?.ScaleX(1).ScaleY(1).Alpha(1).SetDuration(120)
                    .SetInterpolator(new global::Android.Views.Animations.OvershootInterpolator()).Start();
            }
            int trackWidth = Math.Max(1, _waveform.Width);
            _scrubBubble.Measure(
                View.MeasureSpec.MakeMeasureSpec(trackWidth, MeasureSpecMode.AtMost),
                View.MeasureSpec.MakeMeasureSpec(Dp(40), MeasureSpecMode.AtMost));
            float rawX = fraction * trackWidth - (_scrubBubble.MeasuredWidth * 0.5f);
            _scrubBubble.TranslationX = Math.Clamp(rawX, 0f, Math.Max(0f, trackWidth - _scrubBubble.MeasuredWidth));
        };
        _bottomPanel.AddView(_waveform, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, Dp(42)));

        LinearLayout utilityRow = new(this) { Orientation = Orientation.Horizontal };
        utilityRow.SetGravity(GravityFlags.CenterVertical);

        _elapsedText = new TextView(this)
        {
            Text = "0:00",
            TextSize = 12f
        };
        _elapsedText.SetTextColor(ObsidianColors.TextPrimary);
        _elapsedText.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        utilityRow.AddView(_elapsedText);

        TextView slash = new(this)
        {
            Text = " / ",
            TextSize = 12f
        };
        slash.SetTextColor(ObsidianColors.TextMuted);
        utilityRow.AddView(slash);

        _durationText = new TextView(this)
        {
            Text = "0:00",
            TextSize = 12f,
            Clickable = true
        };
        _durationText.SetTextColor(ObsidianColors.TextMuted);
        _durationText.SetPadding(Dp(2), Dp(6), Dp(8), Dp(6));
        _durationText.Click += (_, _) =>
        {
            _showRemainingTime = !_showRemainingTime;
            RefreshTimeLabels();
            ScheduleAutoHide();
        };
        utilityRow.AddView(_durationText);

        View spacer = new(this);
        utilityRow.AddView(spacer, new LinearLayout.LayoutParams(0, 1, 1f));

        _speedChip = new TextView(this)
        {
            Text = "1x",
            TextSize = 12f,
            Clickable = true
        };
        _speedChip.SetMinimumHeight(Dp(48));
        _speedChip.SetMinimumWidth(Dp(48));
        _speedChip.Gravity = GravityFlags.Center;
        _speedChip.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _speedChip.SetPadding(Dp(10), Dp(6), Dp(10), Dp(6));
        _speedChip.Click += (_, _) =>
        {
            _speedMenuVisible = !_speedMenuVisible;
            _speedStrip.Visibility = _speedMenuVisible ? ViewStates.Visible : ViewStates.Gone;
            RefreshSpeedUi();
            ScheduleAutoHide();
        };
        utilityRow.AddView(_speedChip, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            MarginEnd = Dp(6)
        });

        LinearLayout aspectChip = CreateFrostedChip(
            Resource.Drawable.ic_aspect,
            AspectModes[0].Label,
            out _aspectChipLabel,
            contentDescription: "Масштаб видео");
        aspectChip.SetMinimumHeight(Dp(48));
        aspectChip.Click += (_, _) =>
        {
            CycleAspectMode();
            ScheduleAutoHide();
        };
        utilityRow.AddView(aspectChip, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            MarginEnd = Dp(4)
        });

        var (rotateHost, _, _) = ObsidianUiFactory.CreateCircleIconButton(
            this,
            Resource.Drawable.ic_rotate,
            visualSizeDp: 34,
            iconSizeDp: 17,
            fill: Color.Argb(135, 14, 20, 30),
            stroke: ObsidianColors.BorderSubtle,
            strokeWidthPx: Dp(1),
            iconTint: ObsidianColors.TextPrimary,
            contentDescription: GetString(Resource.String.screen_rotate),
            minTouchDp: 48);
        rotateHost.Click += (_, _) =>
        {
            ToggleOrientation();
            ScheduleAutoHide();
        };
        utilityRow.AddView(rotateHost);

        _bottomPanel.AddView(utilityRow, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = Dp(4)
        });

        _controlsLayer.AddView(_bottomPanel, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom));

        RefreshSpeedUi();
    }

    private void BuildLockOverlay(FrameLayout root)
    {
        _lockOverlay = new FrameLayout(this)
        {
            Visibility = ViewStates.Gone,
            Clickable = false
        };

        LinearLayout unlockPill = CreateFrostedChip(
            Resource.Drawable.ic_unlock,
            GetString(Resource.String.unlock),
            out _,
            contentDescription: "Разблокировать экран",
            horizontalPadDp: 16,
            verticalPadDp: 10,
            accentStroke: true);
        unlockPill.Click += (_, _) => ToggleLock(false);
        _lockOverlay.AddView(unlockPill, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.Bottom | GravityFlags.CenterHorizontal));

        root.AddView(_lockOverlay, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
    }

    private void BuildHudLayer(FrameLayout root)
    {
        _hudLayer = new FrameLayout(this) { Clickable = false, Focusable = false };

        _speedBoostBadge = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            Visibility = ViewStates.Gone
        };
        _speedBoostBadge.SetGravity(GravityFlags.CenterVertical);
        _speedBoostBadge.SetPadding(Dp(14), Dp(6), Dp(14), Dp(6));
        _speedBoostBadge.Background = ObsidianColors.RoundedRect(
            Color.Argb(220, 14, 20, 30),
            Dp(18),
            ObsidianColors.WithAlpha(ObsidianColors.AccentYouTube, 190),
            Dp(1));
        _speedBoostLabel = new TextView(this)
        {
            Text = "2.0x ускорение",
            TextSize = 13f
        };
        _speedBoostLabel.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _speedBoostLabel.SetTextColor(ObsidianColors.AccentYouTube);
        _speedBoostBadge.AddView(_speedBoostLabel);
        _hudLayer.AddView(_speedBoostBadge, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.Top | GravityFlags.CenterHorizontal)
        {
            TopMargin = Dp(44)
        });

        (_leftSeekHud, _leftSeekLabel) = BuildSeekBurstPill(Resource.Drawable.ic_rewind_10, "-10 сек");
        _hudLayer.AddView(_leftSeekHud, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.Start | GravityFlags.CenterVertical)
        {
            MarginStart = Dp(36)
        });

        (_rightSeekHud, _rightSeekLabel) = BuildSeekBurstPill(Resource.Drawable.ic_forward_10, "+10 сек");
        _hudLayer.AddView(_rightSeekHud, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.End | GravityFlags.CenterVertical)
        {
            MarginEnd = Dp(36)
        });

        _meterHud = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone
        };
        _meterHud.SetGravity(GravityFlags.CenterHorizontal);
        _meterHud.SetPadding(Dp(18), Dp(12), Dp(18), Dp(14));
        _meterHud.Background = ObsidianColors.RoundedRect(
            Color.Argb(215, 14, 20, 30),
            Dp(18),
            ObsidianColors.BorderSubtle,
            Dp(1));

        LinearLayout meterHeader = new(this) { Orientation = Orientation.Horizontal };
        meterHeader.SetGravity(GravityFlags.CenterVertical);
        _meterIcon = new ImageView(this);
        _meterIcon.SetColorFilter(ObsidianColors.AccentYouTube, PorterDuff.Mode.SrcIn);
        meterHeader.AddView(_meterIcon, new LinearLayout.LayoutParams(Dp(18), Dp(18)) { MarginEnd = Dp(8) });

        _meterValue = new TextView(this)
        {
            Text = "50%",
            TextSize = 14f
        };
        _meterValue.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _meterValue.SetTextColor(ObsidianColors.TextPrimary);
        meterHeader.AddView(_meterValue);
        _meterHud.AddView(meterHeader, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = Dp(8)
        });

        _meterTrack = new FrameLayout(this);
        _meterTrack.Background = ObsidianColors.RoundedRect(Color.Argb(75, 255, 255, 255), Dp(3));
        _meterFill = new View(this);
        _meterFill.Background = ObsidianColors.RoundedRect(ObsidianColors.AccentYouTube, Dp(3));
        _meterTrack.AddView(_meterFill, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        _meterHud.AddView(_meterTrack, new LinearLayout.LayoutParams(Dp(126), Dp(5)));

        _hudLayer.AddView(_meterHud, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Center));

        _statusToastHud = new TextView(this)
        {
            TextSize = 12f,
            Visibility = ViewStates.Gone
        };
        _statusToastHud.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _statusToastHud.SetTextColor(ObsidianColors.TextPrimary);
        _statusToastHud.SetPadding(Dp(14), Dp(7), Dp(14), Dp(7));
        _statusToastHud.Background = ObsidianColors.RoundedRect(
            Color.Argb(220, 14, 20, 30),
            Dp(16),
            ObsidianColors.BorderSubtle,
            Dp(1));
        _hudLayer.AddView(_statusToastHud, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.Top | GravityFlags.CenterHorizontal)
        {
            TopMargin = Dp(92)
        });

        root.AddView(_hudLayer, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
    }

    private (LinearLayout Pill, TextView Label) BuildSeekBurstPill(int iconRes, string initialText)
    {
        LinearLayout pill = new(this)
        {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone
        };
        pill.SetGravity(GravityFlags.CenterHorizontal);
        pill.SetPadding(Dp(18), Dp(12), Dp(18), Dp(12));
        pill.Background = ObsidianColors.RoundedRect(
            Color.Argb(205, 14, 20, 30),
            Dp(20),
            ObsidianColors.WithAlpha(ObsidianColors.AccentYouTube, 110),
            Dp(1));

        ImageView icon = new(this);
        icon.SetImageResource(iconRes);
        icon.SetColorFilter(ObsidianColors.AccentYouTube, PorterDuff.Mode.SrcIn);
        pill.AddView(icon, new LinearLayout.LayoutParams(Dp(24), Dp(24)) { BottomMargin = Dp(4) });

        TextView label = new(this)
        {
            Text = initialText,
            TextSize = 13f
        };
        label.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        label.SetTextColor(ObsidianColors.TextPrimary);
        pill.AddView(label);
        return (pill, label);
    }

    private LinearLayout CreateFrostedChip(
        int iconRes,
        string text,
        out TextView labelView,
        string contentDescription,
        int horizontalPadDp = 11,
        int verticalPadDp = 7,
        bool accentStroke = false)
    {
        LinearLayout chip = new(this)
        {
            Orientation = Orientation.Horizontal,
            Clickable = true,
            Focusable = true,
            ContentDescription = contentDescription
        };
        chip.SetGravity(GravityFlags.CenterVertical);
        chip.SetPadding(Dp(horizontalPadDp), Dp(verticalPadDp), Dp(horizontalPadDp), Dp(verticalPadDp));
        chip.Background = ObsidianUiFactory.WithRipple(
            ObsidianColors.RoundedRect(
                Color.Argb(150, 14, 20, 30),
                Dp(18),
                accentStroke
                    ? ObsidianColors.WithAlpha(ObsidianColors.AccentYouTube, 160)
                    : ObsidianColors.BorderSubtle,
                Dp(1)));

        ImageView icon = new(this);
        icon.SetImageResource(iconRes);
        icon.SetColorFilter(
            accentStroke ? ObsidianColors.AccentYouTube : ObsidianColors.TextPrimary,
            PorterDuff.Mode.SrcIn);
        chip.AddView(icon, new LinearLayout.LayoutParams(Dp(15), Dp(15)) { MarginEnd = Dp(6) });

        labelView = new TextView(this)
        {
            Text = text,
            TextSize = 12f
        };
        labelView.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        labelView.SetTextColor(ObsidianColors.TextPrimary);
        chip.AddView(labelView);
        return chip;
    }

    private void WireGestureOverlay()
    {
        _gestureOverlay.SingleTap += () =>
        {
            if (IsInPictureInPictureMode)
                return;

            if (_isLocked)
            {
                ShowLockOverlayTemporarily();
                return;
            }

            SetControlsVisible(!_controlsVisible, animate: true);
        };

        _gestureOverlay.DoubleTapSeekRequested += deltaSec =>
        {
            if (_isLocked || IsInPictureInPictureMode)
                return;

            SeekRelative(deltaSec * 1000L, showHud: true);
            if (_controlsVisible)
                ScheduleAutoHide();
        };

        _gestureOverlay.SpeedBoostHoldChanged += active =>
        {
            if (IsInPictureInPictureMode)
                return;

            if (active && !_isLocked)
            {
                if (_isBoostActive)
                    return;

                _preBoostSpeed = _playback.PlaybackSpeed;
                float boostTarget = _preBoostSpeed >= 1.99f ? 2.5f : 2.0f;
                _isBoostActive = true;
                _playback.SetTemporarySpeedBoost(boostTarget);
                _speedBoostLabel.Text = $"{boostTarget.ToString("0.##", CultureInfo.InvariantCulture)}x ускорение";
                AnimateViewVisibility(_speedBoostBadge, true);
            }
            else
            {
                EndSpeedBoost();
            }
        };

        _gestureOverlay.BrightnessDragDelta += delta =>
        {
            if (_isLocked || IsInPictureInPictureMode)
                return;

            ApplyBrightnessDelta(delta);
        };

        _gestureOverlay.VolumeDragDelta += delta =>
        {
            if (_isLocked || IsInPictureInPictureMode)
                return;

            ApplyVolumeDelta(delta);
        };

        _gestureOverlay.VerticalGestureEnded += () =>
        {
            _uiHandler.RemoveCallbacks(_hideMeterHudAction!);
            _uiHandler.PostDelayed(_hideMeterHudAction!, MeterHudHideDelayMs);
        };

        _gestureOverlay.PinchZoomRequested += zoomIn =>
        {
            if (_isLocked || IsInPictureInPictureMode)
                return;

            int targetIndex = zoomIn ? 1 : 0;
            if (_aspectIndex != targetIndex)
            {
                ApplyAspectMode(targetIndex);
            }
            ShowStatusToast(AspectModes[targetIndex].Label);
        };
    }

    protected override void OnStart()
    {
        base.OnStart();
        _isStarted = true;
        if (!UpdateCurrentTrack())
            return;

        _playback.StateChanged += OnPlaybackStateChanged;
        _playback.Player.AddListener(this);
        _video.Player = _playback.Player;
        _playback.SetVideoSurfaceVisible(true);
        _waveform.SetHostActive(true);

        RefreshPlaybackControls();
        RefreshSpeedUi();
        RefreshTimeLabels();
        UpdatePipParamsIfSupported();

        if (_controlsVisible && !IsInPictureInPictureMode)
        {
            StartTimeTick();
            ScheduleAutoHide();
        }
    }

    protected override void OnUserLeaveHint()
    {
        base.OnUserLeaveHint();
        if (!OperatingSystem.IsAndroidVersionAtLeast(31)
            && !IsInPictureInPictureMode
            && _playback.Player.IsPlaying
            && IsPipSupported()
            && _playback.CurrentTrack is { Section: MediaSection.YouTube, HasLocalVideo: true })
        {
            EnterPip(showErrorToast: false);
        }
    }

    protected override void OnStop()
    {
        _isStarted = false;
        EndSpeedBoost();
        _uiHandler.RemoveCallbacksAndMessages(null);
        _playback.StateChanged -= OnPlaybackStateChanged;
        _playback.Player.RemoveListener(this);
        _playback.SetVideoSurfaceVisible(false);
        _waveform.SetHostActive(false);
        _video.Player = null;
        _playback.FlushPersistState();
        base.OnStop();
    }

    protected override void OnDestroy()
    {
        _uiHandler.RemoveCallbacksAndMessages(null);
        _waveformCts?.Cancel();
        _waveformCts?.Dispose();
        _waveformCts = null;
        base.OnDestroy();
    }

    public override void OnPictureInPictureModeChanged(bool isInPictureInPictureMode, Configuration? newConfig)
    {
        base.OnPictureInPictureModeChanged(isInPictureInPictureMode, newConfig);
        if (isInPictureInPictureMode)
            EndSpeedBoost();
        UpdatePresentation(isInPictureInPictureMode);
    }

    public void OnVideoSizeChanged(VideoSize? videoSize)
    {
        if (videoSize is { Width: > 0, Height: > 0 })
        {
            RunOnUiThread(() =>
            {
                if (IsFinishing || IsDestroyed)
                    return;

                UpdateSubtitleForTrack(_playback.CurrentTrack, videoSize);
                if (IsPipSupported())
                    UpdatePipParamsIfSupported();
            });
        }
    }

    private void OnPlaybackStateChanged()
    {
        RunOnUiThread(() =>
        {
            if (IsFinishing || IsDestroyed)
                return;

            if (UpdateCurrentTrack())
            {
                if (_playback.Player.PlaybackState == ENDED && !_isLocked && !IsInPictureInPictureMode && !_controlsVisible)
                {
                    SetControlsVisible(true, true);
                }
                RefreshPlaybackControls();
                RefreshSpeedUi();
                RefreshTimeLabels();
                UpdatePipParamsIfSupported();
            }
        });
    }

    private bool UpdateCurrentTrack()
    {
        TrackDescriptor? track = _playback.CurrentTrack;
        if (track is not { Section: MediaSection.YouTube, HasLocalVideo: true })
        {
            if (_hasShownVideoTrack && !IsFinishing)
            {
                Toast.MakeText(
                    this,
                    "Следующий трек без видео — воспроизведение продолжается в аудиорежиме",
                    ToastLength.Short)?.Show();
            }
            Finish();
            return false;
        }

        _hasShownVideoTrack = true;
        _title.Text = track.Title;
        UpdateSubtitleForTrack(track, _playback.Player.VideoSize);
        _video.KeepScreenOn = Playing;
        LoadWaveformForTrack(track);
        return true;
    }

    private void UpdateSubtitleForTrack(TrackDescriptor? track, VideoSize? videoSize)
    {
        if (track is null)
        {
            _subtitle.Visibility = ViewStates.Gone;
            return;
        }

        string artist = string.IsNullOrWhiteSpace(track.Artist) ? "" : track.Artist.Trim();
        string quality = videoSize is { Width: > 0, Height: > 0 }
            ? $"{Math.Min(videoSize.Width, videoSize.Height)}p"
            : "";

        string combined = (artist.Length > 0, quality.Length > 0) switch
        {
            (true, true) => $"{artist} • {quality}",
            (true, false) => artist,
            (false, true) => quality,
            _ => ""
        };

        if (combined.Length == 0)
        {
            _subtitle.Visibility = ViewStates.Gone;
        }
        else
        {
            _subtitle.Text = combined;
            _subtitle.Visibility = ViewStates.Visible;
        }
    }

    private void LoadWaveformForTrack(TrackDescriptor track)
    {
        if (string.Equals(_loadedWaveformTrackId, track.Id, StringComparison.Ordinal))
            return;

        EndSpeedBoost();
        _loadedWaveformTrackId = track.Id;
        _waveform.SetWaveform(null);

        _waveformCts?.Cancel();
        _waveformCts?.Dispose();
        CancellationTokenSource cts = new();
        _waveformCts = cts;
        CancellationToken ct = cts.Token;

        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                TrackAudioProfile? profile = await ExonApp.Services.WaveformExtractor
                    .GetOrExtractAsync(track, ct)
                    .ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                    return;

                RunOnUiThread(() =>
                {
                    if (ct.IsCancellationRequested || IsFinishing || IsDestroyed)
                        return;
                    if (string.Equals(_loadedWaveformTrackId, track.Id, StringComparison.Ordinal))
                        _waveform.SetWaveform(profile?.WaveformPeaks);
                });
            }
            catch (System.OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                ExonLog.Warn("Playback", $"Video waveform extraction failed for {track.Id}", ex);
            }
        }, ct);
    }

    private void RefreshPlaybackControls()
    {
        UpdatePlayPauseState();

        bool canPrev = _playback.CanSkipPrevious();
        _prevBtnHost.Enabled = canPrev;
        _prevBtnHost.Alpha = canPrev ? 1f : 0.34f;

        bool canNext = _playback.CanSkipNext();
        _nextBtnHost.Enabled = canNext;
        _nextBtnHost.Alpha = canNext ? 1f : 0.34f;

        _video.KeepScreenOn = Playing;
    }

    private void UpdatePlayPauseState()
    {
        bool isPlaying = Playing;
        bool isBuffering = _playback.Player.PlaybackState == PlayerStateBuffering;

        _playPauseIcon.SetImageResource(isPlaying ? Resource.Drawable.ic_pause : Resource.Drawable.ic_play);
        _bufferingSpinner.Visibility = isBuffering ? ViewStates.Visible : ViewStates.Gone;
    }

    private void RefreshSpeedUi()
    {
        float active = _isBoostActive ? _preBoostSpeed : _playback.PlaybackSpeed;
        _speedChip.Text = FormatSpeed(active);

        bool nonDefault = Math.Abs(active - 1.0f) > 0.02f;
        _speedChip.SetTextColor(nonDefault ? ObsidianColors.AccentYouTube : ObsidianColors.TextPrimary);
        _speedChip.Background = ObsidianUiFactory.WithRipple(ObsidianColors.RoundedRect(
            nonDefault
                ? ObsidianColors.WithAlpha(ObsidianColors.AccentYouTube, 44)
                : Color.Argb(150, 14, 20, 30),
            Dp(18),
            nonDefault
                ? ObsidianColors.WithAlpha(ObsidianColors.AccentYouTube, 180)
                : ObsidianColors.BorderSubtle,
            Dp(1)));

        foreach (var (chipSpeed, chip) in _speedChips)
        {
            bool selected = Math.Abs(chipSpeed - active) < 0.02f;
            chip.SetTextColor(selected ? ObsidianColors.AccentYouTube : ObsidianColors.TextPrimary);
            chip.Background = ObsidianUiFactory.WithRipple(ObsidianColors.RoundedRect(
                selected
                    ? ObsidianColors.WithAlpha(ObsidianColors.AccentYouTube, 48)
                    : Color.Argb(150, 14, 20, 30),
                Dp(16),
                selected
                    ? ObsidianColors.WithAlpha(ObsidianColors.AccentYouTube, 190)
                    : ObsidianColors.BorderSubtle,
                Dp(1)));
        }
    }

    private void RefreshTimeLabels()
    {
        var (positionMs, durationMs, _) = _playback.GetLiveProgress();
        long safeDuration = Math.Max(0L, durationMs);
        long safePosition = Math.Clamp(positionMs, 0L, safeDuration > 0 ? safeDuration : long.MaxValue);

        if (!_scrubbing)
        {
            _elapsedText.Text = FormatDuration(safePosition);
        }
        DateTime now = DateTime.Now;
        if (_lastMinute != now.Minute)
        {
            _lastMinute = now.Minute;
            BatteryManager? battery = GetSystemService(BatteryService) as BatteryManager;
            int charge = battery?.GetIntProperty((int)BatteryProperty.Capacity) ?? -1;
            _clock.Text = charge is >= 0 and <= 100 ? $"{now:HH:mm}   {charge}%" : $"{now:HH:mm}";
        }
        if (_showRemainingTime && safeDuration > 0)
        {
            _durationText.Text = $"-{FormatDuration(Math.Max(0L, safeDuration - safePosition))}";
        }
        else
        {
            _durationText.Text = FormatDuration(safeDuration);
        }
    }

    private void OnTimeTick()
    {
        if (!_isStarted || IsFinishing || IsDestroyed || !_controlsVisible || IsInPictureInPictureMode)
            return;

        RefreshTimeLabels();
        UpdatePlayPauseState();
        _uiHandler.PostDelayed(_timeTickAction!, TimeTickIntervalMs);
    }

    private void StartTimeTick()
    {
        _uiHandler.RemoveCallbacks(_timeTickAction!);
        _uiHandler.Post(_timeTickAction!);
    }

    private void SeekRelative(long deltaMs, bool showHud)
    {
        var (positionMs, durationMs, _) = _playback.GetLiveProgress();
        long maxPos = durationMs > 0 ? durationMs : long.MaxValue;
        long target = Math.Clamp(positionMs + deltaMs, 0L, maxPos);
        _playback.SeekTo(target);
        RefreshTimeLabels();

        if (!showHud || deltaMs == 0)
            return;

        int side = deltaMs > 0 ? 1 : -1;
        GradientDrawable arc = new();
        arc.SetShape(ShapeType.Oval);
        arc.SetColor(Color.Argb(65, 255, 255, 255));
        View flash = new(this) { Background = arc, ScaleX = 0.4f, ScaleY = 0.6f };
        int width = _hudLayer.Width;
        _hudLayer.AddView(flash, 0, new FrameLayout.LayoutParams(width, _hudLayer.Height, GravityFlags.Center)
        {
            LeftMargin = side < 0 ? -width / 2 : width / 2,
            RightMargin = side < 0 ? width / 2 : -width / 2
        });
        flash.Animate()?.ScaleX(1f).ScaleY(1.3f).Alpha(0f).SetDuration(320)
            .WithEndAction(new Java.Lang.Runnable(() => _hudLayer.RemoveView(flash))).Start();
        if (_seekBurstSide != side)
        {
            _seekBurstSide = side;
            _seekBurstAccumSec = 0;
        }
        _seekBurstAccumSec += (int)Math.Round(Math.Abs(deltaMs) / 1000.0);

        if (side < 0)
        {
            _leftSeekLabel.Text = $"-{_seekBurstAccumSec} сек";
            AnimateViewVisibility(_rightSeekHud, false);
            AnimateViewVisibility(_leftSeekHud, true);
        }
        else
        {
            _rightSeekLabel.Text = $"+{_seekBurstAccumSec} сек";
            AnimateViewVisibility(_leftSeekHud, false);
            AnimateViewVisibility(_rightSeekHud, true);
        }

        _uiHandler.RemoveCallbacks(_hideSeekHudAction!);
        _uiHandler.PostDelayed(_hideSeekHudAction!, SeekHudResetDelayMs);
    }

    private void ApplyBrightnessDelta(float delta)
    {
        if (Window is not Window window)
            return;

        WindowManagerLayoutParams? lp = window.Attributes;
        if (lp is null)
            return;

        if (_brightnessNorm < 0f)
        {
            float current = lp.ScreenBrightness;
            if (current < 0f)
            {
                current = 0.5f;
            }
            _brightnessNorm = Math.Clamp(current, 0.01f, 1f);
        }

        _brightnessNorm = Math.Clamp(_brightnessNorm + delta, 0.01f, 1f);
        lp.ScreenBrightness = _brightnessNorm;
        window.Attributes = lp;

        ShowMeterHud(Resource.Drawable.ic_sun, _brightnessNorm);
    }

    private void ApplyVolumeDelta(float delta)
    {
        if (GetSystemService(AudioService) is not AudioManager audio)
            return;

        int maxVol = audio.GetStreamMaxVolume(AudioStream.Music);
        if (maxVol <= 0)
            return;

        if (_volumeNorm < 0f)
        {
            int curVol = audio.GetStreamVolume(AudioStream.Music);
            _volumeNorm = Math.Clamp(curVol / (float)maxVol, 0f, 1f);
        }

        _volumeNorm = Math.Clamp(_volumeNorm + delta, 0f, 1f);
        int targetVol = Math.Clamp((int)MathF.Round(_volumeNorm * maxVol), 0, maxVol);
        audio.SetStreamVolume(AudioStream.Music, targetVol, 0);

        ShowMeterHud(Resource.Drawable.ic_volume, targetVol / (float)maxVol);
    }

    private void ShowMeterHud(int iconRes, float normalized)
    {
        float clamped = Math.Clamp(normalized, 0f, 1f);
        _meterIcon.SetImageResource(iconRes);
        _meterValue.Text = $"{(int)MathF.Round(clamped * 100f)}%";

        _meterFill.PivotX = 0;
        _meterFill.Animate()?.ScaleX(clamped).SetDuration(80L).Start();
        _uiHandler.RemoveCallbacks(_hideMeterHudAction!);
        AnimateViewVisibility(_meterHud, true);
    }

    private void ShowStatusToast(string text)
    {
        _statusToastHud.Text = text;
        _uiHandler.RemoveCallbacks(_hideToastHudAction!);
        AnimateViewVisibility(_statusToastHud, true);
        _uiHandler.PostDelayed(_hideToastHudAction!, 1400L);
    }

    private void EndSpeedBoost()
    {
        if (!_isBoostActive)
            return;

        _isBoostActive = false;
        _playback.SetTemporarySpeedBoost(null);
        RefreshSpeedUi();
        AnimateViewVisibility(_speedBoostBadge, false);
    }

    private void CycleAspectMode()
    {
        int next = (_aspectIndex + 1) % AspectModes.Length;
        ApplyAspectMode(next);
        ShowStatusToast(AspectModes[next].Label);
    }

    private void ApplyAspectMode(int index)
    {
        _aspectIndex = Math.Clamp(index, 0, AspectModes.Length - 1);
        _video.ResizeMode = AspectModes[_aspectIndex].Mode;
        _aspectChipLabel.Text = AspectModes[_aspectIndex].Label;
    }

    private sealed class VideoBackCallback(VideoPlayerActivity owner) : AndroidX.Activity.OnBackPressedCallback(true)
    {
        public override void HandleOnBackPressed()
        {
            if (owner._isLocked)
            {
                owner.ShowLockOverlayTemporarily();
                return;
            }
            owner.Finish();
        }
    }

    private void ShowTracks()
    {
        List<string> labels = ["Автовыбор звука", "Отключить субтитры"];
        List<TrackSelectionOverride> choices = new();
        foreach (Tracks.Group group in _playback.Player.CurrentTracks!.Groups!)
        {
            if (group.Type != C.TrackTypeAudio && group.Type != C.TrackTypeText)
            {
                continue;
            }
            for (int i = 0; i < group.Length; i++)
            {
                if (!group.IsTrackSupported(i))
                {
                    continue;
                }
                AndroidX.Media3.Common.Format format = group.GetTrackFormat(i)!;
                string type = group.Type == C.TrackTypeAudio ? "Звук" : "Субтитры";
                labels.Add($"{type} · {format.Label ?? format.Language ?? (i + 1).ToString()}");
                choices.Add(new TrackSelectionOverride(group.MediaTrackGroup!, i));
            }
        }
        ObsidianUiFactory.ShowChoices(this, GetString(Resource.String.audio_tracks), labels, index =>
        {
            TrackSelectionParameters.Builder builder = _playback.Player.TrackSelectionParameters!.BuildUpon()!;
            if (index == 0)
            {
                builder.ClearOverridesOfType(C.TrackTypeAudio);
            }
            else if (index == 1)
            {
                builder.SetTrackTypeDisabled(C.TrackTypeText, true);
            }
            else
            {
                TrackSelectionOverride selection = choices[index - 2];
                builder.SetTrackTypeDisabled(selection.Type, false);
                builder.SetOverrideForType(selection);
            }
            _playback.Player.TrackSelectionParameters = builder.Build();
        });
    }

    private void ToggleOrientation()
    {
        ResOrientation current = Resources?.Configuration?.Orientation ?? ResOrientation.Portrait;
        RequestedOrientation = current == ResOrientation.Landscape
            ? ScreenOrientation.SensorPortrait
            : ScreenOrientation.SensorLandscape;
    }

    private void ToggleLock(bool locked)
    {
        _isLocked = locked;
        _gestureOverlay.IsLocked = locked;

        if (locked)
        {
            EndSpeedBoost();
            SetControlsVisible(false, animate: true);
            ShowLockOverlayTemporarily();
        }
        else
        {
            _uiHandler.RemoveCallbacks(_hideLockOverlayAction!);
            AnimateViewVisibility(_lockOverlay, false);
            SetControlsVisible(true, animate: true);
        }
    }

    private void ShowLockOverlayTemporarily()
    {
        _uiHandler.RemoveCallbacks(_hideLockOverlayAction!);
        AnimateViewVisibility(_lockOverlay, true);
        _uiHandler.PostDelayed(_hideLockOverlayAction!, LockOverlayHideDelayMs);
    }

    private void SetControlsVisible(bool visible, bool animate)
    {
        _controlsVisible = visible;
        if (!visible)
        {
            _speedMenuVisible = false;
            _speedStrip.Visibility = ViewStates.Gone;
            _uiHandler.RemoveCallbacks(_autoHideAction!);
            _uiHandler.RemoveCallbacks(_timeTickAction!);
        }
        else if (!IsInPictureInPictureMode)
        {
            RefreshPlaybackControls();
            RefreshSpeedUi();
            RefreshTimeLabels();
            StartTimeTick();
            ScheduleAutoHide();
        }

        if (animate)
        {
            _topBar.Animate()?.TranslationY(visible ? 0 : -Dp(18)).SetDuration(180).Start();
            _bottomPanel.Animate()?.TranslationY(visible ? 0 : Dp(18)).SetDuration(180).Start();
            AnimateViewVisibility(_controlsLayer, visible);
        }
        else
        {
            _topBar.TranslationY = visible ? 0 : -Dp(18);
            _bottomPanel.TranslationY = visible ? 0 : Dp(18);
            _controlsLayer.Animate()?.Cancel();
            _controlsLayer.Alpha = visible ? 1f : 0f;
            _controlsLayer.Visibility = visible ? ViewStates.Visible : ViewStates.Gone;
        }
    }

    private void ScheduleAutoHide()
    {
        _uiHandler.RemoveCallbacks(_autoHideAction!);
        if (_controlsVisible && Playing && !IsInPictureInPictureMode && !_isLocked)
        {
            _uiHandler.PostDelayed(_autoHideAction!, AutoHideDelayMs);
        }
    }

    private static void AnimateViewVisibility(View view, bool visible)
    {
        view.Animate()?.Cancel();
        if (visible)
        {
            if (view.Visibility != ViewStates.Visible)
                view.Alpha = 0f;
            view.Visibility = ViewStates.Visible;
            view.Animate()?.Alpha(1f).SetDuration(160L).Start();
        }
        else
        {
            if (view.Visibility != ViewStates.Visible)
                return;

            view.Animate()?.Alpha(0f).SetDuration(200L).WithEndAction(new Java.Lang.Runnable(() =>
            {
                view.Visibility = ViewStates.Gone;
                view.Alpha = 1f;
            })).Start();
        }
    }

    private bool IsPipSupported() =>
        PackageManager?.HasSystemFeature(global::Android.Content.PM.PackageManager.FeaturePictureInPicture) == true;

    private void UpdatePipParamsIfSupported()
    {
        if (!IsPipSupported() || IsFinishing || IsDestroyed)
            return;

        try
        {
            using PictureInPictureParams parameters = BuildPipParams();
            SetPictureInPictureParams(parameters);
        }
        catch (Java.Lang.IllegalStateException)
        {
        }
    }

    private void EnterPip(bool showErrorToast = true)
    {
        using PictureInPictureParams parameters = BuildPipParams();
        SetControlsVisible(false, animate: false);
        try
        {
            if (EnterPictureInPictureMode(parameters))
                return;
        }
        catch (Java.Lang.IllegalStateException ex)
        {
            ExonLog.Warn("Playback", "Could not enter picture-in-picture.", ex);
        }

        UpdatePresentation(inPip: false);
        if (showErrorToast)
        {
            Toast.MakeText(this, "Android не разрешил открыть «картинку в картинке»", ToastLength.Short)?.Show();
        }
    }

    private RemoteAction CreateAction(int offset, int resource, string label)
    {
        Intent intent = new Intent(this, typeof(PipReceiver)).PutExtra(PipReceiver.OFFSET, offset);
        PendingIntent action = PendingIntent.GetBroadcast(this, offset, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;
        return new RemoteAction(Icon.CreateWithResource(this, resource)!, label, label, action);
    }

    private PictureInPictureParams BuildPipParams()
    {
        VideoSize? size = _playback.Player.VideoSize;
        float ratio = size is { Width: > 0, Height: > 0 }
            ? size.Width * size.PixelWidthHeightRatio / size.Height
            : 16f / 9f;
        ratio = Math.Clamp(ratio, 1f / MaxPipAspectRatio, MaxPipAspectRatio);
        using Rational aspect = new((int)MathF.Round(ratio * PipAspectPrecision), PipAspectPrecision);
        using PictureInPictureParams.Builder builder = new();
        builder.SetAspectRatio(aspect);
        builder.SetActions([
            CreateAction(-SKIP_MS, Resource.Drawable.ic_rewind_10, "Назад на 10 секунд"),
            CreateAction(0, Playing ? Resource.Drawable.ic_pause : Resource.Drawable.ic_play, Playing ? GetString(Resource.String.pause) : GetString(Resource.String.play)),
            CreateAction(SKIP_MS, Resource.Drawable.ic_forward_10, "Вперёд на 10 секунд")
        ]);

        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            builder.SetAutoEnterEnabled(_playback.Player.IsPlaying);
        }

        using Rect bounds = new();
        if (!IsInPictureInPictureMode && _video.VideoSurfaceView?.GetGlobalVisibleRect(bounds) == true)
        {
            builder.SetSourceRectHint(bounds);
        }

        return builder.Build()!;
    }

    private void UpdatePresentation(bool inPip)
    {
        _video.UseController = false;
        _gestureOverlay.Visibility = inPip ? ViewStates.Gone : ViewStates.Visible;
        _hudLayer.Visibility = inPip ? ViewStates.Gone : ViewStates.Visible;

        if (inPip)
        {
            _uiHandler.RemoveCallbacksAndMessages(null);
            _controlsLayer.Visibility = ViewStates.Gone;
            _lockOverlay.Visibility = ViewStates.Gone;
            return;
        }

        SetControlsVisible(!_isLocked && _controlsVisible, animate: false);

        if (Window is Window window)
        {
            WindowCompat.SetDecorFitsSystemWindows(window, false);
            WindowInsetsControllerCompat? bars = WindowCompat.GetInsetsController(window, window.DecorView);
            if (bars is not null)
            {
                bars.SystemBarsBehavior = WindowInsetsControllerCompat.BehaviorShowTransientBarsBySwipe;
                bars.Hide(WindowInsetsCompat.Type.SystemBars());
            }
        }
    }

    private int Dp(float value) => ObsidianUiFactory.Dp(this, value);

    private LinearLayout.LayoutParams CenterGapLp(int endDp) => new(
        ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
    {
        MarginEnd = Dp(endDp)
    };

    private static string FormatSpeed(float speed)
    {
        string formatted = speed.ToString("0.##", CultureInfo.InvariantCulture);
        return $"{formatted}x";
    }

    private static string FormatDuration(long ms)
    {
        TimeSpan ts = TimeSpan.FromMilliseconds(Math.Max(0L, ms));
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes}:{ts.Seconds:D2}";
    }

    private sealed class CinemaInsetsListener(
        Context context,
        View topBar,
        View bottomPanel,
        View centerCluster,
        View lockOverlay, View hud) : Java.Lang.Object, IOnApplyWindowInsetsListener
    {
        private readonly int _baseSide = ObsidianUiFactory.Dp(context, 14);
        private readonly int _baseTop = ObsidianUiFactory.Dp(context, 12);
        private readonly int _baseBottom = ObsidianUiFactory.Dp(context, 16);

        public WindowInsetsCompat OnApplyWindowInsets(View? view, WindowInsetsCompat? insets)
        {
            global::AndroidX.Core.Graphics.Insets topBars = insets!.GetInsets(
                WindowInsetsCompat.Type.StatusBars() | WindowInsetsCompat.Type.DisplayCutout())!;
            global::AndroidX.Core.Graphics.Insets sideBars = insets.GetInsets(
                WindowInsetsCompat.Type.SystemBars() | WindowInsetsCompat.Type.DisplayCutout())!;
            global::AndroidX.Core.Graphics.Insets bottomBars = insets.GetInsets(
                WindowInsetsCompat.Type.NavigationBars() | WindowInsetsCompat.Type.DisplayCutout())!;

            int left = sideBars.Left + _baseSide;
            int right = sideBars.Right + _baseSide;

            topBar.SetPadding(left, topBars.Top + _baseTop, right, ObsidianUiFactory.Dp(context, 18));
            bottomPanel.SetPadding(left, ObsidianUiFactory.Dp(context, 18), right, bottomBars.Bottom + _baseBottom);
            hud.SetPadding(sideBars.Left, topBars.Top, sideBars.Right, bottomBars.Bottom);
            centerCluster.SetPadding(sideBars.Left, 0, sideBars.Right, 0);
            lockOverlay.SetPadding(left, 0, right, bottomBars.Bottom + ObsidianUiFactory.Dp(context, 24));
            return insets;
        }
    }
}
