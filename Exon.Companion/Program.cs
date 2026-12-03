using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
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
        builder.Services.AddHttpClient<NavidromeTokenValidator>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(5);
        });

        var app = builder.Build();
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
        });

        app.MapPut("/api/v1/admin/profiles", async (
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
        });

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
                    var client = httpFactory.CreateClient();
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
                            var client = httpFactory.CreateClient();
                            string scanUrl = $"{navUrl}/rest/startScan.view?u={Uri.EscapeDataString(subUser)}&t={Uri.EscapeDataString(subToken)}&s={Uri.EscapeDataString(subSalt)}&v=1.16.1&c=ExonCompanion&f=json";
                            await client.GetAsync(scanUrl, ctx.RequestAborted);
                            triggeredScan = true;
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
}
