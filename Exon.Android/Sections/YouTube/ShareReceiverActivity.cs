using Android.App;
using Exon.Android.UI.Obsidian;
using Android.Content;
using Android.OS;
using Android.Widget;
using Exon.Android.Diagnostics;

namespace Exon.Android.Sections.YouTube;

/// <summary>
/// Intercepts "Share -> Exon" intents from any browser, Telegram, or external YouTube app
/// so videos/podcasts can be queued for local download without even opening WebView.
/// </summary>
[Activity(
    Label = "@string/youtube_share_label",
    Exported = true,
    Theme = "@style/Theme.Exon.Obsidian")]
[IntentFilter(
    new[] { Intent.ActionSend },
    Categories = new[] { Intent.CategoryDefault },
    DataMimeType = "text/plain")]
public sealed class ShareReceiverActivity : Activity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        string? sharedText = Intent?.GetStringExtra(Intent.ExtraText);
        string? videoId = YouTubeDownloadService.TryExtractVideoId(sharedText);

        if (string.IsNullOrWhiteSpace(videoId))
        {
            Toast.MakeText(this, GetString(Resource.String.youtube_no_url), ToastLength.Short)?.Show();
            Finish();
            return;
        }

        string[] options =
        {
            GetString(Resource.String.youtube_video_1080),
            GetString(Resource.String.youtube_video_720),
            GetString(Resource.String.youtube_audio_only)
        };

        ObsidianUiFactory.ShowChoices(this, GetString(Resource.String.youtube_share_title), options, index =>
        {
            YouTubeDownloadQuality quality = index switch
            {
                0 => YouTubeDownloadQuality.Video1080p,
                1 => YouTubeDownloadQuality.Video720p,
                _ => YouTubeDownloadQuality.AudioOnlyOpus
            };

            try
            {
                bool queued = ExonApp.Services.YouTubeDownloads.Enqueue(videoId, quality);
                string message = queued ? GetString(Resource.String.youtube_queued) : GetString(Resource.String.youtube_already_queued);
                Toast.MakeText(this, message, ToastLength.Short)?.Show();
            }
            catch (Exception ex)
            {
                ExonLog.Error("YouTube", $"Could not schedule shared video {videoId}.", ex);
                Toast.MakeText(this, GetString(Resource.String.youtube_failed), ToastLength.Short)?.Show();
            }
        }, Finish);
    }
}
