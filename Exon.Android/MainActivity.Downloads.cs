using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using Exon.Android.Diagnostics;
using Exon.Android.Sections.YouTube;
using Exon.Android.UI.Obsidian;
using Exon.Core.Domain;
using Google.Android.Material.ProgressIndicator;

namespace Exon.Android;

public sealed partial class MainActivity
{
    private sealed record DownloadRow(LinearLayout Root, TextView Title, TextView Status,
        LinearProgressIndicator Progress, FrameLayout Action, ImageView Icon, FrameLayout Cancel);

    private readonly Dictionary<int, DownloadRow> _downloadRows = new();
    private readonly Dictionary<int, YouTubeDownloadQueueItem> _downloadItems = new();
    private TextView? _retryAllFailedButton;
    private ScrollView _downloadsScroll = null!;
    private bool _downloadsExpanded = true;
    private int _downloadsRevision;

    private void RefreshYouTubeDownloadQueueUi()
    {
        int revision = ++_downloadsRevision;
        if (_svc.Playback.ActiveSection != MediaSection.YouTube || _isSettingsTabActive)
        {
            _downloadsScroll.Visibility = _downloadBadge.Visibility = ViewStates.Gone;
            return;
        }
        _ = RefreshDownloadsAsync(revision, CancellationToken.None);
    }

    private async Task RefreshDownloadsAsync(int revision, CancellationToken cancellationToken)
    {
        IReadOnlyList<YouTubeDownloadQueueItem> jobs;
        try
        {
            jobs = await Task.Run(_svc.YouTubeDownloads.GetQueueSnapshot, cancellationToken);
        }
        catch (Exception ex)
        {
            ExonLog.Error("YouTube", "Could not read the download queue.", ex);
            return;
        }
        if (revision != _downloadsRevision || IsDestroyed || _isSettingsTabActive)
        {
            return;
        }
        foreach (int id in _downloadRows.Keys.Except(jobs.Select(j => j.JobId)).ToArray())
        {
            _ytDownloadQueueCard.RemoveView(_downloadRows[id].Root);
            _downloadRows.Remove(id);
            _downloadItems.Remove(id);
        }

        _downloadBadge.Visibility = jobs.Count == 0 ? ViewStates.Gone : ViewStates.Visible;
        _downloadsScroll.Visibility = jobs.Count == 0 || !_downloadsExpanded ? ViewStates.Gone : ViewStates.Visible;

        int failedCount = jobs.Count(j => j.IsFailed);
        int activeOrPendingCount = jobs.Count - failedCount;
        int? percent = jobs.FirstOrDefault(job => job.IsActive)?.Percent;
        if (failedCount > 0 && activeOrPendingCount == 0)
        {
            _downloadBadge.Text = $"Ошибки · {failedCount}";
            StylePillButton(_downloadBadge, active: true, ObsidianColors.HeartRose);
        }
        else if (failedCount > 0)
        {
            _downloadBadge.Text = percent.HasValue
                ? $"{activeOrPendingCount} · {percent}% · !{failedCount}"
                : $"Загрузки · {activeOrPendingCount} · !{failedCount}";
            StylePillButton(_downloadBadge, active: true, ObsidianColors.HeartRose);
        }
        else
        {
            _downloadBadge.Text = percent.HasValue ? $"{jobs.Count} · {percent}%" : $"Загрузки · {jobs.Count}";
            StylePillButton(_downloadBadge, active: false, ObsidianColors.AccentNavidrome);
        }

        int targetHeight = jobs.Count <= 1 ? ViewGroup.LayoutParams.WrapContent : Dp(156);
        if (_downloadsScroll.LayoutParameters is LinearLayout.LayoutParams scrollLp && scrollLp.Height != targetHeight)
        {
            scrollLp.Height = targetHeight;
            _downloadsScroll.LayoutParameters = scrollLp;
        }

        for (int i = 0; i < jobs.Count; i++)
        {
            YouTubeDownloadQueueItem job = jobs[i];
            _downloadItems[job.JobId] = job;
            if (!_downloadRows.TryGetValue(job.JobId, out DownloadRow? row))
            {
                row = CreateDownloadRow(job.JobId);
                _downloadRows.Add(job.JobId, row);
                _ytDownloadQueueCard.AddView(row.Root, Math.Min(i, _ytDownloadQueueCard.ChildCount));
            }
            else if (_ytDownloadQueueCard.IndexOfChild(row.Root) != i)
            {
                _ytDownloadQueueCard.RemoveView(row.Root);
                _ytDownloadQueueCard.AddView(row.Root, Math.Min(i, _ytDownloadQueueCard.ChildCount));
            }

            string quality = FormatQualityLabel(job.Quality);
            row.Title.Text = job.Title;
            if (job.IsFailed)
            {
                row.Status.Text = $"{quality} · {job.StatusText}";
                row.Status.SetTextColor(ObsidianColors.HeartRose);
                row.Status.SetSingleLine(false);
                row.Status.SetMaxLines(2);
                row.Progress.Visibility = ViewStates.Gone;
                row.Action.ContentDescription = "Повторить загрузку";
                row.Icon.SetImageResource(Resource.Drawable.ic_refresh);
                row.Icon.SetColorFilter(ObsidianColors.AccentYouTube, PorterDuff.Mode.SrcIn);
                row.Cancel.ContentDescription = "Удалить из списка";
            }
            else
            {
                row.Status.Text = $"{quality} · {job.StatusText}";
                row.Status.SetTextColor(ObsidianColors.TextMuted);
                row.Status.SetSingleLine(true);
                row.Status.SetMaxLines(1);
                row.Progress.Visibility = ViewStates.Visible;
                row.Action.ContentDescription = job.IsPaused ? "Возобновить загрузку" : "Приостановить загрузку";
                row.Icon.SetImageResource(job.IsPaused ? Resource.Drawable.ic_play : Resource.Drawable.ic_pause);
                row.Icon.SetColorFilter(ObsidianColors.TextPrimary, PorterDuff.Mode.SrcIn);
                row.Cancel.ContentDescription = "Отменить загрузку";
                row.Progress.Indeterminate = job.IsActive && !job.Percent.HasValue;
                if (!row.Progress.Indeterminate)
                {
                    row.Progress.SetProgressCompat(job.Percent ?? 0, true);
                }
            }
        }

        UpdateRetryAllFailedButton(failedCount);
    }

    private void UpdateRetryAllFailedButton(int failedCount)
    {
        if (failedCount < 2)
        {
            if (_retryAllFailedButton is not null)
            {
                _retryAllFailedButton.Visibility = ViewStates.Gone;
            }
            return;
        }

        if (_retryAllFailedButton is null)
        {
            _retryAllFailedButton = MakePillButton("", "Повторить все неудавшиеся загрузки");
            _retryAllFailedButton.Gravity = GravityFlags.Center;
            StylePillButton(_retryAllFailedButton, active: true, ObsidianColors.AccentYouTube);
            _retryAllFailedButton.Click += (_, _) =>
            {
                int retried = _svc.YouTubeDownloads.RetryAllFailed();
                if (retried > 0)
                {
                    ShowToast($"Повторно поставлено в очередь: {retried}");
                }
            };
            _ytDownloadQueueCard.AddView(_retryAllFailedButton,
                new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                {
                    TopMargin = Dp(4)
                });
        }

        _retryAllFailedButton.Text = $"Повторить все ошибки ({failedCount})";
        _retryAllFailedButton.Visibility = ViewStates.Visible;
        if (_ytDownloadQueueCard.IndexOfChild(_retryAllFailedButton) != _ytDownloadQueueCard.ChildCount - 1)
        {
            _ytDownloadQueueCard.RemoveView(_retryAllFailedButton);
            _ytDownloadQueueCard.AddView(_retryAllFailedButton);
        }
    }

    private DownloadRow CreateDownloadRow(int id)
    {
        LinearLayout root = new(this) { Orientation = Orientation.Vertical };
        root.SetPadding(0, Dp(2), 0, Dp(4));
        LinearLayout header = new(this) { Orientation = Orientation.Horizontal };
        LinearLayout labels = new(this)
        {
            Orientation = Orientation.Vertical,
            Clickable = true,
            Focusable = true,
            Background = ObsidianUiFactory.WithRipple(null)
        };
        labels.SetPadding(0, Dp(2), Dp(6), Dp(2));
        labels.Click += (_, _) =>
        {
            if (_downloadItems.TryGetValue(id, out YouTubeDownloadQueueItem? item))
            {
                ShowDownloadJobActions(item);
            }
        };

        TextView title = new(this) { TextSize = 13f, Typeface = Typeface.DefaultBold };
        TextView status = new(this) { TextSize = 11f };
        title.SetSingleLine(true);
        status.SetSingleLine(true);
        title.Ellipsize = status.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
        title.SetTextColor(ObsidianColors.TextPrimary);
        status.SetTextColor(ObsidianColors.TextMuted);
        labels.AddView(title);
        labels.AddView(status);
        header.SetGravity(GravityFlags.CenterVertical);
        header.AddView(labels, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        (FrameLayout action, ImageView icon, int size) = ObsidianUiFactory.CreateCircleIconButton(this,
            Resource.Drawable.ic_pause, 32, 16);
        action.Click += (_, _) =>
        {
            if (!_downloadItems.TryGetValue(id, out YouTubeDownloadQueueItem? item))
            {
                return;
            }
            if (item.IsFailed)
            {
                _svc.YouTubeDownloads.RetryJob(id);
                ShowToast("Повтор загрузки запущен.");
            }
            else if (item.IsPaused)
            {
                _svc.YouTubeDownloads.ResumeJob(id);
            }
            else
            {
                _svc.YouTubeDownloads.PauseJob(id);
            }
        };
        (FrameLayout cancel, _, _) = ObsidianUiFactory.CreateCircleIconButton(this, Resource.Drawable.ic_close,
            32, 16, contentDescription: "Отменить загрузку");
        cancel.Click += (_, _) =>
        {
            if (_downloadItems.TryGetValue(id, out YouTubeDownloadQueueItem? item) && item.IsFailed)
            {
                _svc.YouTubeDownloads.DismissFailedJob(id);
            }
            else
            {
                _svc.YouTubeDownloads.CancelJob(id);
            }
        };
        header.AddView(action, new LinearLayout.LayoutParams(size, size));
        header.AddView(cancel, new LinearLayout.LayoutParams(size, size));
        root.AddView(header);
        LinearProgressIndicator progress = new(this) { TrackThickness = Dp(5), TrackCornerRadius = Dp(2) };
        progress.SetIndicatorColor(ObsidianColors.AccentYouTube.ToArgb());
        root.AddView(progress, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(8)) { BottomMargin = Dp(8) });
        return new DownloadRow(root, title, status, progress, action, icon, cancel);
    }

    private void ShowDownloadJobActions(YouTubeDownloadQueueItem job)
    {
        string qualityLabel = FormatQualityLabel(job.Quality);
        List<(string Label, int Icon, Action Run)> actions = [];
        if (job.IsFailed)
        {
            actions.Add(($"Повторить ({qualityLabel})", Resource.Drawable.ic_refresh, () =>
            {
                _svc.YouTubeDownloads.RetryJob(job.JobId);
                ShowToast("Повтор загрузки запущен.");
            }));
            actions.Add(("Повторить в другом качестве…", Resource.Drawable.ic_download, () => ShowRetryQualityPicker(job)));
        }
        else if (job.IsPaused)
        {
            actions.Add(("Возобновить загрузку", Resource.Drawable.ic_play, () => _svc.YouTubeDownloads.ResumeJob(job.JobId)));
        }
        else
        {
            actions.Add(("Приостановить загрузку", Resource.Drawable.ic_pause, () => _svc.YouTubeDownloads.PauseJob(job.JobId)));
        }

        actions.Add(("Открыть видео в браузере YouTube", Resource.Drawable.ic_youtube, () => OpenVideoInYouTubeBrowser(job.VideoId)));
        actions.Add(("Скопировать ссылку", Resource.Drawable.ic_copy, () => CopyYouTubeVideoLink(job.VideoId)));
        actions.Add((job.IsFailed ? "Удалить из списка" : "Отменить загрузку",
            job.IsFailed ? Resource.Drawable.ic_trash : Resource.Drawable.ic_close,
            () =>
            {
                if (job.IsFailed)
                {
                    _svc.YouTubeDownloads.DismissFailedJob(job.JobId);
                }
                else
                {
                    _svc.YouTubeDownloads.CancelJob(job.JobId);
                }
            }));

        ObsidianUiFactory.ShowChoices(
            this,
            job.Title,
            actions.Select(a => a.Label).ToArray(),
            index => actions[index].Run(),
            icons: actions.Select(a => a.Icon).ToArray());
    }

    private void ShowRetryQualityPicker(YouTubeDownloadQueueItem job)
    {
        (string Label, YouTubeDownloadQuality Quality)[] qualities =
        [
            ("Видео до 1080p", YouTubeDownloadQuality.Video1080p),
            ("Видео до 720p", YouTubeDownloadQuality.Video720p),
            ("Только аудио (Opus)", YouTubeDownloadQuality.AudioOnlyOpus)
        ];
        ObsidianUiFactory.ShowChoices(
            this,
            $"Повторить: {job.Title}",
            qualities.Select(q => q.Label).ToArray(),
            index =>
            {
                _svc.YouTubeDownloads.RetryJob(job.JobId, qualities[index].Quality);
                ShowToast($"Повтор ({FormatQualityLabel(qualities[index].Quality)}) запущен.");
            });
    }

    private void OpenVideoInYouTubeBrowser(string videoId)
    {
        OpenSectionOrSettingsTab(ObsidianBottomNavBar.TabYouTube);
        _tabPager.AnimateToPage((int)SubTab.YouTubeBrowser);
        _ytBrowserView.OpenVideo(videoId);
    }

    private void CopyYouTubeVideoLink(string videoId)
    {
        string url = $"https://www.youtube.com/watch?v={videoId}";
        if (GetSystemService(ClipboardService) is ClipboardManager clipboard)
        {
            clipboard.PrimaryClip = ClipData.NewPlainText("YouTube", url);
            ShowToast("Ссылка на видео скопирована.");
        }
    }

    private static string FormatQualityLabel(YouTubeDownloadQuality quality) => quality switch
    {
        YouTubeDownloadQuality.AudioOnlyOpus => "Opus",
        YouTubeDownloadQuality.Video720p => "720p",
        _ => "1080p"
    };
}
