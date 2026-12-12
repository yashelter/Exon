using System;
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
    private const int FEATURE_WINDOW_SECONDS = 120;
    private const int READ_BUFFER_BYTES = 65536;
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

        using CancellationTokenRegistration registration = ct.Register(() =>
        {
            try
            {
                proc.Kill();
            }
            catch (InvalidOperationException)
            {
                // FFmpeg may already have exited.
            }
        });
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(ct);
        byte[] buffer = new byte[READ_BUFFER_BYTES];
        float[] samples = new float[TargetSampleRate * FEATURE_WINDOW_SECONDS];
        AudioEnvelope envelope = new();
        int copied = 0;
        int read;
        while ((read = await proc.StandardOutput.BaseStream.ReadAtLeastAsync(
            buffer, buffer.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false)) > 0)
        {
            ReadOnlySpan<float> block = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, read));
            envelope.Append(block);
            int length = Math.Min(block.Length, samples.Length - copied);
            block[..length].CopyTo(samples.AsSpan(copied));
            copied += length;
        }

        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        if (proc.ExitCode != 0 || copied == 0)
        {
            throw new InvalidOperationException($"FFmpeg failed ({proc.ExitCode}) on '{audioFilePath}': {stderr}");
        }

        Array.Resize(ref samples, copied);
        return envelope.Complete(samples);
    }

    public static DecodedAudioMetrics ComputeMetricsFromSamples(float[] samples)
    {
        AudioEnvelope envelope = new();
        envelope.Append(samples);
        return envelope.Complete(samples);
    }

    // Merge adjacent buckets whenever they fill the buffer so the waveform spans even multi-hour sets.
    private sealed class AudioEnvelope
    {
        private const int MAX_BUCKETS = TrackAudioProfile.WaveformBarCount * 8;
        private const float SILENCE_GATE = 0.00316f;
        private const float PRE_EMPHASIS = 0.85f;
        private const float BROADBAND_WEIGHT = 0.52f;
        private readonly double[] _energy = new double[MAX_BUCKETS];
        private readonly double[] _presence = new double[MAX_BUCKETS];
        private int _bucketSamples = 256;
        private int _index;
        private int _filled;
        private float _previous;
        private float _peak;

        public void Append(ReadOnlySpan<float> samples)
        {
            while (!samples.IsEmpty)
            {
                if (_index == MAX_BUCKETS)
                {
                    _index /= 2;
                    _bucketSamples *= 2;
                    for (int i = 0; i < _index; i++)
                    {
                        _energy[i] = _energy[2 * i] + _energy[2 * i + 1];
                        _presence[i] = _presence[2 * i] + _presence[2 * i + 1];
                    }
                    Array.Clear(_energy, _index, _index);
                    Array.Clear(_presence, _index, _index);
                }

                int count = Math.Min(samples.Length, _bucketSamples - _filled);
                ReadOnlySpan<float> slice = samples[..count];
                _energy[_index] += TensorPrimitives.Dot(slice, slice);
                _peak = MathF.Max(_peak, MathF.Abs(TensorPrimitives.MaxMagnitude(slice)));
                double highPass = 0;
                foreach (float sample in slice)
                {
                    float hp = sample - PRE_EMPHASIS * _previous;
                    _previous = sample;
                    highPass += (double)hp * hp;
                }
                _presence[_index] += highPass;
                samples = samples[count..];
                _filled += count;
                if (_filled == _bucketSamples)
                {
                    _index++;
                    _filled = 0;
                }
            }
        }

        public DecodedAudioMetrics Complete(float[] samples)
        {
            if (samples.Length == 0)
            {
                byte[] flat = new byte[TrackAudioProfile.WaveformBarCount];
                Array.Fill(flat, (byte)16);
                return new DecodedAudioMetrics(flat, 120f, 0.5f, 0f, 1.0f, samples);
            }

            float[] visual = new float[_index + (_filled > 0 ? 1 : 0)];
            double total = 0;
            double gated = 0;
            long gatedCount = 0;
            for (int i = 0; i < visual.Length; i++)
            {
                int count = i == _index ? _filled : _bucketSamples;
                float rms = (float)Math.Sqrt(_energy[i] / count);
                float presence = (float)Math.Sqrt(_presence[i] / count);
                visual[i] = BROADBAND_WEIGHT * rms + (1f - BROADBAND_WEIGHT) * presence;
                total += _energy[i];
                if (rms > SILENCE_GATE)
                {
                    gated += _energy[i];
                    gatedCount += count;
                }
            }

            long totalCount = (long)_index * _bucketSamples + _filled;
            double meanRms = Math.Sqrt(gatedCount > 0 ? gated / gatedCount : total / totalCount);
            float lufsApprox = meanRms > 1e-6 ? (float)(20.0 * Math.Log10(meanRms) - 0.691) : -60f;
            float replayGainDb = Math.Clamp(-18.0f - lufsApprox, -18.0f, 15.0f);
            float replayGainPeak = Math.Clamp(_peak, 0.01f, 2.0f);
            float energy = Math.Clamp((lufsApprox + 36f) / 30f, 0f, 1f);
            float bpm = EstimateBpm(samples, TargetSampleRate);
            return new DecodedAudioMetrics(WaveformQuantizer.QuantizeRmsBuckets(visual), bpm,
                energy, replayGainDb, replayGainPeak, samples);
        }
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
