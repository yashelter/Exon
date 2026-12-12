using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using Android.Webkit;
using Exon.Android.Diagnostics;
using Exon.Core.YouTube;

namespace Exon.Android.Sections.YouTube;

internal sealed record YouTubeCookieSnapshot(
    IReadOnlyDictionary<string, string> RawCookies,
    IReadOnlyList<Cookie> NetCookies,
    bool HasAuthCookies);

internal sealed record ExportedCookieFile(
    string? Path,
    int CookieCount,
    bool HasAuthCookies) : IDisposable
{
    public void Dispose()
    {
        if (string.IsNullOrEmpty(Path))
        {
            return;
        }

        try
        {
            File.Delete(Path);
        }
        catch (IOException ex)
        {
            ExonLog.Warn("YouTube", "Could not delete temporary yt-dlp cookies file.", ex);
        }
    }
}

internal static class YouTubeWebViewCookies
{
    private static readonly string[] YouTubeCookieUrls =
    [
        "https://m.youtube.com",
        "https://www.youtube.com",
        "https://youtube.com"
    ];

    public static YouTubeCookieSnapshot Capture()
    {
        List<(string Host, string? Header)> headers = new(YouTubeCookieUrls.Length);
        try
        {
            CookieManager? manager = CookieManager.Instance;
            if (manager is not null)
            {
                foreach (string url in YouTubeCookieUrls)
                {
                    headers.Add((new Uri(url).Host, manager.GetCookie(url)));
                }
            }
        }
        catch (Exception ex)
        {
            ExonLog.Warn("YouTube", "Could not read WebView cookies.", ex);
        }

        Dictionary<string, string> parsed = YouTubeCookieFormatter.ParseCookieHeaders(headers.Select(entry => entry.Header));
        bool hasAuth = YouTubeCookieFormatter.HasAuthenticationCookies(parsed);
        IReadOnlyList<Cookie> netCookies = YouTubeCookieFormatter.ToNetCookies(headers);
        return new YouTubeCookieSnapshot(parsed, netCookies, hasAuth);
    }

    public static bool HasAuthenticatedSession() => Capture().HasAuthCookies;

    public static ExportedCookieFile ExportNetscapeFile(string cacheDir)
    {
        YouTubeCookieSnapshot snapshot = Capture();
        if (snapshot.RawCookies.Count == 0)
        {
            return new ExportedCookieFile(null, 0, false);
        }

        Directory.CreateDirectory(cacheDir);
        string path = System.IO.Path.Combine(cacheDir, $"yt-cookies-{Guid.NewGuid():N}.txt");
        string content = YouTubeCookieFormatter.FormatNetscapeFile(snapshot.NetCookies);
        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return new ExportedCookieFile(path, snapshot.RawCookies.Count, snapshot.HasAuthCookies);
    }

    public static void CleanupStaleFiles(string cacheDir)
    {
        if (string.IsNullOrWhiteSpace(cacheDir) || !Directory.Exists(cacheDir))
        {
            return;
        }

        try
        {
            foreach (string file in Directory.EnumerateFiles(cacheDir, "yt-cookies-*.txt"))
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ExonLog.Warn("YouTube", $"Could not delete stale cookies file {System.IO.Path.GetFileName(file)}.", ex);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ExonLog.Warn("YouTube", "Could not sweep stale yt-dlp cookies files.", ex);
        }
    }
}
