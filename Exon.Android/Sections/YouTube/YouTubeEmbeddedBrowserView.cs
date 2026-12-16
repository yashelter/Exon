using System;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Views.InputMethods;
using Android.Text;
using Exon.Core.Domain;
using Exon.Core.Storage;
using Exon.Android.Diagnostics;
using Android.Webkit;
using Android.Widget;
using Exon.Android.UI.Obsidian;

namespace Exon.Android.Sections.YouTube;

public sealed class YouTubeEmbeddedBrowserView : LinearLayout
{
    private readonly Action<string, YouTubeDownloadQuality> _onDownloadRequested;
    private const string HOME = "https://m.youtube.com";
    private const int FLUSH_INTERVAL_MS = 5000;
    private const int HANDOFF_TIMEOUT_MS = 1000;
    private readonly EditText _urlPill;
    private readonly ExonClientDatabase _database;
    private readonly FrameLayout _webHost;
    private readonly TextView _offline;
    private readonly TextView _error;
    private readonly LinearLayout _qualities;
    private TrackDescriptor? _offlineTrack;
    private View? _customView;
    private WebChromeClient.ICustomViewCallback? _customCallback;
    private long _lastFlush = -FLUSH_INTERVAL_MS;
    private int _handoff;
    private int _handoffSequence;
    private int _offlineRequest;
    private readonly ProgressBar _progressBar;
    private readonly LinearLayout _downloadDock;
    private readonly TextView _detectedVideoLabel;
    private WebView? _webView;
    private string _currentUrl = HOME;
    private bool _isTabVisible;

    public YouTubeEmbeddedBrowserView(
        Context context,
        Action<string, YouTubeDownloadQuality> onDownloadRequested,
        ExonClientDatabase database,
        Action<TrackDescriptor> onPlayOffline)
        : base(context)
    {
        _onDownloadRequested = onDownloadRequested;
        _database = database;
        Orientation = Orientation.Vertical;
        SetBackgroundColor(ObsidianColors.BgCanvas);

        LinearLayout navBar = new(context) { Orientation = Orientation.Horizontal };
        navBar.SetGravity(GravityFlags.CenterVertical);
        navBar.SetPadding(Dp(6), Dp(2), Dp(6), Dp(2));
        navBar.Background = ObsidianColors.RoundedRect(
            ObsidianColors.BgChip,
            Dp(12),
            ObsidianColors.BorderSubtle,
            Math.Max(1, Dp(1)));

        (FrameLayout btnBack, _, int backW, int backH) = ObsidianUiFactory.CreateRoundedIconButton(
            context, Resource.Drawable.ic_chevron_left, 34, 30, 16, 8f,
            ObsidianColors.BorderSubtle, contentDescription: Context!.GetString(Resource.String.youtube_back));
        btnBack.Click += (_, _) => NavigateBack();

        (FrameLayout btnHome, _, int homeW, int homeH) = ObsidianUiFactory.CreateRoundedIconButton(
            context, Resource.Drawable.ic_home, 34, 30, 16, 8f,
            ObsidianColors.BorderSubtle, contentDescription: Context!.GetString(Resource.String.youtube_home));
        btnHome.Click += (_, _) => _webView?.LoadUrl(HOME);

        _urlPill = new EditText(context)
        {
            Text = HOME,
            Hint = Context!.GetString(Resource.String.youtube_address),
            InputType = InputTypes.ClassText | InputTypes.TextVariationUri,
            ImeOptions = ImeAction.Go,
            TextSize = 11.5f
        };
        _urlPill.SetSingleLine(true);
        _urlPill.SetSelectAllOnFocus(true);
        _urlPill.EditorAction += (_, args) =>
        {
            if (args.ActionId == ImeAction.Go || args.Event is { KeyCode: Keycode.Enter, Action: KeyEventActions.Up })
            {
                args.Handled = true;
                string input = _urlPill.Text?.Trim() ?? string.Empty;
                string address = input.Contains("://") ? input : "https://" + input;
                bool isYouTube = Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) &&
                    uri.Scheme is "http" or "https" && string.IsNullOrEmpty(uri.UserInfo) &&
                    (uri.Host is "youtu.be" or "youtube.com" || uri.Host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase));
                _webView?.LoadUrl(isYouTube ? address : HOME + "/results?search_query=" + Uri.EscapeDataString(input));
                _urlPill.ClearFocus();
                (context.GetSystemService(Context.InputMethodService) as InputMethodManager)?
                    .HideSoftInputFromWindow(_urlPill.WindowToken, HideSoftInputFlags.None);
            }
        };
        _urlPill.SetTextColor(ObsidianColors.TextMuted);
        _urlPill.SetPadding(Dp(10), Dp(6), Dp(10), Dp(6));
        _urlPill.Background = ObsidianColors.RoundedRect(ObsidianColors.BgCanvas, Dp(9));

        (FrameLayout btnReload, _, int reloadW, int reloadH) = ObsidianUiFactory.CreateRoundedIconButton(
            context, Resource.Drawable.ic_refresh, 34, 30, 16, 8f,
            ObsidianColors.BorderSubtle, contentDescription: Context!.GetString(Resource.String.youtube_reload));
        btnReload.Click += (_, _) => _webView?.Reload();

        navBar.AddView(btnBack, new LayoutParams(backW, backH));
        navBar.AddView(btnHome, new LayoutParams(homeW, homeH) { RightMargin = Dp(2) });
        navBar.AddView(_urlPill, new LayoutParams(0, Dp(48), 1f));
        navBar.AddView(btnReload, new LayoutParams(reloadW, reloadH));
        AddView(navBar, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            LeftMargin = Dp(12),
            RightMargin = Dp(12),
            BottomMargin = Dp(6)
        });

        _progressBar = new ProgressBar(context, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal)
        {
            Max = 100,
            Visibility = ViewStates.Invisible,
            ProgressTintList = global::Android.Content.Res.ColorStateList.ValueOf(ObsidianColors.AccentYouTube)
        };
        AddView(_progressBar, new LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(2.5f))
        {
            LeftMargin = Dp(12),
            RightMargin = Dp(12)
        });

        _webHost = new FrameLayout(context)
        {
            Background = ObsidianColors.RoundedRect(ObsidianColors.BgSurface, Dp(14)),
            ClipToOutline = true
        };
        _error = new TextView(context)
        {
            Text = Context!.GetString(Resource.String.youtube_retry),
            Gravity = GravityFlags.Center,
            Background = ObsidianUiFactory.WithRipple(new global::Android.Graphics.Drawables.ColorDrawable(ObsidianColors.BgSurface)),
            Visibility = ViewStates.Gone
        };
        _error.SetTextColor(ObsidianColors.TextPrimary);
        _error.Click += (_, _) => _webView?.Reload();
        _webHost.AddView(_error, new FrameLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));
        AddView(_webHost, new LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f)
        {
            LeftMargin = Dp(12),
            RightMargin = Dp(12)
        });

        _downloadDock = new LinearLayout(context)
        {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone
        };
        _downloadDock.SetGravity(GravityFlags.CenterVertical);
        _downloadDock.SetPadding(Dp(10), Dp(8), Dp(10), Dp(8));
        _downloadDock.Background = ObsidianColors.RoundedRect(
            ObsidianColors.BgElevated,
            Dp(14),
            ObsidianColors.WithAlpha(ObsidianColors.AccentYouTube, 95),
            Math.Max(1, Dp(1)));

        _detectedVideoLabel = new TextView(context)
        {
            Text = Context!.GetString(Resource.String.youtube_download),
            TextSize = 11.5f,
            Typeface = Typeface.DefaultBold
        };
        _detectedVideoLabel.SetTextColor(ObsidianColors.TextPrimary);
        _detectedVideoLabel.SetSingleLine(true);
        _detectedVideoLabel.Ellipsize = TextUtils.TruncateAt.End;

        TextView btn1080 = MakeActionPill(context, Context!.GetString(Resource.String.youtube_up_to_1080), ObsidianColors.AccentNavidrome, ObsidianColors.BgCanvas, Context!.GetString(Resource.String.youtube_get_1080));
        btn1080.Click += (_, _) => TriggerDownload(YouTubeDownloadQuality.Video1080p);

        TextView btn720 = MakeActionPill(context, Context!.GetString(Resource.String.youtube_up_to_720), ObsidianColors.BgElevated, ObsidianColors.TextPrimary, Context!.GetString(Resource.String.youtube_get_720));
        btn720.Click += (_, _) => TriggerDownload(YouTubeDownloadQuality.Video720p);

        TextView btnAudio = MakeActionPill(context, Context!.GetString(Resource.String.youtube_audio), ObsidianColors.AccentYouTube, ObsidianColors.BgCanvas, Context!.GetString(Resource.String.youtube_get_audio));
        btnAudio.Click += (_, _) => TriggerDownload(YouTubeDownloadQuality.AudioOnlyOpus);

        _downloadDock.AddView(_detectedVideoLabel, new LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));
        _qualities = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        foreach (TextView button in new[] { btn1080, btn720, btnAudio })
        {
            _qualities.AddView(button, new LayoutParams(0, Dp(48), 1f) { LeftMargin = Dp(2), RightMargin = Dp(2) });
        }
        _downloadDock.AddView(_qualities);
        _offline = MakeActionPill(context, Context!.GetString(Resource.String.youtube_watch_offline), ObsidianColors.AccentYouTube,
            ObsidianColors.BgCanvas, Context!.GetString(Resource.String.youtube_play_offline));
        _offline.Visibility = ViewStates.Gone;
        _offline.Click += (_, _) =>
        {
            if (_offlineTrack is not null)
            {
                PauseMedia();
                onPlayOffline(_offlineTrack);
            }
        };
        _downloadDock.AddView(_offline, new LayoutParams(LayoutParams.MatchParent, Dp(48)));

        AddView(_downloadDock, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            LeftMargin = Dp(12),
            RightMargin = Dp(12),
            TopMargin = Dp(8)
        });

    }

    public bool CanNavigateBack => _isTabVisible && (_customView is not null || _webView?.CanGoBack() == true);
    public string? CurrentVideoUrl => IsVideoPageOpen ? _currentUrl : null;
    public string? CurrentVideoId => IsVideoPageOpen ? YouTubeDownloadService.TryExtractVideoId(_currentUrl) : null;
    public string? CurrentVideoTitle => IsVideoPageOpen ? _webView?.Title?.Replace(" - YouTube", "").Trim() : null;

    public bool IsVideoPageOpen => Uri.TryCreate(_currentUrl, UriKind.Absolute, out Uri? uri) &&
        (uri.Host == "youtube.com" || uri.Host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase)) &&
        (uri.AbsolutePath == "/watch" || uri.AbsolutePath.StartsWith("/shorts/", StringComparison.Ordinal) ||
            uri.AbsolutePath.StartsWith("/live/", StringComparison.Ordinal)) &&
        YouTubeDownloadService.TryExtractVideoId(_currentUrl) is not null;

    public void NavigateBack()
    {
        if (_customView is not null)
        {
            HideCustomView();
        }
        else if (_webView?.CanGoBack() == true)
        {
            _webView.GoBack();
        }
    }

    public void SignIn()
    {
        EnsureWebViewCreated();
        _webView?.LoadUrl(HOME + "/signin");
    }

    public void OpenVideo(string videoId)
    {
        EnsureWebViewCreated();
        _webView?.LoadUrl($"{HOME}/watch?v={videoId}");
    }

    public void SignOut(Action onComplete)
    {
        DestroyWebView();
        OnUrlUpdated(HOME);
        CookieManager.Instance?.RemoveAllCookies(new JsStringCallback(_ =>
        {
            FlushCookies(force: true);
            onComplete();
        }));
    }

    public void RefreshOfflineStatus()
    {
        _ = RefreshOfflineStatusAsync(CancellationToken.None);
    }

    private async Task RefreshOfflineStatusAsync(CancellationToken cancellationToken)
    {
        int request = ++_offlineRequest;
        _offlineTrack = null;
        _offline.Visibility = ViewStates.Gone;
        _qualities.Visibility = ViewStates.Visible;
        if (CurrentVideoId is not string id)
        {
            return;
        }

        try
        {
            TrackDescriptor? track = await Task.Run(() =>
                _database.GetTrackById(TrackDescriptor.MakeId(MediaSection.YouTube, id)), cancellationToken);
            if (request == _offlineRequest && track is not null && File.Exists(track.LocalFilePath))
            {
                _offlineTrack = track;
                _offline.Text = track.HasLocalVideo ? Context!.GetString(Resource.String.youtube_watch_offline) : Context!.GetString(Resource.String.youtube_listen_offline);
                _offline.Visibility = ViewStates.Visible;
                _qualities.Visibility = track.HasLocalVideo ? ViewStates.Gone : ViewStates.Visible;
            }
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            ExonLog.Warn("YouTube", "Could not check offline status.", ex);
        }
    }

    private void FlushCookies(bool force = false)
    {
        long now = Environment.TickCount64;
        if (!force && now - _lastFlush < FLUSH_INTERVAL_MS)
        {
            return;
        }
        _lastFlush = now;
        _ = Task.Run(() =>
        {
            try
            {
                CookieManager.Instance?.Flush();
            }
            catch (Java.Lang.Exception ex)
            {
                ExonLog.Warn("YouTube", "Could not persist browser cookies.", ex);
            }
        });
    }

    public void CaptureActiveVideoForHandoff(Action<string, string, long> onPlayingVideoDetected)
    {
        if (_webView is null || CurrentVideoId is not string videoId || _handoff != 0)
        {
            return;
        }
        string url = _currentUrl;
        int request = ++_handoffSequence;
        _handoff = request;
        const string CAPTURE = """
            (() => {
                const v = [...document.querySelectorAll('video')].find(v => !v.paused && !v.ended && v.readyState >= 2);
                if (!v || document.querySelector('.ad-showing')) return -1;
                const ms = Math.floor(v.currentTime * 1000);
                v.pause();
                return ms;
            })()
            """;
        void FinishCapture(string? value)
        {
            if (_handoff != request || _webView is null)
            {
                return;
            }
            _handoff = 0;
            if (!_isTabVisible)
            {
                PauseMedia();
            }
            if (_currentUrl == url && long.TryParse(value, out long position) && position >= 0)
            {
                onPlayingVideoDetected(url, videoId, position);
            }
        }
        PostDelayed(() => FinishCapture(null), HANDOFF_TIMEOUT_MS);
        try
        {
            _webView.EvaluateJavascript(CAPTURE, new JsStringCallback(FinishCapture));
        }
        catch (Java.Lang.Exception ex)
        {
            ExonLog.Warn("YouTube", "Could not read the playback position.", ex);
            FinishCapture(null);
        }
    }

    private sealed class JsStringCallback : Java.Lang.Object, IValueCallback
    {
        private readonly Action<string?> _cb;
        public JsStringCallback(Action<string?> cb) => _cb = cb;
        public void OnReceiveValue(Java.Lang.Object? value) => _cb(value?.ToString());
    }

    public void SetTabVisible(bool visible)
    {
        if (_isTabVisible == visible)
        {
            return;
        }
        _isTabVisible = visible;
        if (visible)
        {
            _handoff = 0;
            EnsureWebViewCreated();
            _webView?.OnResume();
            RefreshOfflineStatus();
        }
        else if (_webView is not null)
        {
            FlushCookies(force: true);
            if (_handoff == 0)
            {
                PauseMedia();
            }
        }
    }

    private void PauseMedia()
    {
        _webView?.EvaluateJavascript("document.querySelectorAll('video,audio').forEach(e => e.pause());", null);
        HideCustomView();
        if (!_isTabVisible)
        {
            _webView?.OnPause();
        }
    }

    public void DestroyWebView()
    {
        if (_webView is null)
        {
            return;
        }

        HideCustomView();
        _isTabVisible = false;
        _handoff = 0;
        _offlineRequest++;
        WebView webView = _webView;
        _webView = null;
        try
        {
            FlushCookies(force: true);
            webView.StopLoading();
            webView.OnPause();
            if (webView.Parent is ViewGroup parent)
            {
                parent.RemoveView(webView);
            }
            webView.SetWebViewClient(null!);
            webView.SetWebChromeClient(null);
            webView.RemoveAllViews();
            webView.Destroy();
        }
        catch { }
    }

    private void EnsureWebViewCreated()
    {
        if (_webView is not null || Context is null)
        {
            return;
        }

        _webView = new WebView(Context);
        _webView.SetBackgroundColor(ObsidianColors.BgSurface);

        WebSettings settings = _webView.Settings;
        settings.JavaScriptEnabled = true;
        settings.DomStorageEnabled = true;
        settings.DatabaseEnabled = true;
        settings.MediaPlaybackRequiresUserGesture = true;
        settings.LoadWithOverviewMode = true;
        settings.UseWideViewPort = true;

        string defaultUa = settings.UserAgentString ?? string.Empty;
        if (!string.IsNullOrEmpty(defaultUa))
        {
            settings.UserAgentString = defaultUa
                .Replace("; wv)", ")")
                .Replace("Version/4.0 ", string.Empty);
        }

        CookieManager.Instance?.SetAcceptCookie(true);
        CookieManager.Instance?.SetAcceptThirdPartyCookies(_webView, true);

        _webView.SetWebViewClient(new EmbeddedYouTubeClient(this));
        _webView.SetWebChromeClient(new EmbeddedChromeClient(this));
        _webView.LoadUrl(_currentUrl);

        _webHost.AddView(_webView, 0, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
    }

    private void OnUrlUpdated(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        string? previous = CurrentVideoId;
        _currentUrl = url;
        if (!_urlPill.HasFocus)
        {
            _urlPill.Text = url;
        }
        bool isVideoPage = IsVideoPageOpen;
        if (previous != CurrentVideoId)
        {
            RefreshOfflineStatus();
        }

        bool wasVisible = _downloadDock.Visibility == ViewStates.Visible;
        _downloadDock.Visibility = isVideoPage ? ViewStates.Visible : ViewStates.Gone;
        if (isVideoPage)
        {
            _detectedVideoLabel.Text = CurrentVideoTitle ?? Context!.GetString(Resource.String.youtube_download_video);
            if (!wasVisible)
            {
                _downloadDock.TranslationY = Dp(18);
                _downloadDock.Alpha = 0f;
                _downloadDock.Animate()!.TranslationY(0f).Alpha(1f).SetDuration(220).Start();
            }
        }

        FlushCookies();
    }

    private void TriggerDownload(YouTubeDownloadQuality quality)
    {
        PauseMedia();
        _onDownloadRequested(_currentUrl, quality);
    }

    private TextView MakeActionPill(Context ctx, string text, Color bg, Color fg, string contentDescription)
    {
        TextView tv = ObsidianUiFactory.CreatePillButton(ctx, text, textSizeSp: 11f, horizontalPaddingDp: 11,
            contentDescription: contentDescription, visualHeightDp: 32);
        ObsidianUiFactory.StylePill(tv, bg, fg, cornerRadiusDp: 16f);
        return tv;
    }

    private int Dp(float v) => ObsidianUiFactory.Dp(Context, v);

    private sealed class EmbeddedYouTubeClient : WebViewClient
    {
        private readonly YouTubeEmbeddedBrowserView _owner;
        public EmbeddedYouTubeClient(YouTubeEmbeddedBrowserView owner) => _owner = owner;

        public override void OnPageStarted(WebView? view, string? url, Bitmap? favicon)
        {
            _owner._error.Visibility = ViewStates.Gone;
            base.OnPageStarted(view, url, favicon);
        }

        public override void OnReceivedError(WebView? view, IWebResourceRequest? request, WebResourceError? error)
        {
            if (request?.IsForMainFrame == true)
            {
                _owner._error.Visibility = ViewStates.Visible;
            }
        }

        public override bool ShouldOverrideUrlLoading(WebView? view, IWebResourceRequest? request)
        {
            string? scheme = request?.Url?.Scheme;
            if (string.Equals(scheme, "http", StringComparison.OrdinalIgnoreCase)
                || string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return true;
        }

        public override void DoUpdateVisitedHistory(WebView? view, string? url, bool isReload)
        {
            base.DoUpdateVisitedHistory(view, url, isReload);
            _owner.OnUrlUpdated(url);
        }

        public override void OnPageFinished(WebView? view, string? url)
        {
            base.OnPageFinished(view, url);
            _owner.OnUrlUpdated(url);
        }
    }

    private void HideCustomView()
    {
        if (_customView?.Parent is ViewGroup parent)
        {
            parent.RemoveView(_customView);
        }
        _customView = null;
        WebChromeClient.ICustomViewCallback? callback = _customCallback;
        _customCallback = null;
        callback?.OnCustomViewHidden();
    }

    private sealed class EmbeddedChromeClient(YouTubeEmbeddedBrowserView owner) : WebChromeClient
    {
        public override void OnShowCustomView(View? view, ICustomViewCallback? callback)
        {
            if (view is null || owner._customView is not null ||
                owner.Context is not global::Android.App.Activity activity ||
                activity.Window?.DecorView is not ViewGroup decor)
            {
                callback?.OnCustomViewHidden();
                return;
            }
            owner._customView = view;
            owner._customCallback = callback;
            view.SetBackgroundColor(Color.Black);
            decor.AddView(view, new FrameLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));
        }

        public override void OnHideCustomView() => owner.HideCustomView();

        public override void OnReceivedTitle(WebView? view, string? title)
        {
            if (owner.IsVideoPageOpen)
            {
                owner._detectedVideoLabel.Text = owner.CurrentVideoTitle ?? title;
            }
        }

        public override void OnProgressChanged(WebView? view, int newProgress)
        {
            owner._progressBar.Progress = newProgress;
            owner._progressBar.Visibility = newProgress is > 0 and < 100 ? ViewStates.Visible : ViewStates.Invisible;
        }
    }
}
