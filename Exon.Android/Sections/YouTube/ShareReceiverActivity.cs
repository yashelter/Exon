using System.Threading;
using Android.App;
using Android.Content;
using Android.OS;
using Android.Widget;

namespace Exon.Android.Sections.YouTube;

/// <summary>
/// Intercepts "Share -> Exon" intents from any browser, Telegram, or external YouTube app
/// so videos/podcasts can be queued for local download without even opening WebView.
/// </summary>
[Activity(
    Label = "Скачать в Exon (YouTube)",
    Exported = true,
    Theme = "@style/Theme.Material3.Dark.Dialog")]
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
            Toast.MakeText(this, "В переданном тексте не найдена ссылка на YouTube", ToastLength.Short)?.Show();
            Finish();
            return;
        }

        string[] options =
        {
            "⬇ Видео + Звук (1080p, аппаратный декодер)",
            "⬇ Видео + Звук (720p, экономия места)",
            "🎵 Только аудио (Opus 160 kbps — минимум батареи)"
        };

        new AlertDialog.Builder(this)
            .SetTitle($"Скачать с YouTube ({videoId})")
            .SetItems(options, (_, args) =>
            {
                var quality = args.Which switch
                {
                    0 => YouTubeDownloadQuality.Video1080p,
                    1 => YouTubeDownloadQuality.Video720p,
                    _ => YouTubeDownloadQuality.AudioOnlyOpus
                };

                Toast.MakeText(this, "Загрузка запущена в фоне...", ToastLength.Short)?.Show();
                var yt = ExonApp.Services.YouTube;
                _ = yt.DownloadAsync(videoId, quality, CancellationToken.None);
                Finish();
            })
            .SetOnCancelListener(new FinishOnCancel(this))
            .Show();
    }

    private sealed class FinishOnCancel : Java.Lang.Object, IDialogInterfaceOnCancelListener
    {
        private readonly Activity _activity;
        public FinishOnCancel(Activity activity) => _activity = activity;
        public void OnCancel(IDialogInterface? dialog) => _activity.Finish();
    }
}
