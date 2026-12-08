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
    private readonly ConcurrentDictionary<string, Task<TrackAudioProfile?>> _inFlight = new(StringComparer.Ordinal);

    public LocalWaveformExtractor(ExonClientDatabase db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public Task<TrackAudioProfile?> GetOrExtractAsync(TrackDescriptor track, CancellationToken ct = default)
    {
        var cached = _db.GetTrackProfile(track.Id);
        if (cached is not null)
            return Task.FromResult<TrackAudioProfile?>(cached);

        if (string.IsNullOrWhiteSpace(track.LocalFilePath) || !File.Exists(track.LocalFilePath))
            return Task.FromResult<TrackAudioProfile?>(null);

        return _inFlight.GetOrAdd(track.Id, _ => ExtractAndStoreAsync(track, ct));
    }

    private async Task<TrackAudioProfile?> ExtractAndStoreAsync(TrackDescriptor track, CancellationToken ct)
    {
        try
        {
            await _codecGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var cached = _db.GetTrackProfile(track.Id);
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

                _db.UpsertTrackProfiles(new[] { (track.Id, (string?)null, 0L, profile) });
                return profile;
            }
            finally
            {
                _codecGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return null;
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
            int pcmEncoding = selectedFormat.ContainsKey(MediaFormat.KeyPcmEncoding)
                ? selectedFormat.GetInteger(MediaFormat.KeyPcmEncoding)
                : (int)global::Android.Media.Encoding.Pcm16bit;

            using var codec = MediaCodec.CreateDecoderByType(mime);
            codec.Configure(selectedFormat, surface: null, crypto: null, flags: MediaCodecConfigFlags.None);
            codec.Start();

            using var bufferInfo = new MediaCodec.BufferInfo();
            try
            {
                if (durationUs > 12_000_000L)
                {
                    for (int b = 0; b < targetBuckets; b++)
                    {
                        ct.ThrowIfCancellationRequested();
                        long seekUs = (durationUs * b) / targetBuckets;
                        extractor.SeekTo(seekUs, MediaExtractorSeekTo.ClosestSync);
                        codec.Flush();
                        rmsBuckets[b] = DecodeSingleWindowRmsSafe(extractor, codec, bufferInfo, managedScratch, ref pcmEncoding);
                    }
                }
                else
                {
                    // Unknown duration (e.g. WebM/Opus without KeyDuration) or short track: scan sequentially and resample
                    var sequential = new List<float>(targetBuckets * 2);
                    const int maxSequentialWindows = 1600;
                    for (int w = 0; w < maxSequentialWindows; w++)
                    {
                        ct.ThrowIfCancellationRequested();
                        float rms = DecodeSingleWindowRmsSafe(extractor, codec, bufferInfo, managedScratch, ref pcmEncoding, out bool reachedEnd);
                        if (rms > 0f || !reachedEnd)
                            sequential.Add(rms);
                        if (reachedEnd)
                            break;
                    }

                    if (sequential.Count > 0)
                    {
                        for (int b = 0; b < targetBuckets; b++)
                        {
                            int start = (b * sequential.Count) / targetBuckets;
                            int end = Math.Max(start + 1, ((b + 1) * sequential.Count) / targetBuckets);
                            float sum = 0f;
                            int count = 0;
                            for (int j = start; j < end && j < sequential.Count; j++)
                            {
                                sum += sequential[j];
                                count++;
                            }
                            rmsBuckets[b] = count > 0 ? sum / count : 0f;
                        }
                    }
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
        byte[] scratch,
        ref int pcmEncoding)
        => DecodeSingleWindowRmsSafe(extractor, codec, info, scratch, ref pcmEncoding, out _);

    private static float DecodeSingleWindowRmsSafe(
        MediaExtractor extractor,
        MediaCodec codec,
        MediaCodec.BufferInfo info,
        byte[] scratch,
        ref int pcmEncoding,
        out bool reachedEnd)
    {
        double sumSq = 0.0;
        double preSumSq = 0.0;
        float prevPcm = 0f;
        int sampleCount = 0;
        reachedEnd = false;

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
                        reachedEnd = true;
                        break;
                    }

                    long pts = Math.Max(0L, extractor.SampleTime);
                    codec.QueueInputBuffer(inIdx, 0, read, pts, MediaCodecBufferFlags.None);
                    extractor.Advance();
                }
            }

            int outIdx = codec.DequeueOutputBuffer(info, 3_000);
            if (outIdx == (int)MediaCodecInfoState.OutputFormatChanged)
            {
                using var outFmt = codec.OutputFormat;
                if (outFmt is not null && outFmt.ContainsKey(MediaFormat.KeyPcmEncoding))
                    pcmEncoding = outFmt.GetInteger(MediaFormat.KeyPcmEncoding);
                continue;
            }

            if (outIdx >= 0)
            {
                try
                {
                    using var outBuf = codec.GetOutputBuffer(outIdx);
                    int bytesPerSample = GetBytesPerSample(pcmEncoding);
                    if (outBuf is not null && info.Size >= bytesPerSample)
                    {
                        outBuf.Position(info.Offset);
                        int available = Math.Min(info.Size, outBuf.Remaining());
                        int toCopy = Math.Min(available, scratch.Length);
                        toCopy -= toCopy % bytesPerSample;
                        if (toCopy >= bytesPerSample)
                        {
                            outBuf.Get(scratch, 0, toCopy);
                            int totalSamples = toCopy / bytesPerSample;
                            int step = Math.Max(1, totalSamples / 256);
                            ReadOnlySpan<byte> span = scratch.AsSpan(0, toCopy);

                            for (int s = 0; s < totalSamples; s += step)
                            {
                                float pcm = ReadNormalizedSample(span.Slice(s * bytesPerSample, bytesPerSample), pcmEncoding);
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

    private static int GetBytesPerSample(int pcmEncoding) => pcmEncoding switch
    {
        3 => 1,  // ENCODING_PCM_8BIT
        4 => 4,  // ENCODING_PCM_FLOAT
        21 => 3, // ENCODING_PCM_24BIT_PACKED
        22 => 4, // ENCODING_PCM_32BIT
        _ => 2   // ENCODING_PCM_16BIT
    };

    private static float ReadNormalizedSample(ReadOnlySpan<byte> sampleBytes, int pcmEncoding) => pcmEncoding switch
    {
        3 => (sampleBytes[0] - 128) / 128f,
        4 => Math.Clamp(BinaryPrimitives.ReadSingleLittleEndian(sampleBytes), -1f, 1f),
        21 => (((sbyte)sampleBytes[2] << 16) | (sampleBytes[1] << 8) | sampleBytes[0]) / 8388608f,
        22 => BinaryPrimitives.ReadInt32LittleEndian(sampleBytes) / 2147483648f,
        _ => BinaryPrimitives.ReadInt16LittleEndian(sampleBytes) / 32768f
    };
}
