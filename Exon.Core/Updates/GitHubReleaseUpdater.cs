using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Exon.Core.Updates;

public sealed record ReleaseAsset(string Name, string DownloadUrl, long Size);

public sealed record AvailableRelease(string Tag, Version Version, string ReleaseUrl, string Notes, ReleaseAsset Asset);

public sealed class GitHubReleaseUpdater(HttpClient http)
{
    private const int CHECK_TIMEOUT_SECONDS = 15;
    private const int DOWNLOAD_TIMEOUT_MINUTES = 10;
    private const int BUFFER_SIZE = 128 * 1024;
    private const string PRODUCT_NAME = "Exon";
    private const string GITHUB_API_ACCEPT = "application/vnd.github+json";
    private const string BINARY_ACCEPT = "application/octet-stream";

    public async Task<AvailableRelease?> CheckAsync(
        string repository, string currentVersion, CancellationToken cancellationToken)
    {
        ValidateRepository(repository);
        if (!TryParseVersion(currentVersion, out Version current))
        {
            throw new ArgumentException("Invalid installed application version.", nameof(currentVersion));
        }

        try
        {
            return await CheckApiAsync(repository, current, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return await CheckWebAsync(repository, current, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return await CheckWebAsync(repository, current, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<AvailableRelease?> CheckApiAsync(
        string repository, Version current, CancellationToken cancellationToken)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(CHECK_TIMEOUT_SECONDS));
        using HttpRequestMessage request = CreateRequest(
            $"https://api.github.com/repos/{repository}/releases?per_page=10", GITHUB_API_ACCEPT);
        using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using Stream content = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        List<ReleaseDto>? releases = await JsonSerializer.DeserializeAsync(content, ReleaseJsonContext.Default.ListReleaseDto,
            deadline.Token).ConfigureAwait(false);

        AvailableRelease? best = null;
        foreach (ReleaseDto release in releases ?? [])
        {
            if (release.Draft || release.Prerelease || !TryParseVersion(release.Tag, out Version version)
                || version <= current || best is not null && version <= best.Version)
            {
                continue;
            }

            string expectedName = $"Exon-{release.Tag}-android.apk";
            AssetDto? asset = release.Assets?.FirstOrDefault(candidate =>
                candidate.Name == expectedName && candidate.Size > 0 && IsGitHubApiUrl(candidate.Url));
            if (asset is not null)
            {
                best = new AvailableRelease(release.Tag!, version,
                    $"https://github.com/{repository}/releases/tag/{Uri.EscapeDataString(release.Tag!)}",
                    release.Body ?? string.Empty, new ReleaseAsset(expectedName, asset.Url!, asset.Size));
            }
        }
        return best;
    }

    private async Task<AvailableRelease?> CheckWebAsync(
        string repository, Version current, CancellationToken cancellationToken)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(CHECK_TIMEOUT_SECONDS));
        using HttpRequestMessage request = CreateRequest($"https://github.com/{repository}/releases/latest", "text/html");
        using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        response.EnsureSuccessStatusCode();

        string prefix = $"/{repository}/releases/tag/";
        string? path = response.RequestMessage?.RequestUri?.AbsolutePath;
        if (path is null || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string tag = Uri.UnescapeDataString(path[prefix.Length..]);
        if (!TryParseVersion(tag, out Version version) || version <= current)
        {
            return null;
        }

        string assetName = $"Exon-{tag}-android.apk";
        string downloadUrl = $"https://github.com/{repository}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(assetName)}";
        using HttpRequestMessage head = new(HttpMethod.Head, downloadUrl);
        head.Headers.UserAgent.Add(new ProductInfoHeaderValue(PRODUCT_NAME, "1.0"));
        using HttpResponseMessage asset = await http.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
            .ConfigureAwait(false);
        if (asset.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        asset.EnsureSuccessStatusCode();
        long size = asset.Content.Headers.ContentLength ?? 0;
        return size > 0 ? new AvailableRelease(tag, version,
            $"https://github.com/{repository}/releases/tag/{Uri.EscapeDataString(tag)}",
            string.Empty, new ReleaseAsset(assetName, downloadUrl, size)) : null;
    }

    public async Task DownloadAsync(
        ReleaseAsset asset, string destination, IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        if (!IsDownloadUrl(asset.DownloadUrl) || asset.Size <= 0)
        {
            throw new ArgumentException("Invalid release asset.", nameof(asset));
        }

        string partial = destination + ".download";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(DOWNLOAD_TIMEOUT_MINUTES));
        try
        {
            using HttpRequestMessage request = CreateRequest(asset.DownloadUrl, BINARY_ACCEPT);
            using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using (Stream source = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false))
            await using (FileStream target = new(partial, FileMode.Create, FileAccess.Write, FileShare.None,
                BUFFER_SIZE, useAsync: true))
            {
                byte[] buffer = new byte[BUFFER_SIZE];
                long total = 0;
                int previousPercent = -1;
                int read;
                while ((read = await source.ReadAsync(buffer, deadline.Token).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), deadline.Token).ConfigureAwait(false);
                    total += read;
                    if (total > asset.Size)
                    {
                        throw new IOException("Downloaded APK exceeds the expected release asset size.");
                    }

                    int percent = (int)(total * 100d / asset.Size);
                    if (percent != previousPercent)
                    {
                        progress?.Report(percent);
                        previousPercent = percent;
                    }
                }

                if (total != asset.Size)
                {
                    throw new IOException("Downloaded APK size differs from the release asset size.");
                }
            }
            File.Move(partial, destination, overwrite: true);
        }
        finally
        {
            File.Delete(partial);
        }
    }

    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string clean = text.Trim().TrimStart('v', 'V').Split('+', '-')[0];
        if (!Version.TryParse(clean, out Version? parsed) || parsed.Build < 0)
        {
            return false;
        }

        version = new Version(parsed.Major, parsed.Minor, parsed.Build);
        return true;
    }

    private static void ValidateRepository(string repository)
    {
        if (!Regex.IsMatch(repository, @"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$"))
        {
            throw new ArgumentException("Invalid GitHub repository.", nameof(repository));
        }
    }

    private static bool IsGitHubApiUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsDownloadUrl(string url) =>
        IsGitHubApiUrl(url) || Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase);

    private static HttpRequestMessage CreateRequest(string url, string accept)
    {
        HttpRequestMessage request = new(HttpMethod.Get, url);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue(PRODUCT_NAME, "1.0"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        return request;
    }
}

internal sealed record ReleaseDto(
    [property: JsonPropertyName("tag_name")] string? Tag,
    [property: JsonPropertyName("body")] string? Body,
    [property: JsonPropertyName("draft")] bool Draft,
    [property: JsonPropertyName("prerelease")] bool Prerelease,
    [property: JsonPropertyName("assets")] List<AssetDto>? Assets);

internal sealed record AssetDto(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("url")] string? Url,
    [property: JsonPropertyName("size")] long Size);

[JsonSerializable(typeof(List<ReleaseDto>))]
internal sealed partial class ReleaseJsonContext : JsonSerializerContext;
