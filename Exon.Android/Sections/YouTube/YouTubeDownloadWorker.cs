using Android.App;
using Android.Content;
using Android.Runtime;
using AndroidX.Concurrent.Futures;
using AndroidX.Work;
using Exon.Android.Diagnostics;
using Google.Common.Util.Concurrent;

namespace Exon.Android.Sections.YouTube;

[Register("com/exon/player/YouTubeDownloadWorker")]
public sealed class YouTubeDownloadWorker : ListenableWorker
{
    private readonly CancellationTokenSource _stop = new();
    private volatile bool _disposed;

    public YouTubeDownloadWorker(Context context, WorkerParameters parameters) : base(context, parameters)
    {
    }

    public override IListenableFuture StartWork()
    {
        using WorkResolver resolver = new(this);
        return CallbackToFutureAdapter.GetFuture(resolver)!;
    }

    public override void OnStopped()
    {
        if (!_disposed)
        {
            try
            {
                _stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
        base.OnStopped();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _stop.Dispose();
        }
        base.Dispose(disposing);
    }

    private async Task RunAsync(CallbackToFutureAdapter.Completer result, CancellationToken cancellationToken)
    {
        int id = InputData!.GetInt(YouTubeDownloadScheduler.JOB_KEY, 0);
        YouTubeDownloadScheduler scheduler = ExonApp.Services.YouTubeDownloads;
        int finished = 0;
        object progressSync = new();
        long lastNotificationTicks = 0;
        try
        {
            using Notification notification = scheduler.BuildNotification(id, new YouTubeDownloadProgress("Подготовка загрузки…", null));
            using ForegroundInfo foreground = new(YouTubeDownloadScheduler.NotificationId(id), notification);
            IListenableFuture started = SetForegroundAsync(foreground)!;
            await AwaitForegroundAsync(started).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            IProgress<YouTubeDownloadProgress> progress = new CallbackProgress<YouTubeDownloadProgress>(value =>
            {
                lock (progressSync)
                {
                    if (cancellationToken.IsCancellationRequested || Volatile.Read(ref finished) != 0)
                    {
                        return;
                    }

                    long nowTicks = Environment.TickCount64;
                    if (value.Percent is not null && value.Percent < 100 && nowTicks - lastNotificationTicks < 250)
                    {
                        return;
                    }

                    lastNotificationTicks = nowTicks;
                    scheduler.UpdateNotification(id, value);
                }
            });
            bool retry = await scheduler.RunAsync(id, progress, cancellationToken).ConfigureAwait(false);
            lock (progressSync)
            {
                Volatile.Write(ref finished, 1);
            }
            result.Set(retry ? Result.InvokeRetry() : Result.InvokeSuccess());
        }
        catch (OperationCanceledException)
        {
            lock (progressSync)
            {
                Volatile.Write(ref finished, 1);
            }
            result.Set(ExonApp.Services.Database.HasYouTubeJob(id, includePaused: false, includeFailed: false)
                ? Result.InvokeRetry()
                : Result.InvokeSuccess());
        }
        catch (Exception ex)
        {
            lock (progressSync)
            {
                Volatile.Write(ref finished, 1);
            }
            ExonLog.Error("YouTube", $"Could not run WorkManager download {id}.", ex);
            bool fgDenied = OperatingSystem.IsAndroidVersionAtLeast(31)
                && (ex is ForegroundServiceStartNotAllowedException
                    || ex.InnerException is ForegroundServiceStartNotAllowedException
                    || (ex as Java.Lang.Throwable)?.Cause is ForegroundServiceStartNotAllowedException);
            string failureMessage = fgDenied
                ? "Android запретил запуск фоновой загрузки YouTube — откройте приложение для повтора."
                : "Ошибка фоновой загрузки YouTube — нажмите «Повторить» или откройте Логи.";
            scheduler.MarkJobFailed(id, failureMessage);
            result.Set(Result.InvokeFailure());
        }
    }

    private sealed class WorkResolver(YouTubeDownloadWorker worker) : Java.Lang.Object, CallbackToFutureAdapter.IResolver
    {
        public Java.Lang.Object? AttachCompleter(CallbackToFutureAdapter.Completer? completer)
        {
            if (completer is not null)
            {
                _ = worker.RunAsync(completer, worker._stop.Token);
            }
            return null;
        }
    }

    private static async Task AwaitForegroundAsync(IListenableFuture future)
    {
        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using Java.Lang.Runnable listener = new(() =>
        {
            try
            {
                future.Get();
                completion.TrySetResult();
            }
            catch (Java.Lang.Exception ex)
            {
                completion.TrySetException(ex);
            }
        });
        using InlineExecutor executor = new();
        future.AddListener(listener, executor);
        await completion.Task.ConfigureAwait(false);
    }

    private sealed class InlineExecutor : Java.Lang.Object, Java.Util.Concurrent.IExecutor
    {
        public void Execute(Java.Lang.IRunnable? command) => command?.Run();
    }
}
