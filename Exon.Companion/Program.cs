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

        return app;
    }
}
