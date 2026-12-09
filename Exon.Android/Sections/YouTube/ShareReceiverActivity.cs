using Android.App;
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
            "Видео со звуком до 1080p",
            "Видео со звуком до 720p",
            "Только аудио"
        };

        new AlertDialog.Builder(this)
            .SetTitle($"Скачать с YouTube ({videoId})")!
            .SetItems(options, (_, args) =>
            {
                YouTubeDownloadQuality quality = args.Which switch
                {
                    0 => YouTubeDownloadQuality.Video1080p,
                    1 => YouTubeDownloadQuality.Video720p,
                    _ => YouTubeDownloadQuality.AudioOnlyOpus
                };

                try
                {
                    bool queued = ExonApp.Services.YouTubeDownloads.Enqueue(videoId, quality);
                    string message = queued ? "Загрузка YouTube добавлена в очередь." : "Ролик уже в очереди загрузок.";
                    Toast.MakeText(this, message, ToastLength.Short)?.Show();
                }
                catch (Exception ex)
                {
                    ExonLog.Error("YouTube", $"Could not schedule shared video {videoId}.", ex);
                    Toast.MakeText(this, "Ошибка YouTube — детали в Настройки → Логи", ToastLength.Short)?.Show();
                }
                Finish();
            })!
            .SetOnCancelListener(new FinishOnCancel(this))!
            .Show();
    }

    private sealed class FinishOnCancel : Java.Lang.Object, IDialogInterfaceOnCancelListener
    {
        private readonly Activity _activity;
        public FinishOnCancel(Activity activity) => _activity = activity;
        public void OnCancel(IDialogInterface? dialog) => _activity.Finish();
    }
}
