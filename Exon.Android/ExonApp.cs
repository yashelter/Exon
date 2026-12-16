using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Runtime;
using Android.Util;
using Exon.Android.Audio;
using Exon.Android.Diagnostics;
using Exon.Android.Playback;
using Exon.Android.Sections.Navidrome;
using Exon.Android.Sections.YouTube;
using Exon.Android.UI;
using Exon.Android.Updates;
using Exon.Core.Companion;
using Exon.Core.SmartQueue;
using Exon.Core.Storage;
using Exon.Core.Updates;
using Exon.Core.Subsonic;

namespace Exon.Android;

[Application(Label = "Exon")]
public sealed class ExonApp : Application
{
    private static readonly object InitLock = new();
    private static ExonServiceContainer? _services;
    private static bool _crashHandlersInstalled;

    public static ExonServiceContainer Services
    {
        get
        {
            if (_services is not null)
                return _services;

            lock (InitLock)
            {
                _services ??= new ExonServiceContainer(Context);
                return _services;
            }
        }
    }

    public ExonApp(IntPtr javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    public override void OnCreate()
    {
        base.OnCreate();
        InstallGlobalCrashGuards();

        lock (InitLock)
        {
            _services ??= new ExonServiceContainer(ApplicationContext!);
        }
    }

    public override void OnTrimMemory(TrimMemory level)
    {
        base.OnTrimMemory(level);
        _services?.CoverArt.TrimMemory();
    }

    public override void OnTerminate()
    {
        _services?.Playback.Dispose();
        base.OnTerminate();
    }

    private static void InstallGlobalCrashGuards()
    {
        if (_crashHandlersInstalled)
            return;
        _crashHandlersInstalled = true;

        AndroidEnvironment.UnhandledExceptionRaiser += (_, e) =>
        {
            ExonLog.Error("CrashGuard", $"Unhandled UI/JNI exception: {e.Exception?.Message}", e.Exception);
            ExonLog.Flush();
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            ExonLog.Warn("CrashGuard", $"Unobserved background task exception: {e.Exception?.Message}", e.Exception);
            e.SetObserved();
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            ExonLog.Error("CrashGuard", $"Unhandled domain exception: {e.ExceptionObject}", e.ExceptionObject as Exception);
            ExonLog.Flush();
        };
    }
}

public sealed class ExonServiceContainer
{
    public Context AppContext { get; }
    public ExonClientDatabase Database { get; }
    public HttpClient HttpClient { get; }
    public OpenSubsonicClient Subsonic { get; }
    public CompanionApiClient Companion { get; }
    public SmartQueueSelector SmartQueue { get; }
    public LocalWaveformExtractor WaveformExtractor { get; }
    public CoverArtLoader CoverArt { get; }
    public NavidromeSyncService Navidrome { get; }
    public YouTubeDownloadService YouTube { get; }
    public YouTubeDownloadScheduler YouTubeDownloads { get; }
    public AppUpdateService AppUpdates { get; }
    public ExonPlaybackController Playback { get; }

    public ExonServiceContainer(Context appContext)
    {
        AppContext = appContext;

        string filesDir = appContext.FilesDir?.AbsolutePath
            ?? Environment.GetFolderPath(Environment.SpecialFolder.Personal);
        string cacheDir = appContext.CacheDir?.AbsolutePath ?? Path.Combine(filesDir, "cache");
        Directory.CreateDirectory(filesDir);
        Directory.CreateDirectory(cacheDir);
        Sections.Navidrome.AudioUploadHelper.SweepStaleUploads(cacheDir);
        ExonLog.Initialize(filesDir);

        string dbPath = Path.Combine(filesDir, "exon_client.db");
        Database = new ExonClientDatabase(dbPath);

        var socketsHandler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.Brotli | DecompressionMethods.GZip,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 8,
            PlaintextStreamFilter = (connection, token) =>
            {
                Uri? uri = connection.InitialRequestMessage.RequestUri;
                if (uri?.Scheme == Uri.UriSchemeHttp && global::Android.Security.NetworkSecurityPolicy.Instance?.InvokeIsCleartextTrafficPermitted(uri.Host) != true)
                {
                    throw new HttpRequestException("Для подключения к этому серверу требуется HTTPS.");
                }
                return ValueTask.FromResult(connection.PlaintextStream);
            }
        };
        HttpClient = new HttpClient(socketsHandler)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        AppUpdates = new AppUpdateService(appContext, new GitHubReleaseUpdater(HttpClient));

        Subsonic = new OpenSubsonicClient(HttpClient);
        Companion = new CompanionApiClient(HttpClient);
        SmartQueue = new SmartQueueSelector();
        WaveformExtractor = new LocalWaveformExtractor(Database);
        CoverArt = new CoverArtLoader(HttpClient, Subsonic, cacheDir);

        bool IsWifiConnected()
        {
            global::Android.Net.ConnectivityManager? manager = appContext.GetSystemService(Context.ConnectivityService) as global::Android.Net.ConnectivityManager;
            return manager?.GetNetworkCapabilities(manager.ActiveNetwork)?.HasTransport(global::Android.Net.TransportType.Wifi) == true;
        }

        Navidrome = new NavidromeSyncService(Database, Subsonic, Companion, HttpClient, filesDir, IsWifiConnected);
        Navidrome.LoadSavedCredentials();

        Playback = new ExonPlaybackController(
            appContext,
            Database,
            Subsonic,
            Navidrome,
            WaveformExtractor,
            CoverArt,
            SmartQueue);
        Navidrome.TrackLocalPathChanged += Playback.RefreshTrackInActiveQueue;
        Navidrome.TrackDeleted += Playback.RemoveTrackByIdFromQueue;
        YouTubeWebViewCookies.CleanupStaleFiles(cacheDir);
        YouTube = new YouTubeDownloadService(Database, WaveformExtractor, HttpClient, new YtDlpDownloadEngine(appContext, HttpClient), filesDir, () => Playback.CurrentTrack?.Id);
        YouTube.TrackLocalPathChanged += Playback.RefreshTrackInActiveQueue;
        YouTube.TrackDeleted += Playback.RemoveTrackByIdFromQueue;
        YouTubeDownloads = new YouTubeDownloadScheduler(appContext, Database, YouTube);
        _ = Task.Run(YouTube.CleanUpInterruptedDownloads);
    }
}
