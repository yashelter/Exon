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
    private static readonly HashSet<string> SupportedAudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".flac", ".mp3", ".opus", ".ogg", ".m4a", ".aac", ".wav", ".wv", ".alac", ".ape"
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
        var serverTracks = await subsonic.FetchFullLibraryAsync(cts.Token);
        var existingIds = new HashSet<string>(StringComparer.Ordinal);

        if (!forceReindex && health is { LatestVersion: > 0 })
        {
            var (_, existingItems) = await companion.FetchProfilesDeltaAsync(0, cts.Token);
            foreach (var item in existingItems)
                existingIds.Add(item.SubsonicId);
        }

        // Index server tracks by (Title|Artist|Duration) and Size for instant matching with local PC files
        var byMetaKey = new Dictionary<string, TrackDescriptor>(StringComparer.OrdinalIgnoreCase);
        var byFileNameKey = new Dictionary<string, List<TrackDescriptor>>(StringComparer.OrdinalIgnoreCase);

        foreach (var tr in serverTracks)
        {
            string metaKey = $"{tr.Artist.Trim()}|{tr.Title.Trim()}|{(int)Math.Round(tr.Duration.TotalSeconds)}";
            byMetaKey.TryAdd(metaKey, tr);

            string titleNorm = NormalizeToken(tr.Title);
            if (!byFileNameKey.TryGetValue(titleNorm, out var bucket))
            {
                bucket = new List<TrackDescriptor>();
                byFileNameKey[titleNorm] = bucket;
            }
            bucket.Add(tr);
        }

        var localFiles = Directory.EnumerateFiles(musicRoot, "*.*", SearchOption.AllDirectories)
            .Where(f => SupportedAudioExtensions.Contains(Path.GetExtension(f)))
            .ToList();

        Console.WriteLine($"      На сервере Navidrome: {serverTracks.Count} треков. Локальных аудиофайлов на ПК: {localFiles.Count}.");

        using var embedder = new OnnxGpuEmbedder(onnxModel, preferGpu: !cpuOnly);
        var analyzer = new FfmpegAudioAnalyzer(ffmpegPath);
        Console.WriteLine($"[3/4] Движок признаков: {embedder.ActiveBackendDescription} (потоков декодирования: {parallelism})");

        var workItems = new List<(string LocalPath, string RelativePath, TrackDescriptor ServerTrack)>();
        foreach (var filePath in localFiles)
        {
            string rel = Path.GetRelativePath(musicRoot, filePath).Replace('\\', '/');
            var matched = MatchLocalFileToServerTrack(filePath, serverTracks, byFileNameKey);
            if (matched is null)
                continue;

            if (!forceReindex && existingIds.Contains(matched.ExternalId))
                continue;

            workItems.Add((filePath, rel, matched));
        }

        if (workItems.Count == 0)
        {
            Console.WriteLine("Все сопоставленные треки уже проиндексированы! Нечего докачивать.");
            return 0;
        }

        Console.WriteLine($"[4/4] К расчёту новых треков: {workItems.Count}...");
        var sw = Stopwatch.StartNew();
        var readyQueue = new ConcurrentQueue<(string SubsonicId, string Fingerprint, TrackAudioProfile Profile)>();
        var gpuLock = new object();
        int processed = 0;
        int uploaded = 0;

        await Parallel.ForEachAsync(
            workItems,
            new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cts.Token },
            async (item, token) =>
            {
                var metrics = await analyzer.AnalyzeFileAsync(item.LocalPath, token);
                Half[] embedding;
                lock (gpuLock)
                {
                    embedding = embedder.ComputeEmbedding(metrics.Mono16kSamples);
                }

                var profile = new TrackAudioProfile(
                    metrics.WaveformPeaks,
                    embedding,
                    metrics.Bpm,
                    metrics.Energy,
                    metrics.ReplayGainDb,
                    metrics.ReplayGainPeak);

                string fp = OpenSubsonicClient.BuildMatchFingerprint(
                    item.RelativePath,
                    item.ServerTrack.Title,
                    item.ServerTrack.Artist,
                    (int)item.ServerTrack.Duration.TotalSeconds,
                    item.ServerTrack.FileSizeBytes);

                readyQueue.Enqueue((item.ServerTrack.ExternalId, fp, profile));
                int done = Interlocked.Increment(ref processed);

                if (done % 25 == 0 || done == workItems.Count)
                {
                    double rate = done / Math.Max(0.1, sw.Elapsed.TotalSeconds);
                    Console.WriteLine($"      Обработано {done}/{workItems.Count} ({rate:0.0} треков/сек)");
                }
            });

        // Push in batches of 200 profiles
        var batch = new List<(string, string, TrackAudioProfile)>(200);
        while (readyQueue.TryDequeue(out var entry))
        {
            batch.Add(entry);
            if (batch.Count >= 200)
            {
                var resp = await companion.UploadProfilesBatchAsync(batch, cts.Token);
                uploaded += resp.UpsertedCount;
                batch.Clear();
            }
        }

        if (batch.Count > 0)
        {
            var resp = await companion.UploadProfilesBatchAsync(batch, cts.Token);
            uploaded += resp.UpsertedCount;
        }

        Console.WriteLine($"Готово за {sw.Elapsed.TotalSeconds:0.1} сек! Загружено профилей в Companion API: {uploaded}.");
        return 0;
    }

    private static TrackDescriptor? MatchLocalFileToServerTrack(
        string localPath,
        IReadOnlyList<TrackDescriptor> serverTracks,
        IReadOnlyDictionary<string, List<TrackDescriptor>> byTitleToken)
    {
        var fi = new FileInfo(localPath);
        long size = fi.Length;

        // 1. Exact file size + filename stem match (99.9% instant hit when local files are identical to Navidrome)
        string stemNorm = NormalizeToken(Path.GetFileNameWithoutExtension(localPath));
        foreach (var tr in serverTracks)
        {
            if (tr.FileSizeBytes > 0 && tr.FileSizeBytes == size)
            {
                string titleNorm = NormalizeToken(tr.Title);
                if (titleNorm.Length > 0 && stemNorm.Contains(titleNorm, StringComparison.OrdinalIgnoreCase))
                    return tr;
            }
        }

        if (size > 0)
        {
            TrackDescriptor? uniqueSizeMatch = null;
            int sizeMatches = 0;
            foreach (var tr in serverTracks)
            {
                if (tr.FileSizeBytes == size)
                {
                    uniqueSizeMatch = tr;
                    sizeMatches++;
                    if (sizeMatches > 1)
                        break;
                }
            }

            if (sizeMatches == 1 && uniqueSizeMatch is not null)
            {
                string artistNorm = NormalizeToken(uniqueSizeMatch.Artist);
                if (uniqueSizeMatch.Title.Length < 3 ||
                    (artistNorm.Length > 0 && stemNorm.Contains(artistNorm, StringComparison.OrdinalIgnoreCase)))
                {
                    return uniqueSizeMatch;
                }
            }
        }

        // 2. Title token match inside filename stem (guard against short ambiguous substrings)
        foreach (var kvp in byTitleToken)
        {
            bool keyMatches = kvp.Key.Length >= 4
                ? stemNorm.Contains(kvp.Key, StringComparison.OrdinalIgnoreCase)
                : string.Equals(stemNorm, kvp.Key, StringComparison.OrdinalIgnoreCase);

            if (!keyMatches)
                continue;

            foreach (var candidate in kvp.Value)
            {
                string artistNorm = NormalizeToken(candidate.Artist);
                if (artistNorm.Length > 0 && stemNorm.Contains(artistNorm, StringComparison.OrdinalIgnoreCase))
                    return candidate;
            }

            if (kvp.Value.Count == 1 && kvp.Key.Length >= 6)
                return kvp.Value[0];
        }

        return null;
    }

    private static string NormalizeToken(string value)
    {
        Span<char> buf = stackalloc char[Math.Min(value.Length, 256)];
        int idx = 0;
        for (int i = 0; i < value.Length && idx < buf.Length; i++)
        {
            char c = value[i];
            if (char.IsLetterOrDigit(c))
                buf[idx++] = char.ToLowerInvariant(c);
        }
        return new string(buf[..idx]);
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

