namespace Exon.Android.Sections.YouTube;

internal static class SplitDownload
{
    private const int AUDIO_WEIGHT = 20;
    private const int VIDEO_WEIGHT = 100 - AUDIO_WEIGHT;

    internal static async Task<(string Audio, string Video)> RunAsync(
        Func<IProgress<YouTubeDownloadProgress>, CancellationToken, Task<string>> downloadAudio,
        Func<IProgress<YouTubeDownloadProgress>, CancellationToken, Task<string>> downloadVideo,
        IProgress<YouTubeDownloadProgress>? progress, CancellationToken cancellationToken)
    {
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        object sync = new();
        int audio = 0;
        int video = 0;

        void Update(bool isAudio, int percent)
        {
            lock (sync)
            {
                if (isAudio)
                {
                    audio = Math.Max(audio, percent);
                }
                else
                {
                    video = Math.Max(video, percent);
                }
                int combined = Math.Min(99, (audio * AUDIO_WEIGHT + video * VIDEO_WEIGHT) / 100);
                progress?.Report(new YouTubeDownloadProgress("Скачивание аудио и видео…", combined));
            }
        }

        async Task<string> DownloadAsync(bool isAudio, CancellationToken token)
        {
            try
            {
                CallbackProgress<YouTubeDownloadProgress> sink = new(p => Update(isAudio, p.Percent ?? 0));
                string path = await (isAudio ? downloadAudio : downloadVideo)(sink, token).ConfigureAwait(false);
                Update(isAudio, 100);
                return path;
            }
            catch
            {
                await stop.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }

        string[] paths = await Task.WhenAll(DownloadAsync(true, stop.Token), DownloadAsync(false, stop.Token))
            .ConfigureAwait(false);
        return (paths[0], paths[1]);
    }
}
