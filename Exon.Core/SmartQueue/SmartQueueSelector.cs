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
    private const int RecentTrackHistoryLimit = 60;
    private const int RecentArtistCooldownLimit = 3;
    private const int MaxInfluenceHistory = 18;
    private const float SoftmaxTemperature = 0.08f;

    private readonly float[] _sessionVector = new float[Dimensions];
    private readonly List<(float[] Vector, float Weight)> _negativeSkipVectors = new(MaxNegativeSkips);
    private readonly LinkedList<string> _recentTrackLru = new();
    private readonly Dictionary<string, LinkedListNode<string>> _recentTrackNodes = new(StringComparer.Ordinal);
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
                BlendIntoSessionVector(trackVec, alpha: _hasSessionVector ? 0.18f : 1.0f);
                DecaySkipPenalties(0.85f);
            }

            AddInfluence("✓ Дослушан", previousTrack.Title, previousTrack.Artist, "+18% к вектору сессии");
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

    public void HydrateFromHistory(
        IEnumerable<TrackDescriptor> recentTracks,
        IReadOnlyDictionary<string, TrackAudioProfile>? profiles = null,
        TrackDescriptor? anchorTrack = null)
    {
        ArgumentNullException.ThrowIfNull(recentTracks);

        TrackDescriptor? lastWithProfile = null;
        foreach (var track in recentTracks)
        {
            RememberPlayedTrack(track);
            if (profiles is not null && profiles.TryGetValue(track.Id, out var prof) && prof.HasEmbedding)
                lastWithProfile = track;
        }

        TrackDescriptor? seedTrack = anchorTrack ?? lastWithProfile;
        if (!_hasSessionVector &&
            seedTrack is not null &&
            profiles is not null &&
            profiles.TryGetValue(seedTrack.Id, out var seedProf) &&
            seedProf.HasEmbedding)
        {
            Span<float> vec = stackalloc float[Dimensions];
            seedProf.UnpackEmbeddingToFloat(vec);
            NormalizeInPlace(vec);
            BlendIntoSessionVector(vec, 1.0f);
            _activeAnchorTitle = seedTrack.Title;
        }
    }

    public void ResetSession()
    {
        Array.Clear(_sessionVector);
        _hasSessionVector = false;
        _manualBoostPending = false;
        _activeAnchorTitle = null;
        _negativeSkipVectors.Clear();
        _recentTrackLru.Clear();
        _recentTrackNodes.Clear();
        _recentArtists.Clear();
        _lastScores.Clear();
        _influenceHistory.Clear();
    }

    /// <summary>
    /// Selects ordered next tracks from the candidate pool using SIMD cosine scoring,
    /// recency decay, exclusion filtering, and temperature-scaled Top-K softmax sampling.
    /// </summary>
    public List<TrackDescriptor> SelectNextTracks(
        IReadOnlyList<TrackDescriptor> candidates,
        IReadOnlyDictionary<string, TrackAudioProfile> profiles,
        IReadOnlyDictionary<string, UserTrackAffinity>? affinities,
        TrackDescriptor? currentTrack,
        int count = 10,
        int deterministicSeed = 0,
        IReadOnlySet<string>? excludedTrackIds = null)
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

        int freshCount = 0;
        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            if (currentTrack is not null && c.Id == currentTrack.Id)
                continue;
            if (excludedTrackIds is not null && excludedTrackIds.Contains(c.Id))
                continue;
            if (!_recentTrackNodes.ContainsKey(c.Id))
                freshCount++;
        }
        bool hardSkipRecent = freshCount >= count;

        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var rng = deterministicSeed == 0 ? Random.Shared : new Random(deterministicSeed);
        var scored = new List<(TrackDescriptor Track, SmartQueueTrackScore Detail)>(candidates.Count);
        Span<float> candidateVec = stackalloc float[Dimensions];

        for (int i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (currentTrack is not null && candidate.Id == currentTrack.Id)
                continue;
            if (excludedTrackIds is not null && excludedTrackIds.Contains(candidate.Id))
                continue;

            bool isRecentlyPlayed = _recentTrackNodes.ContainsKey(candidate.Id);
            if (isRecentlyPlayed && hardSkipRecent)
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

            // Long-term user affinity (Favorites + capped PlayCount + Completion ratio)
            float affinityRaw = ComputeAffinityBonus(candidate, affinities, nowUnix);
            float affinityBonus = 0.15f * affinityRaw;
            score += affinityBonus;

            // Time-based recency decay across app restarts
            if (affinities is not null &&
                affinities.TryGetValue(candidate.Id, out var affRecency) &&
                affRecency.LastPlayedUnix > 0)
            {
                double hoursAgo = Math.Max(0.0, (nowUnix - affRecency.LastPlayedUnix) / 3600.0);
                if (hoursAgo < 2.0)
                    score -= 0.55f;
                else if (hoursAgo < 6.0)
                    score -= 0.35f;
                else if (hoursAgo < 24.0)
                    score -= 0.18f;
            }

            // Artist spacing penalty to prevent monotonous blocks of the same artist
            if (IsArtistInCooldown(candidate.Artist))
            {
                artistPenalty = 0.22f;
                score -= artistPenalty;
            }

            if (isRecentlyPlayed)
                score -= 0.85f;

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

        // Temperature-scaled Top-K softmax selection with dynamic artist spacing & periodic discovery slots
        var selected = new List<TrackDescriptor>(Math.Min(count, scored.Count));
        var batchRecentArtists = new Queue<string>(RecentArtistCooldownLimit);
        foreach (var art in _recentArtists)
            batchRecentArtists.Enqueue(art);

        var usedIndices = new bool[scored.Count];
        const int topK = 24;
        Span<int> poolIndices = stackalloc int[topK];
        Span<float> poolScores = stackalloc float[topK];
        Span<float> poolBatchPenalties = stackalloc float[topK];
        Span<int> discoveryIndices = stackalloc int[topK];
        Span<float> discoveryScores = stackalloc float[topK];
        Span<float> discoveryBatchPenalties = stackalloc float[topK];

        for (int pick = 0; pick < count && selected.Count < scored.Count; pick++)
        {
            int poolCount = 0;
            int discoveryCount = 0;
            int unusedCount = 0;

            int scanLimit = Math.Min(scored.Count, 96);
            for (int i = 0; i < scanLimit; i++)
            {
                if (usedIndices[i])
                    continue;
                unusedCount++;

                float batchPen = 0f;
                if (!string.IsNullOrWhiteSpace(scored[i].Track.Artist) &&
                    ContainsIgnoreCase(batchRecentArtists, scored[i].Track.Artist))
                {
                    batchPen = 0.22f;
                }
                float adj = scored[i].Detail.TotalScore - batchPen;

                if (poolCount < topK)
                {
                    poolIndices[poolCount] = i;
                    poolScores[poolCount] = adj;
                    poolBatchPenalties[poolCount] = batchPen;
                    poolCount++;
                }

                if (pick > 0 && (pick % 7 == 6) && discoveryCount < topK && i < 48)
                {
                    var d = scored[i].Detail;
                    int effectivePlays = scored[i].Track.PlayCount;
                    if (affinities is not null && affinities.TryGetValue(scored[i].Track.Id, out var dAff))
                        effectivePlays = Math.Max(effectivePlays, dAff.CompletedPlays);

                    if (effectivePlays <= 2 &&
                        (d.SessionSimilarity >= 0.30f || d.AnchorSimilarity >= 0.30f))
                    {
                        discoveryIndices[discoveryCount] = i;
                        discoveryScores[discoveryCount] = adj;
                        discoveryBatchPenalties[discoveryCount] = batchPen;
                        discoveryCount++;
                    }
                }
            }

            int chosenIdx = -1;
            float chosenAdjusted = 0f;
            float chosenBatchPen = 0f;

            if (discoveryCount > 0 && unusedCount >= 12)
            {
                int slot = SampleSoftmaxIndex(discoveryScores[..discoveryCount], SoftmaxTemperature, rng);
                chosenIdx = discoveryIndices[slot];
                chosenAdjusted = discoveryScores[slot];
                chosenBatchPen = discoveryBatchPenalties[slot];
            }
            else if (poolCount > 0)
            {
                int slot = SampleSoftmaxIndex(poolScores[..poolCount], SoftmaxTemperature, rng);
                chosenIdx = poolIndices[slot];
                chosenAdjusted = poolScores[slot];
                chosenBatchPen = poolBatchPenalties[slot];
            }
            else
            {
                for (int i = 0; i < scored.Count; i++)
                {
                    if (!usedIndices[i])
                    {
                        chosenIdx = i;
                        chosenAdjusted = scored[i].Detail.TotalScore;
                        chosenBatchPen = 0f;
                        break;
                    }
                }
            }

            if (chosenIdx < 0)
                break;

            usedIndices[chosenIdx] = true;
            var chosen = scored[chosenIdx].Track;
            var chosenDetail = scored[chosenIdx].Detail with
            {
                TotalScore = chosenAdjusted,
                ArtistPenalty = scored[chosenIdx].Detail.ArtistPenalty + chosenBatchPen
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

    private static int SampleSoftmaxIndex(ReadOnlySpan<float> scores, float temperature, Random rng)
    {
        if (scores.Length <= 1)
            return 0;

        float maxScore = float.NegativeInfinity;
        for (int i = 0; i < scores.Length; i++)
        {
            if (scores[i] > maxScore)
                maxScore = scores[i];
        }

        Span<float> weights = stackalloc float[scores.Length];
        float totalWeight = 0f;
        float invTemp = 1f / MathF.Max(0.01f, temperature);
        for (int i = 0; i < scores.Length; i++)
        {
            float scaled = Math.Clamp((scores[i] - maxScore) * invTemp, -40f, 0f);
            float w = MathF.Exp(scaled);
            weights[i] = w;
            totalWeight += w;
        }

        if (totalWeight <= 0f || float.IsNaN(totalWeight))
            return 0;

        double target = rng.NextDouble() * totalWeight;
        float cumulative = 0f;
        for (int i = 0; i < weights.Length; i++)
        {
            cumulative += weights[i];
            if (cumulative >= target)
                return i;
        }
        return weights.Length - 1;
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
        if (_recentTrackNodes.TryGetValue(track.Id, out var existingNode))
        {
            _recentTrackLru.Remove(existingNode);
            _recentTrackLru.AddLast(existingNode);
        }
        else
        {
            if (_recentTrackLru.Count >= RecentTrackHistoryLimit && _recentTrackLru.First is { } oldest)
            {
                _recentTrackNodes.Remove(oldest.Value);
                _recentTrackLru.RemoveFirst();
            }

            var node = _recentTrackLru.AddLast(track.Id);
            _recentTrackNodes[track.Id] = node;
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
        IReadOnlyDictionary<string, UserTrackAffinity>? affinities,
        long nowUnix)
    {
        float score = track.IsFavorite ? 0.45f : 0f;
        int plays = track.PlayCount;

        if (affinities is not null && affinities.TryGetValue(track.Id, out var aff))
        {
            plays = Math.Max(plays, aff.CompletedPlays);
            score += (aff.EmaCompletionRatio - 0.5f) * 0.5f;
            if (aff.EarlySkips > aff.CompletedPlays + 1)
                score -= MathF.Min(0.6f, (aff.EarlySkips - aff.CompletedPlays) * 0.15f);

            if (plays > 12 && aff.LastPlayedUnix > 0 && (nowUnix - aff.LastPlayedUnix) / 3600.0 < 48.0)
                score -= 0.12f;
        }

        if (plays > 0)
            score += MathF.Min(0.22f, MathF.Log2(1f + plays) * 0.05f);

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
