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
    private readonly Dictionary<int, JobState> _jobs = new();

    private sealed class JobState(CancellationTokenSource cancellation)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public object NotificationSync { get; } = new();
        public bool IsFinished { get; set; }
    }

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
        JobState state = new(cancellation);
        lock (_sync)
        {
            if (_jobs.TryGetValue(id, out JobState? previous))
            {
                previous.Cancellation.Cancel();
            }
            _jobs[id] = state;
        }

        long lastNotificationTicks = 0;
        IProgress<YouTubeDownloadProgress> progress = new CallbackProgress<YouTubeDownloadProgress>(value =>
        {
            lock (_sync)
            {
                if (!_jobs.TryGetValue(id, out JobState? current) || !ReferenceEquals(current, state) || state.IsFinished)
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

            lock (state.NotificationSync)
            {
                if (state.IsFinished || cancellation.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    using Notification updated = scheduler.BuildNotification(id, value);
                    SetNotification(parameters, YouTubeDownloadScheduler.NotificationId(id), updated, JobEndNotificationPolicy.Remove);
                }
                catch (Java.Lang.Exception ex)
                {
                    ExonLog.Warn("YouTube", $"SetNotification failed for active job {id}; skipping fallback notification.", ex);
                }
            }
        });
        _ = RunAsync(scheduler, parameters, progress, state, cancellation.Token);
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
            if (_jobs.Remove(parameters.JobId, out JobState? state))
            {
                state.IsFinished = true;
                state.Cancellation.Cancel();
            }
        }

        if (parameters.StopReason == (int)global::Android.App.Job.StopReason.User)
        {
            ExonLog.Info("YouTube", $"Download job {parameters.JobId} stopped by user in Android task manager.");
            ExonApp.Services.YouTubeDownloads.MarkJobFailed(parameters.JobId, "Загрузка YouTube остановлена. Нажмите «Повторить».");
            return false;
        }

        return ExonApp.Services.Database.HasYouTubeJob(parameters.JobId, includePaused: false, includeFailed: false);
    }

    private async Task RunAsync(
        YouTubeDownloadScheduler scheduler, JobParameters parameters, IProgress<YouTubeDownloadProgress> progress,
        JobState state, CancellationToken cancellationToken)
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
                shouldFinish = _jobs.TryGetValue(parameters.JobId, out JobState? current) && ReferenceEquals(current, state);
                if (shouldFinish)
                {
                    _jobs.Remove(parameters.JobId);
                }
            }

            lock (state.NotificationSync)
            {
                state.IsFinished = true;
                if (shouldFinish)
                {
                    JobFinished(parameters, retry);
                }
            }
            state.Cancellation.Dispose();
        }
    }
}
