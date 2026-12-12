using System;
using System.Collections.Generic;
using System.IO;
using Exon.Core.Domain;
using Xunit;

namespace Exon.Core.Tests;

public sealed class ProfileAndReplayGainTests
{
    [Fact]
    public void DisplayBars_SeparateDensePeaksWithoutMovingThem()
    {
        byte[] peaks = new byte[TrackAudioProfile.WaveformBarCount];
        Array.Fill(peaks, (byte)220);
        for (int i = 1; i < peaks.Length; i += 2)
        {
            peaks[i] = 245;
        }
        float[] bars = new float[peaks.Length];
        WaveformQuantizer.GetDisplayBars(peaks, bars);
        Assert.True(bars[1] - bars[0] > 0.4f);
        for (int i = 0; i < bars.Length; i++)
        {
            Assert.Equal(bars[i % 2], bars[i]);
        }
    }

    [Fact]
    public void DisplayBars_KeepQuietDetailsAndIsolatedHits()
    {
        byte[] peaks = new byte[TrackAudioProfile.WaveformBarCount];
        float[] bars = new float[peaks.Length];
        WaveformQuantizer.GetDisplayBars(peaks, bars);
        Assert.All(bars, height => Assert.InRange(height, 0f, 0.1f));

        Array.Fill(peaks, (byte)200);
        peaks[0] = 8;
        peaks[1] = 30;
        peaks[2] = 70;
        peaks[^1] = 255;
        WaveformQuantizer.GetDisplayBars(peaks, bars);
        Assert.All(bars, height => Assert.InRange(height, 0f, 1f));
        Assert.True(bars[0] < bars[1] && bars[1] < bars[2] && bars[2] < bars[3]);
        Assert.True(bars[^1] > bars[^2]);
    }

    [Fact]
    public void TrackAudioProfile_BinaryRoundTrip_PreservesExact432BytePayload()
    {
        var waveform = new byte[TrackAudioProfile.WaveformBarCount];
        for (int i = 0; i < waveform.Length; i++)
            waveform[i] = (byte)(8 + (i % 240));

        var emb = new Half[TrackAudioProfile.EmbeddingDimensions];
        for (int i = 0; i < emb.Length; i++)
            emb[i] = (Half)MathF.Sin(i * 0.1f);

        var original = new TrackAudioProfile(
            waveform,
            emb,
            bpm: 128.5f,
            energy: 0.82f,
            replayGainDb: -6.45f,
            replayGainPeak: 0.985f);

        byte[] bytes = original.ToBytes();
        Assert.Equal(TrackAudioProfile.BinaryPayloadBytes, bytes.Length);
        Assert.Equal(432, bytes.Length);

        var restored = TrackAudioProfile.FromBytes(bytes);
        Assert.Equal(original.WaveformPeaks, restored.WaveformPeaks);
        Assert.Equal(original.Embedding, restored.Embedding);
        Assert.Equal(128.5f, restored.Bpm, precision: 3);
        Assert.Equal(0.82f, restored.Energy, precision: 3);
        Assert.Equal(-6.45f, restored.ReplayGainDb, precision: 3);
        Assert.Equal(0.985f, restored.ReplayGainPeak, precision: 3);
        Assert.True(restored.HasEmbedding);
    }

    [Fact]
    public void DeltaBatchStream_RoundTripsMultipleProfilesAndMetadata()
    {
        var list = new List<(string SubsonicId, string MatchFingerprint, long Version, TrackAudioProfile Profile)>();
        for (int k = 1; k <= 25; k++)
        {
            var wf = new byte[TrackAudioProfile.WaveformBarCount];
            Array.Fill(wf, (byte)(k * 5));
            var emb = new Half[TrackAudioProfile.EmbeddingDimensions];
            emb[k % TrackAudioProfile.EmbeddingDimensions] = (Half)1.0f;

            list.Add((
                $"song-{k}",
                $"path:artist/album/track{k}.flac",
                k,
                new TrackAudioProfile(wf, emb, 110f + k, 0.5f, -4.2f, 0.95f)));
        }

        using var ms = new MemoryStream();
        TrackAudioProfile.WriteDeltaBatch(ms, latestVersion: 25, list);

        ms.Position = 0;
        var (ver, parsed) = TrackAudioProfile.ReadDeltaBatch(ms);

        Assert.Equal(25, ver);
        Assert.Equal(25, parsed.Count);
        Assert.Equal("song-17", parsed[16].SubsonicId);
        Assert.Equal("path:artist/album/track17.flac", parsed[16].MatchFingerprint);
        Assert.Equal(17, parsed[16].Version);
        Assert.Equal((byte)85, parsed[16].Profile.WaveformPeaks[0]);
    }

    [Fact]
    public void ReplayGainCalculator_PreventsDigitalClippingAndRespectsBypass()
    {
        // Bypass returns unity 1.0f
        Assert.Equal(1.0f, ReplayGainCalculator.CalculateLinearVolume(-8.0f, 1.0f, enableReplayGain: false));

        // -6 dB attenuation -> ~0.501187f
        float attenuated = ReplayGainCalculator.CalculateLinearVolume(-6.0f, 0.99f);
        Assert.InRange(attenuated, 0.49f, 0.51f);

        // Positive +8 dB gain on a hot peak (0.8f) MUST clamp to 1.0 / 0.8 = 1.25 -> clamped to <= 1.0f max volume
        // Specifically with peak = 1.25f (true peak > 1.0), linear * peak <= 1.0 forces linear <= 0.80f!
        float protectedGain = ReplayGainCalculator.CalculateLinearVolume(+6.0f, replayGainPeak: 1.25f);
        Assert.Equal(0.80f, protectedGain, precision: 3);
    }

    [Fact]
    public void WaveformQuantizer_ProducesContrastBetweenQuietIntroAndLoudDrop()
    {
        var rms = new float[320];
        for (int i = 0; i < 80; i++) rms[i] = 0.02f;   // Quiet intro
        for (int i = 80; i < 240; i++) rms[i] = 0.65f; // Loud main section
        for (int i = 240; i < 320; i++) rms[i] = 0.01f; // Fade out

        byte[] bars = WaveformQuantizer.QuantizeRmsBuckets(rms);
        Assert.Equal(TrackAudioProfile.WaveformBarCount, bars.Length);
        Assert.True(bars[10] < 110, $"Expected quiet intro bar < 110, got {bars[10]}");
        Assert.True(bars[80] > 235, $"Expected loud chorus bar > 235, got {bars[80]}");
    }

    [Fact]
    public void WaveformQuantizer_SeparatesModernCompressedVerseFromChorus()
    {
        // Simulates a modern loudness-mastered track where verse is only -6 dB (0.32) vs chorus (0.64)
        var rms = new float[320];
        for (int i = 0; i < 40; i++) rms[i] = 0.15f;    // Intro
        for (int i = 40; i < 120; i++) rms[i] = 0.32f;  // Verse (-6 dB)
        for (int i = 120; i < 200; i++) rms[i] = 0.64f; // Chorus (0 dB)
        for (int i = 200; i < 260; i++) rms[i] = 0.28f; // Breakdown
        for (int i = 260; i < 320; i++) rms[i] = 0.65f; // Final drop

        byte[] bars = WaveformQuantizer.QuantizeRmsBuckets(rms);
        Assert.True(bars[40] < 130, $"Expected -6 dB verse bar < 130 for clear cycle contrast, got {bars[40]}");
        Assert.True(bars[80] > 235, $"Expected chorus bar > 235, got {bars[80]}");
        Assert.True(bars[80] - bars[40] > 110, $"Expected strong visual gap (>110) between chorus and verse, got {bars[80] - bars[40]}");
    }
}
