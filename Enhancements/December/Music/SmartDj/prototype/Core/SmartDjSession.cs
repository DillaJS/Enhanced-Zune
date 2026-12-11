using System.Security.Cryptography;

namespace Zune.SmartDj.Core;

// A session owns a stable analysis/metadata snapshot. Serialize calls through NextBatch;
// a fresh catalog/cache generation requires a fresh session. No all-pairs matrix is built.
public sealed class SmartDjCatalog
{
    private readonly AnalyzedTrack[] tracks;
    public int TrackCount => tracks.Length;
    public SmartDjCatalog(IEnumerable<AnalyzedTrack> analyzedTracks)
    {
        tracks = analyzedTracks.Select(t =>
        {
            BlissMetric.Validate(t);
            return t with { Features = (float[])t.Features.Clone() };
        }).OrderBy(t => t.TrackId).ToArray();
        if (tracks.Select(t => t.TrackId).Distinct().Count() != tracks.Length)
            throw new ArgumentException("Duplicate track IDs.");
        if (tracks.Select(t => t.Analysis).Distinct().Count() > 1)
            throw new ArgumentException("Do not mix analysis generations or extraction profiles in one catalog.");
    }

    public SmartDjSession Start(SeedRequest seed, QueryPolicy policy, int? randomSeed=null) => new(tracks, seed, policy, randomSeed);
}

public sealed class SmartDjSession
{
    private readonly object gate = new();
    private readonly Guid id = Guid.NewGuid();
    private readonly AnalyzedTrack[] tracks;
    private readonly QueryPolicy policy;
    private readonly Random? random;
    private readonly int[] seeds;
    private readonly int lead;
    private readonly bool[]? similarityMatches;
    private readonly bool[] remaining;
    private readonly double[] anchorDistance;
    private readonly double[] anchorScore;
    private readonly long[][] matchedSeeds;
    private readonly List<long> artistHistory = new();
    private int previous;
    private int emitted;
    private int remainingCount;
    private bool openingPending;

    internal SmartDjSession(AnalyzedTrack[] tracks, SeedRequest seed, QueryPolicy policy, int? randomSeed=null)
    {
        ArgumentNullException.ThrowIfNull(seed);
        ArgumentNullException.ThrowIfNull(policy);
        if (!double.IsFinite(policy.AnchorWeight) || policy.AnchorWeight < 0 || policy.AnchorWeight > 1 || policy.ArtistGap < 0 ||
            !Enum.IsDefined(policy.Aggregation) || !Enum.IsDefined(policy.ScoreSpace) || !Enum.IsDefined(policy.Similarity))
            throw new ArgumentException("Invalid query policy.");
        if (!Enum.IsDefined(seed.Scope) || seed.MemberTrackIds is null || seed.MemberTrackIds.Length == 0 ||
            seed.MemberTrackIds.Distinct().Count() != seed.MemberTrackIds.Length)
            throw new ArgumentException("Seed membership must be nonempty and distinct.");
        this.tracks = tracks;
        this.policy = policy;
        if(policy.RandomizeCloseChoices && (policy.ScoreSpace!=ScoreSpace.Percentile || policy.Aggregation!=SeedAggregation.WholeGroup))
            throw new ArgumentException("Balanced random selection requires whole-group percentile scoring.");
        random=policy.RandomizeCloseChoices?new Random(randomSeed??RandomNumberGenerator.GetInt32(int.MaxValue)):null;
        var index = tracks.Select((t, i) => (t.TrackId, i)).ToDictionary(v => v.TrackId, v => v.i);
        seeds = seed.MemberTrackIds.Order().Select(t => index.TryGetValue(t, out int i) ? i :
            throw new ArgumentException("Seed member has no valid cached analysis.")).ToArray();
        if (seed.Scope == SeedScope.Song && (seeds.Length != 1 || tracks[seeds[0]].TrackId != seed.NativeSeedId) ||
            seed.Scope == SeedScope.Album && seeds.Any(i => tracks[i].AlbumId != seed.NativeSeedId) ||
            seed.Scope == SeedScope.Artist && seeds.Any(i => tracks[i].ArtistId != seed.NativeSeedId))
            throw new ArgumentException("Seed native identity does not match explicit membership.");
        lead = seeds.MinBy(s => (seeds.Sum(t => (double)Distance(s, t)), tracks[s].TrackId));
        anchorDistance = new double[tracks.Length];
        anchorScore = new double[tracks.Length];
        matchedSeeds = new long[tracks.Length][];
        BuildAnchors();
        if(random is not null && seed.Scope!=SeedScope.Song)lead=ChooseClose(seeds,i=>anchorScore[i]);
        similarityMatches = policy.Similarity switch
        {
            MixSimilarity.Broad => null,
            MixSimilarity.Close => FindSimilarityMatches(.08),
            MixSimilarity.VeryClose => FindSimilarityMatches(.04),
            _ => throw new ArgumentException("Invalid similarity setting.")
        };
        previous = lead;
        artistHistory.Add(tracks[lead].ArtistId);
        openingPending = policy.IncludeOpeningSeed;
        remaining = Enumerable.Range(0, tracks.Length).Select(MatchesSimilarity).ToArray();
        foreach (int s in policy.AllowOtherSeedMembers ? new[] { lead } : seeds) remaining[s] = false;
        remainingCount = remaining.Count(v => v);
    }

    // Rank preference within a tight B-score band; one stream belongs to this
    // invocation and survives arbitrary batch boundaries and automatic refills.
    private int ChooseClose(int[] candidates,Func<int,double> score)
    {
        if(random is null)return candidates.MinBy(i=>(score(i),tracks[i].TrackId));
        var best=candidates.OrderBy(score).ThenBy(i=>tracks[i].TrackId).Take(5).ToArray();
        double ceiling=score(best[0])+.05;
        best=best.Where(i=>score(i)<=ceiling).ToArray();
        int draw=random.Next(best.Length*(11-best.Length)/2);
        for(int rank=0;rank<best.Length;rank++){draw-=5-rank;if(draw<0)return best[rank];}
        throw new InvalidOperationException("Invalid weighted selection.");
    }

    private float Distance(int a, int b) => BlissMetric.Distance(tracks[a].Features, tracks[b].Features);

    private bool MatchesSimilarity(int trackIndex) => similarityMatches is null || similarityMatches[trackIndex];

    private bool[] FindSimilarityMatches(double allowance)
    {
        var seedIndices = seeds.ToHashSet();
        double nearestOutsideSeed = double.PositiveInfinity;
        double nearestOtherSeedMember = double.PositiveInfinity;
        for (int i = 0; i < tracks.Length; i++)
        {
            if (!seedIndices.Contains(i))
                nearestOutsideSeed = Math.Min(nearestOutsideSeed, anchorDistance[i]);
            else if (policy.AllowOtherSeedMembers && i != lead)
                nearestOtherSeedMember = Math.Min(nearestOtherSeedMember, anchorDistance[i]);
        }

        // Preserve the seed's full anchor. Establish the gate once so neither
        // transition ordering nor a later refill can admit a distant track.
        double reference = double.IsFinite(nearestOutsideSeed) ? nearestOutsideSeed : nearestOtherSeedMember;
        return anchorDistance.Select((distance, i) => i == lead
            ? policy.IncludeOpeningSeed
            : double.IsFinite(reference) && distance <= reference + allowance).ToArray();
    }

    private (float[] Distances, double[] Ranks) Row(int source)
    {
        var distances = new float[tracks.Length];
        for (int i = 0; i < distances.Length; i++) distances[i] = Distance(source, i);
        var order = Enumerable.Range(0, distances.Length).OrderBy(i => distances[i]).ToArray();
        var ranks = new double[tracks.Length];
        for (int first = 0; first < order.Length;)
        {
            int end = first + 1;
            while (end < order.Length && distances[order[end]] == distances[order[first]]) end++;
            double rank = order.Length == 1 ? 0 : (first + end - 1) / 2.0 / (order.Length - 1);
            for (int i = first; i < end; i++) ranks[order[i]] = rank;
            first = end;
        }
        return (distances, ranks);
    }

    private void BuildAnchors()
    {
        if (policy.Aggregation == SeedAggregation.WholeGroup)
        {
            // bliss-rs 0de922d src/playlist.rs FunctionDistanceMetric::distance
            // sums raw distances to every initial song. Dividing by group size
            // preserves that ranking and keeps the raw scale independent of size.
            long[] wholeSeedIds = seeds.Select(s => tracks[s].TrackId).ToArray();
            foreach (int seed in seeds)
                for (int i = 0; i < tracks.Length; i++)
                    anchorDistance[i] += Distance(seed, i);
            for (int i = 0; i < tracks.Length; i++)
            {
                anchorDistance[i] /= seeds.Length;
                anchorScore[i] = anchorDistance[i];
                matchedSeeds[i] = wholeSeedIds;
            }
            if (policy.ScoreSpace == ScoreSpace.Percentile)
            {
                // Normalize the ONE aggregate row, not each seed separately.
                // For one seed this is exactly Row(seed).Ranks, retaining B.
                var order = Enumerable.Range(0, tracks.Length).OrderBy(i => anchorDistance[i]).ToArray();
                for (int first = 0; first < order.Length;)
                {
                    int end = first + 1;
                    while (end < order.Length && anchorDistance[order[end]] == anchorDistance[order[first]]) end++;
                    double rank = order.Length == 1 ? 0 : (first + end - 1) / 2.0 / (order.Length - 1);
                    for (int i = first; i < end; i++) anchorScore[order[i]] = rank;
                    first = end;
                }
            }
            return;
        }
        // Each seed row is consumed then discarded; nearest-three keeps only 3*N items.
        // Mean-all needs only sums. There is no N*N cached distance/rank storage.
        var nearest = policy.Aggregation == SeedAggregation.NearestThree ?
            Enumerable.Range(0, tracks.Length).Select(_ => new List<(float D, double R, long Id)>(4)).ToArray() : null;
        foreach (int seed in seeds)
        {
            var row = Row(seed);
            for (int i = 0; i < tracks.Length; i++)
            {
                double score = policy.ScoreSpace == ScoreSpace.Percentile ? row.Ranks[i] : row.Distances[i];
                if (nearest is null)
                {
                    anchorDistance[i] += row.Distances[i] / (double)seeds.Length;
                    anchorScore[i] += score / seeds.Length;
                }
                else
                {
                    var list = nearest[i];
                    list.Add((row.Distances[i], score, tracks[seed].TrackId));
                    list.Sort((a,b) => a.D != b.D ? a.D.CompareTo(b.D) : a.Id.CompareTo(b.Id));
                    if (list.Count > 3) list.RemoveAt(3);
                }
            }
        }
        long[] allSeedIds = seeds.Select(s => tracks[s].TrackId).ToArray();
        for (int i = 0; i < tracks.Length; i++)
        {
            if (nearest is null) matchedSeeds[i] = allSeedIds;
            else
            {
                anchorDistance[i] = nearest[i].Average(t => (double)t.D);
                anchorScore[i] = nearest[i].Average(t => t.R);
                matchedSeeds[i] = nearest[i].Select(t => t.Id).ToArray();
            }
        }
    }

    public SessionState State { get { lock (gate) return Snapshot(); } }
    private SessionState Snapshot() => new(id, remainingCount == 0 && !openingPending ? SessionStatus.Exhausted : SessionStatus.Ready,
        emitted, remainingCount + (openingPending ? 1 : 0), tracks[lead].TrackId, tracks[previous].TrackId,
        seeds.Select(s => tracks[s].TrackId).ToArray());

    public RecommendationBatch NextBatch(int count)
    {
        if (count < 1) throw new ArgumentOutOfRangeException(nameof(count));
        lock (gate)
        {
            var result = new List<Recommendation>(Math.Min(count, remainingCount + (openingPending ? 1 : 0)));
            if (openingPending)
            {
                result.Add(new(tracks[lead].TrackId, ++emitted, true, 0, null, 0, null, 0, false, new[] { tracks[lead].TrackId }));
                openingPending = false;
            }
            while (result.Count < count && remainingCount > 0)
            {
                var recent = artistHistory.TakeLast(policy.ArtistGap).ToHashSet();
                var candidates = Enumerable.Range(0, tracks.Length).Where(i => remaining[i] && !recent.Contains(tracks[i].ArtistId)).ToArray();
                bool relaxed = candidates.Length == 0;
                if (relaxed) candidates = Enumerable.Range(0, tracks.Length).Where(i => remaining[i]).ToArray();
                var row = Row(previous);
                double Flow(int i) => policy.ScoreSpace == ScoreSpace.Percentile ? row.Ranks[i] : row.Distances[i];
                double Score(int i) => policy.AnchorWeight * anchorScore[i] + (1-policy.AnchorWeight) * Flow(i);
                int chosen = ChooseClose(candidates,Score);
                result.Add(new(tracks[chosen].TrackId, ++emitted, false, anchorDistance[chosen], row.Distances[chosen],
                    anchorScore[chosen], Flow(chosen), Score(chosen), relaxed, (long[])matchedSeeds[chosen].Clone()));
                remaining[chosen] = false;
                remainingCount--;
                previous = chosen;
                artistHistory.Add(tracks[chosen].ArtistId);
                int historyLimit=Math.Max(1,policy.ArtistGap);
                if(artistHistory.Count>historyLimit)artistHistory.RemoveRange(0,artistHistory.Count-historyLimit);
            }
            return new(result.ToArray(), Snapshot());
        }
    }

    // Saved Refresh reuses this unchanged B scorer/anchor and its continuation.
    // Current saved contents seed cold history; recycling older candidates never
    // repeats a track inside the new batch, even when the library is small.
    public RecommendationBatch NextFreshBatch(int count,IEnumerable<long> currentSaved,IEnumerable<long>? reserved=null)
    {
        if(count<1)throw new ArgumentOutOfRangeException(nameof(count));
        lock(gate)
        {
            var recent=currentSaved.ToHashSet();var selected=(reserved??Array.Empty<long>()).ToHashSet();
            if(openingPending&&(recent.Contains(tracks[lead].TrackId)||selected.Contains(tracks[lead].TrackId)))openingPending=false;
            for(int i=0;i<tracks.Length;i++)if(remaining[i]&&(recent.Contains(tracks[i].TrackId)||selected.Contains(tracks[i].TrackId))){remaining[i]=false;remainingCount--;}
            void Recycle(bool avoidCurrent)
            {
                remainingCount=0;
                for(int i=0;i<tracks.Length;i++)
                {
                    bool allowed=policy.AllowOtherSeedMembers||!seeds.Contains(i)||(i==lead&&policy.IncludeOpeningSeed);
                    remaining[i]=allowed&&MatchesSimilarity(i)&&!selected.Contains(tracks[i].TrackId)&&(!avoidCurrent||!recent.Contains(tracks[i].TrackId));
                    if(remaining[i])remainingCount++;
                }
            }
            var result=new List<Recommendation>();
            while(result.Count<count)
            {
                if(remainingCount==0&&!openingPending){Recycle(true);if(remainingCount==0)Recycle(false);if(remainingCount==0)break;}
                var next=NextBatch(1).Tracks;if(next.Length==0)break;
                result.Add(next[0]);selected.Add(next[0].TrackId);
            }
            return new(result.ToArray(),Snapshot());
        }
    }
}
