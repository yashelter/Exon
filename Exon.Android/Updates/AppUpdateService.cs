using System.Reflection;
using System.Security.Cryptography;
using Android.Content;
using Android.Content.PM;
using AndroidX.Core.Content;
using Exon.Android.Diagnostics;
using Exon.Core.Updates;

namespace Exon.Android.Updates;

public sealed record AppUpdateState(string Status, string ActionText, bool IsBusy);

/// <summary>
/// Keeps update failures at the UI boundary so background checks cannot interrupt playback.
/// </summary>
public sealed class AppUpdateService
{
    private const string REPOSITORY_METADATA_KEY = "GitHubRepository";
    private const string DEFAULT_REPOSITORY = "yashelter/Exon";
    private const string APK_FILE_NAME = "exon-update.apk";
    private const string APK_MIME_TYPE = "application/vnd.android.package-archive";
    private const int AUTO_CHECK_INTERVAL_HOURS = 6;

    private readonly Context _context;
    private readonly GitHubReleaseUpdater _updater;
    private readonly string _repository;
    private readonly string _currentVersion;
    private AvailableRelease? _available;
    private int _busy;
    private DateTimeOffset _lastCheck;

    public event Action? StateChanged;

    public string CurrentVersion => _currentVersion;
    public bool UpdateAvailable => _available is not null;
    public AppUpdateState State { get; private set; }

    public AppUpdateService(Context context, GitHubReleaseUpdater updater)
    {
        _context = context;
        _updater = updater;
        _repository = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == REPOSITORY_METADATA_KEY)?.Value ?? DEFAULT_REPOSITORY;
        using PackageInfo? installed = ReadInstalledPackage(context, PackageInfoFlags.MetaData);
        _currentVersion = installed?.VersionName ?? "1.0.0";
        State = new AppUpdateState($"Установлена версия {_currentVersion}", "Проверить обновления", false);
    }

    public async Task CheckAsync(bool automatic, CancellationToken cancellationToken)
    {
        if (automatic && DateTimeOffset.UtcNow - _lastCheck < TimeSpan.FromHours(AUTO_CHECK_INTERVAL_HOURS)
            || Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            return;
        }

        _lastCheck = DateTimeOffset.UtcNow;
        SetState("Проверка GitHub Releases…", busy: true);
        try
        {
            _available = await _updater.CheckAsync(_repository, _currentVersion, cancellationToken);
            SetState(_available is null
                ? $"Установлена последняя версия ({_currentVersion})"
                : $"Доступна {_available.Tag} · {_available.Asset.Size / (1024d * 1024d):0.0} МБ", busy: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            SetState("Проверка обновлений отменена", busy: false);
        }
        catch (Exception ex)
        {
            ExonLog.Error("AppUpdate", "Could not check GitHub Releases.", ex);
            SetState("Не удалось проверить обновления. Повторите попытку.", busy: false);
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    public async Task HandleActionAsync(CancellationToken cancellationToken)
    {
        if (_available is null)
        {
            await CheckAsync(automatic: false, cancellationToken);
            return;
        }

        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            return;
        }

        try
        {
            if (_context.PackageManager!.CanRequestPackageInstalls() == false)
            {
                SetState("Разрешите установку из Exon и нажмите «Установить» ещё раз", busy: false);
                using Intent permission = new(global::Android.Provider.Settings.ActionManageUnknownAppSources,
                    global::Android.Net.Uri.Parse($"package:{_context.PackageName}"));
                permission.AddFlags(ActivityFlags.NewTask);
                _context.StartActivity(permission);
                return;
            }

            AvailableRelease release = _available;
            SetState($"Загрузка {release.Tag}…", busy: true);
            string path = Path.Combine(_context.CacheDir!.AbsolutePath, "updates", APK_FILE_NAME);
            IProgress<int> progress = new Progress<int>(percent =>
            {
                if (Volatile.Read(ref _busy) != 0)
                {
                    SetState($"Загрузка {release.Tag} · {percent}%", busy: true);
                }
            });
            await _updater.DownloadAsync(release.Asset, path, progress, cancellationToken);
            ValidatePackage(path, release.Version);
            cancellationToken.ThrowIfCancellationRequested();

            global::Android.Net.Uri uri = FileProvider.GetUriForFile(_context,
                $"{_context.PackageName}.updates", new Java.IO.File(path))
                ?? throw new InvalidOperationException("Android FileProvider не вернул URI для APK.");
            using Intent install = new(Intent.ActionView);
            install.SetDataAndType(uri, APK_MIME_TYPE);
            install.ClipData = ClipData.NewRawUri("APK", uri);
            install.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
            _context.StartActivity(install);
            SetState("Подтвердите обновление в установщике Android", busy: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            SetState("Загрузка обновления отменена", busy: false);
        }
        catch (InvalidDataException ex)
        {
            ExonLog.Error("AppUpdate", "Release APK validation failed.", ex);
            SetState(ex.Message, busy: false);
        }
        catch (Exception ex)
        {
            ExonLog.Error("AppUpdate", "Could not install application update.", ex);
            SetState("Не удалось установить обновление. Подробности в логах.", busy: false);
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    private void ValidatePackage(string path, Version releaseVersion)
    {
        PackageManager manager = _context.PackageManager!;
        PackageInfoFlags flags = OperatingSystem.IsAndroidVersionAtLeast(28)
            ? PackageInfoFlags.SigningCertificates
            : PackageInfoFlags.Signatures;
        using PackageInfo candidate = (OperatingSystem.IsAndroidVersionAtLeast(33)
            ? manager.GetPackageArchiveInfo(path, PackageManager.PackageInfoFlags.Of((long)flags)!)
            : manager.GetPackageArchiveInfo(path, flags))
            ?? throw new InvalidDataException("Скачанный APK повреждён.");
        using PackageInfo installed = ReadInstalledPackage(_context, flags)!;
        if (candidate.PackageName != _context.PackageName
            || !GitHubReleaseUpdater.TryParseVersion(candidate.VersionName, out Version version)
            || version != releaseVersion || GetVersionCode(candidate) <= GetVersionCode(installed))
        {
            throw new InvalidDataException("APK не соответствует выбранному обновлению Exon.");
        }

        IList<Signature>? expected = OperatingSystem.IsAndroidVersionAtLeast(28)
            ? installed.SigningInfo?.GetApkContentsSigners() : installed.Signatures;
        IList<Signature>? actual = OperatingSystem.IsAndroidVersionAtLeast(28)
            ? candidate.SigningInfo?.GetApkContentsSigners() : candidate.Signatures;
        if (expected is null || actual is null || expected.Count == 0 || expected.Count != actual.Count
            || !expected.All(signature => actual.Any(other =>
                CryptographicOperations.FixedTimeEquals(signature.ToByteArray()!, other.ToByteArray()!))))
        {
            throw new InvalidDataException("Подпись APK отличается. Для перехода с debug-сборки установите релиз Exon заново.");
        }
    }

    private static PackageInfo? ReadInstalledPackage(Context context, PackageInfoFlags flags) =>
        OperatingSystem.IsAndroidVersionAtLeast(33)
            ? context.PackageManager!.GetPackageInfo(context.PackageName!, PackageManager.PackageInfoFlags.Of((long)flags)!)
            : context.PackageManager!.GetPackageInfo(context.PackageName!, flags);

    private static long GetVersionCode(PackageInfo package) =>
        OperatingSystem.IsAndroidVersionAtLeast(28) ? package.LongVersionCode : package.VersionCode;

    private void SetState(string status, bool busy)
    {
        State = new AppUpdateState(status,
            _available is null ? "Проверить обновления" : $"Установить {_available.Tag}", busy);
        StateChanged?.Invoke();
    }
}
