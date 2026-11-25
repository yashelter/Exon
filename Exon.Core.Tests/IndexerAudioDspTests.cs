using System;
using System.Numerics.Tensors;
using Exon.Core.Domain;
using Exon.Indexer.Audio;
using Exon.Indexer.Ml;
using Xunit;

namespace Exon.Core.Tests;

public sealed class IndexerAudioDspTests
{
    [Fact]
    public void IndexerAnalyzer_ExtractsBpmWaveformReplayGain_AndDistinct128DAcousticEmbeddings()
    {
        const int sr = FfmpegAudioAnalyzer.TargetSampleRate;
        int totalSamples = sr * 12; // 12 seconds

        // Track 1: 120 BPM (2.0 beats/sec) low-bass 110 Hz synth
        var bassTrack = new float[totalSamples];
        for (int n = 0; n < totalSamples; n++)
        {
            float t = (float)n / sr;
            float beatEnv = MathF.Pow(MathF.Abs(MathF.Sin(MathF.PI * 2.0f * t)), 10f); // |sin(2*pi*t)| -> 2 peaks/sec = 120 BPM
            bassTrack[n] = 0.5f * beatEnv * MathF.Sin(2f * MathF.PI * 110f * t);
        }

        // Track 2: Continuous high-frequency 3200 Hz ambient pad
        var padTrack = new float[totalSamples];
        for (int n = 0; n < totalSamples; n++)
        {
            float t = (float)n / sr;
            padTrack[n] = 0.15f * MathF.Sin(2f * MathF.PI * 3200f * t);
        }

        var metricsBass = FfmpegAudioAnalyzer.ComputeMetricsFromSamples(bassTrack);
        var metricsPad = FfmpegAudioAnalyzer.ComputeMetricsFromSamples(padTrack);

        Assert.Equal(TrackAudioProfile.WaveformBarCount, metricsBass.WaveformPeaks.Length);
        Assert.InRange(metricsBass.Bpm, 114f, 126f);
        Assert.InRange(metricsBass.ReplayGainPeak, 0.45f, 0.55f);

        using var embedder = new OnnxGpuEmbedder(onnxModelPath: null, preferGpu: false);
        Half[] embBass = embedder.ComputeEmbedding(bassTrack);
        Half[] embPad = embedder.ComputeEmbedding(padTrack);

        Span<float> fBass = stackalloc float[128];
        Span<float> fPad = stackalloc float[128];
        for (int i = 0; i < 128; i++)
        {
            fBass[i] = (float)embBass[i];
            fPad[i] = (float)embPad[i];
        }

        // Embeddings are unit-normalized and acoustically distinct
        Assert.InRange(TensorPrimitives.Norm(fBass), 0.99f, 1.01f);
        Assert.InRange(TensorPrimitives.Norm(fPad), 0.99f, 1.01f);
        float crossSim = TensorPrimitives.CosineSimilarity(fBass, fPad);
        Assert.True(crossSim < 0.85f, $"Expected distinct embeddings between 110Hz pulse and 3.2kHz pad, got {crossSim}");
    }
}
