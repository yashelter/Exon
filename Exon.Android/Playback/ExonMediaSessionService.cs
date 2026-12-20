using Android.App;
using Android.OS;
using AndroidX.Media3.Common;
using Android.Content;
using Android.Content.PM;
using AndroidX.Concurrent.Futures;
using AndroidX.Media3.Session;
using Exon.Android.Diagnostics;
using Transport = AndroidX.Media3.Common.ForwardingPlayer.InterfaceConsts;
using PlatformController = Android.Media.Session.MediaController;
using PlatformState = Android.Media.Session.PlaybackState;
using Exon.Core.Domain;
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
    private const string FAVORITE = "com.exon.player.favorite";
    private const string HUAWEI_HEALTH = "com.huawei.health";
    private const string LOG_TAG = "MediaSession";
    private readonly StateObserver _observer = new();
    private PlatformController? _platform;
    private static SessionCommand FavoriteCommand => new(FAVORITE, Bundle.Empty!);
    private MediaSession? _mediaSession;
    private ExonPlaybackController _playback = null!;
    private bool? _favorite;

    private void UpdateFavorite()
    {
        bool favorite = _playback.CurrentTrack?.IsFavorite == true;
        if (_favorite == favorite || _mediaSession is null)
        {
            return;
        }
        _favorite = favorite;
        CommandButton button = new CommandButton.Builder(favorite ? CommandButton.IconHeartFilled : CommandButton.IconHeartUnfilled)
            .SetDisplayName(favorite ? "Убрать из избранного" : "В избранное")!
            .SetSessionCommand(FavoriteCommand)!
            .Build()!;
        CommandButton previous = new CommandButton.Builder(CommandButton.IconPrevious)
            .SetDisplayName(GetString(Resource.String.previous_track))!
            .SetPlayerCommand(ForwardingPlayer.InterfaceConsts.CommandSeekToPrevious)!.Build()!;
        CommandButton next = new CommandButton.Builder(CommandButton.IconNext)
            .SetDisplayName(GetString(Resource.String.next_track))!
            .SetPlayerCommand(ForwardingPlayer.InterfaceConsts.CommandSeekToNext)!.Build()!;
        _mediaSession.SetMediaButtonPreferences([previous, next, button]);
    }

    private sealed class SessionPlayer(ExonPlaybackController playback) : ForwardingPlayer(playback.Player)
    {
        public override PlayerCommands AvailableCommands
        {
            get
            {
                PlayerCommands commands = base.AvailableCommands!;
                if (!playback.IsSmartOrderEnabled || playback.CurrentTrack is null)
                {
                    return commands;
                }

                // ExoPlayer cannot see the next smart batch until it has been appended.
                return commands.BuildUpon()!.Add(ForwardingPlayer.InterfaceConsts.CommandSeekToNext)!
                    .Add(ForwardingPlayer.InterfaceConsts.CommandSeekToNextMediaItem)!.Build()!;
            }
        }

        public override bool IsCommandAvailable(int command) => AvailableCommands.Contains(command);
        public override void SeekToNext() => playback.SkipNext();
        public override void SeekToNextMediaItem() => playback.SkipNext();
        public override void SeekToPrevious() => playback.SkipPrevious(restartAfterThreshold: false);
        public override void SeekToPreviousMediaItem() => SeekToPrevious();

        public override void SeekForward()
        {
            if (playback.ActiveSection == MediaSection.Navidrome)
            {
                SeekToNext();
                return;
            }
            base.SeekForward();
        }

        public override void SeekBack()
        {
            if (playback.ActiveSection == MediaSection.Navidrome)
            {
                SeekToPrevious();
                return;
            }
            base.SeekBack();
        }

        public override void SeekTo(long positionMs) => playback.SeekTo(positionMs);
        public override void SeekTo(int index, long positionMs)
        {
            if (index != playback.GetCurrentQueueIndex())
            {
                playback.JumpToQueueIndex(index);
            }
            if (positionMs >= 0)
            {
                playback.SeekTo(positionMs);
            }
        }

        public override void SetMediaItems(IList<MediaItem>? items, int index, long positionMs)
            => playback.SetSessionItems(items ?? [], index, positionMs);

        public override void Play()
        {
            if (!playback.Player.PlayWhenReady || playback.Player.PlaybackState == 4)
            {
                playback.TogglePlayPause();
            }
        }
    }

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

        _playback = ExonApp.Services.Playback;
        MediaSession.Builder sessionBuilder = new MediaSession.Builder(this, new SessionPlayer(_playback))
            .SetCallback(new SessionCallback(_playback, PackageManager!))!;
        if (pendingActivity is not null)
        {
            sessionBuilder.SetSessionActivity(pendingActivity);
        }

        _mediaSession = sessionBuilder.Build();
        _platform = new PlatformController(this, _mediaSession!.PlatformToken!);
        _platform.RegisterCallback(_observer);
        _playback.StateChanged += UpdateFavorite;
        UpdateFavorite();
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
        _platform?.UnregisterCallback(_observer);
        _platform?.Dispose();
        _platform = null;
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
        _playback.StateChanged -= UpdateFavorite;
        base.OnDestroy();
    }

    private sealed class StateObserver : PlatformController.Callback
    {
        private PlatformState? _last;

        public override void OnPlaybackStateChanged(PlatformState? state)
        {
            if (state is null || (_last?.State == state.State && _last.Actions == state.Actions))
            {
                return;
            }
            _last = state;
            ExonLog.Info(LOG_TAG, $"Android playback state={state.State}, actions={state.Actions}");
        }
    }

    private sealed class SessionCallback(ExonPlaybackController playback, PackageManager packages) : Java.Lang.Object, MediaSession.ICallback
    {
        public MediaSession.ConnectionResult OnConnect(MediaSession? session, MediaSession.ControllerInfo? controller)
        {
            ArgumentNullException.ThrowIfNull(controller);
            MediaSession.ConnectionResult.AcceptedResultBuilder builder = new(session, controller);
            bool health = controller.PackageName == HUAWEI_HEALTH &&
                (controller.IsPackageNameVerified || packages.GetPackagesForUid(controller.Uid)?.Contains(HUAWEI_HEALTH) == true);
            ExonLog.Info(LOG_TAG, $"Connected package={controller.PackageName}, trusted={controller.IsTrusted}, HuaweiHealth={health}");
            if (!controller.IsTrusted)
            {
                if (health)
                {
                    PlayerCommands transport = MediaSession.ConnectionResult.DefaultUntrustedPlayerCommands!.BuildUpon()!
                        .Add(Transport.CommandPlayPause)!
                        .Add(Transport.CommandPrepare)!
                        .Add(Transport.CommandSeekToNext)!
                        .Add(Transport.CommandSeekToPrevious)!
                        .Add(Transport.CommandSeekToNextMediaItem)!
                        .Add(Transport.CommandSeekToPreviousMediaItem)!
                        .Add(Transport.CommandSeekInCurrentMediaItem)!
                        .Add(Transport.CommandSeekBack)!
                        .Add(Transport.CommandSeekForward)!.Build()!;
                    builder.SetAvailablePlayerCommands(transport);
                }
                return builder.Build()!;
            }
            SessionCommands commands = MediaSession.ConnectionResult.DefaultSessionCommands!.BuildUpon()!
                .Add(FavoriteCommand)!.Build()!;
            return builder.SetAvailableSessionCommands(commands)!.Build()!;
        }

        public int OnPlayerCommandRequest(MediaSession? session, MediaSession.ControllerInfo? controller, int command)
        {
            ExonLog.Info(LOG_TAG, $"Player command={command}, package={controller?.PackageName}");
            return SessionResult.ResultSuccess;
        }

        public IListenableFuture OnCustomCommand(MediaSession? session, MediaSession.ControllerInfo? controller, SessionCommand? command, Bundle? args)
        {
            bool allowed = command?.CustomAction == FAVORITE && controller?.IsTrusted == true && playback.CurrentTrack is not null;
            if (allowed)
            {
                _ = playback.ToggleCurrentFavoriteAsync();
            }
            return CallbackToFutureAdapter.GetFuture(new CommandResolver(allowed))!;
        }

        private sealed class CommandResolver(bool success) : Java.Lang.Object, CallbackToFutureAdapter.IResolver
        {
            public Java.Lang.Object? AttachCompleter(CallbackToFutureAdapter.Completer? completer)
            {
                completer?.Set(new SessionResult(success ? SessionResult.ResultSuccess : SessionResult.ResultErrorNotSupported));
                return null;
            }
        }

        public IListenableFuture OnPlaybackResumption(
            MediaSession? mediaSession,
            MediaSession.ControllerInfo? controller)
            => CreateResumptionFuture();

        public IListenableFuture OnPlaybackResumption(
            MediaSession? mediaSession,
            MediaSession.ControllerInfo? controller,
            bool isForPlayback)
            => CreateResumptionFuture();

        private IListenableFuture CreateResumptionFuture()
        {
            using var resolver = new ResumptionResolver(playback);
            return CallbackToFutureAdapter.GetFuture(resolver)!;
        }
    }

    private sealed class ResumptionResolver(ExonPlaybackController playback) : Java.Lang.Object, CallbackToFutureAdapter.IResolver
    {
        public Java.Lang.Object? AttachCompleter(CallbackToFutureAdapter.Completer? completer)
        {
            if (completer is not null)
            {
                try
                {
                    playback.ResumeWhenReady(result =>
                    {
                        if (result is not null)
                        {
                            completer.Set(result);
                        }
                        else
                        {
                            completer.SetException(new Java.Lang.IllegalStateException("No saved playback queue."));
                        }
                    });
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
