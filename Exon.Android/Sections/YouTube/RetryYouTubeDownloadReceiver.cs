using Android.App;
using Android.Content;

namespace Exon.Android.Sections.YouTube;

[BroadcastReceiver(Exported = false)]
public sealed class RetryYouTubeDownloadReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        int id = intent?.GetIntExtra(YouTubeDownloadScheduler.JOB_KEY, 0) ?? 0;
        if (id > 0)
        {
            ExonApp.Services.YouTubeDownloads.RetryJob(id);
        }
    }
}
