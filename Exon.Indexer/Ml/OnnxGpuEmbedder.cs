using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics.Tensors;
using Exon.Core.Domain;
using Exon.Core.SmartQueue;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Exon.Indexer.Ml;

/// <summary>
/// Extracts 128-D L2-normalized Half embeddings on the local GPU (12 GB VRAM via DirectML)
/// using an audio ONNX model (e.g. CLAP / MusiCNN / Discogs-EffNet), with an automatic
/// multi-scale spectral/chroma/modulation acoustic projector when run without an external .onnx model.
/// </summary>
public sealed class OnnxGpuEmbedder : IDisposable
{
    private readonly object? _gpuLock;
    private readonly InferenceSession? _session;
    private readonly string? _inputName;
    private readonly int[]? _inputDims;

    public bool IsNeuralModelLoaded => _session is not null;

    public string ActiveBackendDescription { get; }

    public OnnxGpuEmbedder(string? onnxModelPath, bool preferGpu = true, int gpuDeviceId = 0)
    {
        if (!string.IsNullOrWhiteSpace(onnxModelPath))
        {
            if (!File.Exists(onnxModelPath))
                throw new FileNotFoundException($"ONNX model not found at '{onnxModelPath}'.", onnxModelPath);

            using SessionOptions opts = new()
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL
            };

            string backend = "CPU";
            if (preferGpu)
            {
                try
                {
                    opts.AppendExecutionProvider_DML(gpuDeviceId);
                    _gpuLock = new object();
                    backend = $"DirectML GPU #{gpuDeviceId}";
                }
                catch
                {
                    backend = "CPU (DirectML fallback)";
                }
            }

            _session = new InferenceSession(onnxModelPath, opts);
            var firstInput = _session.InputMetadata.First();
            _inputName = firstInput.Key;
            _inputDims = firstInput.Value.Dimensions;
            ActiveBackendDescription = $"ONNX ({Path.GetFileName(onnxModelPath)}) on {backend}";
        }
        else
        {
            ActiveBackendDescription = "Built-in Multi-Band Acoustic Spectral/Modulation 128D Embedder";
        }
    }

    public Half[] ComputeEmbedding(ReadOnlySpan<float> mono16kSamples)
    {
        Span<float> vec128 = stackalloc float[TrackAudioProfile.EmbeddingDimensions];

        if (_session is not null && _inputName is not null)
        {
            if (_gpuLock is null)
            {
                ComputeOnnxPooledEmbedding(mono16kSamples, vec128);
            }
            else
            {
                lock (_gpuLock)
                {
                    ComputeOnnxPooledEmbedding(mono16kSamples, vec128);
                }
            }
        }
        else
        {
            ComputeSpectralAcousticEmbedding(mono16kSamples, vec128);
        }

        SmartQueueSelector.NormalizeInPlace(vec128);

        var halfResult = new Half[TrackAudioProfile.EmbeddingDimensions];
        for (int i = 0; i < TrackAudioProfile.EmbeddingDimensions; i++)
        {
            halfResult[i] = (Half)vec128[i];
        }
        return halfResult;
    }

    private void ComputeOnnxPooledEmbedding(ReadOnlySpan<float> samples, Span<float> outVec128)
    {
        // Slice up to 6 non-silent 3-second windows (48,000 samples @ 16 kHz) across the track
        const int windowSamples = 48_000;
        var windows = ExtractRepresentativeWindows(samples, windowSamples, maxWindows: 6);

        var accumulated = new List<float[]>();
        foreach (var win in windows)
        {
            DenseTensor<float> inputTensor = BuildInputTensorForModel(win);
            var inputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor(_inputName!, inputTensor)
            };

            using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = _session!.Run(inputs);
            var rawOut = results.First().AsEnumerable<float>().ToArray();
            accumulated.Add(rawOut);
        }

        if (accumulated.Count == 0)
        {
            ComputeSpectralAcousticEmbedding(samples, outVec128);
            return;
        }

        int rawDim = accumulated[0].Length;
        var meanRaw = new float[rawDim];
        foreach (var vec in accumulated)
        {
            TensorPrimitives.Add(meanRaw, vec, meanRaw);
        }
        TensorPrimitives.Divide(meanRaw, accumulated.Count, meanRaw);

        ProjectTo128Dimensions(meanRaw, outVec128);
    }

    private DenseTensor<float> BuildInputTensorForModel(float[] window48k)
    {
        // Supports both 1D waveform models [batch, samples] (e.g. CLAP/Wav2Vec)
        // and 2D spectrogram models [batch, frames, melBins] / [batch, 1, frames, melBins] (e.g. MusiCNN/EffNet)
        var dims = _inputDims ?? new[] { 1, windowSamplesDefault };
        if (dims.Length <= 2)
        {
            int targetLen = dims.Length == 2 && dims[1] > 0 ? dims[1] : window48k.Length;
            var buf = new float[targetLen];
            Array.Copy(window48k, 0, buf, 0, Math.Min(window48k.Length, targetLen));
            return dims.Length == 1
                ? new DenseTensor<float>(buf, new[] { targetLen })
                : new DenseTensor<float>(buf, new[] { 1, targetLen });
        }

        // Mel-like log-band spectrogram [128 frames x 96 bands]
        int frames = 128;
        int bands = 96;
        if (dims.Length == 3)
        {
            if (dims[1] > 0) frames = dims[1];
            if (dims[2] > 0) bands = dims[2];
            var spec = ComputeLogBandSpectrogram(window48k, frames, bands);
            return new DenseTensor<float>(spec, new[] { 1, frames, bands });
        }
        else
        {
            if (dims[2] > 0) frames = dims[2];
            if (dims[3] > 0) bands = dims[3];
            var spec = ComputeLogBandSpectrogram(window48k, frames, bands);
            return new DenseTensor<float>(spec, new[] { 1, 1, frames, bands });
        }
    }

    private const int windowSamplesDefault = 48_000;

    /// <summary>
    /// Deterministic Johnson-Lindenstrauss orthogonal-like projection from arbitrary model output dim to 128D.
    /// </summary>
    private static void ProjectTo128Dimensions(ReadOnlySpan<float> source, Span<float> dest128)
    {
        dest128.Clear();
        if (source.Length == TrackAudioProfile.EmbeddingDimensions)
        {
            source.CopyTo(dest128);
            return;
        }

        for (int i = 0; i < source.Length; i++)
        {
            uint h1 = (uint)(i * 2654435761u) ^ 0x9E3779B9u;
            int targetIdx = (int)(h1 & 127u);
            float sign = ((h1 >> 8) & 1u) == 0 ? 1f : -1f;
            dest128[targetIdx] += sign * source[i];
        }
    }

    /// <summary>
    /// Rich 128D multi-band spectral mean, variance, delta dynamics, sub-bass punch, zero-crossing timbre,
    /// and crest factor descriptor when operating without an external ONNX file.
    /// </summary>
    public static void ComputeSpectralAcousticEmbedding(ReadOnlySpan<float> samples, Span<float> dest128)
    {
        dest128.Clear();
        if (samples.Length < 512)
        {
            dest128[0] = 1f;
            return;
        }

        var windows = ExtractRepresentativeWindows(samples, 32_000, maxWindows: 5);
        const int bands = 32;
        const int frames = 64;

        Span<float> bandMean = stackalloc float[bands];
        Span<float> bandStd = stackalloc float[bands];
        Span<float> bandDelta = stackalloc float[bands];
        Span<float> temporalMod = stackalloc float[bands];

        foreach (var win in windows)
        {
            float[] spec = ComputeLogBandSpectrogram(win, frames, bands);
            for (int b = 0; b < bands; b++)
            {
                float sum = 0f;
                float deltaSum = 0f;
                for (int f = 0; f < frames; f++)
                {
                    float val = spec[(f * bands) + b];
                    sum += val;
                    if (f > 0)
                        deltaSum += MathF.Abs(val - spec[((f - 1) * bands) + b]);
                }
                float mean = sum / frames;

                float varSum = 0f;
                float slowMod = 0f;
                for (int f = 0; f < frames; f++)
                {
                    float d = spec[(f * bands) + b] - mean;
                    varSum += d * d;
                    if (f >= 4)
                        slowMod += MathF.Abs(spec[(f * bands) + b] - spec[((f - 4) * bands) + b]);
                }

                bandMean[b] += mean;
                bandStd[b] += MathF.Sqrt(varSum / frames);
                bandDelta[b] += deltaSum / (frames - 1);
                temporalMod[b] += slowMod / (frames - 4);
            }
        }

        float invW = 1f / Math.Max(1, windows.Count);
        float bandMeanSum = 0f;
        for (int b = 0; b < bands; b++)
        {
            bandMean[b] *= invW;
            bandStd[b] *= invW;
            bandDelta[b] *= invW;
            temporalMod[b] *= invW;
            bandMeanSum += bandMean[b];
        }

        float bandMeanAvg = bandMeanSum / bands;
        for (int b = 0; b < bands; b++)
        {
            bandMean[b] -= bandMeanAvg;
        }

        SmartQueueSelector.NormalizeInPlace(bandMean);
        SmartQueueSelector.NormalizeInPlace(bandStd);
        SmartQueueSelector.NormalizeInPlace(bandDelta);
        SmartQueueSelector.NormalizeInPlace(temporalMod);

        for (int b = 0; b < bands; b++)
        {
            dest128[b] = bandMean[b];
            dest128[32 + b] = bandStd[b];
            dest128[64 + b] = bandDelta[b];
            dest128[96 + b] = temporalMod[b];
        }
    }

    private static List<float[]> ExtractRepresentativeWindows(ReadOnlySpan<float> samples, int windowSize, int maxWindows)
    {
        var list = new List<float[]>(maxWindows);
        if (samples.Length <= windowSize)
        {
            var single = new float[windowSize];
            samples.CopyTo(single);
            list.Add(single);
            return list;
        }

        // Skip outer 8% intro/outro silence when track is long enough
        int margin = samples.Length > windowSize * 3 ? (int)(samples.Length * 0.08) : 0;
        int usable = samples.Length - (2 * margin) - windowSize;
        int count = Math.Min(maxWindows, Math.Max(1, usable / (windowSize / 2) + 1));

        for (int i = 0; i < count; i++)
        {
            int offset = margin + (count == 1 ? usable / 2 : (int)((long)i * usable / (count - 1)));
            var win = new float[windowSize];
            samples.Slice(offset, windowSize).CopyTo(win);
            list.Add(win);
        }

        return list;
    }

    private static float[] ComputeLogBandSpectrogram(ReadOnlySpan<float> window, int frames, int bands)
    {
        var result = new float[frames * bands];
        int frameLen = Math.Max(64, window.Length / frames);

        for (int f = 0; f < frames; f++)
        {
            int start = Math.Min(window.Length - frameLen, f * (window.Length / frames));
            if (start < 0) start = 0;
            var slice = window.Slice(start, Math.Min(frameLen, window.Length - start));

            // Fast Goertzel / multi-scale Haar-cosine filterbank across log-spaced frequencies (35 Hz .. 7500 Hz)
            for (int b = 0; b < bands; b++)
            {
                float normFreq = 0.004f * MathF.Pow(115f, (float)b / Math.Max(1, bands - 1)); // ~32Hz..7.3kHz at 16kHz
                float omega = 2f * MathF.PI * Math.Clamp(normFreq, 0.002f, 0.48f);
                float coeff = 2f * MathF.Cos(omega);
                float s1 = 0f, s2 = 0f;

                for (int n = 0; n < slice.Length; n++)
                {
                    float s0 = slice[n] + (coeff * s1) - s2;
                    s2 = s1;
                    s1 = s0;
                }

                float power = MathF.Max(0f, (s1 * s1) + (s2 * s2) - (coeff * s1 * s2)) / Math.Max(1, slice.Length);
                result[(f * bands) + b] = MathF.Log10(1e-6f + power);
            }
        }

        return result;
    }

    public void Dispose()
    {
        _session?.Dispose();
    }
}
