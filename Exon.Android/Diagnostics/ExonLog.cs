using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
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
/// Thread-safe in-app diagnostic log buffer + asynchronous persistent log file.
/// Captures all playback, sync, YouTube download, permission, and crash errors so
/// the user can inspect and copy them directly from the Settings tab.
/// </summary>
public static class ExonLog
{
    private const int MaxEntries = 400;
    private const long MaxFileBytes = 256 * 1024;
    private const int TrimRetainLines = 250;

    private static readonly object Sync = new();
    private static readonly List<ExonLogEntry> Entries = new(128);
    private static readonly Regex LogLineRegex = new(
        @"^\[(?<time>(?:\d{4}-\d{2}-\d{2} )?\d{2}:\d{2}:\d{2})\] \[(?<lvl>INF|WRN|ERR)\] \[(?<tag>[^\]]+)\] (?<msg>.*)$",
        RegexOptions.Compiled);

    private static readonly Channel<LogWriteOp> WriteChannel = Channel.CreateUnbounded<LogWriteOp>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private static int _writerStarted;
    private static string? _logFilePath;

    public static event Action? EntriesChanged;

    private abstract record LogWriteOp;
    private sealed record AppendOp(string Text) : LogWriteOp;
    private sealed record ClearOp : LogWriteOp;
    private sealed record FlushOp(TaskCompletionSource Done) : LogWriteOp;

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
                    TrimLogFileIfOversized(_logFilePath);

                    // Restore last entries from previous session so crash diagnostics remain visible
                    var tailLines = File.ReadAllLines(_logFilePath).TakeLast(80);
                    foreach (var line in tailLines)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        Match match = LogLineRegex.Match(line);
                        if (match.Success)
                        {
                            ExonLogLevel lvl = match.Groups["lvl"].Value switch
                            {
                                "ERR" => ExonLogLevel.Error,
                                "WRN" => ExonLogLevel.Warn,
                                _ => ExonLogLevel.Info
                            };
                            string timestamp = match.Groups["time"].Value;
                            if (!DateTime.TryParseExact(timestamp, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                                DateTimeStyles.None, out DateTime localTime))
                            {
                                DateTime lastWrite = File.GetLastWriteTime(_logFilePath);
                                localTime = lastWrite.Date.Add(TimeSpan.Parse(timestamp, CultureInfo.InvariantCulture));
                                if (localTime > lastWrite)
                                {
                                    localTime = localTime.AddDays(-1);
                                }
                            }
                            string tag = $"Prev:{match.Groups["tag"].Value}";
                            Entries.Add(new ExonLogEntry(localTime, lvl, tag, match.Groups["msg"].Value));
                        }
                        else if (Entries.Count > 0 && Entries[^1].Tag.StartsWith("Prev:", StringComparison.Ordinal))
                        {
                            ExonLogEntry last = Entries[^1];
                            string nl = global::System.Environment.NewLine;
                            string combined = string.IsNullOrEmpty(last.ExceptionDetails)
                                ? line
                                : $"{last.ExceptionDetails}{nl}{line}";
                            Entries[^1] = last with { ExceptionDetails = combined };
                        }
                        else
                        {
                            ExonLogLevel lvl = line.Contains("[ERR]", StringComparison.Ordinal)
                                ? ExonLogLevel.Error
                                : line.Contains("[WRN]", StringComparison.Ordinal)
                                    ? ExonLogLevel.Warn
                                    : ExonLogLevel.Info;
                            Entries.Add(new ExonLogEntry(DateTime.Now, lvl, "PrevSession", line));
                        }
                    }
                }
            }
            catch { }
        }

        EnsureWriterStarted();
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
        }
        WriteChannel.Writer.TryWrite(new ClearOp());
        EntriesChanged?.Invoke();
    }

    public static void Flush(int timeoutMs = 250)
    {
        if (Volatile.Read(ref _writerStarted) == 0)
            return;

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (WriteChannel.Writer.TryWrite(new FlushOp(tcs)))
        {
            tcs.Task.Wait(timeoutMs);
        }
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
            if (string.Equals(e.Tag, "PrevSession", StringComparison.Ordinal))
            {
                sb.AppendLine($"[PrevSession] {e.Message}");
            }
            else
            {
                string lvl = e.Level switch
                {
                    ExonLogLevel.Error => "ERR",
                    ExonLogLevel.Warn => "WRN",
                    _ => "INF"
                };
                sb.AppendLine($"[{e.LocalTime:yyyy-MM-dd HH:mm:ss}] [{lvl}] [{e.Tag}] {e.Message}");
            }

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

        bool hasFile;
        lock (Sync)
        {
            Entries.Add(entry);
            if (Entries.Count > MaxEntries)
                Entries.RemoveRange(0, Entries.Count - MaxEntries);
            hasFile = !string.IsNullOrEmpty(_logFilePath);
        }

        if (hasFile)
        {
            string lvl = level switch
            {
                ExonLogLevel.Error => "ERR",
                ExonLogLevel.Warn => "WRN",
                _ => "INF"
            };
            string nl = global::System.Environment.NewLine;
            string line = details is null
                ? $"[{entry.LocalTime:yyyy-MM-dd HH:mm:ss}] [{lvl}] [{tag}] {message}{nl}"
                : $"[{entry.LocalTime:yyyy-MM-dd HH:mm:ss}] [{lvl}] [{tag}] {message}{nl}{details}{nl}";
            EnsureWriterStarted();
            WriteChannel.Writer.TryWrite(new AppendOp(line));
        }

        EntriesChanged?.Invoke();
    }

    private static void EnsureWriterStarted()
    {
        if (Interlocked.CompareExchange(ref _writerStarted, 1, 0) == 0)
        {
            _ = Task.Run(ProcessWriteQueueAsync);
        }
    }

    private static async Task ProcessWriteQueueAsync()
    {
        var batch = new StringBuilder(1024);
        while (await WriteChannel.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            string? path;
            lock (Sync)
            {
                path = _logFilePath;
            }

            batch.Clear();
            List<TaskCompletionSource>? flushes = null;
            bool cleared = false;

            while (WriteChannel.Reader.TryRead(out LogWriteOp? op))
            {
                switch (op)
                {
                    case AppendOp append:
                        batch.Append(append.Text);
                        break;
                    case ClearOp:
                        batch.Clear();
                        cleared = true;
                        break;
                    case FlushOp flush:
                        flushes ??= new List<TaskCompletionSource>(2);
                        flushes.Add(flush.Done);
                        break;
                }
            }

            if (!string.IsNullOrEmpty(path))
            {
                try
                {
                    if (cleared)
                    {
                        File.WriteAllText(path, string.Empty);
                    }
                    if (batch.Length > 0)
                    {
                        File.AppendAllText(path, batch.ToString());
                        TrimLogFileIfOversized(path);
                    }
                }
                catch { }
            }

            if (flushes is not null)
            {
                foreach (TaskCompletionSource tcs in flushes)
                {
                    tcs.TrySetResult();
                }
            }
        }
    }

    private static void TrimLogFileIfOversized(string path)
    {
        if (!File.Exists(path))
            return;

        var fi = new FileInfo(path);
        if (fi.Length > MaxFileBytes)
        {
            var lines = File.ReadAllLines(path);
            File.WriteAllLines(path, lines.Skip(Math.Max(0, lines.Length - TrimRetainLines)));
        }
    }
}
