using System;
using System.Collections.Generic;
using System.Numerics.Tensors;
using Exon.Core.Domain;

namespace Exon.Core.SmartQueue;

public sealed record SmartQueueTrackScore(
    string TrackId,
    float TotalScore,
    float SessionSimilarity,
    float AnchorSimilarity,
    float TempoEnergyScore,
    float AffinityScore,
    float SkipPenalty,
    float ArtistPenalty,
    bool HasAcousticProfile);

public sealed record SmartQueueInfluenceEvent(
    DateTime LocalTime,
    string Kind,
    string TrackTitle,
    string Artist,
    string Detail);

/// <summary>
/// Real-time hardware SIMD adaptive smart queue selector.
/// Tracks session taste drift from completed plays and repels candidate tracks away from early-skipped regions,
/// treats manual track selections as high-priority anchors (completing the previous track cleanly),
/// and exposes per-track score coefficients + session influence history for the Queue UI.
/// </summary>
public sealed class SmartQueueSelector
{
    private const int Dimensions = TrackAudioProfile.EmbeddingDimensions;
    private const int MaxNegativeSkips = 8;
    private const int RecentTrackHistoryLimit = 40;
    private const int RecentArtistCooldownLimit = 3;
    private const int MaxInfluenceHistory = 18;

    private readonly float[] _sessionVector = new float[Dimensions];
    private readonly List<(float[] Vector, float Weight)> _negativeSkipVectors = new(MaxNegativeSkips);
    private readonly Queue<string> _recentTrackQueue = new(RecentTrackHistoryLimit);
    private readonly HashSet<string> _recentTrackSet = new(StringComparer.Ordinal);
    private readonly Queue<string> _recentArtists = new(RecentArtistCooldownLimit);
    private readonly Dictionary<string, SmartQueueTrackScore> _lastScores = new(StringComparer.Ordinal);
    private readonly List<SmartQueueInfluenceEvent> _influenceHistory = new(MaxInfluenceHistory);

    private bool _hasSessionVector;
    private bool _manualBoostPending;
    private string? _activeAnchorTitle;

    public bool HasActiveSessionVector => _hasSessionVector;
    public int ActiveSkipRepulsionCount => _negativeSkipVectors.Count;
    public string? ActiveAnchorTitle => _activeAnchorTitle;
    public IReadOnlyDictionary<string, SmartQueueTrackScore> LastScores => _lastScores;
    public IReadOnlyList<SmartQueueInfluenceEvent> InfluenceHistory => _influenceHistory;

    public ReadOnlySpan<float> SessionVector => _sessionVector;

    public void RecordCustomInfluence(string kind, string trackTitle, string artist, string detail)
    {
        AddInfluence(kind, trackTitle, artist, detail);
    }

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

            AddInfluence("✓ Дослушан", previousTrack.Title, previousTrack.Artist, "+28% к вектору сессии");
            return ListenEventType.CompletedPlay;
        }

        // Manual user tap on a specific new song treats previous track positively without skip penalty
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

            AddInfluence("✕ Ранний пропуск", previousTrack.Title, previousTrack.Artist, "−0.55 отталкивание похожих");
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
        _activeAnchorTitle = anchorTrack.Title;
        if (anchorProfile is { HasEmbedding: true })
        {
            Span<float> vec = stackalloc float[Dimensions];
            anchorProfile.UnpackEmbeddingToFloat(vec);
            NormalizeInPlace(vec);
            BlendIntoSessionVector(vec, alpha: _hasSessionVector ? 0.55f : 1.0f);
        }

        AddInfluence("✨ Старт волны", anchorTrack.Title, anchorTrack.Artist, "Базовый якорь 128D");
    }

    /// <summary>
    /// Called when the user explicitly taps a specific track while Smart Queue is active:
    /// 1) Finishes the outgoing track cleanly (gentle positive blend, zero skip penalty).
    /// 2) Gives the newly picked track dominant anchor priority (+78% session blend & boosted immediate weight)
    ///    so the upcoming queue immediately adapts to the newly selected sound.
    /// </summary>
    public void SeedFromManualPick(
        TrackDescriptor pickedTrack,
        TrackAudioProfile? pickedProfile,
        TrackDescriptor? previousTrack,
        TrackAudioProfile? previousProfile)
    {
        if (previousTrack is not null && previousTrack.Id != pickedTrack.Id)
        {
            RememberPlayedTrack(previousTrack);
            if (previousProfile is { HasEmbedding: true })
            {
                Span<float> prevVec = stackalloc float[Dimensions];
                previousProfile.UnpackEmbeddingToFloat(prevVec);
                NormalizeInPlace(prevVec);
                BlendIntoSessionVector(prevVec, alpha: _hasSessionVector ? 0.20f : 1.0f);
            }

            AddInfluence("✓ Завершён", previousTrack.Title, previousTrack.Artist, "Переход на выбранный трек");
        }

        RememberPlayedTrack(pickedTrack);
        _activeAnchorTitle = pickedTrack.Title;
        _manualBoostPending = true;
        DecaySkipPenalties(0.70f);

        if (pickedProfile is { HasEmbedding: true })
        {
            Span<float> vec = stackalloc float[Dimensions];
            pickedProfile.UnpackEmbeddingToFloat(vec);
            NormalizeInPlace(vec);
            BlendIntoSessionVector(vec, alpha: _hasSessionVector ? 0.78f : 1.0f);
        }

        AddInfluence("★ Выбран вручную", pickedTrack.Title, pickedTrack.Artist, "+78% приоритет · перестройка очереди");
    }

    public void ResetSession()
    {
        Array.Clear(_sessionVector);
        _hasSessionVector = false;
        _manualBoostPending = false;
        _activeAnchorTitle = null;
        _negativeSkipVectors.Clear();
        _recentTrackQueue.Clear();
        _recentTrackSet.Clear();
        _recentArtists.Clear();
        _lastScores.Clear();
        _influenceHistory.Clear();
    }

    /// <summary>
    /// Selects the top ordered next tracks from the candidate pool in under 1 ms for 10,000 tracks,
    /// recording detailed per-track score coefficients in <see cref="LastScores"/>.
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

        if (currentTrack is not null)
            _activeAnchorTitle = currentTrack.Title;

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

        // After an explicit manual pick, give extra immediate weight to the newly chosen track
        float sessionWeight = _manualBoostPending ? 0.45f : 0.55f;
        float anchorWeight = _manualBoostPending ? 0.35f : 0.20f;
        _manualBoostPending = false;

        var rng = deterministicSeed == 0 ? Random.Shared : new Random(deterministicSeed);
        var scored = new List<(TrackDescriptor Track, SmartQueueTrackScore Detail)>(candidates.Count);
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
            float sessionSim = 0f;
            float immediateSim = 0f;
            float tempoEnergy = 0f;
            float skipPenalty = 0f;
            float artistPenalty = 0f;
            bool hasProfile = false;

            if (profiles.TryGetValue(candidate.Id, out var profile) && profile.HasEmbedding)
            {
                hasProfile = true;
                profile.UnpackEmbeddingToFloat(candidateVec);

                if (_hasSessionVector)
                {
                    sessionSim = SafeCosineSimilarity(_sessionVector, candidateVec);
                    score += sessionWeight * sessionSim;
                }

                if (hasCurrentVec)
                {
                    immediateSim = SafeCosineSimilarity(currentVec, candidateVec);
                    score += anchorWeight * immediateSim;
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
                skipPenalty = 0.55f * maxSkipPenalty;
                score -= skipPenalty;

                // Smooth BPM & Energy continuity bonus
                if (currentProfile is not null)
                {
                    tempoEnergy = ComputeTempoEnergyContinuity(currentProfile, profile);
                    score += 0.10f * tempoEnergy;
                }
            }
            else
            {
                // Unindexed track fallback: neutral acoustic score so newly added songs remain playable
                score += 0.12f;
            }

            // Long-term user affinity (Favorites + PlayCount + Completion ratio)
            float affinityRaw = ComputeAffinityBonus(candidate, affinities);
            float affinityBonus = 0.15f * affinityRaw;
            score += affinityBonus;

            // Artist spacing penalty to prevent monotonous blocks of the same artist
            if (IsArtistInCooldown(candidate.Artist))
            {
                artistPenalty = 0.22f;
                score -= artistPenalty;
            }

            if (isRecentlyPlayed)
                score -= 0.80f;

            // Subtle exploration jitter (0..0.025) so queues stay fresh
            score += (float)(rng.NextDouble() * 0.025);

            var detail = new SmartQueueTrackScore(
                TrackId: candidate.Id,
                TotalScore: score,
                SessionSimilarity: sessionSim,
                AnchorSimilarity: immediateSim,
                TempoEnergyScore: tempoEnergy,
                AffinityScore: affinityBonus,
                SkipPenalty: skipPenalty,
                ArtistPenalty: artistPenalty,
                HasAcousticProfile: hasProfile);

            scored.Add((candidate, detail));
        }

        scored.Sort(static (a, b) => b.Detail.TotalScore.CompareTo(a.Detail.TotalScore));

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
            float bestBatchArtistPen = 0f;

            int searchWindow = Math.Min(scored.Count, 64 + pick * 8);
            for (int i = 0; i < searchWindow; i++)
            {
                if (usedIndices[i])
                    continue;

                float adj = scored[i].Detail.TotalScore;
                float batchPen = 0f;
                if (!string.IsNullOrWhiteSpace(scored[i].Track.Artist) &&
                    ContainsIgnoreCase(batchRecentArtists, scored[i].Track.Artist))
                {
                    batchPen = 0.20f;
                    adj -= batchPen;
                }

                if (adj > bestAdjusted)
                {
                    bestAdjusted = adj;
                    bestIdx = i;
                    bestBatchArtistPen = batchPen;
                }
            }

            if (bestIdx < 0)
            {
                for (int i = 0; i < scored.Count; i++)
                {
                    if (!usedIndices[i])
                    {
                        bestIdx = i;
                        bestAdjusted = scored[i].Detail.TotalScore;
                        bestBatchArtistPen = 0f;
                        break;
                    }
                }
            }

            if (bestIdx < 0)
                break;

            usedIndices[bestIdx] = true;
            var chosen = scored[bestIdx].Track;
            var chosenDetail = scored[bestIdx].Detail with
            {
                TotalScore = bestAdjusted,
                ArtistPenalty = scored[bestIdx].Detail.ArtistPenalty + bestBatchArtistPen
            };
            _lastScores[chosen.Id] = chosenDetail;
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

    private void AddInfluence(string kind, string title, string artist, string detail)
    {
        _influenceHistory.Insert(0, new SmartQueueInfluenceEvent(DateTime.Now, kind, title, artist, detail));
        if (_influenceHistory.Count > MaxInfluenceHistory)
            _influenceHistory.RemoveAt(_influenceHistory.Count - 1);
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
