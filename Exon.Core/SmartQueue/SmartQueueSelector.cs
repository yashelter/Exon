using System;
using System.Collections.Generic;
using System.Numerics.Tensors;
using Exon.Core.Domain;

namespace Exon.Core.SmartQueue;

/// <summary>
/// Real-time hardware SIMD adaptive smart queue selector.
/// Tracks session taste drift from completed plays and repels candidate tracks away from early-skipped regions,
/// while distinguishing intentional manual track picks from negative skips.
/// </summary>
public sealed class SmartQueueSelector
{
    private const int Dimensions = TrackAudioProfile.EmbeddingDimensions;
    private const int MaxNegativeSkips = 8;
    private const int RecentTrackHistoryLimit = 40;
    private const int RecentArtistCooldownLimit = 3;

    private readonly float[] _sessionVector = new float[Dimensions];
    private readonly List<(float[] Vector, float Weight)> _negativeSkipVectors = new(MaxNegativeSkips);
    private readonly Queue<string> _recentTrackQueue = new(RecentTrackHistoryLimit);
    private readonly HashSet<string> _recentTrackSet = new(StringComparer.Ordinal);
    private readonly Queue<string> _recentArtists = new(RecentArtistCooldownLimit);

    private bool _hasSessionVector;

    public bool HasActiveSessionVector => _hasSessionVector;

    public ReadOnlySpan<float> SessionVector => _sessionVector;

    /// <summary>
    /// Classifies a track transition and updates the session vector accordingly.
    /// Returns the classified event type (CompletedPlay, EarlySkip, or ManualSwitch).
    /// </summary>
    public ListenEventType RecordTransition(
        TrackDescriptor? previousTrack,
        TrackAudioProfile? previousProfile,
        TimeSpan listenedDuration,
        bool isManualUserSelectionOfSpecificTrack)
    {
        if (previousTrack is null)
            return ListenEventType.ManualSwitch;

        RememberPlayedTrack(previousTrack);

        double totalSec = Math.Max(previousTrack.Duration.TotalSeconds, 1.0);
        double listenedSec = Math.Max(listenedDuration.TotalSeconds, 0.0);
        double ratio = listenedSec / totalSec;

        // Completed listen (>= 65% or >= 180 seconds on long tracks)
        if (ratio >= 0.65 || listenedSec >= 180.0)
        {
            if (previousProfile is { HasEmbedding: true })
            {
                Span<float> trackVec = stackalloc float[Dimensions];
                previousProfile.UnpackEmbeddingToFloat(trackVec);
                NormalizeInPlace(trackVec);
                BlendIntoSessionVector(trackVec, alpha: _hasSessionVector ? 0.28f : 1.0f);
                DecaySkipPenalties(0.85f);
            }

            return ListenEventType.CompletedPlay;
        }

        // Manual user tap on a specific new song resets/nudges anchor without penalizing previous track as a skip
        if (isManualUserSelectionOfSpecificTrack)
        {
            return ListenEventType.ManualSwitch;
        }

        // Early skip via Next button (< 20 seconds or < 18% of track)
        if (listenedSec < 20.0 || ratio < 0.18)
        {
            if (previousProfile is { HasEmbedding: true })
            {
                var skipVec = new float[Dimensions];
                previousProfile.UnpackEmbeddingToFloat(skipVec);
                NormalizeInPlace(skipVec);

                DecaySkipPenalties(0.90f);
                if (_negativeSkipVectors.Count >= MaxNegativeSkips)
                    _negativeSkipVectors.RemoveAt(0);

                _negativeSkipVectors.Add((skipVec, 1.0f));
            }

            return ListenEventType.EarlySkip;
        }

        return ListenEventType.ManualSwitch;
    }

    /// <summary>
    /// Seeds or nudges the session vector when the user explicitly taps a track to start smart playback.
    /// </summary>
    public void SeedFromAnchorTrack(TrackDescriptor anchorTrack, TrackAudioProfile? anchorProfile)
    {
        RememberPlayedTrack(anchorTrack);
        if (anchorProfile is { HasEmbedding: true })
        {
            Span<float> vec = stackalloc float[Dimensions];
            anchorProfile.UnpackEmbeddingToFloat(vec);
            NormalizeInPlace(vec);
            BlendIntoSessionVector(vec, alpha: _hasSessionVector ? 0.55f : 1.0f);
        }
    }

    public void ResetSession()
    {
        Array.Clear(_sessionVector);
        _hasSessionVector = false;
        _negativeSkipVectors.Clear();
        _recentTrackQueue.Clear();
        _recentTrackSet.Clear();
        _recentArtists.Clear();
    }

    /// <summary>
    /// Selects the top ordered next tracks from the candidate pool in under 1 ms for 10,000 tracks.
    /// </summary>
    public List<TrackDescriptor> SelectNextTracks(
        IReadOnlyList<TrackDescriptor> candidates,
        IReadOnlyDictionary<string, TrackAudioProfile> profiles,
        IReadOnlyDictionary<string, UserTrackAffinity>? affinities,
        TrackDescriptor? currentTrack,
        int count = 10,
        int deterministicSeed = 0)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(profiles);

        if (candidates.Count == 0 || count <= 0)
            return new List<TrackDescriptor>();

        TrackAudioProfile? currentProfile = null;
        Span<float> currentVec = stackalloc float[Dimensions];
        bool hasCurrentVec = false;

        if (currentTrack is not null &&
            profiles.TryGetValue(currentTrack.Id, out currentProfile) &&
            currentProfile.HasEmbedding)
        {
            currentProfile.UnpackEmbeddingToFloat(currentVec);
            NormalizeInPlace(currentVec);
            hasCurrentVec = true;

            if (!_hasSessionVector)
                BlendIntoSessionVector(currentVec, 1.0f);
        }

        var rng = deterministicSeed == 0 ? Random.Shared : new Random(deterministicSeed);
        var scored = new List<(TrackDescriptor Track, float Score)>(candidates.Count);
        Span<float> candidateVec = stackalloc float[Dimensions];

        for (int i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (currentTrack is not null && candidate.Id == currentTrack.Id)
                continue;

            bool isRecentlyPlayed = _recentTrackSet.Contains(candidate.Id);
            if (isRecentlyPlayed && candidates.Count > count + _recentTrackSet.Count)
                continue;

            float score = 0f;

            if (profiles.TryGetValue(candidate.Id, out var profile) && profile.HasEmbedding)
            {
                profile.UnpackEmbeddingToFloat(candidateVec);

                if (_hasSessionVector)
                {
                    float sessionSim = SafeCosineSimilarity(_sessionVector, candidateVec);
                    score += 0.55f * sessionSim;
                }

                if (hasCurrentVec)
                {
                    float immediateSim = SafeCosineSimilarity(currentVec, candidateVec);
                    score += 0.20f * immediateSim;
                }

                // Repulsion away from early-skipped vectors in this session
                float maxSkipPenalty = 0f;
                for (int s = 0; s < _negativeSkipVectors.Count; s++)
                {
                    var (skipVec, weight) = _negativeSkipVectors[s];
                    float skipSim = SafeCosineSimilarity(skipVec, candidateVec);
                    if (skipSim > 0.55f)
                    {
                        float excess = (skipSim - 0.55f) / 0.45f; // 0..1
                        maxSkipPenalty = MathF.Max(maxSkipPenalty, weight * excess);
                    }
                }
                score -= 0.55f * maxSkipPenalty;

                // Smooth BPM & Energy continuity bonus
                if (currentProfile is not null)
                {
                    score += 0.10f * ComputeTempoEnergyContinuity(currentProfile, profile);
                }
            }
            else
            {
                // Unindexed track fallback: neutral acoustic score so newly added songs remain playable
                score += 0.12f;
            }

            // Long-term user affinity (Favorites + PlayCount + Completion ratio)
            score += 0.15f * ComputeAffinityBonus(candidate, affinities);

            // Artist spacing penalty to prevent monotonous blocks of the same artist
            if (IsArtistInCooldown(candidate.Artist))
                score -= 0.22f;

            if (isRecentlyPlayed)
                score -= 0.80f;

            // Subtle exploration jitter (0..0.025) so queues stay fresh
            score += (float)(rng.NextDouble() * 0.025);

            scored.Add((candidate, score));
        }

        scored.Sort(static (a, b) => b.Score.CompareTo(a.Score));

        // Greedy selection with dynamic artist spacing across the returned batch
        var selected = new List<TrackDescriptor>(Math.Min(count, scored.Count));
        var batchRecentArtists = new Queue<string>(RecentArtistCooldownLimit);
        foreach (var art in _recentArtists)
            batchRecentArtists.Enqueue(art);

        var usedIndices = new bool[scored.Count];
        for (int pick = 0; pick < count && selected.Count < scored.Count; pick++)
        {
            int bestIdx = -1;
            float bestAdjusted = float.NegativeInfinity;

            int searchWindow = Math.Min(scored.Count, 64 + pick * 8);
            for (int i = 0; i < searchWindow; i++)
            {
                if (usedIndices[i])
                    continue;

                float adj = scored[i].Score;
                if (!string.IsNullOrWhiteSpace(scored[i].Track.Artist) &&
                    ContainsIgnoreCase(batchRecentArtists, scored[i].Track.Artist))
                {
                    adj -= 0.20f;
                }

                if (adj > bestAdjusted)
                {
                    bestAdjusted = adj;
                    bestIdx = i;
                }
            }

            if (bestIdx < 0)
            {
                for (int i = 0; i < scored.Count; i++)
                {
                    if (!usedIndices[i])
                    {
                        bestIdx = i;
                        break;
                    }
                }
            }

            if (bestIdx < 0)
                break;

            usedIndices[bestIdx] = true;
            var chosen = scored[bestIdx].Track;
            selected.Add(chosen);

            if (!string.IsNullOrWhiteSpace(chosen.Artist))
            {
                if (batchRecentArtists.Count >= RecentArtistCooldownLimit)
                    batchRecentArtists.Dequeue();
                batchRecentArtists.Enqueue(chosen.Artist);
            }
        }

        return selected;
    }

    private void BlendIntoSessionVector(ReadOnlySpan<float> target, float alpha)
    {
        if (!_hasSessionVector || alpha >= 0.999f)
        {
            target.CopyTo(_sessionVector);
            NormalizeInPlace(_sessionVector);
            _hasSessionVector = true;
            return;
        }

        float keep = 1.0f - alpha;
        for (int i = 0; i < Dimensions; i++)
        {
            _sessionVector[i] = (keep * _sessionVector[i]) + (alpha * target[i]);
        }

        NormalizeInPlace(_sessionVector);
    }

    private void DecaySkipPenalties(float factor)
    {
        for (int i = _negativeSkipVectors.Count - 1; i >= 0; i--)
        {
            var item = _negativeSkipVectors[i];
            float nextWeight = item.Weight * factor;
            if (nextWeight < 0.15f)
                _negativeSkipVectors.RemoveAt(i);
            else
                _negativeSkipVectors[i] = (item.Vector, nextWeight);
        }
    }

    private void RememberPlayedTrack(TrackDescriptor track)
    {
        if (_recentTrackSet.Add(track.Id))
        {
            if (_recentTrackQueue.Count >= RecentTrackHistoryLimit)
            {
                string evicted = _recentTrackQueue.Dequeue();
                _recentTrackSet.Remove(evicted);
            }
            _recentTrackQueue.Enqueue(track.Id);
        }

        if (!string.IsNullOrWhiteSpace(track.Artist))
        {
            if (_recentArtists.Count >= RecentArtistCooldownLimit)
                _recentArtists.Dequeue();
            _recentArtists.Enqueue(track.Artist);
        }
    }

    private bool IsArtistInCooldown(string? artist)
        => !string.IsNullOrWhiteSpace(artist) && ContainsIgnoreCase(_recentArtists, artist);

    private static bool ContainsIgnoreCase(Queue<string> queue, string value)
    {
        foreach (var item in queue)
        {
            if (string.Equals(item, value, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static float ComputeTempoEnergyContinuity(TrackAudioProfile prev, TrackAudioProfile next)
    {
        float tempoScore = 0.5f;
        if (prev.Bpm > 30f && next.Bpm > 30f)
        {
            // Octave-invariant BPM distance (e.g. 75 BPM pairs smoothly with 75 or 150 BPM)
            float diff1 = MathF.Abs(prev.Bpm - next.Bpm);
            float diffHalf = MathF.Abs(prev.Bpm - (next.Bpm * 0.5f));
            float diffDouble = MathF.Abs(prev.Bpm - (next.Bpm * 2.0f));
            float minDiff = MathF.Min(diff1, MathF.Min(diffHalf, diffDouble));
            tempoScore = Math.Clamp(1.0f - (minDiff / 40f), 0f, 1f);
        }

        float energyDiff = MathF.Abs(prev.Energy - next.Energy);
        float energyScore = Math.Clamp(1.0f - energyDiff, 0f, 1f);
        return (0.55f * tempoScore) + (0.45f * energyScore);
    }

    private static float ComputeAffinityBonus(
        TrackDescriptor track,
        IReadOnlyDictionary<string, UserTrackAffinity>? affinities)
    {
        float score = track.IsFavorite ? 0.45f : 0f;
        int plays = track.PlayCount;

        if (affinities is not null && affinities.TryGetValue(track.Id, out var aff))
        {
            plays = Math.Max(plays, aff.CompletedPlays);
            score += (aff.EmaCompletionRatio - 0.5f) * 0.5f;
            if (aff.EarlySkips > aff.CompletedPlays + 1)
                score -= MathF.Min(0.6f, (aff.EarlySkips - aff.CompletedPlays) * 0.15f);
        }

        if (plays > 0)
            score += MathF.Min(0.35f, MathF.Log2(1f + plays) * 0.07f);

        return Math.Clamp(score, -0.7f, 1.0f);
    }

    private static float SafeCosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        float sim = TensorPrimitives.CosineSimilarity(a, b);
        return float.IsNaN(sim) || float.IsInfinity(sim) ? 0f : sim;
    }

    public static void NormalizeInPlace(Span<float> vector)
    {
        float norm = TensorPrimitives.Norm(vector);
        if (norm > 1e-6f && !float.IsNaN(norm))
        {
            TensorPrimitives.Divide(vector, norm, vector);
        }
    }
}
