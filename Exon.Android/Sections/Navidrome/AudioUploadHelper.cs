using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.Database;
using Android.Provider;
using AndroidUri = Android.Net.Uri;

namespace Exon.Android.Sections.Navidrome;

public sealed record StagedAudioUpload(string TempFilePath, string DisplayFileName);

/// <summary>
/// Extracts audio URIs from Android document pickers / Share intents and stages them in app cache
/// before URI read grants expire when an Activity finishes.
/// </summary>
public static class AudioUploadHelper
{
    private const string UploadCacheFolder = "nav_uploads";

    private static readonly HashSet<string> KnownExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".flac", ".mp3", ".opus", ".ogg", ".oga", ".m4a", ".m4b", ".aac",
        ".wav", ".wv", ".alac", ".ape", ".wma", ".aif", ".aiff", ".mka", ".webm"
    };

    public static void SweepStaleUploads(string cacheDir)
    {
        try
        {
            string dir = Path.Combine(cacheDir, UploadCacheFolder);
            if (!Directory.Exists(dir))
                return;

            foreach (string file in Directory.EnumerateFiles(dir))
            {
                try { File.Delete(file); } catch { }
            }
        }
        catch { }
    }

    public static List<AndroidUri> ExtractPickerUris(Intent? data)
    {
        var result = new List<AndroidUri>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (data is null)
            return result;

        ClipData? clip = data.ClipData;
        if (clip is not null)
        {
            for (int i = 0; i < clip.ItemCount; i++)
            {
                AndroidUri? uri = clip.GetItemAt(i)?.Uri;
                AddUniqueUri(uri, seen, result);
            }
        }

        AddUniqueUri(data.Data, seen, result);
        return result;
    }

    public static List<AndroidUri> ExtractSharedUris(Intent? intent)
    {
        var result = new List<AndroidUri>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (intent is null)
            return result;

        ClipData? clip = intent.ClipData;
        if (clip is not null)
        {
            for (int i = 0; i < clip.ItemCount; i++)
            {
                AndroidUri? uri = clip.GetItemAt(i)?.Uri;
                AddUniqueUri(uri, seen, result);
            }
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            if (intent.GetParcelableExtra(Intent.ExtraStream, Java.Lang.Class.FromType(typeof(AndroidUri))) is AndroidUri single)
                AddUniqueUri(single, seen, result);

            System.Collections.IList? list = intent.GetParcelableArrayListExtra(
                Intent.ExtraStream,
                Java.Lang.Class.FromType(typeof(AndroidUri)));
            if (list is not null)
            {
                foreach (object? item in list)
                {
                    if (item is AndroidUri uri)
                        AddUniqueUri(uri, seen, result);
                }
            }
        }
        else
        {
#pragma warning disable CS0618, CA1422
            if (intent.GetParcelableExtra(Intent.ExtraStream) is AndroidUri single)
                AddUniqueUri(single, seen, result);

            System.Collections.IList? list = intent.GetParcelableArrayListExtra(Intent.ExtraStream);
#pragma warning restore CS0618, CA1422
            if (list is not null)
            {
                foreach (object? item in list)
                {
                    if (item is AndroidUri uri)
                        AddUniqueUri(uri, seen, result);
                }
            }
        }

        return result;
    }

    public static string ResolveDisplayFileName(Context context, AndroidUri uri)
    {
        string? name = null;
        try
        {
            ContentResolver? resolver = context.ContentResolver;
            if (resolver is not null)
            {
                using ICursor? cursor = resolver.Query(
                    uri,
                    new[] { IOpenableColumns.DisplayName },
                    null,
                    null,
                    null);
                if (cursor is not null && cursor.MoveToFirst())
                {
                    int col = cursor.GetColumnIndex(IOpenableColumns.DisplayName);
                    if (col >= 0)
                        name = cursor.GetString(col);
                }
            }
        }
        catch { }

        if (string.IsNullOrWhiteSpace(name))
        {
            name = Path.GetFileName(uri.LastPathSegment);
        }

        name = string.IsNullOrWhiteSpace(name) ? "track" : Path.GetFileName(name.Trim());
        string ext = Path.GetExtension(name);
        if (string.IsNullOrEmpty(ext) || !KnownExtensions.Contains(ext))
        {
            string? mime = null;
            try { mime = context.ContentResolver?.GetType(uri); } catch { }
            name = Path.GetFileNameWithoutExtension(name);
            if (string.IsNullOrWhiteSpace(name))
                name = "track";
            name += InferExtensionFromMime(mime);
        }

        return name;
    }

    public static async Task<List<StagedAudioUpload>> StageUrisToCacheAsync(
        Context context,
        IReadOnlyList<AndroidUri> uris,
        CancellationToken ct = default)
    {
        string cacheBase = context.CacheDir?.AbsolutePath
            ?? context.FilesDir?.AbsolutePath
            ?? Path.GetTempPath();
        string stageDir = Path.Combine(cacheBase, UploadCacheFolder);
        Directory.CreateDirectory(stageDir);

        ContentResolver? resolver = context.ContentResolver;
        var staged = new List<StagedAudioUpload>(uris.Count);
        if (resolver is null)
            return staged;

        foreach (AndroidUri uri in uris)
        {
            ct.ThrowIfCancellationRequested();
            string displayName = ResolveDisplayFileName(context, uri);
            string tempPath = Path.Combine(stageDir, $"{Guid.NewGuid():N}.upload");

            try
            {
                await using Stream? input = resolver.OpenInputStream(uri);
                if (input is null)
                    continue;

                await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65_536, useAsync: true))
                {
                    await input.CopyToAsync(output, 65_536, ct).ConfigureAwait(false);
                }

                if (new FileInfo(tempPath).Length > 0)
                {
                    staged.Add(new StagedAudioUpload(tempPath, displayName));
                }
                else
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                if (ct.IsCancellationRequested)
                    throw;
            }
        }

        return staged;
    }

    private static void AddUniqueUri(AndroidUri? uri, HashSet<string> seen, List<AndroidUri> list)
    {
        if (uri is null)
            return;

        string key = uri.ToString() ?? string.Empty;
        if (key.Length > 0 && seen.Add(key))
            list.Add(uri);
    }

    private static string InferExtensionFromMime(string? mime) =>
        (mime ?? string.Empty).ToLowerInvariant() switch
        {
            "audio/flac" or "audio/x-flac" => ".flac",
            "audio/mpeg" or "audio/mp3" => ".mp3",
            "audio/mp4" or "audio/x-m4a" or "audio/m4a" => ".m4a",
            "audio/opus" => ".opus",
            "audio/ogg" or "application/ogg" => ".ogg",
            "audio/webm" => ".webm",
            "audio/wav" or "audio/x-wav" or "audio/vnd.wave" => ".wav",
            "audio/aac" or "audio/x-aac" => ".aac",
            _ => ".mp3"
        };
}
