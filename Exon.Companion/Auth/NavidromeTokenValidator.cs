using System;
using Microsoft.Extensions.Caching.Memory;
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
    private static readonly TimeSpan CACHE_LIFETIME = TimeSpan.FromMinutes(15);
    private readonly IMemoryCache _validCache;

    public NavidromeTokenValidator(HttpClient httpClient, IConfiguration config, IMemoryCache validCache)
    {
        _validCache = validCache;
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

        string cacheKey = Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{user.Length}:{user}{token.Length}:{token}{salt}")));
        if (_validCache.TryGetValue(cacheKey, out _))
        {
            return user;
        }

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
                _validCache.Set(cacheKey, true, new MemoryCacheEntryOptions
                {
                    Size = 1,
                    AbsoluteExpirationRelativeToNow = CACHE_LIFETIME
                });
                return user;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested)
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
