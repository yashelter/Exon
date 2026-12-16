using System.Collections.Concurrent;
using System.Net;
using System.Runtime.Versioning;
using Android.App;
using Android.App.Job;
using Android.Content;
using AndroidX.Work;
using Exon.Android.Diagnostics;
using Exon.Core.Domain;
using Exon.Core.Storage;

namespace Exon.Android.Sections.YouTube;

public sealed record YouTubeDownloadQueueItem(
    int JobId,
    string VideoId,
    YouTubeDownloadQuality Quality,
    bool IsActive,
    string StatusText,
    int? Percent,
    int NetworkRetries,
    string Title,
    bool IsPaused,
    bool IsFailed,
    string? ErrorMessage);

public sealed class YouTubeDownloadScheduler(
    Context context, ExonClientDatabase database, YouTubeDownloadService downloader)
{
    internal const string JOB_KEY = "youtube_download_job";
    internal const string EXTRA_OPEN_YOUTUBE_DOWNLOADS = "com.exon.player.OPEN_YT_DOWNLOADS";
    private const string CHANNEL_ID = "youtube_downloads";
    private const int NOTIFICATION_OFFSET = 10_000;
    private const int FAILED_NOTIFICATION_OFFSET = 20_000;
    private const int MAX_NETWORK_RETRIES = 2;
    private sealed class DownloadRun
    {
        public volatile bool Paused;
    }

    private readonly ConcurrentDictionary<int, DownloadRun> _running = new();
    private readonly ConcurrentDictionary<int, YouTubeDownloadProgress> _liveProgress = new();
    private readonly object _scheduleSync = new();
    private volatile bool _channelCreated;

    public event Action<string>? Finished;
    public event Action<TrackDescriptor>? TrackCompleted;
    public event Action? QueueChanged;

    public IReadOnlyList<YouTubeDownloadQueueItem> GetQueueSnapshot()
    {
        IReadOnlyList<YouTubeDownloadJobDetail> jobs = database.GetDetailedPendingYouTubeJobs();
        List<YouTubeDownloadQueueItem> list = new(jobs.Count);
        foreach (YouTubeDownloadJobDetail j in jobs)
        {
            bool active = !j.IsPaused && !j.IsFailed && _running.ContainsKey(j.Id);
            _liveProgress.TryGetValue(j.Id, out YouTubeDownloadProgress? prog);
            string status = j.IsFailed
                ? (string.IsNullOrWhiteSpace(j.ErrorMessage)
                    ? context.GetString(Resource.String.youtube_failed_short)
                    : j.ErrorMessage)
                : j.IsPaused
                    ? context.GetString(Resource.String.youtube_paused)
                    : prog?.Message ?? (active
                        ? context.GetString(Resource.String.youtube_preparing)
                        : (j.Started
                            ? context.GetString(Resource.String.youtube_resuming)
                            : context.GetString(Resource.String.youtube_pending)));
            list.Add(new YouTubeDownloadQueueItem(
                j.Id,
                j.VideoId,
                (YouTubeDownloadQuality)j.Quality,
                active,
                status,
                j.IsFailed ? null : prog?.Percent,
                j.NetworkRetries,
                j.Title,
                j.IsPaused,
                j.IsFailed,
                j.ErrorMessage));
        }
        return list;
    }

    public void CancelJob(int id) => Cancel(id);

    public void DismissFailedJob(int id)
    {
        database.RemoveYouTubeJob(id);
        CancelFailedNotification(id);
        _liveProgress.TryRemove(id, out _);
        ExonLog.Info("YouTube", $"Failed download job {id} dismissed by user.");
        QueueChanged?.Invoke();
    }

    public bool RetryJob(int id, YouTubeDownloadQuality? newQuality = null)
    {
        if (!database.RetryYouTubeJob(id, newQuality is null ? null : (int)newQuality.Value))
        {
            return false;
        }

        CancelFailedNotification(id);
        ExonLog.Info("YouTube", $"Download job {id} queued for retry{(newQuality is null ? "" : $" ({newQuality})")}.");
        QueueChanged?.Invoke();
        ScheduleNextPending();
        return true;
    }

    public int RetryAllFailed()
    {
        List<int> failedIds = database.GetDetailedPendingYouTubeJobs()
            .Where(j => j.IsFailed)
            .Select(j => j.Id)
            .ToList();
        int count = database.RetryAllFailedYouTubeJobs();
        if (count > 0)
        {
            foreach (int id in failedIds)
            {
                CancelFailedNotification(id);
            }
            ExonLog.Info("YouTube", $"Queued {count} failed download(s) for retry.");
            QueueChanged?.Invoke();
            ScheduleNextPending();
        }
        return count;
    }

    public void PauseJob(int id)
    {
        if (database.SetYouTubeJobPaused(id, true))
        {
            if (_running.TryGetValue(id, out DownloadRun? run))
            {
                run.Paused = true;
            }
            StopTransfer(id);
            QueueChanged?.Invoke();
            ScheduleNextPending();
        }
    }

    public void ResumeJob(int id)
    {
        if (database.SetYouTubeJobPaused(id, false))
        {
            QueueChanged?.Invoke();
            ScheduleNextPending();
        }
    }

    public bool Enqueue(string input, YouTubeDownloadQuality quality, string? title = null, bool updateQuality = true)
    {
        string videoId = YouTubeDownloadService.TryExtractVideoId(input)
            ?? throw new ArgumentException(context.GetString(Resource.String.youtube_invalid_link));
        int? jobId = database.TryCreateYouTubeJob(videoId, (int)quality, title, updateQuality);
        if (jobId is null)
        {
            return false;
        }

        CancelFailedNotification(jobId.Value);
        lock (_scheduleSync)
        {
            IReadOnlyList<PendingYouTubeDownloadJob> pending = database.GetPendingYouTubeJobs();
            if (_running.IsEmpty && pending.Count > 0 && pending[0].Id == jobId.Value)
            {
                try
                {
                    Schedule(jobId.Value);
                }
                catch (Exception ex)
                {
                    database.MarkYouTubeJobFailed(jobId.Value, ex.Message);
                    QueueChanged?.Invoke();
                    throw;
                }
            }
        }
        QueueChanged?.Invoke();
        return true;
    }

    public void ReschedulePending()
    {
        lock (_scheduleSync)
        {
            if (!_running.IsEmpty)
            {
                return;
            }

            IReadOnlyList<PendingYouTubeDownloadJob> pendingJobs = database.GetPendingYouTubeJobs();
            if (pendingJobs.Count == 0)
            {
                return;
            }

            PendingYouTubeDownloadJob head = pendingJobs[0];
            try
            {
                if (OperatingSystem.IsAndroidVersionAtLeast(34) && head.Started)
                {
                    using JobInfo? pending = GetJobScheduler().GetPendingJob(head.Id);
                    if (pending is not null)
                    {
                        return;
                    }
                }

                Schedule(head.Id);
            }
            catch (Exception ex) when (ex is Java.Lang.Exception or InvalidOperationException)
            {
                ExonLog.Warn("YouTube", $"Could not restore download job {head.Id}.", ex);
            }
        }
    }

    internal void ScheduleNextPending()
    {
        lock (_scheduleSync)
        {
            if (!_running.IsEmpty)
            {
                return;
            }

            IReadOnlyList<PendingYouTubeDownloadJob> pendingJobs = database.GetPendingYouTubeJobs();
            if (pendingJobs.Count == 0)
            {
                return;
            }

            PendingYouTubeDownloadJob next = pendingJobs[0];
            try
            {
                Schedule(next.Id);
            }
            catch (Exception ex) when (ex is Java.Lang.Exception or InvalidOperationException)
            {
                ExonLog.Warn("YouTube", $"Could not schedule next queued download job {next.Id}.", ex);
            }
        }
    }

    private static bool IsProcessInForeground()
    {
        ActivityManager.RunningAppProcessInfo info = new();
        ActivityManager.GetMyMemoryState(info);
        return info.Importance <= Importance.Foreground;
    }

    private void Schedule(int id)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(34))
        {
            ScheduleTransfer(id);
            return;
        }

        using Data input = new Data.Builder().PutInt(JOB_KEY, id).Build();
        using Constraints constraints = new Constraints.Builder().SetRequiredNetworkType(AndroidX.Work.NetworkType.Connected!).Build();
        using OneTimeWorkRequest request = new OneTimeWorkRequest.Builder(Java.Lang.Class.FromType(typeof(YouTubeDownloadWorker)))
            .SetInputData(input).SetConstraints(constraints).Build() as OneTimeWorkRequest
            ?? throw new InvalidOperationException(context.GetString(Resource.String.youtube_creation_failed));
        WorkManager.GetInstance(context).EnqueueUniqueWork(WorkName(id), ExistingWorkPolicy.Keep!, request);
    }

    [SupportedOSPlatform("android34.0")]
    private void ScheduleTransfer(int id)
    {
        JobScheduler jobs = GetJobScheduler();
        using JobInfo? existing = jobs.GetPendingJob(id);
        if (existing is not null)
        {
            return;
        }

        using ComponentName service = new(context, Java.Lang.Class.FromType(typeof(YouTubeTransferJobService)));
        if (IsProcessInForeground())
        {
            try
            {
                if (TryScheduleTransfer(jobs, id, service, userInitiated: true))
                {
                    return;
                }
            }
            catch (Java.Lang.Exception ex) when (ex is Java.Lang.SecurityException or Java.Lang.IllegalStateException)
            {
                ExonLog.Warn("YouTube", $"Android rejected user-initiated job {id}, retrying as background work.", ex);
            }
        }
        if (!TryScheduleTransfer(jobs, id, service, userInitiated: false))
        {
            throw new InvalidOperationException(context.GetString(Resource.String.youtube_scheduling_failed));
        }
    }

    [SupportedOSPlatform("android34.0")]
    private static bool TryScheduleTransfer(JobScheduler jobs, int id, ComponentName service, bool userInitiated)
    {
        using JobInfo job = new JobInfo.Builder(id, service)
            .SetRequiredNetworkType(global::Android.App.Job.NetworkType.Any)!
            .SetUserInitiated(userInitiated)!
            .Build()!;
        return jobs.Schedule(job) == JobScheduler.ResultSuccess;
    }

    private void StopTransfer(int id)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(34))
        {
            GetJobScheduler().Cancel(id);
        }
        else
        {
            WorkManager.GetInstance(context).CancelUniqueWork(WorkName(id));
        }

        if (context.GetSystemService(Context.NotificationService) is NotificationManager manager)
        {
            manager.Cancel(NotificationId(id));
        }
        _liveProgress.TryRemove(id, out _);
    }

    internal void Cancel(int id)
    {
        YouTubeDownloadJobDetail? detail = database.GetYouTubeJobDetail(id);
        database.RemoveYouTubeJob(id);
        StopTransfer(id);
        CancelFailedNotification(id);
        ExonLog.Info("YouTube", $"Download job {id} cancelled by user.");
        QueueChanged?.Invoke();
        if (detail is not { IsFailed: true })
        {
            Finished?.Invoke(context.GetString(Resource.String.youtube_canceled));
        }
        ScheduleNextPending();
    }

    internal void MarkJobFailed(int id, string message)
    {
        if (database.MarkYouTubeJobFailed(id, message))
        {
            _liveProgress.TryRemove(id, out _);
            YouTubeDownloadJobDetail? detail = database.GetYouTubeJobDetail(id);
            PostFailedNotification(id, detail?.Title ?? detail?.VideoId ?? "YouTube", message);
            QueueChanged?.Invoke();
            Finished?.Invoke(message);
        }
        ScheduleNextPending();
    }

    private JobScheduler GetJobScheduler() =>
        (JobScheduler?)context.GetSystemService(Context.JobSchedulerService)
        ?? throw new InvalidOperationException(context.GetString(Resource.String.youtube_unavailable));

    private static string WorkName(int id) => $"youtube-download-{id}";

    internal async Task<bool> RunAsync(
        int id, IProgress<YouTubeDownloadProgress> progress, CancellationToken cancellationToken)
    {
        DownloadRun runToken = new();
        if (!_running.TryAdd(id, runToken))
        {
            return true;
        }

        bool scheduleNext = false;
        int runCompleted = 0;
        try
        {
            YouTubeDownloadJob? job = database.StartYouTubeJob(id);
            if (job is null)
            {
                scheduleNext = true;
                return false;
            }

            try
            {
                ExonLog.Info("YouTube", $"Starting download {job.VideoId}, job {id}, quality {(YouTubeDownloadQuality)job.Quality}.");
                _liveProgress[id] = new YouTubeDownloadProgress(context.GetString(Resource.String.youtube_downloading), 0);
                QueueChanged?.Invoke();

                object progressSync = new();
                long lastUiTicks = 0;
                CallbackProgress<YouTubeDownloadProgress> trackedProgress = new(p =>
                {
                    bool shouldNotifyUi = false;
                    lock (progressSync)
                    {
                        if (runToken.Paused || cancellationToken.IsCancellationRequested || Volatile.Read(ref runCompleted) != 0
                            || !_running.TryGetValue(id, out DownloadRun? activeToken)
                            || !ReferenceEquals(activeToken, runToken))
                        {
                            return;
                        }

                        if (!string.IsNullOrWhiteSpace(p.Title))
                        {
                            database.SetYouTubeJobTitle(id, p.Title);
                        }
                        _liveProgress[id] = p;
                        long nowTicks = Environment.TickCount64;
                        if (p.Percent is null or 100 || nowTicks - lastUiTicks >= 200)
                        {
                            lastUiTicks = nowTicks;
                            shouldNotifyUi = true;
                        }
                    }

                    progress.Report(p);
                    if (shouldNotifyUi)
                    {
                        QueueChanged?.Invoke();
                    }
                });

                TrackDescriptor track = await downloader.DownloadAsync(job, trackedProgress, cancellationToken)
                    .ConfigureAwait(false);
                Volatile.Write(ref runCompleted, 1);
                _liveProgress.TryRemove(id, out _);
                CancelFailedNotification(id);
                QueueChanged?.Invoke();
                TrackCompleted?.Invoke(track);
                Finished?.Invoke(track.HasLocalVideo
                    ? $"Готово: {track.Title} · {track.Album}"
                    : $"Готово: {track.Title}");
                scheduleNext = true;
            }
            catch (YouTubeDownloadBusyException)
            {
                return database.HasYouTubeJob(id, includePaused: false, includeFailed: false);
            }
            catch (OperationCanceledException)
            {
                bool stillPending = database.HasYouTubeJob(id, includePaused: false, includeFailed: false);
                scheduleNext = !stillPending;
                return stillPending;
            }
            catch (Exception ex)
            {
                if (runToken.Paused)
                {
                    return false;
                }

                if (IsTransientNetworkFailure(ex) && database.TryRetryYouTubeJob(id, MAX_NETWORK_RETRIES))
                {
                    ExonLog.Warn("YouTube", $"Network failure on {job.VideoId}, job {id}. Retrying: {ex.Message}", ex);
                    return true;
                }

                ExonLog.Error("YouTube", $"Download failed for {job.VideoId}, job {id}: {ex.Message}", ex);
                string message = FindAuthRequired(ex)?.Message
                    ?? (IsTooManyRequests(ex)
                        ? context.GetString(Resource.String.youtube_rate_limited)
                        : IsDiskFull(ex)
                            ? context.GetString(Resource.String.youtube_no_space)
                            : IsTransientNetworkFailure(ex)
                                ? context.GetString(Resource.String.youtube_network_failed)
                                : context.GetString(Resource.String.youtube_failure));
                if (database.MarkYouTubeJobFailed(id, message))
                {
                    YouTubeDownloadJobDetail? detail = database.GetYouTubeJobDetail(id);
                    PostFailedNotification(id, detail?.Title ?? job.VideoId, message);
                    Finished?.Invoke(message);
                }
                scheduleNext = true;
            }
            return false;
        }
        finally
        {
            Volatile.Write(ref runCompleted, 1);
            _running.TryRemove(new KeyValuePair<int, DownloadRun>(id, runToken));
            _liveProgress.TryRemove(id, out _);
            QueueChanged?.Invoke();
            if (runToken.Paused || scheduleNext)
            {
                ScheduleNextPending();
            }
        }
    }

    private static bool IsTransientNetworkFailure(Exception exception) =>
        FindAuthRequired(exception) is null && !IsTooManyRequests(exception) && !IsDiskFull(exception) && (
            exception is TimeoutException or HttpRequestException
            {
                StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.BadGateway
                    or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
            }
            || exception is AggregateException aggregate && aggregate.InnerExceptions.Any(IsTransientNetworkFailure)
            || exception.InnerException is not null && IsTransientNetworkFailure(exception.InnerException));

    private static YouTubeAuthRequiredException? FindAuthRequired(Exception exception)
    {
        if (exception is YouTubeAuthRequiredException auth)
        {
            return auth;
        }
        if (exception is AggregateException aggregate)
        {
            foreach (Exception inner in aggregate.InnerExceptions)
            {
                if (FindAuthRequired(inner) is { } found)
                {
                    return found;
                }
            }
        }
        return exception.InnerException is not null ? FindAuthRequired(exception.InnerException) : null;
    }

    private static bool IsTooManyRequests(Exception exception) =>
        exception is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }
        || exception is AggregateException aggregate && aggregate.InnerExceptions.Any(IsTooManyRequests)
        || exception.InnerException is not null && IsTooManyRequests(exception.InnerException);

    private static bool IsDiskFull(Exception exception) =>
        exception is IOException io && ((io.HResult & 0xFFFF) == 28 || io.Message.Contains("No space left on device", StringComparison.OrdinalIgnoreCase))
        || exception is AggregateException aggregate && aggregate.InnerExceptions.Any(IsDiskFull)
        || exception.InnerException is not null && IsDiskFull(exception.InnerException);

    internal Notification BuildNotification(int id, YouTubeDownloadProgress progress)
    {
        EnsureNotificationChannel();
        using Intent open = new(context, typeof(MainActivity));
        open.AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        open.PutExtra(EXTRA_OPEN_YOUTUBE_DOWNLOADS, true);
        using PendingIntent openIntent = PendingIntent.GetActivity(context, id, open,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;
        using Intent cancel = new(context, typeof(CancelYouTubeDownloadReceiver));
        cancel.SetAction($"com.exon.player.CANCEL_YT_{id}");
        cancel.PutExtra(JOB_KEY, id);
        using PendingIntent cancelIntent = PendingIntent.GetBroadcast(context, id, cancel,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;
        using global::Android.Graphics.Drawables.Icon cancelIcon =
            global::Android.Graphics.Drawables.Icon.CreateWithResource(context, Resource.Drawable.ic_download)!;
        using Notification.Action action = new Notification.Action.Builder(cancelIcon, context.GetString(Resource.String.youtube_cancel), cancelIntent)
            .Build();
        using Notification.Builder builder = new(context, CHANNEL_ID);
        return builder.SetContentTitle(context.GetString(Resource.String.youtube_notification_title))!
            .SetContentIntent(openIntent)!
            .SetContentText(progress.Message)!
            .SetSmallIcon(Resource.Drawable.ic_download)!
            .SetOnlyAlertOnce(true)!
            .SetOngoing(true)!
            .SetProgress(100, progress.Percent ?? 0, progress.Percent is null)!
            .AddAction(action)!
            .Build();
    }

    private void EnsureNotificationChannel()
    {
        if (_channelCreated)
        {
            return;
        }
        if (context.GetSystemService(Context.NotificationService) is NotificationManager manager)
        {
            using NotificationChannel channel = new(CHANNEL_ID, context.GetString(Resource.String.youtube_notification_channel), NotificationImportance.Low);
            manager.CreateNotificationChannel(channel);
            _channelCreated = true;
        }
    }

    private void PostFailedNotification(int id, string title, string reason)
    {
        try
        {
            if (context.GetSystemService(Context.NotificationService) is not NotificationManager manager)
            {
                return;
            }

            EnsureNotificationChannel();
            using Intent open = new(context, typeof(MainActivity));
            open.AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
            open.PutExtra(EXTRA_OPEN_YOUTUBE_DOWNLOADS, true);
            using PendingIntent openIntent = PendingIntent.GetActivity(context, FailedNotificationId(id), open,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;

            using Intent retry = new(context, typeof(RetryYouTubeDownloadReceiver));
            retry.SetAction($"com.exon.player.RETRY_YT_{id}");
            retry.PutExtra(JOB_KEY, id);
            using PendingIntent retryIntent = PendingIntent.GetBroadcast(context, FailedNotificationId(id), retry,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;

            using global::Android.Graphics.Drawables.Icon retryIcon =
                global::Android.Graphics.Drawables.Icon.CreateWithResource(context, Resource.Drawable.ic_refresh)!;
            using Notification.Action retryAction = new Notification.Action.Builder(
                retryIcon, context.GetString(Resource.String.youtube_retry_action), retryIntent).Build();

            using Notification.BigTextStyle style = new Notification.BigTextStyle().BigText(reason)!;
            using Notification.Builder builder = new(context, CHANNEL_ID);
            using Notification notification = builder
                .SetContentTitle($"{context.GetString(Resource.String.youtube_failed_notification_title)}: {title}")!
                .SetContentText(reason)!
                .SetStyle(style)!
                .SetSmallIcon(Resource.Drawable.ic_download)!
                .SetContentIntent(openIntent)!
                .SetAutoCancel(true)!
                .SetOngoing(false)!
                .AddAction(retryAction)!
                .Build();
            manager.Notify(FailedNotificationId(id), notification);
        }
        catch (Java.Lang.Exception ex)
        {
            ExonLog.Warn("YouTube", $"Could not show failed download notification for job {id}.", ex);
        }
    }

    private void CancelFailedNotification(int id)
    {
        if (context.GetSystemService(Context.NotificationService) is NotificationManager manager)
        {
            manager.Cancel(FailedNotificationId(id));
        }
    }

    internal void UpdateNotification(int id, YouTubeDownloadProgress progress)
    {
        using Notification notification = BuildNotification(id, progress);
        NotificationManager manager = (NotificationManager)context.GetSystemService(Context.NotificationService)!;
        manager.Notify(NotificationId(id), notification);
    }

    internal static int NotificationId(int jobId) => jobId + NOTIFICATION_OFFSET;
    internal static int FailedNotificationId(int jobId) => jobId + FAILED_NOTIFICATION_OFFSET;
}

internal sealed class CallbackProgress<T>(Action<T> onReport) : IProgress<T>
{
    public void Report(T value) => onReport(value);
}
