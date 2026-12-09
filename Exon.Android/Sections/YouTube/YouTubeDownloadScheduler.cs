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
    int NetworkRetries);

public sealed class YouTubeDownloadScheduler(
    Context context, ExonClientDatabase database, YouTubeDownloadService downloader)
{
    internal const string JOB_KEY = "youtube_download_job";
    private const string CHANNEL_ID = "youtube_downloads";
    private const int NOTIFICATION_OFFSET = 10_000;
    private const int MAX_NETWORK_RETRIES = 2;
    private readonly ConcurrentDictionary<int, object> _running = new();
    private readonly ConcurrentDictionary<int, YouTubeDownloadProgress> _liveProgress = new();
    private readonly object _scheduleSync = new();
    private volatile bool _channelCreated;

    public event Action<string>? Finished;
    public event Action<TrackDescriptor>? TrackCompleted;
    public event Action? QueueChanged;

    public IReadOnlyList<YouTubeDownloadQueueItem> GetQueueSnapshot()
    {
        var jobs = database.GetDetailedPendingYouTubeJobs();
        var list = new List<YouTubeDownloadQueueItem>(jobs.Count);
        foreach (var j in jobs)
        {
            bool active = _running.ContainsKey(j.Id);
            _liveProgress.TryGetValue(j.Id, out var prog);
            string status = prog?.Message ?? (active ? "Подготовка потоков..." : (j.Started ? "Возобновление..." : "В очереди"));
            list.Add(new YouTubeDownloadQueueItem(
                j.Id,
                j.VideoId,
                (YouTubeDownloadQuality)j.Quality,
                active,
                status,
                prog?.Percent,
                j.NetworkRetries));
        }
        return list;
    }

    public void CancelJob(int id) => Cancel(id);

    public bool Enqueue(string input, YouTubeDownloadQuality quality)
    {
        string videoId = YouTubeDownloadService.TryExtractVideoId(input)
            ?? throw new ArgumentException("Не удалось распознать ссылку или ID ролика YouTube.");
        int? jobId = database.TryCreateYouTubeJob(videoId, (int)quality);
        if (jobId is null)
        {
            return false;
        }

        lock (_scheduleSync)
        {
            IReadOnlyList<PendingYouTubeDownloadJob> pending = database.GetPendingYouTubeJobs();
            if (_running.IsEmpty && pending.Count > 0 && pending[0].Id == jobId.Value)
            {
                try
                {
                    Schedule(jobId.Value);
                }
                catch
                {
                    database.RemoveYouTubeJob(jobId.Value);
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

            if (OperatingSystem.IsAndroidVersionAtLeast(34) && !IsProcessInForeground())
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
        return info.Importance <= Importance.ForegroundService;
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
            ?? throw new InvalidOperationException("Не удалось создать фоновое задание YouTube.");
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
        using JobInfo job = new JobInfo.Builder(id, service)
            .SetRequiredNetworkType(global::Android.App.Job.NetworkType.Any)!
            .SetUserInitiated(true)!
            .Build()!;
        if (jobs.Schedule(job) != JobScheduler.ResultSuccess)
        {
            throw new InvalidOperationException("Android не смог запланировать загрузку YouTube.");
        }
    }

    internal void Cancel(int id)
    {
        database.RemoveYouTubeJob(id);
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
        ExonLog.Info("YouTube", $"Задание загрузки {id} отменено пользователем.");
        QueueChanged?.Invoke();
        Finished?.Invoke("Загрузка YouTube отменена.");
        ScheduleNextPending();
    }

    internal void FailAndCleanupJob(int id, string message)
    {
        if (database.HasYouTubeJob(id))
        {
            database.RemoveYouTubeJob(id);
            _liveProgress.TryRemove(id, out _);
            QueueChanged?.Invoke();
            Finished?.Invoke(message);
        }
        ScheduleNextPending();
    }

    private JobScheduler GetJobScheduler() =>
        (JobScheduler?)context.GetSystemService(Context.JobSchedulerService)
        ?? throw new InvalidOperationException("Android JobScheduler недоступен.");

    private static string WorkName(int id) => $"youtube-download-{id}";

    internal async Task<bool> RunAsync(
        int id, IProgress<YouTubeDownloadProgress> progress, CancellationToken cancellationToken)
    {
        object runToken = new();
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
                _liveProgress[id] = new YouTubeDownloadProgress("Загрузка...", 0);
                QueueChanged?.Invoke();

                object progressSync = new();
                long lastUiTicks = 0;
                var trackedProgress = new CallbackProgress<YouTubeDownloadProgress>(p =>
                {
                    bool shouldNotifyUi = false;
                    lock (progressSync)
                    {
                        if (Volatile.Read(ref runCompleted) != 0
                            || !_running.TryGetValue(id, out object? activeToken)
                            || !ReferenceEquals(activeToken, runToken))
                        {
                            return;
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
                QueueChanged?.Invoke();
                TrackCompleted?.Invoke(track);
                Finished?.Invoke($"Готово: {track.Title}");
                scheduleNext = true;
            }
            catch (YouTubeDownloadBusyException)
            {
                return database.HasYouTubeJob(id);
            }
            catch (OperationCanceledException)
            {
                bool stillPending = database.HasYouTubeJob(id);
                scheduleNext = !stillPending;
                return stillPending;
            }
            catch (Exception ex)
            {
                if (IsTransientNetworkFailure(ex) && database.TryRetryYouTubeJob(id, MAX_NETWORK_RETRIES))
                {
                    ExonLog.Warn("YouTube", $"Попытка загрузки {job.VideoId} (job {id}) прервана сетевым сбоем, запланирован повтор: {ex.Message}", ex);
                    return true;
                }

                ExonLog.Error("YouTube", $"Download failed for {job.VideoId}, job {id}: {ex.Message}", ex);
                if (database.HasYouTubeJob(id))
                {
                    database.RemoveYouTubeJob(id);
                    string message = FindAuthRequired(ex)?.Message
                        ?? (IsTooManyRequests(ex)
                            ? "YouTube ограничил частоту запросов. Повторите попытку позже."
                            : IsDiskFull(ex)
                                ? "Недостаточно места для загрузки YouTube."
                                : "Ошибка YouTube — детали в Настройки → Логи.");
                    Finished?.Invoke(message);
                }
                scheduleNext = true;
            }
            return false;
        }
        finally
        {
            Volatile.Write(ref runCompleted, 1);
            _running.TryRemove(new KeyValuePair<int, object>(id, runToken));
            _liveProgress.TryRemove(id, out _);
            QueueChanged?.Invoke();
            if (scheduleNext)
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
        NotificationManager manager = (NotificationManager)context.GetSystemService(Context.NotificationService)!;
        if (!_channelCreated)
        {
            using NotificationChannel channel = new(CHANNEL_ID, "Загрузки YouTube", NotificationImportance.Low);
            manager.CreateNotificationChannel(channel);
            _channelCreated = true;
        }
        using Intent cancel = new(context, typeof(CancelYouTubeDownloadReceiver));
        cancel.SetAction($"com.exon.player.CANCEL_YT_{id}");
        cancel.PutExtra(JOB_KEY, id);
        using PendingIntent cancelIntent = PendingIntent.GetBroadcast(context, id, cancel,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;
        using global::Android.Graphics.Drawables.Icon cancelIcon =
            global::Android.Graphics.Drawables.Icon.CreateWithResource(context, Resource.Drawable.ic_download)!;
        using Notification.Action action = new Notification.Action.Builder(cancelIcon, "Отменить", cancelIntent)
            .Build();
        using Notification.Builder builder = new(context, CHANNEL_ID);
        return builder.SetContentTitle("Загрузка YouTube")!
            .SetContentText(progress.Message)!
            .SetSmallIcon(Resource.Drawable.ic_download)!
            .SetOnlyAlertOnce(true)!
            .SetOngoing(true)!
            .SetProgress(100, progress.Percent ?? 0, progress.Percent is null)!
            .AddAction(action)!
            .Build();
    }

    internal void UpdateNotification(int id, YouTubeDownloadProgress progress)
    {
        using Notification notification = BuildNotification(id, progress);
        NotificationManager manager = (NotificationManager)context.GetSystemService(Context.NotificationService)!;
        manager.Notify(NotificationId(id), notification);
    }

    internal static int NotificationId(int jobId) => jobId + NOTIFICATION_OFFSET;
}

internal sealed class CallbackProgress<T>(Action<T> onReport) : IProgress<T>
{
    public void Report(T value) => onReport(value);
}
