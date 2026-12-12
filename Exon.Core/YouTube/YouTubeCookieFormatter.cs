using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Exon.Core.YouTube;

public sealed record YouTubePlayerPlayability(
    string Status,
    string Reason,
    bool HasVideoDetails,
    bool HasStreamingData)
{
    public bool IsOk => string.Equals(Status, "OK", StringComparison.OrdinalIgnoreCase);

    public bool IsAvailable =>
        !string.Equals(Status, "ERROR", StringComparison.OrdinalIgnoreCase)
        && HasVideoDetails;
}

public static class YouTubeCookieFormatter
{
    public static Dictionary<string, string> ParseCookieHeaders(IEnumerable<string?> rawHeaders)
    {
        Dictionary<string, string> cookies = new(StringComparer.Ordinal);
        foreach (string? raw in rawHeaders)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            foreach (string part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                string name = part[..eq].Trim();
                string value = part[(eq + 1)..].Trim();
                if (string.IsNullOrEmpty(name)
                    || ContainsControlOrTab(name)
                    || ContainsControlOrTab(value))
                {
                    continue;
                }

                cookies.TryAdd(name, value);
            }
        }

        return cookies;
    }

    public static bool HasAuthenticationCookies(IReadOnlyDictionary<string, string> cookies)
    {
        bool hasApiSid = cookies.ContainsKey("SAPISID")
            || cookies.ContainsKey("__Secure-3PAPISID")
            || cookies.ContainsKey("__Secure-1PAPISID");
        bool hasSid = cookies.ContainsKey("SID")
            || cookies.ContainsKey("__Secure-3PSID")
            || cookies.ContainsKey("__Secure-1PSID");
        return hasApiSid && hasSid;
    }

    public static IReadOnlyList<Cookie> ToNetCookies(IEnumerable<(string Host, string? Header)> headers)
    {
        List<Cookie> result = [];
        HashSet<(string Domain, string Name)> seen = [];
        foreach ((string host, string? header) in headers)
        {
            if (host is not ("m.youtube.com" or "www.youtube.com" or "youtube.com"))
            {
                continue;
            }
            foreach ((string name, string value) in ParseCookieHeaders([header]))
            {
                string domain = name.StartsWith("__Host-", StringComparison.Ordinal) ? host : ".youtube.com";
                if (seen.Add((domain, name)))
                {
                    try
                    {
                        result.Add(new Cookie(name, value, "/", domain) { Secure = true });
                    }
                    catch (CookieException)
                    {
                        seen.Remove((domain, name));
                    }
                }
            }
        }
        return result;
    }

    public static string FormatNetscapeFile(IReadOnlyCollection<Cookie> cookies, DateTimeOffset? now = null)
    {
        long expiry = (now ?? DateTimeOffset.UtcNow).AddDays(30).ToUnixTimeSeconds();
        string expiryText = expiry.ToString(CultureInfo.InvariantCulture);
        StringBuilder sb = new(Math.Max(128, cookies.Count * 80));
        sb.Append("# Netscape HTTP Cookie File\n");
        foreach (Cookie cookie in cookies)
        {
            if (ContainsControlOrTab(cookie.Name) || ContainsControlOrTab(cookie.Value) || ContainsControlOrTab(cookie.Domain))
            {
                continue;
            }
            sb.Append(cookie.Domain).Append('\t')
                .Append(cookie.Domain.StartsWith('.') ? "TRUE" : "FALSE").Append('\t')
                .Append("/\tTRUE\t")
                .Append(expiryText).Append('\t')
                .Append(cookie.Name).Append('\t')
                .Append(cookie.Value).Append('\n');
        }
        return sb.ToString();
    }

    public static string? BuildYoutubeAuthorizationHeader(
        IReadOnlyDictionary<string, string> cookies,
        string origin = "https://www.youtube.com",
        DateTimeOffset? now = null)
    {
        long timestamp = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        List<string> schemes = new(3);

        string? sapisid = TryGetNonEmpty(cookies, "SAPISID") ?? TryGetNonEmpty(cookies, "__Secure-3PAPISID");
        if (sapisid is not null)
        {
            AppendSapisidSchemeValue(schemes, sapisid, "SAPISIDHASH", timestamp, origin);
        }
        AppendSapisidScheme(schemes, cookies, "__Secure-1PAPISID", "SAPISID1PHASH", timestamp, origin);
        AppendSapisidScheme(schemes, cookies, "__Secure-3PAPISID", "SAPISID3PHASH", timestamp, origin);

        return schemes.Count > 0 ? string.Join(' ', schemes) : null;
    }

    public static bool IsNativeNonWebClient(string? clientName) =>
        string.Equals(clientName, "ANDROID", StringComparison.OrdinalIgnoreCase)
        || string.Equals(clientName, "VISIONOS", StringComparison.OrdinalIgnoreCase);

    public static string? ExtractInnertubeClientName(ReadOnlySpan<byte> requestBody)
    {
        if (requestBody.IsEmpty)
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(requestBody.ToArray());
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("context", out JsonElement context)
                && context.ValueKind == JsonValueKind.Object
                && context.TryGetProperty("client", out JsonElement client)
                && client.ValueKind == JsonValueKind.Object
                && client.TryGetProperty("clientName", out JsonElement name)
                && name.ValueKind == JsonValueKind.String)
            {
                return name.GetString();
            }
        }
        catch (JsonException)
        {
            // Ignore malformed request payloads.
        }

        return null;
    }

    public static YouTubePlayerPlayability ParsePlayerPlayability(ReadOnlySpan<byte> responseBody)
    {
        if (responseBody.IsEmpty)
        {
            return new YouTubePlayerPlayability("(empty)", "(empty response)", false, false);
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody.ToArray());
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new YouTubePlayerPlayability("(non-object)", "(unexpected JSON)", false, false);
            }

            bool hasVideoDetails = root.TryGetProperty("videoDetails", out JsonElement details)
                && details.ValueKind == JsonValueKind.Object;
            bool hasStreamingData = root.TryGetProperty("streamingData", out JsonElement streaming)
                && streaming.ValueKind == JsonValueKind.Object;

            string status = "(missing)";
            string reason = "(none)";
            if (root.TryGetProperty("playabilityStatus", out JsonElement playability)
                && playability.ValueKind == JsonValueKind.Object)
            {
                if (playability.TryGetProperty("status", out JsonElement statusProp)
                    && statusProp.ValueKind == JsonValueKind.String)
                {
                    status = statusProp.GetString() ?? "(null)";
                }

                string? extractedReason = ExtractPlayabilityReason(playability);
                if (!string.IsNullOrWhiteSpace(extractedReason))
                {
                    reason = extractedReason.Replace('\r', ' ').Replace('\n', ' ').Trim();
                    if (reason.Length > 240)
                    {
                        reason = reason[..240] + "…";
                    }
                }
            }

            return new YouTubePlayerPlayability(status, reason, hasVideoDetails, hasStreamingData);
        }
        catch (JsonException)
        {
            return new YouTubePlayerPlayability("(invalid-json)", "(failed to parse JSON)", false, false);
        }
    }

    private static string? ExtractPlayabilityReason(JsonElement playability)
    {
        if (playability.TryGetProperty("reason", out JsonElement reasonProp)
            && reasonProp.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(reasonProp.GetString()))
        {
            return reasonProp.GetString();
        }

        if (playability.TryGetProperty("messages", out JsonElement messagesProp)
            && messagesProp.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in messagesProp.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                {
                    return item.GetString();
                }
            }
        }

        if (playability.TryGetProperty("errorScreen", out JsonElement errorScreen)
            && errorScreen.ValueKind == JsonValueKind.Object
            && errorScreen.TryGetProperty("playerErrorMessageRenderer", out JsonElement renderer)
            && renderer.ValueKind == JsonValueKind.Object)
        {
            string? text = ReadRendererText(renderer, "reason") ?? ReadRendererText(renderer, "subreason");
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        return null;
    }

    private static string? ReadRendererText(JsonElement renderer, string propertyName)
    {
        if (!renderer.TryGetProperty(propertyName, out JsonElement field) || field.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (field.TryGetProperty("simpleText", out JsonElement simpleText) && simpleText.ValueKind == JsonValueKind.String)
        {
            return simpleText.GetString();
        }

        if (field.TryGetProperty("runs", out JsonElement runs) && runs.ValueKind == JsonValueKind.Array)
        {
            StringBuilder sb = new();
            foreach (JsonElement run in runs.EnumerateArray())
            {
                if (run.ValueKind == JsonValueKind.Object
                    && run.TryGetProperty("text", out JsonElement text)
                    && text.ValueKind == JsonValueKind.String)
                {
                    sb.Append(text.GetString());
                }
            }
            return sb.Length > 0 ? sb.ToString() : null;
        }

        return null;
    }

    private static string? TryGetNonEmpty(IReadOnlyDictionary<string, string> cookies, string cookieName) =>
        cookies.TryGetValue(cookieName, out string? value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;

    private static void AppendSapisidScheme(
        List<string> schemes,
        IReadOnlyDictionary<string, string> cookies,
        string cookieName,
        string schemeName,
        long timestamp,
        string origin)
    {
        string? value = TryGetNonEmpty(cookies, cookieName);
        if (value is null)
        {
            return;
        }

        AppendSapisidSchemeValue(schemes, value, schemeName, timestamp, origin);
    }

    private static void AppendSapisidSchemeValue(
        List<string> schemes,
        string value,
        string schemeName,
        long timestamp,
        string origin)
    {
        string payload = $"{timestamp} {value} {origin}";
        string hash = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(payload)));
        schemes.Add($"{schemeName} {timestamp}_{hash}");
    }

    private static bool ContainsControlOrTab(string text)
    {
        foreach (char c in text)
        {
            if (c is '\r' or '\n' or '\t' or '\0')
            {
                return true;
            }
        }
        return false;
    }
}
