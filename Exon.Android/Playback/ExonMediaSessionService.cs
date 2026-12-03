using Android.App;
using Android.Content;
using Android.Content.PM;
using AndroidX.Media3.Session;

namespace Exon.Android.Playback;

/// <summary>
/// Rock-solid Android Media3 foreground playback service.
/// Uses Media3's native DefaultMediaNotificationProvider + default Java Callback so Android 8-16
/// automatically displays the rich system MediaStyle notification (Album Cover Art, Track Title,
/// Artist, interactive Seekbar timeline, Prev / Play-Pause / Next) in the status bar, notification shade,
/// and lock screen when minimized or switching to other apps — with zero custom JNI callback crash surface.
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

        var sessionBuilder = new MediaSession.Builder(this, ExonApp.Services.Playback.Player);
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
        var player = ExonApp.Services.Playback.Player;
        if (!player.PlayWhenReady || player.MediaItemCount == 0)
        {
            StopSelf();
        }
    }

    public override void OnDestroy()
    {
        if (_mediaSession is not null)
        {
            try { _mediaSession.Release(); } catch { }
            _mediaSession = null;
        }
        base.OnDestroy();
    }
}
