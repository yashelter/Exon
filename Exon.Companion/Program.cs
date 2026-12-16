using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Exon.Companion.Auth;
using Exon.Companion.Data;
using Exon.Core.Companion;
using Exon.Core.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

var app = CompanionAppFactory.Create(args);
app.Run();

public static class CompanionAppFactory
{
    private const long MAX_BODY_BYTES = 256 * 1024;
    private const long MAX_ADMIN_BODY_BYTES = 64 * 1024 * 1024;
    private const long MAX_UPLOAD_BODY_BYTES = 256L * 1024 * 1024;
    private const int MAX_CACHED_TOKENS = 1024;
    private const int REQUESTS_PER_MINUTE = 60;
    private const string ADMIN_PROFILES = "/api/v1/admin/profiles";
    private const string UPLOAD_TRACK = "/api/v1/tracks/upload";
    private const string SYNC_POLICY = "sync";
    private const string NAV_CLIENT = "Navidrome";
    private static readonly object UploadMoveLock = new();
    private static readonly HashSet<string> SupportedUploadExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".flac", ".mp3", ".opus", ".ogg", ".oga", ".m4a", ".m4b", ".aac",
        ".wav", ".wv", ".alac", ".ape", ".wma", ".aif", ".aiff", ".mka", ".webm"
    };

    public static WebApplication Create(string[] args, IDictionary<string, string?>? configOverrides = null)
    {
        var builder = WebApplication.CreateSlimBuilder(args);
        if (configOverrides is not null)
        {
            builder.Configuration.AddInMemoryCollection(configOverrides);
        }

        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, CompanionJsonContext.Default);
        });

        builder.Services.AddResponseCompression(options =>
        {
            options.EnableForHttps = true;
            options.MimeTypes = new[] { "application/json", "application/octet-stream" };
            options.Providers.Add<BrotliCompressionProvider>();
            options.Providers.Add<GzipCompressionProvider>();
        });
        builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);

        string dataDir = builder.Configuration["EXON_DATA_DIR"] ?? Path.Combine(AppContext.BaseDirectory, "data");
        Directory.CreateDirectory(dataDir);
        string dbPath = builder.Configuration["EXON_DB_PATH"] ?? Path.Combine(dataDir, "companion.db");

        builder.Services.AddSingleton(new CompanionRepository(dbPath));
        HashSet<string> allowedUsers = new((builder.Configuration["EXON_DELETE_ALLOWED_USERS"] ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.Ordinal);
        string rawUploadAllowed = builder.Configuration["EXON_UPLOAD_ALLOWED_USERS"] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(rawUploadAllowed))
            rawUploadAllowed = builder.Configuration["EXON_DELETE_ALLOWED_USERS"] ?? string.Empty;
        HashSet<string> uploadAllowedUsers = new(rawUploadAllowed
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.Ordinal);
        builder.Services.AddMemoryCache(options => options.SizeLimit = MAX_CACHED_TOKENS);
        builder.Services.AddHttpClient<NavidromeTokenValidator>(ConfigureNavidromeClient);
        builder.Services.AddHttpClient(NAV_CLIENT, ConfigureNavidromeClient);
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddFixedWindowLimiter(SYNC_POLICY, limiter =>
            {
                limiter.PermitLimit = REQUESTS_PER_MINUTE;
                limiter.Window = TimeSpan.FromMinutes(1);
            });
        });

        WebApplication app = builder.Build();
        app.UseRouting();
        app.UseRateLimiter();
        app.Use(async (context, next) =>
        {
            IHttpMaxRequestBodySizeFeature? body = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            long limit = context.Request.Path == ADMIN_PROFILES
                ? MAX_ADMIN_BODY_BYTES
                : (context.Request.Path == UPLOAD_TRACK ? MAX_UPLOAD_BODY_BYTES : MAX_BODY_BYTES);
            if (context.Request.ContentLength > limit)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }
            if (body is { IsReadOnly: false })
            {
                body.MaxRequestBodySize = limit;
            }
            await next(context);
        });
        app.UseResponseCompression();

        app.MapGet("/api/v1/health", (CompanionRepository repo) =>
        {
            var (count, ver) = repo.GetStats();
            return Results.Ok(new CompanionHealthDto("ok", count, ver));
        });

        app.MapGet("/api/v1/profiles/delta", async (
            long? sinceVersion,
            HttpContext ctx,
            NavidromeTokenValidator auth,
            CompanionRepository repo) =>
        {
            string? user = await auth.AuthenticateSubsonicUserAsync(ctx, ctx.RequestAborted);
            if (user is null)
                return Results.Unauthorized();

            var (latestVer, items) = repo.GetDelta(sinceVersion.GetValueOrDefault(0L));
            ctx.Response.ContentType = "application/octet-stream";
            await using var ms = new MemoryStream(capacity: 32 + (items.Count * 480));
            TrackAudioProfile.WriteDeltaBatch(ms, latestVer, items);
            ms.Position = 0;
            await ms.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
            return Results.Empty;
        }).RequireRateLimiting(SYNC_POLICY);

        app.MapPut(ADMIN_PROFILES, async (
            ProfileBatchUpsertRequest request,
            HttpContext ctx,
            NavidromeTokenValidator auth,
            CompanionRepository repo) =>
        {
            if (!await auth.AuthorizeAdminPushAsync(ctx, ctx.RequestAborted))
                return Results.Unauthorized();

            var result = repo.UpsertProfiles(request.Items);
            return Results.Ok(result);
        });

        app.MapPost("/api/v1/telemetry/batch", async (
            TelemetryBatchRequest request,
            HttpContext ctx,
            NavidromeTokenValidator auth,
            CompanionRepository repo) =>
        {
            string? user = await auth.AuthenticateSubsonicUserAsync(ctx, ctx.RequestAborted);
            if (user is null)
                return Results.Unauthorized();

            repo.RecordTelemetry(user, request.Events);
            return Results.NoContent();
        }).RequireRateLimiting(SYNC_POLICY);

        app.MapGet("/api/v1/telemetry/affinities", async (
            HttpContext ctx,
            NavidromeTokenValidator auth,
            CompanionRepository repo) =>
        {
            string? user = await auth.AuthenticateSubsonicUserAsync(ctx, ctx.RequestAborted);
            if (user is null)
                return Results.Unauthorized();

            return Results.Ok(repo.GetUserAffinities(user));
        });

        app.MapDelete("/api/v1/tracks/{subsonicId}", async (
            string subsonicId,
            HttpContext ctx,
            NavidromeTokenValidator auth,
            CompanionRepository repo,
            IHttpClientFactory httpFactory) =>
        {
            string? user = await auth.AuthenticateSubsonicUserAsync(ctx, ctx.RequestAborted);
            if (user is null)
                return Results.Unauthorized();

            if (!allowedUsers.Contains(user))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            string? storedFingerprint = repo.DeleteProfile(subsonicId);
            string? musicRoot = builder.Configuration["EXON_MUSIC_DIR"];
            string navUrl = (builder.Configuration["NAVIDROME_INTERNAL_URL"] ?? "http://navidrome:4533").TrimEnd('/');

            string? subUser = ctx.Request.Headers["X-Subsonic-User"].ToString();
            string? subToken = ctx.Request.Headers["X-Subsonic-Token"].ToString();
            string? subSalt = ctx.Request.Headers["X-Subsonic-Salt"].ToString();

            bool deletedFile = false;
            bool triggeredScan = false;
            string message;

            if (!string.IsNullOrWhiteSpace(musicRoot) && Directory.Exists(musicRoot))
            {
                string? relPath = null;
                try
                {
                    using HttpClient client = httpFactory.CreateClient(NAV_CLIENT);
                    string getSongUrl = $"{navUrl}/rest/getSong.view?u={Uri.EscapeDataString(subUser)}&t={Uri.EscapeDataString(subToken)}&s={Uri.EscapeDataString(subSalt)}&v=1.16.1&c=ExonCompanion&f=json&id={Uri.EscapeDataString(subsonicId)}";
                    string json = await client.GetStringAsync(getSongUrl, ctx.RequestAborted);
                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("subsonic-response", out var sr) &&
                        sr.TryGetProperty("song", out var song) &&
                        song.TryGetProperty("path", out var pEl))
                    {
                        relPath = pEl.GetString();
                    }
                }
                catch { }

                if (string.IsNullOrWhiteSpace(relPath) &&
                    !string.IsNullOrWhiteSpace(storedFingerprint) &&
                    storedFingerprint.StartsWith("path:", StringComparison.OrdinalIgnoreCase))
                {
                    relPath = storedFingerprint["path:".Length..];
                }

                if (!string.IsNullOrWhiteSpace(relPath))
                {
                    string fullRoot = Path.GetFullPath(musicRoot);
                    string candidate = Path.GetFullPath(Path.Combine(fullRoot, relPath.TrimStart('/', '\\')));
                    if (candidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal) && File.Exists(candidate))
                    {
                        File.Delete(candidate);
                        deletedFile = true;
                        triggeredScan = await TriggerNavidromeScanAsync(
                            httpFactory, navUrl, subUser, subToken, subSalt, ctx.RequestAborted);
                    }
                }

                message = deletedFile
                    ? "Файл удалён на сервере Navidrome и запущено пересканирование."
                    : "Профиль удалён в Companion, но аудиофайл не найден в EXON_MUSIC_DIR.";
            }
            else
            {
                message = "Удалено локально и в Companion. Для физического удаления файлов в Navidrome смонтируй папку музыки в EXON_MUSIC_DIR в docker-compose.yml.";
            }

            return Results.Ok(new TrackDeleteResultDto(deletedFile, triggeredScan, message));
        });

        app.MapPost(UPLOAD_TRACK, async (
            string? filename,
            bool? scan,
            HttpContext ctx,
            NavidromeTokenValidator auth,
            IHttpClientFactory httpFactory) =>
        {
            string? user = await auth.AuthenticateSubsonicUserAsync(ctx, ctx.RequestAborted);
            if (user is null)
                return Results.Unauthorized();

            if (!uploadAllowedUsers.Contains(user))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            string? musicRoot = builder.Configuration["EXON_MUSIC_DIR"];
            if (string.IsNullOrWhiteSpace(musicRoot) || !Directory.Exists(musicRoot))
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            if (!TrySanitizeUploadFileName(filename, out string stem, out string ext, out string validationError))
                return Results.BadRequest(validationError);

            string fullRoot = Path.GetFullPath(musicRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string tempPath = Path.Combine(fullRoot, $".exon-upload-{Guid.NewGuid():N}.tmp");
            long totalBytes = 0;

            try
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(65_536);
                try
                {
                    await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65_536, useAsync: true))
                    {
                        while (true)
                        {
                            int read = await ctx.Request.Body.ReadAsync(buffer.AsMemory(0, 65_536), ctx.RequestAborted);
                            if (read <= 0)
                                break;

                            totalBytes += read;
                            if (totalBytes > MAX_UPLOAD_BODY_BYTES)
                            {
                                await fs.DisposeAsync();
                                TryDeleteFile(tempPath);
                                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                            }

                            await fs.WriteAsync(buffer.AsMemory(0, read), ctx.RequestAborted);
                        }

                        await fs.FlushAsync(ctx.RequestAborted);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                if (totalBytes == 0)
                {
                    TryDeleteFile(tempPath);
                    return Results.BadRequest("Пустой файл.");
                }

                string targetPath;
                lock (UploadMoveLock)
                {
                    targetPath = ResolveUniqueTargetPath(fullRoot, stem, ext);
                    File.Move(tempPath, targetPath, overwrite: false);
                }

                if (!OperatingSystem.IsWindows())
                {
                    try
                    {
                        File.SetUnixFileMode(targetPath,
                            UnixFileMode.UserRead | UnixFileMode.UserWrite |
                            UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                    }
                    catch { }
                }

                bool shouldScan = scan ?? true;
                bool triggeredScan = false;
                if (shouldScan)
                {
                    string navUrl = (builder.Configuration["NAVIDROME_INTERNAL_URL"] ?? "http://navidrome:4533").TrimEnd('/');
                    string subUser = ctx.Request.Headers["X-Subsonic-User"].ToString();
                    string subToken = ctx.Request.Headers["X-Subsonic-Token"].ToString();
                    string subSalt = ctx.Request.Headers["X-Subsonic-Salt"].ToString();
                    triggeredScan = await TriggerNavidromeScanAsync(
                        httpFactory, navUrl, subUser, subToken, subSalt, ctx.RequestAborted);
                }

                string savedName = Path.GetFileName(targetPath);
                string message = triggeredScan
                    ? $"Загружено на сервер ({savedName}) и запущен скан Navidrome."
                    : $"Загружено на сервер ({savedName}).";
                return Results.Ok(new TrackUploadResultDto(savedName, totalBytes, triggeredScan, message));
            }
            finally
            {
                TryDeleteFile(tempPath);
            }
        });

        return app;
    }

    private static async Task<bool> TriggerNavidromeScanAsync(
        IHttpClientFactory httpFactory,
        string navUrl,
        string subUser,
        string subToken,
        string subSalt,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(subUser) || string.IsNullOrWhiteSpace(subToken))
            return false;

        try
        {
            using HttpClient client = httpFactory.CreateClient(NAV_CLIENT);
            string scanUrl = $"{navUrl}/rest/startScan.view?u={Uri.EscapeDataString(subUser)}&t={Uri.EscapeDataString(subToken)}&s={Uri.EscapeDataString(subSalt)}&v=1.16.1&c=ExonCompanion&f=json";
            using HttpResponseMessage response = await client.GetAsync(scanUrl, ct);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private static bool TrySanitizeUploadFileName(string? rawName, out string stem, out string ext, out string error)
    {
        stem = string.Empty;
        ext = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(rawName))
        {
            error = "Некорректное имя файла.";
            return false;
        }

        string leaf = Path.GetFileName(rawName.Replace('\\', '/')).Trim();
        ext = Path.GetExtension(leaf).ToLowerInvariant();
        if (string.IsNullOrEmpty(ext) || !SupportedUploadExtensions.Contains(ext))
        {
            error = "Неподдерживаемый формат аудиофайла.";
            return false;
        }

        string rawStem = Path.GetFileNameWithoutExtension(leaf);
        var sb = new StringBuilder(rawStem.Length);
        bool prevUnderscore = false;
        foreach (char ch in rawStem)
        {
            bool invalid = ch < 0x20 || ch is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*';
            if (invalid)
            {
                if (!prevUnderscore)
                {
                    sb.Append('_');
                    prevUnderscore = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevUnderscore = false;
            }
        }

        stem = sb.ToString().Trim(' ', '.', '_');
        if (stem.Length > 160)
            stem = stem[..160].Trim(' ', '.', '_');

        if (string.IsNullOrWhiteSpace(stem))
        {
            error = "Некорректное имя файла.";
            return false;
        }

        return true;
    }

    private static string ResolveUniqueTargetPath(string fullRoot, string stem, string ext)
    {
        string rootPrefix = fullRoot + Path.DirectorySeparatorChar;
        for (int index = 1; ; index++)
        {
            string fileName = index == 1 ? $"{stem}{ext}" : $"{stem} ({index}){ext}";
            string candidate = Path.GetFullPath(Path.Combine(fullRoot, fileName));
            if (!candidate.StartsWith(rootPrefix, StringComparison.Ordinal))
                throw new InvalidOperationException("Resolved upload path escapes EXON_MUSIC_DIR.");

            if (!File.Exists(candidate))
                return candidate;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    private static void ConfigureNavidromeClient(HttpClient client)
    {
        client.Timeout = TimeSpan.FromSeconds(5);
    }
}
