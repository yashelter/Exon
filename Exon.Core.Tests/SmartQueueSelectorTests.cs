using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Exon.Core.Domain;
using Exon.Core.SmartQueue;
using Xunit;

namespace Exon.Core.Tests;

public sealed class SmartQueueSelectorTests
{
    [Fact]
    public void SmartQueue_ConvergesToListenedCluster_AndRepelsEarlySkippedCluster()
    {
        var candidates = new List<TrackDescriptor>();
        var profiles = new Dictionary<string, TrackAudioProfile>();

        // Cluster A (basis dim 0): Synthwave / Electronic
        for (int i = 0; i < 10; i++)
        {
            var tr = MakeTrack($"a{i}", $"Synth Artist {i}", 122f);
            candidates.Add(tr);
            profiles[tr.Id] = MakeBasisProfile(primaryDim: 0, secondaryDim: 1, secWeight: 0.1f * i, bpm: 122f);
        }

        // Cluster B (basis dim 10): Acoustic Folk
        for (int i = 0; i < 10; i++)
        {
            var tr = MakeTrack($"b{i}", $"Folk Artist {i}", 92f);
            candidates.Add(tr);
            profiles[tr.Id] = MakeBasisProfile(primaryDim: 10, secondaryDim: 11, secWeight: 0.1f * i, bpm: 92f);
        }

        var selector = new SmartQueueSelector();

        // 1. User listens to Synth track a0 almost completely (90% of 200s = 180s)
        var outcome1 = selector.RecordTransition(
            candidates[0],
            profiles[candidates[0].Id],
            TimeSpan.FromSeconds(180),
            isManualUserSelectionOfSpecificTrack: false);
        Assert.Equal(ListenEventType.CompletedPlay, outcome1);

        var nextAfterSynth = selector.SelectNextTracks(candidates, profiles, null, candidates[0], count: 5, deterministicSeed: 42);
        Assert.All(nextAfterSynth.Take(4), t => Assert.StartsWith("nav:a", t.Id));

        // 2. Suppose Folk track b0 comes up and user hits Next after 5 seconds -> EarlySkip!
        var outcomeSkip = selector.RecordTransition(
            candidates[10],
            profiles[candidates[10].Id],
            TimeSpan.FromSeconds(5),
            isManualUserSelectionOfSpecificTrack: false);
        Assert.Equal(ListenEventType.EarlySkip, outcomeSkip);

        //Even if we ask for 12 tracks, all remaining Synth tracks should strongly outrank skipped Folk tracks
        var rankedAfterSkip = selector.SelectNextTracks(candidates, profiles, null, candidates[1], count: 12, deterministicSeed: 42);
        Assert.All(rankedAfterSkip.Take(7), t => Assert.StartsWith("nav:a", t.Id));
    }

    [Fact]
    public void ManualTrackSelection_DoesNotPenalizePreviousTrackAsEarlySkip()
    {
        var track = MakeTrack("m1", "Artist M", 128f);
        var profile = MakeBasisProfile(5, 6, 0.2f, 128f);
        var selector = new SmartQueueSelector();

        var ev = selector.RecordTransition(
            track,
            profile,
            TimeSpan.FromSeconds(4),
            isManualUserSelectionOfSpecificTrack: true);

        Assert.Equal(ListenEventType.ManualSwitch, ev);
    }

    [Fact]
    public void SeedFromManualPick_TreatsOutgoingAsCompleted_AndPrioritizesPickedCluster()
    {
        var candidates = new List<TrackDescriptor>();
        var profiles = new Dictionary<string, TrackAudioProfile>();

        // Cluster A (dim 0): Synthwave
        for (int i = 0; i < 6; i++)
        {
            var tr = MakeTrack($"a{i}", $"Synth {i}", 124f);
            candidates.Add(tr);
            profiles[tr.Id] = MakeBasisProfile(primaryDim: 0, secondaryDim: 1, secWeight: 0.08f * i, bpm: 124f);
        }

        // Cluster B (dim 10): Ambient Jazz
        for (int i = 0; i < 6; i++)
        {
            var tr = MakeTrack($"b{i}", $"Jazz {i}", 86f);
            candidates.Add(tr);
            profiles[tr.Id] = MakeBasisProfile(primaryDim: 10, secondaryDim: 11, secWeight: 0.08f * i, bpm: 86f);
        }

        var selector = new SmartQueueSelector();
        selector.SeedFromAnchorTrack(candidates[0], profiles[candidates[0].Id]);

        // User taps a Cluster B track while Cluster A was playing -> outgoing A is treated as completed (not repelled),
        // and B becomes dominant anchor so upcoming Smart Queue immediately shifts to Cluster B.
        selector.SeedFromManualPick(
            pickedTrack: candidates[6],
            pickedProfile: profiles[candidates[6].Id],
            previousTrack: candidates[0],
            previousProfile: profiles[candidates[0].Id]);

        var next = selector.SelectNextTracks(candidates, profiles, null, candidates[6], count: 4, deterministicSeed: 7);

        Assert.All(next, t => Assert.StartsWith("nav:b", t.Id));
        Assert.Equal(0, selector.ActiveSkipRepulsionCount);
        Assert.NotEmpty(selector.InfluenceHistory);
        Assert.Contains(selector.InfluenceHistory, e => e.Kind.Contains("Выбран", StringComparison.Ordinal));
        Assert.Contains(selector.InfluenceHistory, e => e.Kind.Contains("Завершён", StringComparison.Ordinal));
        Assert.All(next, t => Assert.True(selector.LastScores.ContainsKey(t.Id)));
    }

    [Fact]
    public void SmartQueue_10000TracksSelection_CompletesInMilliseconds()
    {
        const int count = 10_000;
        var candidates = new List<TrackDescriptor>(count);
        var profiles = new Dictionary<string, TrackAudioProfile>(count, StringComparer.Ordinal);
        var wf = new byte[TrackAudioProfile.WaveformBarCount];

        for (int i = 0; i < count; i++)
        {
            var tr = MakeTrack($"perf{i}", $"Artist {i % 400}", 120f);
            candidates.Add(tr);

            var emb = new Half[TrackAudioProfile.EmbeddingDimensions];
            emb[i % 128] = (Half)0.8f;
            emb[(i * 7) % 128] = (Half)0.6f;
            profiles[tr.Id] = new TrackAudioProfile(wf, emb, 120f, 0.7f, -5f, 0.98f);
        }

        var selector = new SmartQueueSelector();
        selector.SeedFromAnchorTrack(candidates[0], profiles[candidates[0].Id]);

        // Warm-up JIT
        _ = selector.SelectNextTracks(candidates, profiles, null, candidates[0], count: 15, deterministicSeed: 1);

        var sw = Stopwatch.StartNew();
        var top = selector.SelectNextTracks(candidates, profiles, null, candidates[0], count: 20, deterministicSeed: 7);
        sw.Stop();

        Assert.Equal(20, top.Count);
        Assert.True(sw.ElapsedMilliseconds < 150, $"Expected fast SIMD selection, took {sw.ElapsedMilliseconds} ms");
    }

    private static TrackDescriptor MakeTrack(string extId, string artist, float bpm) => new(
        Id: TrackDescriptor.MakeId(MediaSection.Navidrome, extId),
        Section: MediaSection.Navidrome,
        ExternalId: extId,
        Title: $"Song {extId}",
        Artist: artist,
        Album: "Album",
        Duration: TimeSpan.FromSeconds(200),
        Codec: "flac",
        BitrateKbps: 1100,
        SampleRateHz: 44100,
        BitDepth: 16,
        IsFavorite: false,
        PlayCount: 0,
        ReplayGainTrackDb: -5f,
        ReplayGainPeak: 0.95f,
        LocalFilePath: null);

    private static TrackAudioProfile MakeBasisProfile(int primaryDim, int secondaryDim, float secWeight, float bpm)
    {
        var wf = new byte[TrackAudioProfile.WaveformBarCount];
        Array.Fill(wf, (byte)120);
        Span<float> v = stackalloc float[TrackAudioProfile.EmbeddingDimensions];
        v[primaryDim] = 1.0f;
        v[secondaryDim] = secWeight;
        SmartQueueSelector.NormalizeInPlace(v);

        var half = new Half[TrackAudioProfile.EmbeddingDimensions];
        for (int i = 0; i < half.Length; i++)
            half[i] = (Half)v[i];

        return new TrackAudioProfile(wf, half, bpm, 0.65f, -5f, 0.95f);
    }
}
