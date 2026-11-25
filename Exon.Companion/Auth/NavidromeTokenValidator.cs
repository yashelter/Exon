using System;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Exon.Core.Subsonic;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace Exon.Companion.Auth;

/// <summary>
/// Validates incoming Subsonic user/token/salt headers directly against the local Navidrome instance,
/// caching verified credential hashes in memory for 15 minutes to keep RAM and CPU near zero.
/// </summary>
public sealed class NavidromeTokenValidator
{
    private readonly HttpClient _http;
    private readonly string _navidromeBaseUrl;
    private readonly string? _adminApiKey;
    private readonly bool _acceptAllForTesting;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _validCache = new(StringComparer.Ordinal);

    public NavidromeTokenValidator(HttpClient httpClient, IConfiguration config)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _navidromeBaseUrl = (config["NAVIDROME_INTERNAL_URL"] ?? "http://localhost:4533").TrimEnd('/');
        _adminApiKey = config["EXON_ADMIN_KEY"];
        _acceptAllForTesting = string.Equals(
            config["NAVIDROME_AUTH_MODE"],
            "AcceptAllForTesting",
            StringComparison.OrdinalIgnoreCase);
    }

    public async Task<string?> AuthenticateSubsonicUserAsync(HttpContext context, CancellationToken ct)
    {
        string? user = FirstNonEmpty(context.Request.Headers["X-Subsonic-User"], context.Request.Query["u"]);
        string? token = FirstNonEmpty(context.Request.Headers["X-Subsonic-Token"], context.Request.Query["t"]);
        string? salt = FirstNonEmpty(context.Request.Headers["X-Subsonic-Salt"], context.Request.Query["s"]);

        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(salt))
            return null;

        if (_acceptAllForTesting)
            return user;

        string cacheKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{user}:{token}:{salt}")));
        var now = DateTimeOffset.UtcNow;

        if (_validCache.TryGetValue(cacheKey, out var expiresAt) && expiresAt > now)
            return user;

        string pingUrl = $"{_navidromeBaseUrl}/rest/ping.view?u={Uri.EscapeDataString(user)}&t={Uri.EscapeDataString(token)}&s={Uri.EscapeDataString(salt)}&v={OpenSubsonicClient.ApiVersion}&c=ExonCompanion&f=json";
        try
        {
            using var resp = await _http.GetAsync(pingUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var root = await JsonSerializer.DeserializeAsync(stream, SubsonicJsonContext.Default.SubsonicRootDto, ct)
                .ConfigureAwait(false);

            if (string.Equals(root?.Response?.Status, "ok", StringComparison.OrdinalIgnoreCase))
            {
                if (_validCache.Count > 1024)
                    _validCache.Clear();

                _validCache[cacheKey] = now.AddMinutes(15);
                return user;
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    public async Task<bool> AuthorizeAdminPushAsync(HttpContext context, CancellationToken ct)
    {
        // If an explicit EXON_ADMIN_KEY is configured on the server, enforce constant-time comparison
        if (!string.IsNullOrWhiteSpace(_adminApiKey))
        {
            string? provided = context.Request.Headers["X-Exon-Admin-Key"];
            if (string.IsNullOrEmpty(provided))
                return false;

            byte[] a = Encoding.UTF8.GetBytes(_adminApiKey);
            byte[] b = Encoding.UTF8.GetBytes(provided);
            if (a.Length != b.Length || !CryptographicOperations.FixedTimeEquals(a, b))
                return false;

            return true;
        }

        // Otherwise allow authenticated Navidrome user
        return await AuthenticateSubsonicUserAsync(context, ct).ConfigureAwait(false) is not null;
    }

    private static string? FirstNonEmpty(string? a, string? b)
        => !string.IsNullOrWhiteSpace(a) ? a : (!string.IsNullOrWhiteSpace(b) ? b : null);
}
