using Android.App;
using Android.Content;

namespace Exon.Android.Playback;

[BroadcastReceiver(Exported = false)]
public sealed class PipReceiver : BroadcastReceiver
{
    internal const string OFFSET = "offset_ms";

    public override void OnReceive(Context? context, Intent? intent)
    {
        ExonPlaybackController playback = ExonApp.Services.Playback;
        int offset = intent?.GetIntExtra(OFFSET, 0) ?? 0;
        if (offset == 0)
        {
            playback.TogglePlayPause();
            return;
        }
        (long position, long duration, _) = playback.GetLiveProgress();
        playback.SeekTo(Math.Clamp(position + offset, 0, duration > 0 ? duration : long.MaxValue));
    }
}
