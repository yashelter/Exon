using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.OS;
using Android.Widget;
using Exon.Android.Diagnostics;
using Google.Android.Material.Dialog;
using AndroidUri = Android.Net.Uri;

namespace Exon.Android.Sections.Navidrome;

/// <summary>
/// Intercepts "Share -> Exon" audio intents from file managers, Telegram, or browsers
/// and uploads shared audio tracks to Navidrome via Exon.Companion.
/// </summary>
[Activity(
    Label = "@string/navidrome_share_label",
    Exported = true,
    Theme = "@style/Theme.Exon.Obsidian")]
[IntentFilter(
    new[] { Intent.ActionSend, Intent.ActionSendMultiple },
    Categories = new[] { Intent.CategoryDefault },
    DataMimeType = "audio/*")]
[IntentFilter(
    new[] { Intent.ActionSend, Intent.ActionSendMultiple },
    Categories = new[] { Intent.CategoryDefault },
    DataMimeType = "application/ogg")]
public sealed class NavidromeUploadShareActivity : Activity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        List<AndroidUri> uris = AudioUploadHelper.ExtractSharedUris(Intent);
        if (uris.Count == 0)
        {
            Toast.MakeText(this, "Не удалось получить аудиофайл для загрузки", ToastLength.Short)?.Show();
            Finish();
            return;
        }

        if (!ExonApp.Services.Navidrome.IsConfigured)
        {
            Toast.MakeText(this, GetString(Resource.String.upload_navidrome_not_configured), ToastLength.Short)?.Show();
            Finish();
            return;
        }

        List<string> names = uris
            .Select(u => AudioUploadHelper.ResolveDisplayFileName(this, u))
            .ToList();
        string preview = names.Count <= 5
            ? string.Join("\n", names)
            : string.Join("\n", names.Take(5)) + $"\n… и ещё {names.Count - 5}";

        Context appContext = ApplicationContext ?? this;
        Handler mainHandler = new(Looper.MainLooper!);

        new MaterialAlertDialogBuilder(this)
            .SetTitle($"Загрузить в Navidrome ({names.Count})")!
            .SetMessage(preview)!
            .SetPositiveButton("Загрузить", async (_, _) =>
            {
                try
                {
                    Toast.MakeText(appContext, $"Подготовка загрузки ({uris.Count})...", ToastLength.Short)?.Show();
                    List<StagedAudioUpload> staged = await AudioUploadHelper
                        .StageUrisToCacheAsync(this, uris, CancellationToken.None);

                    Finish();

                    if (staged.Count == 0)
                    {
                        mainHandler.Post(() =>
                            Toast.MakeText(appContext, "Не удалось прочитать выбранные аудиофайлы", ToastLength.Short)?.Show());
                        return;
                    }

                    _ = Task.Run(async () =>
                    {
                        var (_, _, summary) = await ExonApp.Services.Navidrome
                            .UploadStagedBatchAsync(staged, CancellationToken.None)
                            .ConfigureAwait(false);
                        mainHandler.Post(() => Toast.MakeText(appContext, summary, ToastLength.Long)?.Show());
                    });
                }
                catch (Exception ex)
                {
                    ExonLog.Error("Navidrome", "Failed to stage shared audio for upload.", ex);
                    mainHandler.Post(() =>
                        Toast.MakeText(appContext, $"Ошибка подготовки файла: {ex.Message}", ToastLength.Short)?.Show());
                    Finish();
                }
            })!
            .SetNegativeButton(GetString(Resource.String.cancel), (_, _) => Finish())!
            .SetOnCancelListener(new CancelFinishListener(this))!
            .Show();
    }

    private sealed class CancelFinishListener(Activity activity) : Java.Lang.Object, IDialogInterfaceOnCancelListener
    {
        public void OnCancel(IDialogInterface? dialog) => activity.Finish();
    }
}
