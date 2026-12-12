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
        LinearProgressIndicator Progress, FrameLayout Pause, ImageView Icon);

    private readonly Dictionary<int, DownloadRow> _downloadRows = new();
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
        }
        _downloadBadge.Visibility = jobs.Count == 0 ? ViewStates.Gone : ViewStates.Visible;
        _downloadsScroll.Visibility = jobs.Count == 0 || !_downloadsExpanded ? ViewStates.Gone : ViewStates.Visible;
        int? percent = jobs.FirstOrDefault(job => job.IsActive)?.Percent;
        _downloadBadge.Text = percent.HasValue ? $"{jobs.Count} · {percent}%" : $"Загрузки · {jobs.Count}";
        foreach (YouTubeDownloadQueueItem job in jobs)
        {
            if (!_downloadRows.TryGetValue(job.JobId, out DownloadRow? row))
            {
                row = CreateDownloadRow(job.JobId);
                _downloadRows.Add(job.JobId, row);
                _ytDownloadQueueCard.AddView(row.Root);
            }
            string quality = job.Quality switch
            {
                YouTubeDownloadQuality.AudioOnlyOpus => "Opus",
                YouTubeDownloadQuality.Video720p => "720p",
                _ => "1080p"
            };
            row.Title.Text = job.Title;
            row.Status.Text = $"{quality} · {job.StatusText}";
            row.Pause.Selected = job.IsPaused;
            row.Pause.ContentDescription = job.IsPaused ? "Возобновить загрузку" : "Приостановить загрузку";
            row.Icon.SetImageResource(job.IsPaused ? Resource.Drawable.ic_play : Resource.Drawable.ic_pause);
            row.Progress.Indeterminate = job.IsActive && !job.Percent.HasValue;
            if (!row.Progress.Indeterminate)
            {
                row.Progress.SetProgressCompat(job.Percent ?? 0, true);
            }
        }
    }

    private DownloadRow CreateDownloadRow(int id)
    {
        LinearLayout root = new(this) { Orientation = Orientation.Vertical };
        LinearLayout header = new(this) { Orientation = Orientation.Horizontal };
        LinearLayout labels = new(this) { Orientation = Orientation.Vertical };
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
        (FrameLayout pause, ImageView icon, int size) = ObsidianUiFactory.CreateCircleIconButton(this,
            Resource.Drawable.ic_pause, 32, 16);
        pause.Click += (_, _) =>
        {
            if (pause.Selected)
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
        cancel.Click += (_, _) => _svc.YouTubeDownloads.CancelJob(id);
        header.AddView(pause, new LinearLayout.LayoutParams(size, size));
        header.AddView(cancel, new LinearLayout.LayoutParams(size, size));
        root.AddView(header);
        LinearProgressIndicator progress = new(this) { TrackThickness = Dp(5), TrackCornerRadius = Dp(2) };
        progress.SetIndicatorColor(ObsidianColors.AccentYouTube.ToArgb());
        root.AddView(progress, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(8)) { BottomMargin = Dp(8) });
        return new DownloadRow(root, title, status, progress, pause, icon);
    }
}
