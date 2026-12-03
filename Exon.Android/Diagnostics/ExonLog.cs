using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Android.OS;
using Android.Util;

namespace Exon.Android.Diagnostics;

public enum ExonLogLevel
{
    Info = 0,
    Warn = 1,
    Error = 2
}

public sealed record ExonLogEntry(
    DateTime LocalTime,
    ExonLogLevel Level,
    string Tag,
    string Message,
    string? ExceptionDetails = null);

/// <summary>
/// Thread-safe in-app diagnostic log buffer + lightweight persistent log file.
/// Captures all playback, sync, YouTube download, permission, and crash errors so
/// the user can inspect and copy them directly from the Settings tab.
/// </summary>
public static class ExonLog
{
    private const int MaxEntries = 400;
    private const long MaxFileBytes = 256 * 1024;

    private static readonly object Sync = new();
    private static readonly List<ExonLogEntry> Entries = new(128);
    private static string? _logFilePath;

    public static event Action? EntriesChanged;

    public static void Initialize(string appFilesDir)
    {
        lock (Sync)
        {
            try
            {
                Directory.CreateDirectory(appFilesDir);
                _logFilePath = Path.Combine(appFilesDir, "exon_diagnostics.log");

                if (File.Exists(_logFilePath))
                {
                    var fi = new FileInfo(_logFilePath);
                    if (fi.Length > MaxFileBytes)
                    {
                        var lines = File.ReadAllLines(_logFilePath);
                        File.WriteAllLines(_logFilePath, lines.Skip(Math.Max(0, lines.Length - 250)));
                    }

                    // Restore last errors from previous session so crash diagnostics remain visible
                    var tailLines = File.ReadAllLines(_logFilePath).TakeLast(80);
                    foreach (var line in tailLines)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        var lvl = line.Contains("[ERR]", StringComparison.Ordinal)
                            ? ExonLogLevel.Error
                            : line.Contains("[WRN]", StringComparison.Ordinal)
                                ? ExonLogLevel.Warn
                                : ExonLogLevel.Info;
                        Entries.Add(new ExonLogEntry(DateTime.Now, lvl, "PrevSession", line));
                    }
                }
            }
            catch { }
        }

        Info("App", $"Exon запущен · Android {Build.VERSION.Release} (API {(int)Build.VERSION.SdkInt}) · {Build.Manufacturer} {Build.Model} · {RuntimeInformation.ProcessArchitecture}");
    }

    public static void Info(string tag, string message)
        => Append(ExonLogLevel.Info, tag, message, null);

    public static void Warn(string tag, string message, Exception? ex = null)
        => Append(ExonLogLevel.Warn, tag, message, ex?.ToString());

    public static void Error(string tag, string message, Exception? ex = null)
        => Append(ExonLogLevel.Error, tag, message, ex?.ToString());

    public static List<ExonLogEntry> GetSnapshot(bool errorsOnly = false)
    {
        lock (Sync)
        {
            return errorsOnly
                ? Entries.Where(e => e.Level == ExonLogLevel.Error || e.Level == ExonLogLevel.Warn).ToList()
                : Entries.ToList();
        }
    }

    public static int GetErrorCount()
    {
        lock (Sync)
        {
            return Entries.Count(e => e.Level == ExonLogLevel.Error);
        }
    }

    public static void Clear()
    {
        lock (Sync)
        {
            Entries.Clear();
            try
            {
                if (!string.IsNullOrEmpty(_logFilePath) && File.Exists(_logFilePath))
                    File.WriteAllText(_logFilePath, string.Empty);
            }
            catch { }
        }
        EntriesChanged?.Invoke();
    }

    public static string FormatForClipboard(bool errorsOnly)
    {
        var list = GetSnapshot(errorsOnly);
        var sb = new StringBuilder(2048);
        sb.AppendLine("=== Exon Android Diagnostics ===");
        sb.AppendLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Device: {Build.Manufacturer} {Build.Model} | Android {Build.VERSION.Release} (API {(int)Build.VERSION.SdkInt}) | ABI: {RuntimeInformation.ProcessArchitecture}");
        sb.AppendLine($"Filter: {(errorsOnly ? "Errors & Warnings" : "All")} ({list.Count} entries)");
        sb.AppendLine("================================");

        foreach (var e in list)
        {
            string lvl = e.Level switch
            {
                ExonLogLevel.Error => "ERR",
                ExonLogLevel.Warn => "WRN",
                _ => "INF"
            };
            sb.AppendLine($"[{e.LocalTime:HH:mm:ss}] [{lvl}] [{e.Tag}] {e.Message}");
            if (!string.IsNullOrWhiteSpace(e.ExceptionDetails))
            {
                sb.AppendLine(e.ExceptionDetails);
            }
        }

        return sb.ToString();
    }

    private static void Append(ExonLogLevel level, string tag, string message, string? details)
    {
        var entry = new ExonLogEntry(DateTime.Now, level, tag, message, details);

        switch (level)
        {
            case ExonLogLevel.Error:
                Log.Error($"Exon.{tag}", details is null ? message : $"{message}\n{details}");
                break;
            case ExonLogLevel.Warn:
                Log.Warn($"Exon.{tag}", details is null ? message : $"{message}\n{details}");
                break;
            default:
                Log.Info($"Exon.{tag}", message);
                break;
        }

        lock (Sync)
        {
            Entries.Add(entry);
            if (Entries.Count > MaxEntries)
                Entries.RemoveRange(0, Entries.Count - MaxEntries);

            try
            {
                if (!string.IsNullOrEmpty(_logFilePath))
                {
                    string lvl = level switch
                    {
                        ExonLogLevel.Error => "ERR",
                        ExonLogLevel.Warn => "WRN",
                        _ => "INF"
                    };
                    string nl = global::System.Environment.NewLine;
                    string line = details is null
                        ? $"[{entry.LocalTime:HH:mm:ss}] [{lvl}] [{tag}] {message}{nl}"
                        : $"[{entry.LocalTime:HH:mm:ss}] [{lvl}] [{tag}] {message}{nl}{details}{nl}";
                    File.AppendAllText(_logFilePath, line);
                }
            }
            catch { }
        }

        EntriesChanged?.Invoke();
    }
}
