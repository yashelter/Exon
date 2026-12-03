using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Exon.Core.Domain;

namespace Exon.Indexer.Audio;

public sealed record DecodedAudioMetrics(
    byte[] WaveformPeaks,
    float Bpm,
    float Energy,
    float ReplayGainDb,
    float ReplayGainPeak,
    float[] Mono16kSamples);

/// <summary>
/// Streams decoded float32 PCM from FFmpeg over stdout pipe without writing temp files.
/// Extracts 160-bar perceptual waveform, BPM, RMS energy, ReplayGain (ITU-R BS.1770 approximation),
/// and 16 kHz mono samples for GPU ONNX embedding extraction.
/// </summary>
public sealed class FfmpegAudioAnalyzer
{
    public const int TargetSampleRate = 16_000;
    private readonly string _ffmpegExecutable;

    public FfmpegAudioAnalyzer(string ffmpegExecutable = "ffmpeg")
    {
        _ffmpegExecutable = ffmpegExecutable;
    }

    public async Task<DecodedAudioMetrics> AnalyzeFileAsync(string audioFilePath, CancellationToken ct = default)
    {
        if (!File.Exists(audioFilePath))
            throw new FileNotFoundException("Audio file not found.", audioFilePath);

        var psi = new ProcessStartInfo
        {
            FileName = _ffmpegExecutable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(audioFilePath);
        psi.ArgumentList.Add("-vn");
        psi.ArgumentList.Add("-ac");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-ar");
        psi.ArgumentList.Add("16000");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("f32le");
        psi.ArgumentList.Add("pipe:1");

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start ffmpeg process. Make sure ffmpeg is in PATH.");

        // Drain stderr asynchronously so pipe never deadlocks
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        using var ms = new MemoryStream(capacity: 16_000 * 4 * 180);
        await proc.StandardOutput.BaseStream.CopyToAsync(ms, 65536, ct).ConfigureAwait(false);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);

        string stderr = await stderrTask.ConfigureAwait(false);
        if (proc.ExitCode != 0 && ms.Length == 0)
        {
            throw new InvalidOperationException($"FFmpeg failed ({proc.ExitCode}) on '{audioFilePath}': {stderr}");
        }

        int sampleCount = (int)(ms.Length / sizeof(float));
        var samples = new float[sampleCount];
        if (sampleCount > 0)
        {
            Buffer.BlockCopy(ms.GetBuffer(), 0, samples, 0, sampleCount * sizeof(float));
        }

        return ComputeMetricsFromSamples(samples);
    }

    public static DecodedAudioMetrics ComputeMetricsFromSamples(float[] samples)
    {
        if (samples.Length == 0)
        {
            var flat = new byte[TrackAudioProfile.WaveformBarCount];
            Array.Fill(flat, (byte)16);
            return new DecodedAudioMetrics(flat, 120f, 0.5f, 0f, 1.0f, samples);
        }

        // 1. Fine RMS buckets (640 buckets):
        //    - rmsBuckets: raw broadband RMS (exact for ReplayGain / LUFS calculation)
        //    - visualBuckets: presence-weighted blend (broadband + high-pass pre-emphasis)
        //      so vocal entries, percussion, and chorus/drop cycles stand out over flat sub-bass.
        int fineBucketCount = Math.Min(640, Math.Max(1, samples.Length / 256));
        var rmsBuckets = new float[fineBucketCount];
        var visualBuckets = new float[fineBucketCount];
        float globalPeak = 0f;
        double globalSumSq = 0.0;
        float prevSample = 0f;

        for (int b = 0; b < fineBucketCount; b++)
        {
            int start = (int)((long)b * samples.Length / fineBucketCount);
            int end = (int)((long)(b + 1) * samples.Length / fineBucketCount);
            int len = end - start;
            if (len <= 0)
                continue;

            ReadOnlySpan<float> slice = samples.AsSpan(start, len);
            float dot = TensorPrimitives.Dot(slice, slice);
            float broadbandRms = MathF.Sqrt(MathF.Max(0f, dot / len));
            rmsBuckets[b] = broadbandRms;
            globalSumSq += dot;

            // 1-pole pre-emphasis (y = x[n] - 0.85 * x[n-1]) emphasizes >500 Hz musical dynamics
            double preSumSq = 0.0;
            for (int s = 0; s < len; s++)
            {
                float cur = slice[s];
                float hp = cur - (0.85f * prevSample);
                prevSample = cur;
                preSumSq += (double)hp * hp;
            }
            float preRms = (float)Math.Sqrt(preSumSq / len);
            visualBuckets[b] = (broadbandRms * 0.52f) + (preRms * 0.48f);

            float sliceMax = TensorPrimitives.MaxMagnitude(slice);
            if (sliceMax > globalPeak)
                globalPeak = sliceMax;
        }

        byte[] waveform = WaveformQuantizer.QuantizeRmsBuckets(visualBuckets);

        // 2. Integrated loudness & ReplayGain (-18 dBFS target with silence gating)
        double gatedSumSq = 0.0;
        int gatedBuckets = 0;
        for (int b = 0; b < fineBucketCount; b++)
        {
            if (rmsBuckets[b] > 0.00316f) // > -50 dBFS gate
            {
                gatedSumSq += (double)rmsBuckets[b] * rmsBuckets[b];
                gatedBuckets++;
            }
        }

        double meanRms = gatedBuckets > 0
            ? Math.Sqrt(gatedSumSq / gatedBuckets)
            : Math.Sqrt(globalSumSq / Math.Max(1, samples.Length));

        float lufsApprox = meanRms > 1e-6 ? (float)(20.0 * Math.Log10(meanRms) - 0.691) : -60f;
        float replayGainDb = Math.Clamp(-18.0f - lufsApprox, -18.0f, 15.0f);
        float replayGainPeak = Math.Clamp(globalPeak, 0.01f, 2.0f);

        // Normalized perceptual energy [0..1]
        float energy = Math.Clamp((lufsApprox + 36f) / 30f, 0f, 1f);

        // 3. Tempo (BPM) estimation via onset flux autocorrelation (60..180 BPM)
        float bpm = EstimateBpm(samples, TargetSampleRate);

        return new DecodedAudioMetrics(waveform, bpm, energy, replayGainDb, replayGainPeak, samples);
    }

    private static float EstimateBpm(ReadOnlySpan<float> samples, int sampleRate)
    {
        const int hop = 256; // 62.5 Hz envelope frame rate at 16 kHz
        int frames = samples.Length / hop;
        if (frames < 250)
            return 120f;

        // Analyze middle 60 seconds max for speed
        int maxFrames = Math.Min(frames, (sampleRate * 60) / hop);
        int startFrame = (frames - maxFrames) / 2;

        var onset = new float[maxFrames];
        float prevEnergy = 0f;
        float meanOnset = 0f;
        for (int f = 0; f < maxFrames; f++)
        {
            var win = samples.Slice((startFrame + f) * hop, hop);
            float e = MathF.Sqrt(TensorPrimitives.Dot(win, win) / hop);
            float flux = MathF.Max(0f, e - prevEnergy);
            onset[f] = flux;
            meanOnset += flux;
            prevEnergy = e;
        }

        meanOnset /= maxFrames;
        for (int f = 0; f < maxFrames; f++)
        {
            onset[f] -= meanOnset;
        }

        float frameRate = (float)sampleRate / hop;
        int minLag = (int)MathF.Round(frameRate * 60f / 185f); // ~185 BPM
        int maxLag = Math.Min(maxFrames / 2, (int)MathF.Round(frameRate * 60f / 62f)); // ~62 BPM

        float bestCorr = -1f;
        int bestLag = (int)MathF.Round(frameRate * 60f / 120f);
        ReadOnlySpan<float> onsetSpan = onset;

        for (int lag = minLag; lag <= maxLag; lag++)
        {
            int len = maxFrames - lag;
            float corr = TensorPrimitives.Dot(onsetSpan[..len], onsetSpan.Slice(lag, len)) / len;
            // Gentle perceptual prior around 120 BPM
            float bpmCandidate = 60f * frameRate / lag;
            float prior = 1.0f - 0.12f * MathF.Abs(MathF.Log2(bpmCandidate / 120f));
            float weighted = corr * prior;
            if (weighted > bestCorr)
            {
                bestCorr = weighted;
                bestLag = lag;
            }
        }

        return Math.Clamp(60f * frameRate / bestLag, 60f, 185f);
    }
}
