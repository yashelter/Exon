using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Exon.Core.Companion;
using Exon.Core.Domain;
using Exon.Core.Subsonic;
using Exon.Indexer.Audio;
using Exon.Indexer.Ml;

namespace Exon.Indexer;

public static class Program
{
    private const int BATCH_SIZE = 50;
    private static readonly HashSet<string> SupportedAudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".flac", ".mp3", ".opus", ".ogg", ".oga", ".m4a", ".m4b", ".aac",
        ".wav", ".wv", ".alac", ".ape", ".wma", ".aif", ".aiff", ".mka", ".webm"
    };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
        {
            PrintUsage();
            return 0;
        }

        string? musicRoot = GetArg(args, "--music-dir");
        string? serverUrl = GetArg(args, "--server-url");
        string? username = GetArg(args, "--user");
        string? password = GetArg(args, "--password");
        string? companionUrl = GetArg(args, "--companion-url");
        string? adminKey = GetArg(args, "--admin-key");
        string? onnxModel = GetArg(args, "--onnx-model");
        string ffmpegPath = GetArg(args, "--ffmpeg") ?? "ffmpeg";
        bool cpuOnly = args.Contains("--cpu-only");
        bool forceReindex = args.Contains("--force");
        int parallelism = int.TryParse(GetArg(args, "--jobs"), out int j) && j > 0
            ? j
            : Math.Clamp(Environment.ProcessorCount / 2, 2, 8);

        if (string.IsNullOrWhiteSpace(musicRoot) ||
            string.IsNullOrWhiteSpace(serverUrl) ||
            string.IsNullOrWhiteSpace(username) ||
            string.IsNullOrWhiteSpace(password))
        {
            Console.Error.WriteLine("Ошибка: необходимо указать --music-dir, --server-url, --user и --password.");
            PrintUsage();
            return 1;
        }

        if (!Directory.Exists(musicRoot))
        {
            Console.Error.WriteLine($"Папка с музыкой не найдена: {musicRoot}");
            return 1;
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        var creds = new SubsonicCredentials(serverUrl, username, password);
        var subsonic = new OpenSubsonicClient(http, creds);
        var companion = new CompanionApiClient(http);
        companion.Configure(creds, companionUrl, adminKey);

        Console.WriteLine($"[1/4] Проверка подключения к Navidrome ({creds.NormalizedBaseUrl})...");
        if (!await subsonic.PingAsync(cts.Token))
        {
            Console.Error.WriteLine("Не удалось авторизоваться в Navidrome. Проверь URL, логин и пароль.");
            return 2;
        }

        var health = await companion.GetHealthAsync(cts.Token);
        Console.WriteLine(health is not null
            ? $"      Companion API доступен: уже в базе {health.IndexedProfileCount} профилей (v{health.LatestVersion})."
            : "      Внимание: /api/v1/health не ответил, проверим при отправке батча.");

        Console.WriteLine("[2/4] Загрузка списка треков с Navidrome и сверка уже проиндексированных...");
        IReadOnlyList<TrackDescriptor> serverTracks = await subsonic.FetchFullLibraryAsync(cts.Token);
        HashSet<string> existingIds = new(StringComparer.Ordinal);

        if (!forceReindex && health is { LatestVersion: > 0 })
        {
            existingIds.UnionWith((await companion.FetchProfilesDeltaAsync(0, cts.Token)).Items.Select(i => i.SubsonicId));
        }

        ServerTrackIndex index = new(serverTracks);

        List<string> localFiles = Directory.EnumerateFiles(musicRoot, "*.*", SearchOption.AllDirectories)
            .Where(f => SupportedAudioExtensions.Contains(Path.GetExtension(f)))
            .ToList();

        Console.WriteLine($"      На сервере Navidrome: {serverTracks.Count} треков. Локальных аудиофайлов на ПК: {localFiles.Count}.");

        using OnnxGpuEmbedder embedder = new(onnxModel, preferGpu: !cpuOnly);
        FfmpegAudioAnalyzer analyzer = new(ffmpegPath);
        Console.WriteLine($"[3/4] Движок признаков: {embedder.ActiveBackendDescription} (потоков декодирования: {parallelism})");

        List<(string LocalPath, string RelativePath, TrackDescriptor ServerTrack)> workItems = new();
        foreach (string filePath in localFiles)
        {
            string rel = Path.GetRelativePath(musicRoot, filePath).Replace('\\', '/');
            TrackDescriptor? matched = index.Match(rel, new FileInfo(filePath).Length);
            if (matched is null || !existingIds.Add(matched.ExternalId))
            {
                continue;
            }

            workItems.Add((filePath, rel, matched));
        }

        if (workItems.Count == 0)
        {
            Console.WriteLine("Все сопоставленные треки уже проиндексированы! Нечего докачивать.");
            return 0;
        }

        Console.WriteLine($"[4/4] К расчёту новых треков: {workItems.Count}...");
        Stopwatch sw = Stopwatch.StartNew();
        int processed = 0;
        int uploaded = 0;
        ParallelOptions options = new() { MaxDegreeOfParallelism = parallelism, CancellationToken = cts.Token };

        foreach ((string LocalPath, string RelativePath, TrackDescriptor ServerTrack)[] batch in workItems.Chunk(BATCH_SIZE))
        {
            ConcurrentQueue<(string, string, TrackAudioProfile)> ready = new();
            await Parallel.ForEachAsync(batch, options, async (item, token) =>
            {
                DecodedAudioMetrics metrics = await analyzer.AnalyzeFileAsync(item.LocalPath, token);
                Half[] embedding = embedder.ComputeEmbedding(metrics.Mono16kSamples);
                TrackAudioProfile profile = new(
                    metrics.WaveformPeaks,
                    embedding,
                    metrics.Bpm,
                    metrics.Energy,
                    metrics.ReplayGainDb,
                    metrics.ReplayGainPeak);
                string fingerprint = OpenSubsonicClient.BuildMatchFingerprint(
                    item.RelativePath,
                    item.ServerTrack.Title,
                    item.ServerTrack.Artist,
                    (int)item.ServerTrack.Duration.TotalSeconds,
                    item.ServerTrack.FileSizeBytes);
                ready.Enqueue((item.ServerTrack.ExternalId, fingerprint, profile));
            });

            ProfileBatchUpsertResponse response = await companion.UploadProfilesBatchAsync(ready.ToArray(), cts.Token);
            uploaded += response.UpsertedCount;
            processed += batch.Length;
            double rate = processed / Math.Max(0.1, sw.Elapsed.TotalSeconds);
            Console.WriteLine($"      Обработано {processed}/{workItems.Count} ({rate:0.0} треков/сек)");
        }

        Console.WriteLine($"Готово за {sw.Elapsed.TotalSeconds:0.0} сек! Загружено профилей в Companion API: {uploaded}.");
        return 0;
    }

    private static string? GetArg(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Exon.Indexer (.NET 10 GPU Preprocessor для Navidrome + Exon.Companion)

            Использование:
              dotnet run --project Exon.Indexer -- \
                --music-dir "D:\Music" \
                --server-url "https://music.yourdomain.com" \
                --user "admin" \
                --password "secret" \
                [--companion-url "https://music.yourdomain.com/exon"] \
                [--admin-key "change-me-admin-key"] \
                [--onnx-model "D:\Models\music-embedder.onnx"] \
                [--jobs 6] [--cpu-only] [--force]
            """);
    }
}

