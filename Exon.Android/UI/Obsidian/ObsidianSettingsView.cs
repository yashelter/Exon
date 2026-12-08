using System;
using System.Linq;
using Android;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Text.Style;
using Android.Views;
using Android.Widget;
using Exon.Android.Diagnostics;
using Exon.Core.Domain;

namespace Exon.Android.UI.Obsidian;

/// <summary>
/// Unified Obsidian Studio Settings tab:
/// - Navidrome and Companion server config, manual sync, Auto-download on sync switch, compact Download List button
/// - YouTube cache quota, direct URL download, yt-dlp self-update
/// - Playback preferences (ReplayGain, Smart Queue, Speed) and system permissions
/// - Live Diagnostic Log Viewer with Errors-only filter and one-tap Clipboard Copy.
/// </summary>
public sealed class ObsidianSettingsView : ScrollView
{
    private readonly float _density;
    private readonly ExonServiceContainer _svc;

    private readonly TextView _lblNavStatus;
    private readonly CheckBox _chkAutoDownloadOnSync;
    private readonly TextView _btnDownloadListCompact;
    private readonly TextView _lblPermNotif;
    private readonly TextView _lblYtStatus;
    private readonly TextView _btnToggleRg;
    private readonly TextView _btnToggleSmart;
    private readonly TextView _btnSpeed;
    private readonly TextView _updateStatus;
    private readonly TextView _updateButton;

    private readonly TextView _chipLogsAll;
    private readonly TextView _chipLogsErrors;
    private readonly TextView _logConsoleText;
    private bool _errorsOnly;
    private int _refreshGeneration;

    public event Action? ConfigureNavidromeClicked;
    public event Action? SyncNavidromeClicked;
    public event Action? ForceDownloadNavidromeListClicked;
    public event Action? RequestPermissionsClicked;
    public event Action? OpenAppPermissionsSettingsClicked;
    public event Action? PasteYouTubeUrlClicked;
    public event Action? ConfigureYouTubeQuotaClicked;
    public event Action? UpdateYtDlpClicked;
    public event Action? UpdateApplicationClicked;
    public event Action? SpeedPickerClicked;
    public event Action<string>? ToastRequested;

    public ObsidianSettingsView(Context context, ExonServiceContainer svc) : base(context)
    {
        _svc = svc;
        _density = context.Resources?.DisplayMetrics?.Density ?? 2.75f;
        VerticalScrollBarEnabled = false;
        SetClipToPadding(false);

        var root = new LinearLayout(context) { Orientation = Orientation.Vertical };
        root.SetPadding(Dp(16), Dp(4), Dp(16), Dp(16));

        LinearLayout updateCard = CreateCard(context, "ОБНОВЛЕНИЯ EXON", ObsidianColors.AccentNavidrome);
        _updateStatus = CreateSubLabel(context);
        _updateButton = CreateActionPill(context, "Проверить обновления", ObsidianColors.AccentNavidrome, filled: true);
        _updateButton.Click += (_, _) => UpdateApplicationClicked?.Invoke();
        updateCard.AddView(_updateStatus);
        updateCard.AddView(_updateButton, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(48)));
        root.AddView(updateCard, CardParams());

        // ── 1. Navidrome + Companion + Offline Sync Card ─────────────────────
        var navCard = CreateCard(context, "NAVIDROME & ОФЛАЙН-СИНХРОНИЗАЦИЯ", ObsidianColors.AccentNavidrome);
        _lblNavStatus = CreateSubLabel(context);
        navCard.AddView(_lblNavStatus);

        var navBtns = CreateButtonRow(context);
        var btnNavCfg = CreateActionPill(context, "Сервер", ObsidianColors.AccentNavidrome, filled: true);
        btnNavCfg.Click += (_, _) => ConfigureNavidromeClicked?.Invoke();
        var btnNavSync = CreateActionPill(context, "Синк", ObsidianColors.AccentNavidrome, filled: false);
        btnNavSync.Click += (_, _) => SyncNavidromeClicked?.Invoke();
        _btnDownloadListCompact = CreateActionPill(context, "⬇ Скачать все", ObsidianColors.TextPrimary, filled: false);
        _btnDownloadListCompact.Click += (_, _) => ForceDownloadNavidromeListClicked?.Invoke();

        navBtns.AddView(btnNavCfg, new LinearLayout.LayoutParams(0, Dp(48), 1f) { RightMargin = Dp(6) });
        navBtns.AddView(btnNavSync, new LinearLayout.LayoutParams(0, Dp(48), 0.9f) { RightMargin = Dp(6) });
        navBtns.AddView(_btnDownloadListCompact, new LinearLayout.LayoutParams(0, Dp(48), 1.25f));
        navCard.AddView(navBtns);

        _chkAutoDownloadOnSync = new CheckBox(context)
        {
            Text = "Автоматически скачивать новые треки при синхронизации",
            TextSize = 12f,
            Checked = _svc.Navidrome.AutoDownloadOnSync
        };
        _chkAutoDownloadOnSync.SetTextColor(ObsidianColors.TextPrimary);
        _chkAutoDownloadOnSync.CheckedChange += (_, e) =>
        {
            _svc.Navidrome.AutoDownloadOnSync = e.IsChecked;
            ToastRequested?.Invoke(e.IsChecked
                ? "Автоскачивание при синхронизации включено"
                : "Автоскачивание при синхронизации выключено");
        };
        navCard.AddView(_chkAutoDownloadOnSync, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = Dp(10)
        });
        root.AddView(navCard, CardParams());

        // ── 2. YouTube Module Card ───────────────────────────────────────────
        var ytCard = CreateCard(context, "YOUTUBE И ХРАНИЛИЩЕ", ObsidianColors.AccentYouTube);
        _lblYtStatus = CreateSubLabel(context);
        ytCard.AddView(_lblYtStatus);

        var ytBtns1 = CreateButtonRow(context);
        var btnYtUrl = CreateActionPill(context, "Скачать по URL", ObsidianColors.AccentYouTube, filled: true);
        btnYtUrl.Click += (_, _) => PasteYouTubeUrlClicked?.Invoke();
        var btnYtQuota = CreateActionPill(context, "Лимит кэша", ObsidianColors.AccentYouTube, filled: false);
        btnYtQuota.Click += (_, _) => ConfigureYouTubeQuotaClicked?.Invoke();
        ytBtns1.AddView(btnYtUrl, new LinearLayout.LayoutParams(0, Dp(48), 1f) { RightMargin = Dp(8) });
        ytBtns1.AddView(btnYtQuota, new LinearLayout.LayoutParams(0, Dp(48), 1f));
        ytCard.AddView(ytBtns1);

        var btnYtDlp = CreateActionPill(context, "Обновить локальный экстрактор yt-dlp", ObsidianColors.TextMuted, filled: false);
        btnYtDlp.Click += (_, _) => UpdateYtDlpClicked?.Invoke();
        ytCard.AddView(btnYtDlp, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(48)) { TopMargin = Dp(2) });
        root.AddView(ytCard, CardParams());

        // ── 3. Playback & Permissions Card ───────────────────────────────────
        var audioCard = CreateCard(context, "ЗВУК И РАЗРЕШЕНИЯ", ObsidianColors.AccentNavidrome);
        var audioBtns = CreateButtonRow(context);

        _btnToggleRg = CreateActionPill(context, "ReplayGain: ON", ObsidianColors.AccentNavidrome, filled: false);
        _btnToggleRg.Click += (_, _) =>
        {
            _svc.Playback.IsReplayGainEnabled = !_svc.Playback.IsReplayGainEnabled;
            RefreshState();
        };

        _btnToggleSmart = CreateActionPill(context, "Умная: ON", ObsidianColors.AccentNavidrome, filled: false);
        _btnToggleSmart.Click += (_, _) =>
        {
            _svc.Playback.ToggleSmartOrder();
            RefreshState();
        };

        _btnSpeed = CreateActionPill(context, "1.0x", ObsidianColors.TextMuted, filled: false);
        _btnSpeed.Click += (_, _) => SpeedPickerClicked?.Invoke();

        audioBtns.AddView(_btnToggleRg, new LinearLayout.LayoutParams(0, Dp(48), 1.25f) { RightMargin = Dp(6) });
        audioBtns.AddView(_btnToggleSmart, new LinearLayout.LayoutParams(0, Dp(48), 1.15f) { RightMargin = Dp(6) });
        audioBtns.AddView(_btnSpeed, new LinearLayout.LayoutParams(0, Dp(48), 0.7f));
        audioCard.AddView(audioBtns, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(4) });

        _lblPermNotif = CreateStatusRow(context, audioCard, "Уведомления плеера и загрузок");
        var permRow = CreateButtonRow(context);
        var btnReqPerm = CreateActionPill(context, "Запросить права", ObsidianColors.TextMuted, filled: false);
        btnReqPerm.Click += (_, _) => RequestPermissionsClicked?.Invoke();
        var btnSysPerm = CreateActionPill(context, "Настройки Android", ObsidianColors.TextMuted, filled: false);
        btnSysPerm.Click += (_, _) => OpenAppPermissionsSettingsClicked?.Invoke();
        permRow.AddView(btnReqPerm, new LinearLayout.LayoutParams(0, Dp(48), 1f) { RightMargin = Dp(6) });
        permRow.AddView(btnSysPerm, new LinearLayout.LayoutParams(0, Dp(48), 1f));
        audioCard.AddView(permRow);
        root.AddView(audioCard, CardParams());

        // ── 4. Diagnostics & Error Logs Card ─────────────────────────────────
        var logCard = CreateCard(context, "ЛОГИ И ОШИБКИ (ДИАГНОСТИКА)", ObsidianColors.HeartRose);

        var filterRow = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        filterRow.SetGravity(GravityFlags.CenterVertical);
        _chipLogsAll = CreateActionPill(context, "Все логи", ObsidianColors.AccentNavidrome, filled: true);
        _chipLogsErrors = CreateActionPill(context, "Только ошибки (0)", ObsidianColors.HeartRose, filled: false);
        _chipLogsAll.Click += (_, _) => { _errorsOnly = false; RefreshLogs(); };
        _chipLogsErrors.Click += (_, _) => { _errorsOnly = true; RefreshLogs(); };
        filterRow.AddView(_chipLogsAll, new LinearLayout.LayoutParams(0, Dp(48), 1f) { RightMargin = Dp(6) });
        filterRow.AddView(_chipLogsErrors, new LinearLayout.LayoutParams(0, Dp(48), 1.2f));
        logCard.AddView(filterRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(8) });

        var copyRow = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        copyRow.SetGravity(GravityFlags.CenterVertical);

        var btnCopyErrors = CreateIconActionPill(context, Resource.Drawable.ic_copy, "Копировать ошибки", ObsidianColors.HeartRose, filled: true);
        btnCopyErrors.Click += (_, _) => CopyLogsToClipboard(errorsOnly: true);

        var btnCopyAll = CreateIconActionPill(context, Resource.Drawable.ic_copy, "Все логи", ObsidianColors.AccentNavidrome, filled: false);
        btnCopyAll.Click += (_, _) => CopyLogsToClipboard(errorsOnly: false);

        var (btnClearLogs, _, clearW, clearH) = ObsidianUiFactory.CreateRoundedIconButton(
            context,
            Resource.Drawable.ic_trash,
            visualWidthDp: 38,
            visualHeightDp: 38,
            iconSizeDp: 16,
            cornerRadiusDp: 10f,
            fill: Color.ParseColor("#12FFFFFF"),
            stroke: ObsidianColors.BorderSubtle,
            strokeWidthPx: Math.Max(1, Dp(1)),
            iconTint: ObsidianColors.TextMuted,
            contentDescription: "Очистить логи");
        btnClearLogs.Click += (_, _) =>
        {
            ExonLog.Clear();
            RefreshLogs();
            ToastRequested?.Invoke("Логи очищены");
        };

        copyRow.AddView(btnCopyErrors, new LinearLayout.LayoutParams(0, Dp(48), 1.35f) { RightMargin = Dp(6) });
        copyRow.AddView(btnCopyAll, new LinearLayout.LayoutParams(0, Dp(48), 1f) { RightMargin = Dp(6) });
        copyRow.AddView(btnClearLogs, new LinearLayout.LayoutParams(clearW, clearH));
        logCard.AddView(copyRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(10) });

        var consoleBox = new ScrollView(context)
        {
            Background = ObsidianColors.RoundedRect(Color.ParseColor("#080B10"), Dp(12), ObsidianColors.BorderSubtle, Math.Max(1, Dp(1)))
        };
        consoleBox.SetPadding(Dp(10), Dp(10), Dp(10), Dp(10));
        consoleBox.NestedScrollingEnabled = true;

        _logConsoleText = new TextView(context)
        {
            TextSize = 10.8f,
            Typeface = Typeface.Monospace
        };
        _logConsoleText.SetTextIsSelectable(true);
        _logConsoleText.SetTextColor(ObsidianColors.TextMuted);
        consoleBox.AddView(_logConsoleText, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        logCard.AddView(consoleBox, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(260)));
        root.AddView(logCard, CardParams());

        AddView(root, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        RefreshState();
    }

    public void RefreshState()
    {
        if (Context is null) return;
        RefreshAppUpdate();

        bool hasNotif = !OperatingSystem.IsAndroidVersionAtLeast(33)
            || Context.CheckSelfPermission(Manifest.Permission.PostNotifications) == Permission.Granted;
        SetStatusBadge(_lblPermNotif, hasNotif, hasNotif ? "✓ Выдано" : "✗ Не выдано");

        if (_chkAutoDownloadOnSync.Checked != _svc.Navidrome.AutoDownloadOnSync)
            _chkAutoDownloadOnSync.Checked = _svc.Navidrome.AutoDownloadOnSync;

        bool rg = _svc.Playback.IsReplayGainEnabled;
        _btnToggleRg.Text = rg ? "ReplayGain: ON" : "ReplayGain: OFF";
        StyleActionPill(_btnToggleRg, ObsidianColors.AccentNavidrome, filled: rg);

        bool smart = _svc.Playback.IsSmartOrderEnabled;
        _btnToggleSmart.Text = smart ? "Умная: ON" : "Умная: OFF";
        StyleActionPill(_btnToggleSmart, ObsidianColors.AccentNavidrome, filled: smart);

        _btnSpeed.Text = $"{_svc.Playback.PlaybackSpeed:0.##}x";

        RefreshLogs();

        int gen = Interlocked.Increment(ref _refreshGeneration);
        _ = Task.Run(() =>
        {
            string? url = _svc.Database.GetSetting("nav_url");
            string? user = _svc.Database.GetSetting("nav_user");
            var navTracks = _svc.Database.GetTracks(MediaSection.Navidrome);
            int dlCount = navTracks.Count(t => t.IsDownloadedLocally);
            int totalNav = navTracks.Count;

            long usedMb = _svc.YouTube.GetCacheUsageBytes() / (1024L * 1024L);
            int limitGb = _svc.YouTube.GetQuotaLimitGb();
            int jobs = _svc.YouTubeDownloads.GetQueueSnapshot().Count;
            bool ytSignedIn = Exon.Android.Sections.YouTube.YouTubeWebViewCookies.HasAuthenticatedSession();

            Post(() =>
            {
                if (Context is null || gen != Volatile.Read(ref _refreshGeneration))
                    return;

                _lblNavStatus.Text = _svc.Navidrome.IsConfigured
                    ? $"{url} ({user}) · Офлайн: {dlCount}/{totalNav}"
                    : "Сервер не настроен — нажми «Сервер»";

                int missing = totalNav - dlCount;
                _btnDownloadListCompact.Text = missing > 0 ? $"⬇ Скачать ({missing})" : "⟳ Перекачать";

                string ytSession = ytSignedIn
                    ? "Сессия: вход выполнен ✓ (yt-dlp)"
                    : "Сессия: гость (YoutubeExplode)";
                _lblYtStatus.Text = jobs > 0
                    ? $"Кэш: {usedMb} МБ / {limitGb} ГБ · В очереди: {jobs} · {ytSession}"
                    : $"Кэш YouTube: {usedMb} МБ / {limitGb} ГБ · {ytSession}";
            });
        });
    }

    public void RefreshAppUpdate()
    {
        _updateStatus.Text = _svc.AppUpdates.State.Status;
        _updateButton.Text = _svc.AppUpdates.State.ActionText;
        _updateButton.Enabled = !_svc.AppUpdates.State.IsBusy;
        _updateButton.Alpha = _svc.AppUpdates.State.IsBusy ? 0.6f : 1f;
    }

    public void RefreshLogs()
    {
        int errCount = ExonLog.GetErrorCount();
        _chipLogsErrors.Text = $"Только ошибки ({errCount})";
        StyleActionPill(_chipLogsAll, ObsidianColors.AccentNavidrome, filled: !_errorsOnly);
        StyleActionPill(_chipLogsErrors, ObsidianColors.HeartRose, filled: _errorsOnly);

        var items = ExonLog.GetSnapshot(_errorsOnly);
        if (items.Count == 0)
        {
            _logConsoleText.Text = _errorsOnly ? "Ошибок пока нет ✓" : "Журнал пуст";
            return;
        }

        var ssb = new SpannableStringBuilder();
        for (int i = items.Count - 1; i >= 0; i--)
        {
            var e = items[i];
            int start = ssb.Length();
            string tag = e.Level switch
            {
                ExonLogLevel.Error => "ERR",
                ExonLogLevel.Warn => "WRN",
                _ => "INF"
            };
            Color col = e.Level switch
            {
                ExonLogLevel.Error => ObsidianColors.HeartRose,
                ExonLogLevel.Warn => Color.ParseColor("#FBBF24"),
                _ => ObsidianColors.TextPrimary
            };

            string header = $"[{e.LocalTime:HH:mm:ss}] [{tag}] [{e.Tag}] ";
            ssb.Append(header);
            ssb.SetSpan(new ForegroundColorSpan(col), start, start + header.Length, SpanTypes.ExclusiveExclusive);

            int msgStart = ssb.Length();
            ssb.Append(e.Message);
            ssb.Append("\n");
            if (e.Level == ExonLogLevel.Error)
                ssb.SetSpan(new ForegroundColorSpan(Color.ParseColor("#FDA4AF")), msgStart, ssb.Length(), SpanTypes.ExclusiveExclusive);

            if (!string.IsNullOrWhiteSpace(e.ExceptionDetails))
            {
                int exStart = ssb.Length();
                string details = e.ExceptionDetails.Length > 1200
                    ? e.ExceptionDetails[..1200] + "…"
                    : e.ExceptionDetails;
                ssb.Append(details);
                ssb.Append("\n");
                ssb.SetSpan(new ForegroundColorSpan(ObsidianColors.TextMuted), exStart, ssb.Length(), SpanTypes.ExclusiveExclusive);
            }

            ssb.Append("\n");
        }

        _logConsoleText.SetText(ssb, TextView.BufferType.Spannable);
    }

    private void CopyLogsToClipboard(bool errorsOnly)
    {
        if (Context is null) return;
        string payload = ExonLog.FormatForClipboard(errorsOnly);
        var cm = Context.GetSystemService(Context.ClipboardService) as global::Android.Content.ClipboardManager;
        if (cm is not null)
        {
            cm.PrimaryClip = ClipData.NewPlainText("Exon Logs", payload);
            ToastRequested?.Invoke(errorsOnly
                ? "Ошибки скопированы в буфер обмена ✓"
                : "Все логи скопированы в буфер обмена ✓");
        }
    }

    private LinearLayout CreateCard(Context ctx, string title, Color accent)
    {
        var card = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
        card.SetPadding(Dp(14), Dp(13), Dp(14), Dp(14));
        card.Background = ObsidianColors.RoundedRect(
            ObsidianColors.BgSurface,
            Dp(16),
            ObsidianColors.BorderSubtle,
            Math.Max(1, Dp(1)));

        var hdr = new TextView(ctx) { Text = title, TextSize = 10.5f, Typeface = Typeface.DefaultBold };
        hdr.SetTextColor(accent);
        card.AddView(hdr, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(8) });
        return card;
    }

    private TextView CreateSubLabel(Context ctx)
    {
        var tv = new TextView(ctx) { TextSize = 12f };
        tv.SetTextColor(ObsidianColors.TextMuted);
        tv.SetPadding(0, 0, 0, Dp(10));
        return tv;
    }

    private TextView CreateStatusRow(Context ctx, LinearLayout parent, string label)
    {
        var row = new LinearLayout(ctx) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        var tvLabel = new TextView(ctx) { Text = label, TextSize = 12f };
        tvLabel.SetTextColor(ObsidianColors.TextPrimary);

        var badge = new TextView(ctx) { TextSize = 10.5f, Typeface = Typeface.DefaultBold, Gravity = GravityFlags.Center };
        badge.SetPadding(Dp(8), Dp(3), Dp(8), Dp(3));

        row.AddView(tvLabel, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        row.AddView(badge, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        parent.AddView(row, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(8) });
        return badge;
    }

    private void SetStatusBadge(TextView badge, bool ok, string text)
    {
        badge.Text = text;
        badge.SetTextColor(ok ? ObsidianColors.OfflineGreenText : ObsidianColors.HeartRose);
        badge.Background = ObsidianColors.RoundedRect(
            ok ? ObsidianColors.OfflineGreenBg : ObsidianColors.WithAlpha(ObsidianColors.HeartRose, 38),
            Dp(7));
    }

    private LinearLayout CreateButtonRow(Context ctx)
    {
        var row = new LinearLayout(ctx) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        return row;
    }

    private TextView CreateActionPill(Context ctx, string text, Color accent, bool filled)
    {
        var tv = ObsidianUiFactory.CreatePillButton(
            ctx, text, textSizeSp: 11.5f, horizontalPaddingDp: 9, contentDescription: text, visualHeightDp: 36);
        StyleActionPill(tv, accent, filled);
        return tv;
    }

    private void StyleActionPill(TextView tv, Color accent, bool filled)
    {
        if (filled)
        {
            ObsidianUiFactory.StylePill(tv, accent, ObsidianColors.BgCanvas, cornerRadiusDp: 10f);
        }
        else
        {
            ObsidianUiFactory.StylePill(
                tv,
                Color.ParseColor("#12FFFFFF"),
                ObsidianColors.TextPrimary,
                cornerRadiusDp: 10f,
                stroke: ObsidianColors.WithAlpha(accent, 85),
                strokeWidthPx: Math.Max(1, Dp(1)));
        }
    }

    private LinearLayout CreateIconActionPill(Context ctx, int iconRes, string text, Color accent, bool filled)
    {
        int insetY = Dp(5);
        var row = new LinearLayout(ctx)
        {
            Orientation = Orientation.Horizontal,
            Clickable = true,
            Focusable = true,
            ContentDescription = text
        };
        row.SetGravity(GravityFlags.Center);
        row.SetMinimumHeight(Dp(48));
        row.SetPadding(Dp(10), insetY, Dp(10), insetY);
        Drawable shape = filled
            ? ObsidianColors.RoundedRect(accent, Dp(10))
            : ObsidianColors.RoundedRect(Color.ParseColor("#12FFFFFF"), Dp(10), ObsidianColors.WithAlpha(accent, 90), Math.Max(1, Dp(1)));
        row.Background = ObsidianUiFactory.WithRipple(new global::Android.Graphics.Drawables.InsetDrawable(shape, 0, insetY, 0, insetY));

        Color fg = filled ? ObsidianColors.BgCanvas : ObsidianColors.TextPrimary;
        var iv = new ImageView(ctx) { ImportantForAccessibility = ImportantForAccessibility.No };
        iv.SetImageResource(iconRes);
        iv.SetColorFilter(fg, PorterDuff.Mode.SrcIn);
        var tv = new TextView(ctx) { Text = text, TextSize = 11.5f, Typeface = Typeface.DefaultBold };
        tv.SetSingleLine(true);
        tv.SetTextColor(fg);

        row.AddView(iv, new LinearLayout.LayoutParams(Dp(15), Dp(15)) { RightMargin = Dp(6) });
        row.AddView(tv);
        return row;
    }

    private LinearLayout.LayoutParams CardParams() => new(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(12) };

    private int Dp(float v) => ObsidianUiFactory.Dp(_density, v);
}
