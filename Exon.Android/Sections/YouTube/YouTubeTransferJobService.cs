using System.Runtime.Versioning;
using Android.App;
using Android.App.Job;
using Exon.Android.Diagnostics;

namespace Exon.Android.Sections.YouTube;

[Service(Exported = true, Permission = "android.permission.BIND_JOB_SERVICE")]
[SupportedOSPlatform("android34.0")]
public sealed class YouTubeTransferJobService : JobService
{
    private readonly object _sync = new();
    private readonly Dictionary<int, CancellationTokenSource> _jobs = new();

    public override bool OnStartJob(JobParameters? parameters)
    {
        if (parameters is null)
        {
            return false;
        }

        YouTubeDownloadScheduler scheduler = ExonApp.Services.YouTubeDownloads;
        int id = parameters.JobId;
        YouTubeDownloadProgress initial = new("Подготовка загрузки…", null);
        using Notification notification = scheduler.BuildNotification(id, initial);
        SetNotification(parameters, YouTubeDownloadScheduler.NotificationId(id), notification, JobEndNotificationPolicy.Remove);
        CancellationTokenSource cancellation = new();
        lock (_sync)
        {
            if (_jobs.TryGetValue(id, out CancellationTokenSource? previous))
            {
                previous.Cancel();
            }
            _jobs[id] = cancellation;
        }

        long lastNotificationTicks = 0;
        IProgress<YouTubeDownloadProgress> progress = new CallbackProgress<YouTubeDownloadProgress>(value =>
        {
            lock (_sync)
            {
                if (!_jobs.TryGetValue(id, out CancellationTokenSource? current) || current != cancellation)
                {
                    return;
                }

                long nowTicks = Environment.TickCount64;
                if (value.Percent is not null && value.Percent < 100 && nowTicks - lastNotificationTicks < 250)
                {
                    return;
                }
                lastNotificationTicks = nowTicks;
            }

            try
            {
                using Notification updated = scheduler.BuildNotification(id, value);
                SetNotification(parameters, YouTubeDownloadScheduler.NotificationId(id), updated, JobEndNotificationPolicy.Remove);
            }
            catch (Java.Lang.Exception)
            {
                scheduler.UpdateNotification(id, value);
            }
        });
        _ = RunAsync(scheduler, parameters, progress, cancellation, cancellation.Token);
        return true;
    }

    public override bool OnStopJob(JobParameters? parameters)
    {
        if (parameters is null)
        {
            return false;
        }

        lock (_sync)
        {
            if (_jobs.Remove(parameters.JobId, out CancellationTokenSource? cancellation))
            {
                cancellation.Cancel();
            }
        }

        if (parameters.StopReason == (int)global::Android.App.Job.StopReason.User)
        {
            ExonLog.Info("YouTube", $"Загрузка job {parameters.JobId} остановлена пользователем в диспетчере задач Android.");
            ExonApp.Services.Database.RemoveYouTubeJob(parameters.JobId);
            return false;
        }

        return ExonApp.Services.Database.HasYouTubeJob(parameters.JobId);
    }

    private async Task RunAsync(
        YouTubeDownloadScheduler scheduler, JobParameters parameters, IProgress<YouTubeDownloadProgress> progress,
        CancellationTokenSource cancellation, CancellationToken cancellationToken)
    {
        bool retry = false;
        try
        {
            retry = await Task.Run(() => scheduler.RunAsync(parameters.JobId, progress, cancellationToken));
        }
        catch (Exception ex)
        {
            ExonLog.Error("YouTube", $"Could not finish Android transfer job {parameters.JobId}.", ex);
        }
        finally
        {
            bool shouldFinish;
            lock (_sync)
            {
                shouldFinish = _jobs.TryGetValue(parameters.JobId, out CancellationTokenSource? current) && current == cancellation;
                if (shouldFinish)
                {
                    _jobs.Remove(parameters.JobId);
                }
            }

            if (shouldFinish)
            {
                JobFinished(parameters, retry);
            }
            cancellation.Dispose();
        }
    }

    private sealed class CallbackProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
