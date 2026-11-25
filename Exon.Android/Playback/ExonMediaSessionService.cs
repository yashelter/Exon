using System;
using System.Collections.Generic;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidX.Media3.Common;
using AndroidX.Media3.Session;
using Google.Common.Util.Concurrent;
using Java.Util.Concurrent;

namespace Exon.Android.Playback;

/// <summary>
/// System Media3 background playback service exposing lock-screen, notification shade,
/// Bluetooth headset (AVRCP), and car head-unit controls, including a dedicated
/// "Понравившиеся" (Heart) custom CommandButton directly in the notification and lock screen.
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
    public const string ActionToggleFavorite = "com.exon.player.COMMAND_TOGGLE_FAVORITE";

    private static ExonMediaSessionService? _activeInstance;
    private MediaSession? _mediaSession;

    public override void OnCreate()
    {
        base.OnCreate();
        _activeInstance = this;

        var pendingActivity = PendingIntent.GetActivity(
            this,
            0,
            new Intent(this, typeof(MainActivity)),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        var sessionBuilder = new MediaSession.Builder(this, ExonApp.Services.Playback.Player)
            .SetCallback(new ExonSessionCallback());

        if (pendingActivity is not null)
            sessionBuilder.SetSessionActivity(pendingActivity);

        _mediaSession = sessionBuilder.Build();
        UpdateFavoriteCustomLayout(ExonApp.Services.Playback.CurrentTrack?.IsFavorite ?? false);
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
        if (_activeInstance == this)
            _activeInstance = null;

        if (_mediaSession is not null)
        {
            _mediaSession.Release();
            _mediaSession = null;
        }
        base.OnDestroy();
    }

    public static void NotifyFavoriteStateChanged(bool isFavorite)
    {
        _activeInstance?.UpdateFavoriteCustomLayout(isFavorite);
    }

    private void UpdateFavoriteCustomLayout(bool isFavorite)
    {
        if (_mediaSession is null)
            return;

        int iconRes = isFavorite
            ? Resource.Drawable.ic_heart_filled
            : Resource.Drawable.ic_heart_outline;

        var favButton = new CommandButton.Builder()
            .SetDisplayName(isFavorite ? "Убрать из понравившихся" : "В понравившиеся")
            .SetIconResId(iconRes)
            .SetSessionCommand(new SessionCommand(ActionToggleFavorite, Bundle.Empty!))
            .Build();

        _mediaSession.SetCustomLayout(new List<CommandButton> { favButton });
    }

    private sealed class ExonSessionCallback : Java.Lang.Object, MediaSession.ICallback
    {
        public MediaSession.ConnectionResult? OnConnect(
            MediaSession? session,
            MediaSession.ControllerInfo? controller)
        {
            if (session is null)
                return null;

            var sessionCommands = MediaSession.ConnectionResult.DefaultSessionCommands
                .BuildUpon()
                .Add(new SessionCommand(ActionToggleFavorite, Bundle.Empty!))
                .Build();

            return new MediaSession.ConnectionResult.AcceptedResultBuilder(session)
                .SetAvailableSessionCommands(sessionCommands)
                .Build();
        }

        public IListenableFuture? OnCustomCommand(
            MediaSession? session,
            MediaSession.ControllerInfo? controller,
            SessionCommand? customCommand,
            Bundle? args)
        {
            if (customCommand?.CustomAction == ActionToggleFavorite)
            {
                _ = ExonApp.Services.Playback.ToggleCurrentFavoriteAsync();
                return new CompletedFuture(new SessionResult(SessionResult.ResultSuccess));
            }

            return new CompletedFuture(new SessionResult(SessionError.ErrorNotSupported));
        }
    }

    /// <summary>
    /// Lightweight zero-dependency IListenableFuture wrapper returning an immediate SessionResult.
    /// </summary>
    private sealed class CompletedFuture : Java.Lang.Object, IListenableFuture
    {
        private readonly Java.Lang.Object _result;

        public CompletedFuture(Java.Lang.Object result) => _result = result;

        public bool IsCancelled => false;
        public bool IsDone => true;

        public void AddListener(Java.Lang.IRunnable listener, IExecutor executor)
            => executor.Execute(listener);

        public bool Cancel(bool mayInterruptIfRunning) => false;

        public Java.Lang.Object Get() => _result;

        public Java.Lang.Object Get(long timeout, TimeUnit? unit) => _result;
    }
}
