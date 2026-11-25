using System;
using System.IO;
using System.Net;
using System.Net.Http;
using Android.App;
using Android.Content;
using Android.Runtime;
using Exon.Android.Audio;
using Exon.Android.Playback;
using Exon.Android.Sections.Local;
using Exon.Android.Sections.Navidrome;
using Exon.Android.Sections.YouTube;
using Exon.Core.Companion;
using Exon.Core.SmartQueue;
using Exon.Core.Storage;
using Exon.Core.Subsonic;

namespace Exon.Android;

[Application(Label = "Exon")]
public sealed class ExonApp : Application
{
    private static ExonServiceContainer? _services;

    public static ExonServiceContainer Services
        => _services ?? throw new InvalidOperationException("ExonApp services have not been initialized yet.");

    public ExonApp(IntPtr javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    public override void OnCreate()
    {
        base.OnCreate();
        _services ??= new ExonServiceContainer(ApplicationContext!);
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
    public NavidromeSyncService Navidrome { get; }
    public LocalFolderService LocalFolders { get; }
    public YouTubeDownloadService YouTube { get; }
    public ExonPlaybackController Playback { get; }

    public ExonServiceContainer(Context appContext)
    {
        AppContext = appContext;

        string filesDir = appContext.FilesDir?.AbsolutePath
            ?? Environment.GetFolderPath(Environment.SpecialFolder.Personal);
        Directory.CreateDirectory(filesDir);

        string dbPath = Path.Combine(filesDir, "exon_client.db");
        Database = new ExonClientDatabase(dbPath);

        // Single pooled SocketsHttpHandler with connection keep-alive & Brotli to minimize TLS/radio battery wakeups
        var socketsHandler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.Brotli | DecompressionMethods.GZip,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 6
        };
        HttpClient = new HttpClient(socketsHandler)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };

        Subsonic = new OpenSubsonicClient(HttpClient);
        Companion = new CompanionApiClient(HttpClient);
        SmartQueue = new SmartQueueSelector();
        WaveformExtractor = new LocalWaveformExtractor(Database);

        Navidrome = new NavidromeSyncService(Database, Subsonic, Companion, HttpClient, filesDir);
        Navidrome.LoadSavedCredentials();

        LocalFolders = new LocalFolderService(appContext, Database);
        YouTube = new YouTubeDownloadService(Database, WaveformExtractor, HttpClient, filesDir);
        Playback = new ExonPlaybackController(
            appContext,
            Database,
            Subsonic,
            Navidrome,
            WaveformExtractor,
            SmartQueue);
    }
}
