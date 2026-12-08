using System;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Webkit;
using Android.Widget;
using Exon.Android.UI.Obsidian;

namespace Exon.Android.Sections.YouTube;

/// <summary>
/// Embedded YouTube browser tab styled in Obsidian Studio.
/// - Preserves Google / YouTube login permanently across app restarts (standard mobile Chrome UA + CookieManager.Flush).
/// - Zero AddJavascriptInterface crashes: detects YouTube video/Shorts URLs via DoUpdateVisitedHistory and animates
///   a sleek Obsidian download action dock (1080p / 720p / Opus audio-only).
/// - Pauses WebView timers and inline HTML5 media automatically when hidden (0% background drain).
/// </summary>
public sealed class YouTubeEmbeddedBrowserView : LinearLayout
{
    private readonly Action<string, YouTubeDownloadQuality> _onDownloadRequested;
    private readonly TextView _urlPill;
    private readonly ProgressBar _progressBar;
    private readonly LinearLayout _downloadDock;
    private readonly TextView _detectedVideoLabel;
    private WebView? _webView;
    private string _currentUrl = "https://m.youtube.com";
    private bool _isTabVisible;

    public YouTubeEmbeddedBrowserView(
        Context context,
        Action<string, YouTubeDownloadQuality> onDownloadRequested)
        : base(context)
    {
        _onDownloadRequested = onDownloadRequested;
        Orientation = Orientation.Vertical;
        SetBackgroundColor(ObsidianColors.BgCanvas);

        // 1. Sleek Obsidian Browser Navigation Bar
        var navBar = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        navBar.SetGravity(GravityFlags.CenterVertical);
        navBar.SetPadding(Dp(6), Dp(2), Dp(6), Dp(2));
        navBar.Background = ObsidianColors.RoundedRect(
            ObsidianColors.BgChip,
            Dp(12),
            ObsidianColors.BorderSubtle,
            Math.Max(1, Dp(1)));

        var (btnBack, _, backW, backH) = ObsidianUiFactory.CreateRoundedIconButton(
            context, Resource.Drawable.ic_chevron_left, 34, 30, 16, 8f,
            Color.ParseColor("#14FFFFFF"), contentDescription: "Назад");
        btnBack.Click += (_, _) => { if (_webView?.CanGoBack() == true) _webView.GoBack(); };

        var (btnHome, _, homeW, homeH) = ObsidianUiFactory.CreateRoundedIconButton(
            context, Resource.Drawable.ic_home, 34, 30, 16, 8f,
            Color.ParseColor("#14FFFFFF"), contentDescription: "Домой на YouTube");
        btnHome.Click += (_, _) => _webView?.LoadUrl("https://m.youtube.com");

        _urlPill = new TextView(context)
        {
            Text = "m.youtube.com",
            TextSize = 11.5f
        };
        _urlPill.SetSingleLine(true);
        _urlPill.SetTextColor(ObsidianColors.TextMuted);
        _urlPill.SetPadding(Dp(10), Dp(6), Dp(10), Dp(6));
        _urlPill.Background = ObsidianColors.RoundedRect(Color.ParseColor("#55000000"), Dp(9));

        var (btnReload, _, reloadW, reloadH) = ObsidianUiFactory.CreateRoundedIconButton(
            context, Resource.Drawable.ic_refresh, 34, 30, 16, 8f,
            Color.ParseColor("#14FFFFFF"), contentDescription: "Обновить страницу");
        btnReload.Click += (_, _) => _webView?.Reload();

        navBar.AddView(btnBack, new LayoutParams(backW, backH));
        navBar.AddView(btnHome, new LayoutParams(homeW, homeH) { RightMargin = Dp(2) });
        navBar.AddView(_urlPill, new LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = Dp(2) });
        navBar.AddView(btnReload, new LayoutParams(reloadW, reloadH));
        AddView(navBar, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            LeftMargin = Dp(12),
            RightMargin = Dp(12),
            BottomMargin = Dp(6)
        });

        // 2. Thin loading progress line
        _progressBar = new ProgressBar(context, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal)
        {
            Max = 100,
            Visibility = ViewStates.Gone
        };
        AddView(_progressBar, new LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(2.5f))
        {
            LeftMargin = Dp(12),
            RightMargin = Dp(12)
        });

        // 3. Rounded WebView Container (lazy initialization)
        var webHost = new FrameLayout(context)
        {
            Background = ObsidianColors.RoundedRect(Color.ParseColor("#0F0F0F"), Dp(14)),
            ClipToOutline = true
        };
        AddView(webHost, new LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f)
        {
            LeftMargin = Dp(12),
            RightMargin = Dp(12)
        });

        // 4. Native Obsidian Download Action Dock (slides up when a video/Short is open)
        _downloadDock = new LinearLayout(context)
        {
            Orientation = Orientation.Horizontal,
            Visibility = ViewStates.Gone
        };
        _downloadDock.SetGravity(GravityFlags.CenterVertical);
        _downloadDock.SetPadding(Dp(10), Dp(8), Dp(10), Dp(8));
        _downloadDock.Background = ObsidianColors.RoundedRect(
            Color.ParseColor("#102230"),
            Dp(14),
            ObsidianColors.WithAlpha(ObsidianColors.AccentYouTube, 95),
            Math.Max(1, Dp(1)));

        _detectedVideoLabel = new TextView(context)
        {
            Text = "Скачать:",
            TextSize = 11.5f,
            Typeface = Typeface.DefaultBold
        };
        _detectedVideoLabel.SetTextColor(ObsidianColors.TextPrimary);
        _detectedVideoLabel.SetSingleLine(true);

        var btn1080 = MakeActionPill(context, "До 1080p", ObsidianColors.AccentNavidrome, ObsidianColors.BgCanvas, "Скачать видео до 1080p");
        btn1080.Click += (_, _) => TriggerDownload(YouTubeDownloadQuality.Video1080p);

        var btn720 = MakeActionPill(context, "До 720p", ObsidianColors.BgElevated, ObsidianColors.TextPrimary, "Скачать видео до 720p");
        btn720.Click += (_, _) => TriggerDownload(YouTubeDownloadQuality.Video720p);

        var btnAudio = MakeActionPill(context, "Звук", ObsidianColors.AccentYouTube, ObsidianColors.BgCanvas, "Скачать только аудио");
        btnAudio.Click += (_, _) => TriggerDownload(YouTubeDownloadQuality.AudioOnlyOpus);

        _downloadDock.AddView(_detectedVideoLabel, new LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = Dp(6) });
        _downloadDock.AddView(btn1080, new LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(48)) { RightMargin = Dp(5) });
        _downloadDock.AddView(btn720, new LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(48)) { RightMargin = Dp(5) });
        _downloadDock.AddView(btnAudio, new LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(48)));

        AddView(_downloadDock, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            LeftMargin = Dp(12),
            RightMargin = Dp(12),
            TopMargin = Dp(8)
        });

        Tag = webHost;
    }

    public bool CanNavigateBack => _isTabVisible && _webView?.CanGoBack() == true;

    public string? CurrentVideoUrl => IsVideoPageOpen ? _currentUrl : null;

    public string? CurrentVideoId => IsVideoPageOpen ? YouTubeDownloadService.TryExtractVideoId(_currentUrl) : null;

    public bool IsVideoPageOpen
    {
        get
        {
            string? vid = YouTubeDownloadService.TryExtractVideoId(_currentUrl);
            return !string.IsNullOrEmpty(vid) &&
                   (_currentUrl.Contains("/watch", StringComparison.OrdinalIgnoreCase) ||
                    _currentUrl.Contains("/shorts/", StringComparison.OrdinalIgnoreCase));
        }
    }

    public void NavigateBack() => _webView?.GoBack();

    /// <summary>
    /// Queries the embedded HTML5 video element for active playback state and current timestamp (ms),
    /// then pauses inline video so native ExoPlayer / background audio download can take over cleanly.
    /// </summary>
    public void CaptureActiveVideoForHandoff(Action<string, string, long> onPlayingVideoDetected)
    {
        if (_webView is null || !IsVideoPageOpen)
            return;

        string url = _currentUrl;
        string? videoId = CurrentVideoId;
        if (string.IsNullOrEmpty(videoId))
            return;

        try
        {
            CookieManager.Instance?.Flush();
            const string js = "(function(){ var v=document.querySelector('video'); if(!v) return '0|0'; var playing = (!v.paused && !v.ended && v.readyState >= 2) ? '1' : '0'; var sec = v.currentTime || 0; v.pause(); return playing + '|' + sec.toFixed(2); })();";
            _webView.EvaluateJavascript(js, new JsStringCallback(raw =>
            {
                if (string.IsNullOrWhiteSpace(raw))
                    return;
                string cleaned = raw.Trim().Trim('"');
                var parts = cleaned.Split('|');
                if (parts.Length == 2 && parts[0] == "1")
                {
                    double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sec);
                    onPlayingVideoDetected(url, videoId, (long)Math.Max(0, sec * 1000.0));
                }
            }));
        }
        catch { }
    }

    private sealed class JsStringCallback : Java.Lang.Object, IValueCallback
    {
        private readonly Action<string?> _cb;
        public JsStringCallback(Action<string?> cb) => _cb = cb;
        public void OnReceiveValue(Java.Lang.Object? value) => _cb(value?.ToString());
    }

    public void SetTabVisible(bool visible)
    {
        _isTabVisible = visible;
        if (visible)
        {
            EnsureWebViewCreated();
            try
            {
                _webView?.OnResume();
            }
            catch { }
        }
        else if (_webView is not null)
        {
            try
            {
                CookieManager.Instance?.Flush();
                _webView.EvaluateJavascript("document.querySelectorAll('video,audio').forEach(e => e.pause());", null);
                _webView.OnPause();
            }
            catch { }
        }
    }

    public void DestroyWebView()
    {
        if (_webView is null)
            return;

        WebView webView = _webView;
        _webView = null;
        try
        {
            CookieManager.Instance?.Flush();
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
            return;

        if (Tag is not FrameLayout webHost)
            return;

        _webView = new WebView(Context);
        _webView.SetBackgroundColor(Color.ParseColor("#0F0F0F"));

        var settings = _webView.Settings;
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
        _webView.SetWebChromeClient(new EmbeddedChromeClient(_progressBar));
        _webView.LoadUrl(_currentUrl);

        webHost.AddView(_webView, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
    }

    private void OnUrlUpdated(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;

        _currentUrl = url;
        string display = url.Replace("https://", "").Replace("http://", "");
        _urlPill.Text = display.Length > 42 ? display[..42] + "…" : display;

        string? vid = YouTubeDownloadService.TryExtractVideoId(url);
        bool isVideoPage = !string.IsNullOrEmpty(vid) &&
                           (url.Contains("/watch", StringComparison.OrdinalIgnoreCase) ||
                            url.Contains("/shorts/", StringComparison.OrdinalIgnoreCase));

        bool wasVisible = _downloadDock.Visibility == ViewStates.Visible;
        _downloadDock.Visibility = isVideoPage ? ViewStates.Visible : ViewStates.Gone;
        if (isVideoPage)
        {
            _detectedVideoLabel.Text = $"Ролик ({vid})";
            if (!wasVisible)
            {
                _downloadDock.TranslationY = Dp(18);
                _downloadDock.Alpha = 0f;
                _downloadDock.Animate()!.TranslationY(0f).Alpha(1f).SetDuration(220).Start();
            }
        }

        CookieManager.Instance?.Flush();
    }

    private void TriggerDownload(YouTubeDownloadQuality quality)
    {
        try
        {
            CookieManager.Instance?.Flush();
            _webView?.EvaluateJavascript("document.querySelectorAll('video').forEach(v => v.pause());", null);
        }
        catch { }

        _onDownloadRequested(_currentUrl, quality);
    }

    private TextView MakeActionPill(Context ctx, string text, Color bg, Color fg, string contentDescription)
    {
        var tv = ObsidianUiFactory.CreatePillButton(ctx, text, textSizeSp: 11f, horizontalPaddingDp: 11,
            contentDescription: contentDescription, visualHeightDp: 32);
        ObsidianUiFactory.StylePill(tv, bg, fg, cornerRadiusDp: 16f);
        return tv;
    }

    private int Dp(float v) => ObsidianUiFactory.Dp(Context, v);

    private sealed class EmbeddedYouTubeClient : WebViewClient
    {
        private readonly YouTubeEmbeddedBrowserView _owner;
        public EmbeddedYouTubeClient(YouTubeEmbeddedBrowserView owner) => _owner = owner;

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

    private sealed class EmbeddedChromeClient : WebChromeClient
    {
        private readonly ProgressBar _bar;
        public EmbeddedChromeClient(ProgressBar bar) => _bar = bar;

        public override void OnProgressChanged(WebView? view, int newProgress)
        {
            base.OnProgressChanged(view, newProgress);
            _bar.Progress = newProgress;
            _bar.Visibility = newProgress is > 0 and < 100 ? ViewStates.Visible : ViewStates.Gone;
        }
    }
}
