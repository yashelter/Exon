using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Exon.Core.Domain;

/// <summary>
/// Compact 432-byte binary profile per track:
/// - 160 bytes: perceptual dBFS waveform bars (0..255)
/// - 256 bytes: 128 x Half L2-normalized neural audio embedding
/// - 16 bytes: Bpm (float), Energy (float), ReplayGainDb (float), ReplayGainPeak (float)
/// </summary>
public sealed class TrackAudioProfile
{
    public const int WaveformBarCount = 160;
    public const int EmbeddingDimensions = 128;
    public const int BinaryPayloadBytes = WaveformBarCount + (EmbeddingDimensions * sizeof(ushort)) + (4 * sizeof(float)); // 432 bytes
    private static ReadOnlySpan<byte> BatchMagic => "EXONP1"u8;

    public byte[] WaveformPeaks { get; }
    public Half[] Embedding { get; }
    public float Bpm { get; }
    public float Energy { get; }
    public float ReplayGainDb { get; }
    public float ReplayGainPeak { get; }

    public TrackAudioProfile(
        byte[] waveformPeaks,
        Half[] embedding,
        float bpm,
        float energy,
        float replayGainDb,
        float replayGainPeak)
    {
        ArgumentNullException.ThrowIfNull(waveformPeaks);
        ArgumentNullException.ThrowIfNull(embedding);

        if (waveformPeaks.Length != WaveformBarCount)
            throw new ArgumentException($"Waveform must contain exactly {WaveformBarCount} bars.", nameof(waveformPeaks));
        if (embedding.Length != EmbeddingDimensions && embedding.Length != 0)
            throw new ArgumentException($"Embedding must contain {EmbeddingDimensions} dimensions (or 0 when waveform-only).", nameof(embedding));

        WaveformPeaks = waveformPeaks;
        Embedding = embedding.Length == 0 ? new Half[EmbeddingDimensions] : embedding;
        HasEmbedding = HasNonZeroEmbedding(Embedding);
        Bpm = bpm;
        Energy = energy;
        ReplayGainDb = replayGainDb;
        ReplayGainPeak = replayGainPeak;
    }

    public bool HasEmbedding { get; }

    public void UnpackEmbeddingToFloat(Span<float> destination)
    {
        if (destination.Length < EmbeddingDimensions)
            throw new ArgumentException($"Destination span must have at least {EmbeddingDimensions} floats.", nameof(destination));

        for (int i = 0; i < EmbeddingDimensions; i++)
        {
            destination[i] = (float)Embedding[i];
        }
    }

    public byte[] ToBytes()
    {
        var buffer = new byte[BinaryPayloadBytes];
        WriteToSpan(buffer);
        return buffer;
    }

    public void WriteToSpan(Span<byte> destination)
    {
        if (destination.Length < BinaryPayloadBytes)
            throw new ArgumentException($"Buffer must be at least {BinaryPayloadBytes} bytes.", nameof(destination));

        WaveformPeaks.AsSpan().CopyTo(destination[..WaveformBarCount]);

        int offset = WaveformBarCount;
        for (int i = 0; i < EmbeddingDimensions; i++)
        {
            ushort bits = BitConverter.HalfToUInt16Bits(Embedding[i]);
            BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(offset, 2), bits);
            offset += 2;
        }

        BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset, 4), Bpm);
        offset += 4;
        BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset, 4), Energy);
        offset += 4;
        BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset, 4), ReplayGainDb);
        offset += 4;
        BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(offset, 4), ReplayGainPeak);
    }

    public static TrackAudioProfile FromBytes(ReadOnlySpan<byte> source)
    {
        if (source.Length < BinaryPayloadBytes)
            throw new ArgumentException($"Source buffer must be at least {BinaryPayloadBytes} bytes.", nameof(source));

        var waveform = source[..WaveformBarCount].ToArray();
        var embedding = new Half[EmbeddingDimensions];

        int offset = WaveformBarCount;
        for (int i = 0; i < EmbeddingDimensions; i++)
        {
            ushort bits = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(offset, 2));
            embedding[i] = BitConverter.UInt16BitsToHalf(bits);
            offset += 2;
        }

        float bpm = BinaryPrimitives.ReadSingleLittleEndian(source.Slice(offset, 4));
        offset += 4;
        float energy = BinaryPrimitives.ReadSingleLittleEndian(source.Slice(offset, 4));
        offset += 4;
        float rgDb = BinaryPrimitives.ReadSingleLittleEndian(source.Slice(offset, 4));
        offset += 4;
        float rgPeak = BinaryPrimitives.ReadSingleLittleEndian(source.Slice(offset, 4));

        return new TrackAudioProfile(waveform, embedding, bpm, energy, rgDb, rgPeak);
    }

    public static void WriteDeltaBatch(
        Stream output,
        long latestVersion,
        IReadOnlyList<(string SubsonicId, string MatchFingerprint, long Version, TrackAudioProfile Profile)> records)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(records);

        output.Write(BatchMagic);
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteInt64LittleEndian(header[..8], latestVersion);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(8, 4), records.Count);
        output.Write(header);

        Span<byte> payload = stackalloc byte[BinaryPayloadBytes];
        Span<byte> lenBuf = stackalloc byte[12];

        foreach (var item in records)
        {
            byte[] idBytes = Encoding.UTF8.GetBytes(item.SubsonicId);
            byte[] fpBytes = Encoding.UTF8.GetBytes(item.MatchFingerprint ?? string.Empty);

            BinaryPrimitives.WriteUInt16LittleEndian(lenBuf[..2], checked((ushort)idBytes.Length));
            BinaryPrimitives.WriteUInt16LittleEndian(lenBuf.Slice(2, 2), checked((ushort)fpBytes.Length));
            BinaryPrimitives.WriteInt64LittleEndian(lenBuf.Slice(4, 8), item.Version);
            output.Write(lenBuf);

            output.Write(idBytes);
            output.Write(fpBytes);

            item.Profile.WriteToSpan(payload);
            output.Write(payload);
        }
    }

    public static (long LatestVersion, List<(string SubsonicId, string MatchFingerprint, long Version, TrackAudioProfile Profile)> Items)
        ReadDeltaBatch(Stream input)
    {
        ArgumentNullException.ThrowIfNull(input);

        Span<byte> magic = stackalloc byte[6];
        input.ReadExactly(magic);
        if (!magic.SequenceEqual(BatchMagic))
            throw new InvalidDataException("Invalid Exon profile delta stream magic header.");

        Span<byte> header = stackalloc byte[12];
        input.ReadExactly(header);
        long latestVersion = BinaryPrimitives.ReadInt64LittleEndian(header[..8]);
        int count = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(8, 4));
        if (count < 0 || count > 1_000_000)
            throw new InvalidDataException($"Unreasonable delta batch item count: {count}");

        var list = new List<(string, string, long, TrackAudioProfile)>(count);
        Span<byte> lenBuf = stackalloc byte[12];
        Span<byte> payload = stackalloc byte[BinaryPayloadBytes];

        for (int i = 0; i < count; i++)
        {
            input.ReadExactly(lenBuf);
            ushort idLen = BinaryPrimitives.ReadUInt16LittleEndian(lenBuf[..2]);
            ushort fpLen = BinaryPrimitives.ReadUInt16LittleEndian(lenBuf.Slice(2, 2));
            long version = BinaryPrimitives.ReadInt64LittleEndian(lenBuf.Slice(4, 8));

            byte[] idBytes = new byte[idLen];
            input.ReadExactly(idBytes);
            string subsonicId = Encoding.UTF8.GetString(idBytes);

            string fingerprint = string.Empty;
            if (fpLen > 0)
            {
                byte[] fpBytes = new byte[fpLen];
                input.ReadExactly(fpBytes);
                fingerprint = Encoding.UTF8.GetString(fpBytes);
            }

            input.ReadExactly(payload);
            var profile = FromBytes(payload);
            list.Add((subsonicId, fingerprint, version, profile));
        }

        return (latestVersion, list);
    }

    private static bool HasNonZeroEmbedding(Half[] embedding)
    {
        for (int i = 0; i < embedding.Length; i++)
        {
            if (embedding[i] != Half.Zero && !Half.IsNaN(embedding[i]))
                return true;
        }
        return false;
    }
}

public static class ReplayGainCalculator
{
    /// <summary>
    /// Computes bit-clean linear volume scaling without dynamic range compression,
    /// protecting peaks against digital clipping above 0 dBFS (1.0f).
    /// </summary>
    public static float CalculateLinearVolume(
        float? replayGainDb,
        float? replayGainPeak,
        float preampDb = 0f,
        bool enableReplayGain = true)
    {
        if (!enableReplayGain || replayGainDb is null || float.IsNaN(replayGainDb.Value))
            return 1.0f;

        float targetDb = replayGainDb.Value + preampDb;
        float linear = MathF.Pow(10f, targetDb / 20f);

        float peak = replayGainPeak.GetValueOrDefault(1.0f);
        if (peak > 0f && !float.IsNaN(peak) && linear * peak > 1.0f)
        {
            linear = 1.0f / peak;
        }

        return Math.Clamp(linear, 0.05f, 1.0f);
    }
}

public static class WaveformQuantizer
{
    private const byte SILENCE = 8;
    private const float QUIET_PERCENTILE = 0.20f;
    private const float MIN_RANGE = 0.15f;
    private const float MIN_HEIGHT = 0.05f;
    private const float QUIET_HEIGHT = 0.24f;

    public static void GetDisplayBars(ReadOnlySpan<byte> peaks, Span<float> bars)
    {
        if (bars.Length != TrackAudioProfile.WaveformBarCount)
        {
            throw new ArgumentException("Expected one height per waveform bar.", nameof(bars));
        }

        Span<byte> active = stackalloc byte[TrackAudioProfile.WaveformBarCount];
        int count = 0;
        if (peaks.IsEmpty)
        {
            bars.Fill(MIN_HEIGHT);
            return;
        }
        for (int i = 0; i < bars.Length; i++)
        {
            byte value = peaks[i * peaks.Length / bars.Length];
            bars[i] = Math.Max(0, value - SILENCE);
            if (value > SILENCE)
            {
                active[count++] = value;
            }
        }
        if (count == 0)
        {
            bars.Fill(MIN_HEIGHT);
            return;
        }

        active = active[..count];
        active.Sort();
        float peak = active[^1] - SILENCE;
        // Bound the contrast gain so a nearly constant signal cannot amplify one-byte jitter.
        float quiet = active[(int)((count - 1) * QUIET_PERCENTILE)] - SILENCE;
        float knee = Math.Min(quiet, peak * (1f - MIN_RANGE / 2));
        float logRange = MathF.Log(Math.Max(peak / knee, 1f + MIN_RANGE));
        for (int i = 0; i < bars.Length; i++)
        {
            float level = bars[i];
            bars[i] = level <= knee
                ? MIN_HEIGHT + (QUIET_HEIGHT - MIN_HEIGHT) * (level / knee)
                : QUIET_HEIGHT + (1f - QUIET_HEIGHT) * MathF.Log(level / knee) / logRange;
        }
    }

    /// <summary>
    /// Converts raw linear energy buckets into high-contrast perceptual waveform bars [8..255]
    /// using peak-preserving resampling, adaptive quiet-floor stretching, and a power-law dynamic curve
    /// so verse / breakdown / chorus cycles remain clearly distinct even on loudness-mastered tracks.
    /// </summary>
    public static byte[] QuantizeRmsBuckets(ReadOnlySpan<float> rmsBuckets)
    {
        var result = new byte[TrackAudioProfile.WaveformBarCount];
        if (rmsBuckets.IsEmpty)
        {
            Array.Fill(result, (byte)32);
            return result;
        }

        Span<float> resampled = stackalloc float[TrackAudioProfile.WaveformBarCount];
        for (int i = 0; i < TrackAudioProfile.WaveformBarCount; i++)
        {
            float startF = (float)i * rmsBuckets.Length / TrackAudioProfile.WaveformBarCount;
            float endF = (float)(i + 1) * rmsBuckets.Length / TrackAudioProfile.WaveformBarCount;
            int start = Math.Clamp((int)MathF.Floor(startF), 0, rmsBuckets.Length - 1);
            int end = Math.Clamp((int)MathF.Ceiling(endF), start + 1, rmsBuckets.Length);

            float sumSq = 0f;
            float localMax = 0f;
            int count = 0;
            for (int j = start; j < end; j++)
            {
                float v = MathF.Max(0f, rmsBuckets[j]);
                sumSq += v * v;
                if (v > localMax) localMax = v;
                count++;
            }

            float rms = count > 0 ? MathF.Sqrt(sumSq / count) : 0f;
            // Peak-preserving envelope keeps rhythmic hits sharp instead of smearing them flat
            resampled[i] = (rms * 0.65f) + (localMax * 0.35f);
        }

        Span<float> sorted = stackalloc float[TrackAudioProfile.WaveformBarCount];
        resampled.CopyTo(sorted);
        sorted.Sort();

        float referencePeak = MathF.Max(sorted[(int)(TrackAudioProfile.WaveformBarCount * 0.97f)], 1e-5f);
        // Adaptive floor lifts contrast on compressed masters while keeping true silence at minimum height
        float p12 = sorted[(int)(TrackAudioProfile.WaveformBarCount * 0.12f)];
        float quietFloor = MathF.Min(p12 * 0.55f, referencePeak * 0.35f);
        float span = MathF.Max(referencePeak - quietFloor, referencePeak * 0.25f);

        for (int i = 0; i < TrackAudioProfile.WaveformBarCount; i++)
        {
            float v = resampled[i];
            if (v <= referencePeak * 0.015f)
            {
                result[i] = 8;
                continue;
            }

            float linear = Math.Clamp((v - quietFloor) / span, 0f, 1.05f);
            float shaped = MathF.Pow(Math.Clamp(linear, 0f, 1f), 1.22f);
            int byteVal = (int)MathF.Round(8f + shaped * 247f);
            result[i] = (byte)Math.Clamp(byteVal, 8, 255);
        }

        return result;
    }
}
