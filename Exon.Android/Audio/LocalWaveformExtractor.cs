using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Android.Media;
using Android.Util;
using Exon.Core.Domain;
using Exon.Core.Storage;

namespace Exon.Android.Audio;

/// <summary>
/// Crash-proof, JNI-safe hardware waveform generator for LocalStorage and YouTube files.
/// Strictly disposes every JNI wrapper (MediaFormat, ByteBuffer) on each iteration and copies PCM bytes
/// in a single bulk call so background threads NEVER overflow Android's 512-entry JNI local reference table.
/// </summary>
public sealed class LocalWaveformExtractor
{
    private readonly ExonClientDatabase _db;
    private readonly SemaphoreSlim _codecGate = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.Ordinal);

    public LocalWaveformExtractor(ExonClientDatabase db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public async Task<TrackAudioProfile?> GetOrExtractAsync(TrackDescriptor track, CancellationToken ct = default)
    {
        var cached = _db.GetTrackProfile(track.Id);
        if (cached is not null)
            return cached;

        if (string.IsNullOrWhiteSpace(track.LocalFilePath) || !File.Exists(track.LocalFilePath))
            return null;

        if (!_inFlight.TryAdd(track.Id, 1))
            return null;

        try
        {
            await _codecGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                cached = _db.GetTrackProfile(track.Id);
                if (cached is not null)
                    return cached;

                byte[] peaks = await Task.Run(() => ExtractPeaksHardwareSafe(track.LocalFilePath!, ct), ct)
                    .ConfigureAwait(false);

                var profile = new TrackAudioProfile(
                    peaks,
                    new System.Half[TrackAudioProfile.EmbeddingDimensions],
                    bpm: 0f,
                    energy: 0.5f,
                    replayGainDb: track.ReplayGainTrackDb ?? 0f,
                    replayGainPeak: track.ReplayGainPeak ?? 1.0f);

                _db.UpsertTrackProfiles(new[] { (track.Id, (string?)null, 1L, profile) });
                return profile;
            }
            finally
            {
                _codecGate.Release();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("ExonWaveform", $"Waveform extraction skipped for '{track.Title}': {ex.Message}");
            return null;
        }
        finally
        {
            _inFlight.TryRemove(track.Id, out _);
        }
    }

    private static byte[] ExtractPeaksHardwareSafe(string filePath, CancellationToken ct)
    {
        const int targetBuckets = TrackAudioProfile.WaveformBarCount;
        var rmsBuckets = new float[targetBuckets];
        byte[] managedScratch = new byte[8192];

        using var extractor = new MediaExtractor();
        extractor.SetDataSource(filePath);

        int audioTrackIndex = -1;
        MediaFormat? selectedFormat = null;
        string? mime = null;

        int trackCount = extractor.TrackCount;
        for (int i = 0; i < trackCount; i++)
        {
            var fmt = extractor.GetTrackFormat(i);
            string? m = fmt.GetString(MediaFormat.KeyMime);
            if (!string.IsNullOrEmpty(m) && m.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            {
                audioTrackIndex = i;
                selectedFormat = fmt;
                mime = m;
                break;
            }
            fmt.Dispose();
        }

        if (audioTrackIndex < 0 || selectedFormat is null || string.IsNullOrEmpty(mime))
        {
            selectedFormat?.Dispose();
            return WaveformQuantizer.QuantizeRmsBuckets(ReadOnlySpan<float>.Empty);
        }

        using (selectedFormat)
        {
            extractor.SelectTrack(audioTrackIndex);
            long durationUs = selectedFormat.ContainsKey(MediaFormat.KeyDuration)
                ? selectedFormat.GetLong(MediaFormat.KeyDuration)
                : 0L;

            using var codec = MediaCodec.CreateDecoderByType(mime);
            codec.Configure(selectedFormat, surface: null, crypto: null, flags: MediaCodecConfigFlags.None);
            codec.Start();

            using var bufferInfo = new MediaCodec.BufferInfo();
            try
            {
                bool useSeekSampling = durationUs > 12_000_000L;
                for (int b = 0; b < targetBuckets; b++)
                {
                    if (ct.IsCancellationRequested)
                        break;

                    if (useSeekSampling)
                    {
                        long seekUs = (durationUs * b) / targetBuckets;
                        extractor.SeekTo(seekUs, MediaExtractorSeekTo.ClosestSync);
                        codec.Flush();
                    }

                    rmsBuckets[b] = DecodeSingleWindowRmsSafe(extractor, codec, bufferInfo, managedScratch);
                }
            }
            finally
            {
                try { codec.Stop(); } catch { }
            }
        }

        return WaveformQuantizer.QuantizeRmsBuckets(rmsBuckets);
    }

    private static float DecodeSingleWindowRmsSafe(
        MediaExtractor extractor,
        MediaCodec codec,
        MediaCodec.BufferInfo info,
        byte[] scratch)
    {
        double sumSq = 0.0;
        double preSumSq = 0.0;
        float prevPcm = 0f;
        int sampleCount = 0;

        for (int attempt = 0; attempt < 8 && sampleCount < 1536; attempt++)
        {
            int inIdx = codec.DequeueInputBuffer(3_000);
            if (inIdx >= 0)
            {
                using var inBuf = codec.GetInputBuffer(inIdx);
                if (inBuf is not null)
                {
                    int read = extractor.ReadSampleData(inBuf, 0);
                    if (read < 0)
                    {
                        // Do NOT queue EndOfStream during multi-seek sampling, as some hardware codecs refuse Flush after EOS!
                        codec.QueueInputBuffer(inIdx, 0, 0, 0, MediaCodecBufferFlags.None);
                        break;
                    }

                    long pts = Math.Max(0L, extractor.SampleTime);
                    codec.QueueInputBuffer(inIdx, 0, read, pts, MediaCodecBufferFlags.None);
                    extractor.Advance();
                }
            }

            int outIdx = codec.DequeueOutputBuffer(info, 3_000);
            if (outIdx >= 0)
            {
                try
                {
                    using var outBuf = codec.GetOutputBuffer(outIdx);
                    if (outBuf is not null && info.Size >= 2)
                    {
                        int available = Math.Min(info.Size, outBuf.Remaining());
                        int toCopy = Math.Min(available, scratch.Length);
                        if (toCopy >= 2)
                        {
                            outBuf.Get(scratch, 0, toCopy);
                            int totalShorts = toCopy / 2;
                            int step = Math.Max(1, totalShorts / 256);
                            ReadOnlySpan<byte> span = scratch.AsSpan(0, toCopy);

                            for (int s = 0; s < totalShorts; s += step)
                            {
                                short sample = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(s * 2, 2));
                                float pcm = sample / 32768f;
                                float hp = pcm - (0.85f * prevPcm);
                                prevPcm = pcm;
                                sumSq += pcm * pcm;
                                preSumSq += hp * hp;
                                sampleCount++;
                            }
                        }
                    }
                }
                finally
                {
                    codec.ReleaseOutputBuffer(outIdx, render: false);
                }
            }
        }

        if (sampleCount <= 0)
            return 0f;

        float rms = (float)Math.Sqrt(sumSq / sampleCount);
        float preRms = (float)Math.Sqrt(preSumSq / sampleCount);
        return (rms * 0.52f) + (preRms * 0.48f);
    }
}
