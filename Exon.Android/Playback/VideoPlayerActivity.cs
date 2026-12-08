using Android.App;
using Android.Content;
using Android.Content.PM;
using Configuration = Android.Content.Res.Configuration;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Util;
using Android.Views;
using Android.Widget;
using AndroidX.Core.View;
using AndroidX.Media3.Common;
using AndroidX.Media3.UI;
using Exon.Android.Diagnostics;
using Exon.Core.Domain;

namespace Exon.Android.Playback;

[Activity(
    Exported = false,
    LaunchMode = LaunchMode.SingleTask,
    SupportsPictureInPicture = true,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize |
        ConfigChanges.ScreenLayout | ConfigChanges.Orientation)]
public sealed class VideoPlayerActivity : Activity, IPlayerListener
{
    private const float MAX_PIP_ASPECT_RATIO = 2.39f;
    private const int PIP_ASPECT_PRECISION = 100;

    private ExonPlaybackController _playback = null!;
    private PlayerView _video = null!;
    private LinearLayout _toolbar = null!;
    private TextView _title = null!;
    private bool _hasShownVideoTrack;
    private bool _controllerVisible = true;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _playback = ExonApp.Services.Playback;

        FrameLayout root = new(this);
        root.SetBackgroundColor(Color.Black);
        _video = new PlayerView(this);
        root.AddView(_video, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        _toolbar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        _toolbar.SetGravity(GravityFlags.CenterVertical);
        _toolbar.SetBackgroundColor(Color.Argb(160, 0, 0, 0));
        Button audioOnly = new(this) { Text = "Только звук" };
        audioOnly.Click += (_, _) => Finish();
        _toolbar.AddView(audioOnly);

        _title = new TextView(this) { TextSize = 14f, Ellipsize = TextUtils.TruncateAt.End };
        _title.SetSingleLine(true);
        _title.SetTextColor(Color.White);
        _toolbar.AddView(_title, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        if (PackageManager?.HasSystemFeature(global::Android.Content.PM.PackageManager.FeaturePictureInPicture) == true)
        {
            Button pip = new(this) { Text = "PiP", ContentDescription = "Картинка в картинке" };
            pip.Click += (_, _) => EnterPip();
            _toolbar.AddView(pip);
        }

        root.AddView(_toolbar, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Top));
        _video.ControllerVisibility += OnVideoControllerVisibilityChanged;
        SetContentView(root);
        ViewCompat.SetOnApplyWindowInsetsListener(root, new ToolbarInsetsListener(_toolbar));
        UpdatePresentation(IsInPictureInPictureMode);
    }

    private void OnVideoControllerVisibilityChanged(object? sender, PlayerView.ControllerVisibilityEventArgs e)
    {
        _controllerVisible = e.P0 == (int)ViewStates.Visible;
        if (!IsInPictureInPictureMode)
        {
            _toolbar.Visibility = _controllerVisible ? ViewStates.Visible : ViewStates.Gone;
        }
    }

    protected override void OnStart()
    {
        base.OnStart();
        if (!UpdateCurrentTrack())
        {
            return;
        }

        _playback.StateChanged += OnPlaybackStateChanged;
        _playback.Player.AddListener(this);
        _video.Player = _playback.Player;
        _playback.SetVideoSurfaceVisible(true);
        UpdatePipParamsIfSupported();
    }

    protected override void OnUserLeaveHint()
    {
        base.OnUserLeaveHint();
        if (!OperatingSystem.IsAndroidVersionAtLeast(31)
            && !IsInPictureInPictureMode
            && IsPipSupported()
            && _playback.CurrentTrack is { Section: MediaSection.YouTube, HasLocalVideo: true })
        {
            EnterPip(showErrorToast: false);
        }
    }

    protected override void OnStop()
    {
        _playback.StateChanged -= OnPlaybackStateChanged;
        _playback.Player.RemoveListener(this);
        _playback.SetVideoSurfaceVisible(false);
        _video.Player = null;
        _playback.FlushPersistState();
        base.OnStop();
    }

    public override void OnPictureInPictureModeChanged(bool isInPictureInPictureMode, Configuration? newConfig)
    {
        base.OnPictureInPictureModeChanged(isInPictureInPictureMode, newConfig);
        UpdatePresentation(isInPictureInPictureMode);
    }

    public void OnVideoSizeChanged(VideoSize? videoSize)
    {
        if (videoSize is { Width: > 0, Height: > 0 } && IsPipSupported())
        {
            UpdatePipParamsIfSupported();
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
                Toast.MakeText(this, "Следующий трек без видео — воспроизведение продолжается в аудиорежиме", ToastLength.Short)?.Show();
            }
            Finish();
            return false;
        }

        _hasShownVideoTrack = true;
        _title.Text = track.Title;
        _video.KeepScreenOn = _playback.Player.PlayWhenReady;
        return true;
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
        _video.HideController();
        _toolbar.Visibility = ViewStates.Gone;
        try
        {
            if (EnterPictureInPictureMode(parameters))
            {
                return;
            }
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

    private PictureInPictureParams BuildPipParams()
    {
        VideoSize? size = _playback.Player.VideoSize;
        float ratio = size is { Width: > 0, Height: > 0 }
            ? size.Width * size.PixelWidthHeightRatio / size.Height
            : 16f / 9f;
        ratio = Math.Clamp(ratio, 1f / MAX_PIP_ASPECT_RATIO, MAX_PIP_ASPECT_RATIO);
        using Rational aspect = new((int)MathF.Round(ratio * PIP_ASPECT_PRECISION), PIP_ASPECT_PRECISION);
        using PictureInPictureParams.Builder builder = new();
        builder.SetAspectRatio(aspect);

        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            builder.SetAutoEnterEnabled(true);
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
        _toolbar.Visibility = inPip || !_controllerVisible ? ViewStates.Gone : ViewStates.Visible;
        _video.UseController = !inPip;
        if (!inPip && Window is Window window)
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

    private sealed class ToolbarInsetsListener(LinearLayout toolbar) : Java.Lang.Object, IOnApplyWindowInsetsListener
    {
        public WindowInsetsCompat OnApplyWindowInsets(View? view, WindowInsetsCompat? insets)
        {
            global::AndroidX.Core.Graphics.Insets topBars = insets!.GetInsets(
                WindowInsetsCompat.Type.StatusBars() | WindowInsetsCompat.Type.DisplayCutout())!;
            global::AndroidX.Core.Graphics.Insets sideBars = insets.GetInsets(
                WindowInsetsCompat.Type.SystemBars() | WindowInsetsCompat.Type.DisplayCutout())!;
            toolbar.SetPadding(sideBars.Left, topBars.Top, sideBars.Right, 0);
            return insets;
        }
    }
}
