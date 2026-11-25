using System;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Webkit;
using Android.Widget;
using Java.Interop;

namespace Exon.Android.Sections.YouTube;

/// <summary>
/// Ephemeral YouTube mobile browser dialog with an injected custom JS download extension bar.
/// Strictly hibernates and destroys the WebView instance the moment the dialog closes or download starts,
/// guaranteeing 0% background Chromium/JS battery drain.
/// </summary>
public sealed class YouTubeWebBrowserDialog : Dialog
{
    private const string InjectedExtensionScript = """
        (function() {
            if (window.__exonInjected) return;
            window.__exonInjected = true;

            function ensureBar() {
                var isVideoPage = location.pathname.indexOf('/watch') === 0 || location.pathname.indexOf('/shorts/') === 0;
                var existing = document.getElementById('exon-dl-bar');
                if (!isVideoPage) {
                    if (existing) existing.style.display = 'none';
                    return;
                }
                if (existing) {
                    existing.style.display = 'flex';
                    return;
                }
                var bar = document.createElement('div');
                bar.id = 'exon-dl-bar';
                bar.style.cssText = 'position:fixed;bottom:68px;right:12px;z-index:2147483647;display:flex;gap:8px;background:#0F172AEE;border:1px solid #38BDF8;padding:8px 12px;border-radius:999px;box-shadow:0 6px 20px rgba(0,0,0,0.65);font-family:sans-serif;';

                function makeBtn(label, mode, bg) {
                    var b = document.createElement('button');
                    b.textContent = label;
                    b.style.cssText = 'border:none;border-radius:999px;padding:7px 12px;font-size:13px;font-weight:600;color:#0F172A;background:' + bg + ';';
                    b.onclick = function(e) {
                        e.preventDefault();
                        e.stopPropagation();
                        if (window.ExonBridge && window.ExonBridge.downloadCurrent) {
                            window.ExonBridge.downloadCurrent(location.href, mode);
                        }
                    };
                    return b;
                }

                bar.appendChild(makeBtn('⬇ 1080p', '1080p', '#38BDF8'));
                bar.appendChild(makeBtn('⬇ 720p', '720p', '#7DD3FC'));
                bar.appendChild(makeBtn('🎵 Аудио', 'audio', '#34D399'));
                document.body.appendChild(bar);
            }

            setInterval(ensureBar, 900);
            ensureBar();
        })();
        """;

    private readonly Action<string, YouTubeDownloadQuality> _onDownloadRequested;
    private WebView? _webView;
    private FrameLayout? _webContainer;
    private bool _destroyed;

    public YouTubeWebBrowserDialog(
        Context context,
        Action<string, YouTubeDownloadQuality> onDownloadRequested)
        : base(context, global::Android.Resource.Style.ThemeBlackNoTitleBarFullScreen)
    {
        _onDownloadRequested = onDownloadRequested;
        BuildUi(context);
    }

    private void BuildUi(Context context)
    {
        float d = context.Resources?.DisplayMetrics?.Density ?? 2.75f;
        int pad = (int)(10 * d);

        var root = new LinearLayout(context)
        {
            Orientation = Orientation.Vertical
        };
        root.SetBackgroundColor(Color.ParseColor("#0E1116"));

        // Top toolbar with URL/Close & direct download fallback buttons
        var header = new LinearLayout(context)
        {
            Orientation = Orientation.Horizontal
        };
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetPadding(pad, pad, pad, pad);
        header.SetBackgroundColor(Color.ParseColor("#161B22"));

        var title = new TextView(context)
        {
            Text = "YouTube Браузер (усыпляется при выходе)",
            TextSize = 14f
        };
        title.SetTextColor(Color.ParseColor("#E2E8F0"));
        header.AddView(title, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        var closeBtn = new Button(context) { Text = "Закрыть ✕" };
        closeBtn.Click += (_, _) => Dismiss();
        header.AddView(closeBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));

        root.AddView(header, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        _webContainer = new FrameLayout(context);
        _webView = new WebView(context);
        var settings = _webView.Settings;
        settings.JavaScriptEnabled = true;
        settings.DomStorageEnabled = true;
        settings.MediaPlaybackRequiresUserGesture = true; // Prevent auto-playing heavy WebView video while just browsing!

        CookieManager.Instance?.SetAcceptCookie(true);
        CookieManager.Instance?.SetAcceptThirdPartyCookies(_webView, true);

        _webView.AddJavascriptInterface(new JsDownloadBridge(this), "ExonBridge");
        _webView.SetWebViewClient(new InjectingWebViewClient(InjectedExtensionScript));
        _webView.LoadUrl("https://m.youtube.com");

        _webContainer.AddView(_webView, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        root.AddView(_webContainer, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        SetContentView(root);
    }

    public override void OnBackPressed()
    {
        if (_webView is not null && _webView.CanGoBack())
        {
            _webView.GoBack();
            return;
        }
        base.OnBackPressed();
    }

    public override void Dismiss()
    {
        HibernateAndDestroyWebView();
        base.Dismiss();
    }

    private void TriggerDownloadFromBridge(string url, string mode)
    {
        var quality = mode switch
        {
            "720p" => YouTubeDownloadQuality.Video720p,
            "1080p" => YouTubeDownloadQuality.Video1080p,
            _ => YouTubeDownloadQuality.AudioOnlyOpus
        };

        _webView?.Post(() =>
        {
            _onDownloadRequested(url, quality);
            Dismiss();
        });
    }

    private void HibernateAndDestroyWebView()
    {
        if (_destroyed)
            return;
        _destroyed = true;

        var wv = _webView;
        _webView = null;
        if (wv is null)
            return;

        try
        {
            CookieManager.Instance?.Flush();
            wv.StopLoading();
            wv.LoadUrl("about:blank");
            wv.OnPause();
            wv.PauseTimers();
            _webContainer?.RemoveView(wv);
            wv.RemoveAllViews();
            wv.Destroy();
        }
        catch
        {
            // Ignore WebView teardown exceptions
        }
    }

    private sealed class InjectingWebViewClient : WebViewClient
    {
        private readonly string _script;

        public InjectingWebViewClient(string script) => _script = script;

        public override void OnPageFinished(WebView? view, string? url)
        {
            base.OnPageFinished(view, url);
            view?.EvaluateJavascript(_script, null);
        }
    }

    private sealed class JsDownloadBridge : Java.Lang.Object
    {
        private readonly YouTubeWebBrowserDialog _owner;

        public JsDownloadBridge(YouTubeWebBrowserDialog owner) => _owner = owner;

        [JavascriptInterface]
        [Export("downloadCurrent")]
        public void DownloadCurrent(string url, string mode)
        {
            _owner.TriggerDownloadFromBridge(url, mode);
        }
    }
}
