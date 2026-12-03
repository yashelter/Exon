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
using Exon.Android.Sections.Local;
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

    private static void InstallGlobalCrashGuards()
    {
        if (_crashHandlersInstalled)
            return;
        _crashHandlersInstalled = true;

        AndroidEnvironment.UnhandledExceptionRaiser += (_, e) =>
        {
            ExonLog.Error("CrashGuard", $"Unhandled UI/JNI exception: {e.Exception?.Message}", e.Exception);
            e.Handled = true;
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            ExonLog.Warn("CrashGuard", $"Unobserved background task exception: {e.Exception?.Message}", e.Exception);
            e.SetObserved();
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            ExonLog.Error("CrashGuard", $"Unhandled domain exception: {e.ExceptionObject}", e.ExceptionObject as Exception);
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
    public LocalFolderService LocalFolders { get; }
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
        ExonLog.Initialize(filesDir);

        string dbPath = Path.Combine(filesDir, "exon_client.db");
        Database = new ExonClientDatabase(dbPath);

        var socketsHandler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.Brotli | DecompressionMethods.GZip,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 8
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

        Navidrome = new NavidromeSyncService(Database, Subsonic, Companion, HttpClient, filesDir);
        Navidrome.LoadSavedCredentials();

        LocalFolders = new LocalFolderService(appContext, Database);
        YouTube = new YouTubeDownloadService(Database, WaveformExtractor, HttpClient, new YtDlpDownloadEngine(appContext, HttpClient), filesDir);
        YouTubeDownloads = new YouTubeDownloadScheduler(appContext, Database, YouTube);
        _ = Task.Run(YouTube.CleanUpInterruptedDownloads);
        Playback = new ExonPlaybackController(
            appContext,
            Database,
            Subsonic,
            Navidrome,
            WaveformExtractor,
            CoverArt,
            SmartQueue);
    }
}
