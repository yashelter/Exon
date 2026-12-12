using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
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
    private const int MAX_BODY_BYTES = 256 * 1024;
    private const int MAX_ADMIN_BODY_BYTES = 64 * 1024 * 1024;
    private const int MAX_CACHED_TOKENS = 1024;
    private const int REQUESTS_PER_MINUTE = 60;
    private const string ADMIN_PROFILES = "/api/v1/admin/profiles";
    private const string SYNC_POLICY = "sync";
    private const string NAV_CLIENT = "Navidrome";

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
            long limit = context.Request.Path == ADMIN_PROFILES ? MAX_ADMIN_BODY_BYTES : MAX_BODY_BYTES;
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
                        try
                        {
                            using HttpClient client = httpFactory.CreateClient(NAV_CLIENT);
                            string scanUrl = $"{navUrl}/rest/startScan.view?u={Uri.EscapeDataString(subUser)}&t={Uri.EscapeDataString(subToken)}&s={Uri.EscapeDataString(subSalt)}&v=1.16.1&c=ExonCompanion&f=json";
                            using HttpResponseMessage response = await client.GetAsync(scanUrl, ctx.RequestAborted);
                            triggeredScan = response.IsSuccessStatusCode;
                        }
                        catch { }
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

        return app;
    }

    private static void ConfigureNavidromeClient(HttpClient client)
    {
        client.Timeout = TimeSpan.FromSeconds(5);
    }
}
