using System;
using System.Linq;
using Android;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using AndroidX.RecyclerView.Widget;
using Google.Android.Material.MaterialSwitch;
using Google.Android.Material.BottomSheet;
using Exon.Android.Sections.YouTube;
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
    private readonly MaterialSwitch _chkAutoDownloadOnSync;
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
    private const long MB = 1024L * 1024L;
    private readonly TextView _overview;
    private readonly TextView _errors;
    private readonly TextView _ytAccount;
    private readonly TextView _cacheUsage;
    private readonly TextView _preamp;
    private readonly LinearLayout _updateCard;
    private readonly MaterialSwitch _wifiOnly;
    private LogAdapter? _visibleLogs;
    private bool _signedIn;
    private bool _refreshPending;
    private bool _logsPending;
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
    public event Action<bool>? YouTubeAccountClicked;
    public event Action<string>? ToastRequested;

    public ObsidianSettingsView(Context context, ExonServiceContainer svc) : base(context)
    {
        _svc = svc;
        _density = context.Resources?.DisplayMetrics?.Density ?? 2.75f;
        VerticalScrollBarEnabled = false;
        SetClipToPadding(false);

        var root = new LinearLayout(context) { Orientation = Orientation.Vertical };
        root.SetPadding(Dp(16), Dp(4), Dp(16), Dp(16));

        LinearLayout summary = CreateCard(context, "СОСТОЯНИЕ", ObsidianColors.AccentNavidrome);
        _overview = CreateSubLabel(context);
        _errors = CreateSubLabel(context);
        summary.AddView(_overview);
        summary.AddView(_errors);
        HorizontalScrollView shortcuts = new(context) { HorizontalScrollBarEnabled = false };
        LinearLayout links = CreateButtonRow(context);
        shortcuts.AddView(links);
        summary.AddView(shortcuts);
        root.AddView(summary, CardParams());

        _updateCard = CreateCard(context, "ОБНОВЛЕНИЕ EXON", ObsidianColors.AccentNavidrome);
        _updateStatus = CreateSubLabel(context);
        _updateButton = CreateActionPill(context, "Проверить обновления", ObsidianColors.AccentNavidrome, filled: true);
        _updateButton.Click += (_, _) => UpdateApplicationClicked?.Invoke();
        _updateCard.AddView(_updateStatus);
        _updateCard.AddView(_updateButton, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(48)));
        root.AddView(_updateCard, CardParams());

        // ── 1. Navidrome + Companion + Offline Sync Card ─────────────────────
        var navCard = CreateCard(context, "NAVIDROME & ОФЛАЙН-СИНХРОНИЗАЦИЯ", ObsidianColors.AccentNavidrome);
        _lblNavStatus = CreateSubLabel(context);
        navCard.AddView(_lblNavStatus);

        var navBtns = CreateButtonRow(context);
        var btnNavCfg = CreateActionPill(context, "Сервер", ObsidianColors.AccentNavidrome, filled: true);
        btnNavCfg.Click += (_, _) => ConfigureNavidromeClicked?.Invoke();
        var btnNavSync = CreateActionPill(context, "Синк", ObsidianColors.AccentNavidrome, filled: false);
        btnNavSync.Click += (_, _) => SyncNavidromeClicked?.Invoke();
        _btnDownloadListCompact = CreateActionPill(context, "Скачать все", ObsidianColors.TextPrimary, filled: false);
        _btnDownloadListCompact.Click += (_, _) => ForceDownloadNavidromeListClicked?.Invoke();

        navBtns.AddView(btnNavCfg, new LinearLayout.LayoutParams(0, Dp(48), 1f) { RightMargin = Dp(6) });
        navBtns.AddView(btnNavSync, new LinearLayout.LayoutParams(0, Dp(48), 0.9f) { RightMargin = Dp(6) });
        navBtns.AddView(_btnDownloadListCompact, new LinearLayout.LayoutParams(0, Dp(48), 1.25f));
        navCard.AddView(navBtns);

        _chkAutoDownloadOnSync = new MaterialSwitch(context)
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
        _wifiOnly = new MaterialSwitch(context)
        {
            Text = "Автозагрузка только по Wi-Fi",
            Checked = _svc.Navidrome.AutoDownloadWifiOnly,
            TextSize = 12f
        };
        _wifiOnly.CheckedChange += (_, e) => _svc.Navidrome.AutoDownloadWifiOnly = e.IsChecked;
        _wifiOnly.SetMinimumHeight(Dp(48));
        _chkAutoDownloadOnSync.SetMinimumHeight(Dp(48));
        navCard.AddView(_wifiOnly);
        root.AddView(navCard, CardParams());

        // ── 2. YouTube Module Card ───────────────────────────────────────────
        var ytCard = CreateCard(context, "YOUTUBE И ХРАНИЛИЩЕ", ObsidianColors.AccentYouTube);
        _lblYtStatus = CreateSubLabel(context);
        ytCard.AddView(_lblYtStatus);
        _ytAccount = CreateActionPill(context, "Войти в YouTube", ObsidianColors.AccentYouTube, false);
        _ytAccount.Click += (_, _) => YouTubeAccountClicked?.Invoke(_signedIn);
        ytCard.AddView(_ytAccount);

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

        _btnToggleRg = CreateActionPill(context, "ReplayGain: вкл", ObsidianColors.AccentNavidrome, filled: false);
        _btnToggleRg.Click += (_, _) =>
        {
            _svc.Playback.IsReplayGainEnabled = !_svc.Playback.IsReplayGainEnabled;
            RefreshState();
        };

        _btnToggleSmart = CreateActionPill(context, "Умная: вкл", ObsidianColors.AccentNavidrome, filled: false);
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

        _preamp = CreateActionPill(context, "Предусиление ReplayGain", ObsidianColors.AccentNavidrome, false);
        _preamp.Click += (_, _) =>
        {
            int[] levels = [-9, -6, -3, 0, 3, 6, 9];
            ObsidianUiFactory.ShowChoices(context, "Предусиление ReplayGain", levels.Select(l => $"{l:+0;-0;0} дБ").ToArray(), index =>
            {
                _svc.Playback.ReplayGainPreampDb = levels[index];
                RefreshState();
            });
        };
        audioCard.AddView(_preamp);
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
        LinearLayout cacheCard = CreateCard(context, "ХРАНИЛИЩЕ", ObsidianColors.AccentNavidrome);
        _cacheUsage = CreateSubLabel(context);
        cacheCard.AddView(_cacheUsage);
        TextView clear = CreateActionPill(context, "Очистить кэш стриминга и обложек", ObsidianColors.AccentNavidrome, false);
        clear.Click += async (_, _) =>
        {
            clear.Enabled = false;
            try
            {
                await Task.Run(() =>
                {
                    _svc.Playback.ClearStreamCache();
                    _svc.CoverArt.ClearCache();
                });
                ToastRequested?.Invoke("Временный кэш очищен");
            }
            catch (Exception ex)
            {
                ExonLog.Error("Settings", "Cache cleanup failed.", ex);
                ToastRequested?.Invoke("Не удалось очистить кэш");
            }
            finally
            {
                clear.Enabled = true;
                RefreshState();
            }
        };
        cacheCard.AddView(clear);
        TextView interrupted = CreateActionPill(context, "Очистить прерванные загрузки", ObsidianColors.AccentYouTube, false);
        interrupted.Click += async (_, _) =>
        {
            try
            {
                await Task.Run(() => _svc.YouTube.ClearInterruptedDownloads());
                RefreshState();
            }
            catch (Exception ex)
            {
                ExonLog.Error("Settings", "Staging cleanup failed.", ex);
                ToastRequested?.Invoke("Не удалось очистить кэш");
            }
        };
        cacheCard.AddView(interrupted);
        root.AddView(cacheCard, CardParams());

        var logCard = CreateCard(context, "ЛОГИ И ОШИБКИ (ДИАГНОСТИКА)", ObsidianColors.HeartRose);

        var filterRow = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        filterRow.SetGravity(GravityFlags.CenterVertical);
        _chipLogsAll = CreateActionPill(context, "Все логи", ObsidianColors.AccentNavidrome, filled: true);
        _chipLogsErrors = CreateActionPill(context, "Только ошибки (0)", ObsidianColors.HeartRose, filled: false);
        _chipLogsAll.Click += (_, _) => ShowLogSheet(context, false);
        _chipLogsErrors.Click += (_, _) => ShowLogSheet(context, true);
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
            fill: ObsidianColors.TintSubtle,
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

        root.AddView(logCard, CardParams());
        foreach ((string label, View target) in new (string, View)[]
        {
            ("Сервер", navCard), ("YouTube", ytCard), ("Аудио", audioCard), ("Кэш", cacheCard), ("Логи", logCard)
        })
        {
            TextView link = CreateActionPill(context, label, ObsidianColors.AccentNavidrome, false);
            link.Click += (_, _) => SmoothScrollTo(0, target.Top);
            links.AddView(link, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(48)) { RightMargin = Dp(6) });
        }

        AddView(root, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        RefreshState();
    }

    public void RefreshState()
    {
        if (Context is null) return;
        RefreshAppUpdate();

        bool hasNotif = !OperatingSystem.IsAndroidVersionAtLeast(33)
            || Context.CheckSelfPermission(Manifest.Permission.PostNotifications) == Permission.Granted;
        SetStatusBadge(_lblPermNotif, hasNotif, hasNotif ? "Выдано" : "Не выдано");

        if (_chkAutoDownloadOnSync.Checked != _svc.Navidrome.AutoDownloadOnSync)
            _chkAutoDownloadOnSync.Checked = _svc.Navidrome.AutoDownloadOnSync;

        bool rg = _svc.Playback.IsReplayGainEnabled;
        _btnToggleRg.Text = rg ? "ReplayGain: вкл" : "ReplayGain: выкл";
        StyleActionPill(_btnToggleRg, ObsidianColors.AccentNavidrome, filled: rg);

        _btnToggleSmart.Visibility = _svc.Playback.ActiveSection == MediaSection.Navidrome ? ViewStates.Visible : ViewStates.Gone;
        bool smart = _svc.Playback.IsSmartOrderEnabled;
        _btnToggleSmart.Text = smart ? "Умная: вкл" : "Умная: выкл";
        StyleActionPill(_btnToggleSmart, ObsidianColors.AccentNavidrome, filled: smart);

        _preamp.Text = $"Предусиление ReplayGain · {_svc.Playback.ReplayGainPreampDb:+0;-0;0} дБ";
        _btnSpeed.Text = $"{_svc.Playback.PlaybackSpeed:0.##}x";

        RefreshLogs();

        if (_refreshPending || Visibility != ViewStates.Visible)
        {
            return;
        }
        _refreshPending = true;
        PostDelayed(() =>
        {
            _refreshPending = false;
            if (IsShown)
            {
                RefreshStorage();
            }
        }, 300);
    }

    private void RefreshStorage()
    {
        int gen = Interlocked.Increment(ref _refreshGeneration);
        _ = Task.Run(() =>
        {
            try
            {
                ReadStorage(gen);
            }
            catch (Exception ex)
            {
                ExonLog.Error("Settings", "Storage usage lookup failed.", ex);
            }
        });
    }

    private void ReadStorage(int gen)
    {
        string? url = _svc.Database.GetSetting("nav_url");
        string? user = _svc.Database.GetSetting("nav_user");
        var navTracks = _svc.Database.GetTracks(MediaSection.Navidrome);
        int dlCount = navTracks.Count(t => t.IsDownloadedLocally);
        int totalNav = navTracks.Count;

        long usedMb = _svc.YouTube.GetCacheUsageBytes() / (1024L * 1024L);
        long navMb = navTracks.Where(t => t.IsDownloadedLocally).Sum(t => t.FileSizeBytes) / MB;
        long streamMb = _svc.Playback.StreamCacheBytesUsed / MB;
        long coverMb = _svc.CoverArt.CacheBytesUsed / MB;
        long partialMb = _svc.YouTube.GetPartialUsageBytes() / MB;
        int limitGb = _svc.YouTube.GetQuotaLimitGb();
        var queue = _svc.YouTubeDownloads.GetQueueSnapshot();
        int activeJobs = queue.Count(j => !j.IsFailed);
        int failedJobs = queue.Count - activeJobs;
        bool ytSignedIn = Exon.Android.Sections.YouTube.YouTubeWebViewCookies.HasAuthenticatedSession();

        Post(() =>
        {
            if (Context is null || gen != Volatile.Read(ref _refreshGeneration))
                return;

            _signedIn = ytSignedIn;
            _ytAccount.Text = ytSignedIn ? "Выйти из YouTube" : "Войти в YouTube";
            _ytAccount.ContentDescription = _ytAccount.Text;
            string nav = _svc.Navidrome.IsConfigured ? $"{dlCount}/{totalNav} офлайн" : "не настроен";
            string session = ytSignedIn ? "вход выполнен" : "гость";
            _overview.Text = $"Navidrome · {nav}\nYouTube · {usedMb} МБ / {limitGb} ГБ · {session}";
            _cacheUsage.Text = $"Стриминг · {streamMb} МБ\nОбложки · {coverMb} МБ\nNavidrome офлайн · {navMb} МБ\nНезавершённые загрузки · {partialMb} МБ";
            _lblNavStatus.Text = _svc.Navidrome.IsConfigured
                ? $"{url} ({user}) · Офлайн: {dlCount}/{totalNav}"
                : "Сервер не настроен — нажми «Сервер»";

            int missing = totalNav - dlCount;
            _btnDownloadListCompact.Text = missing > 0 ? $"Скачать ({missing})" : "Перекачать";

            string ytSession = ytSignedIn
                ? "Сессия: вход выполнен (yt-dlp)"
                : "Сессия: гость (YoutubeExplode)";
            string queueSummary = (activeJobs, failedJobs) switch
            {
                ( > 0, > 0) => $" · В очереди: {activeJobs} · Ошибок: {failedJobs}",
                ( > 0, 0) => $" · В очереди: {activeJobs}",
                (0, > 0) => $" · Ошибок: {failedJobs}",
                _ => string.Empty
            };
            _lblYtStatus.Text = $"Кэш YouTube: {usedMb} МБ / {limitGb} ГБ{queueSummary} · {ytSession}";
        });
    }

    public void RefreshAppUpdate()
    {
        _updateCard.Visibility = _svc.AppUpdates.UpdateAvailable ? ViewStates.Visible : ViewStates.Gone;
        _updateStatus.Text = _svc.AppUpdates.State.Status;
        _updateButton.Text = _svc.AppUpdates.State.ActionText;
        _updateButton.Enabled = !_svc.AppUpdates.State.IsBusy;
        _updateButton.Alpha = _svc.AppUpdates.State.IsBusy ? 0.6f : 1f;
    }

    public void RefreshLogs()
    {
        int errCount = ExonLog.GetErrorCount();
        _chipLogsErrors.Text = $"Только ошибки ({errCount})";
        _errors.Text = $"Ошибок · {errCount}";
        _errors.SetTextColor(errCount == 0 ? ObsidianColors.TextMuted : ObsidianColors.HeartRose);
        if (_visibleLogs is null || _logsPending)
        {
            return;
        }
        _logsPending = true;
        PostDelayed(() =>
        {
            _logsPending = false;
            _visibleLogs?.Refresh(_errorsOnly);
        }, 300);
    }

    private void ShowLogSheet(Context context, bool errorsOnly)
    {
        _errorsOnly = errorsOnly;
        BottomSheetDialog sheet = new(context);
        RecyclerView list = new(context);
        list.SetLayoutManager(new LinearLayoutManager(context));
        _visibleLogs = new LogAdapter();
        list.SetAdapter(_visibleLogs);
        _visibleLogs.Refresh(errorsOnly);
        sheet.SetContentView(list);
        sheet.DismissEvent += (_, _) => _visibleLogs = null;
        sheet.Show();
    }

    private sealed class LogAdapter : RecyclerView.Adapter
    {
        private IReadOnlyList<ExonLogEntry> _entries = [];

        public void Refresh(bool errorsOnly)
        {
            _entries = ExonLog.GetSnapshot(errorsOnly);
            NotifyDataSetChanged();
        }

        public override int ItemCount => Math.Max(1, _entries.Count);

        public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
        {
            TextView text = new(parent.Context) { TextSize = 11f, Typeface = Typeface.Monospace };
            int pad = ObsidianUiFactory.Dp(parent.Context, 12);
            text.SetPadding(pad, pad, pad, pad);
            text.SetTextIsSelectable(true);
            return new LogHolder(text);
        }

        public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
        {
            TextView text = ((LogHolder)holder).Label;
            if (_entries.Count == 0)
            {
                text.Text = "Журнал пуст";
                return;
            }
            ExonLogEntry entry = _entries[_entries.Count - position - 1];
            text.SetTextColor(entry.Level switch
            {
                ExonLogLevel.Error => ObsidianColors.HeartRose,
                ExonLogLevel.Warn => ObsidianColors.Warning,
                _ => ObsidianColors.TextPrimary
            });
            text.Text = $"[{entry.LocalTime:dd.MM HH:mm:ss}] {entry.Level} · {entry.Tag}\n{entry.Message}\n{entry.ExceptionDetails}".TrimEnd();
        }

        private sealed class LogHolder(TextView label) : RecyclerView.ViewHolder(label)
        {
            public TextView Label { get; } = label;
        }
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
                ? "Ошибки скопированы в буфер обмена"
                : "Все логи скопированы в буфер обмена");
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
                ObsidianColors.TintSubtle,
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
            : ObsidianColors.RoundedRect(ObsidianColors.TintSubtle, Dp(10), ObsidianColors.WithAlpha(accent, 90), Math.Max(1, Dp(1)));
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
