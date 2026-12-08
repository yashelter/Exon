using Android.App;
using Android.Content;
using Android.Content.PM;
using AndroidX.Concurrent.Futures;
using AndroidX.Media3.Session;
using Google.Common.Util.Concurrent;

namespace Exon.Android.Playback;

/// <summary>
/// Rock-solid Android Media3 foreground playback service.
/// Uses Media3's native DefaultMediaNotificationProvider + SessionCallback (with playback resumption)
/// so Android 8-16 automatically displays and resumes the system MediaStyle notification.
/// </summary>
[Service(
    Exported = true,
    ForegroundServiceType = ForegroundService.TypeMediaPlayback)]
[IntentFilter(new[]
{
    "androidx.media3.session.MediaSessionService",
    "android.media.browse.MediaBrowserService"
})]
public sealed class ExonMediaSessionService : MediaSessionService
{
    private MediaSession? _mediaSession;

    public override void OnCreate()
    {
        base.OnCreate();

        var notifProvider = new DefaultMediaNotificationProvider.Builder(this).Build();
        SetMediaNotificationProvider(notifProvider);

        var openAppIntent = new Intent(this, typeof(MainActivity));
        openAppIntent.SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);

        var pendingActivity = PendingIntent.GetActivity(
            this,
            0,
            openAppIntent,
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        var sessionBuilder = new MediaSession.Builder(this, ExonApp.Services.Playback.Player)
            .SetCallback(new SessionCallback())!;
        if (pendingActivity is not null)
        {
            sessionBuilder.SetSessionActivity(pendingActivity);
        }

        _mediaSession = sessionBuilder.Build();
    }

    public override MediaSession? OnGetSession(MediaSession.ControllerInfo? controllerInfo)
        => _mediaSession;

    public override void OnTaskRemoved(Intent? rootIntent)
    {
        var playback = ExonApp.Services.Playback;
        playback.FlushPersistState();
        var player = playback.Player;
        if (!player.PlayWhenReady || player.MediaItemCount == 0)
        {
            StopSelf();
        }
        base.OnTaskRemoved(rootIntent);
    }

    public override void OnDestroy()
    {
        try
        {
            ExonApp.Services.Playback.FlushPersistState();
        }
        catch { }

        if (_mediaSession is not null)
        {
            try { _mediaSession.Release(); } catch { }
            _mediaSession = null;
        }
        base.OnDestroy();
    }

    private sealed class SessionCallback : Java.Lang.Object, MediaSession.ICallback
    {
        public IListenableFuture OnPlaybackResumption(
            MediaSession? mediaSession,
            MediaSession.ControllerInfo? controller)
            => CreateResumptionFuture();

        public IListenableFuture OnPlaybackResumption(
            MediaSession? mediaSession,
            MediaSession.ControllerInfo? controller,
            bool isForPlayback)
            => CreateResumptionFuture();

        private static IListenableFuture CreateResumptionFuture()
        {
            using var resolver = new ResumptionResolver();
            return CallbackToFutureAdapter.GetFuture(resolver)!;
        }
    }

    private sealed class ResumptionResolver : Java.Lang.Object, CallbackToFutureAdapter.IResolver
    {
        public Java.Lang.Object? AttachCompleter(CallbackToFutureAdapter.Completer? completer)
        {
            if (completer is not null)
            {
                try
                {
                    var result = ExonApp.Services.Playback.BuildPlaybackResumptionResult();
                    if (result is not null)
                        completer.Set(result);
                    else
                        completer.SetException(new Java.Lang.IllegalStateException("No saved playback queue."));
                }
                catch (Exception ex)
                {
                    completer.SetException(new Java.Lang.IllegalStateException(ex.Message));
                }
            }
            return null;
        }
    }
}
