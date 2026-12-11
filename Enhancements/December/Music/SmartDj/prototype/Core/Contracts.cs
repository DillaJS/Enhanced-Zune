namespace Zune.SmartDj.Core;

public enum SeedScope { Song, Album, Artist }
public enum SeedAggregation { NearestThree, MeanAll, WholeGroup }
public enum ScoreSpace { Percentile, RawDistance }
public enum MixSimilarity { Broad = 0, Close = 1, VeryClose = 2 }
public enum SessionStatus { Ready, Exhausted }
public enum CacheEntryStatus { Valid, MissingInventory, FingerprintChanged, AnalysisChanged }

// Identity is supplied by the native adapter. Album/artist seeds have explicit membership;
// no guessed name matching, live Collection lookup or automatic expansion occurs here.
public sealed record SeedRequest(SeedScope Scope, long NativeSeedId, long[] MemberTrackIds);
public sealed record QueryPolicy(double AnchorWeight, int ArtistGap, SeedAggregation Aggregation,
    ScoreSpace ScoreSpace, bool IncludeOpeningSeed, bool AllowOtherSeedMembers, bool RandomizeCloseChoices=false,
    MixSimilarity Similarity=MixSimilarity.Broad)
{
    public static QueryPolicy PriorBWithExperimentalMultiSeed =>
        new(.5, 3, SeedAggregation.NearestThree, ScoreSpace.Percentile, true, false);
    // Published Bliss all-initial-song raw distance aggregation, with the
    // project's accepted B percentile continuity blend and native whole scope.
    public static QueryPolicy ProductionWholeSeed =>
        new(.5, 3, SeedAggregation.WholeGroup, ScoreSpace.Percentile, true, true);
}

// PathKey must use the adapter's canonical comparison convention. Fingerprinting does not
// read/stat any file here. Optional SHA must be supplied on BOTH sides to compare equal.
public sealed record FileFingerprint(string PathKey, long SizeBytes, long LastWriteUtcTicks, string? Sha256);
public sealed record AnalysisIdentity(int FeaturesVersion, string EngineRevision, string ExtractionProfile)
{
    public const string PinnedBlissRevision = "0de922dd6121e11f958509f05a30444dcf2d12d2";
}
public sealed record AnalyzedTrack(long TrackId, long ArtistId, long AlbumId, string Artist,
    string Album, string Title, FileFingerprint Fingerprint, AnalysisIdentity Analysis, float[] Features,
    AudioRecoveryReport? Recovery = null);
// These durations are demuxer-reported estimates, never exact lost-audio claims.
public sealed record SkippedAudioPacket(long Position,int Bytes,long Duration,int TimebaseNumerator,
    int TimebaseDenominator,string Operation="send_audio_packet",int NativeCode=-1094995529);
public sealed record AudioRecoveryReport(double SourceEstimatedSeconds,double DecodedSeconds,
    SkippedAudioPacket[] Packets,string DurationPrecision="source-reported estimates");
public sealed record InventoryTrack(long TrackId, FileFingerprint Fingerprint, AnalysisIdentity RequiredAnalysis);
public sealed record CacheDocument(int SchemaVersion, AnalyzedTrack[] Tracks);
public sealed record CacheEntryCheck(long TrackId, CacheEntryStatus Status);
public sealed record CacheSelection(AnalyzedTrack[] ValidTracks, CacheEntryCheck[] Checks);

public sealed record Recommendation(long TrackId, int SequenceNumber, bool IsOpeningSeed,
    double AnchorDistance, double? TransitionDistance, double AnchorScore, double? TransitionScore,
    double Score, bool ArtistSpacingRelaxed, long[] MatchedSeedIds);
public sealed record SessionState(Guid SessionId, SessionStatus Status, int EmittedCount, int RemainingCount,
    long LeadTrackId, long? PreviousTrackId, long[] SeedMemberIds);
public sealed record RecommendationBatch(Recommendation[] Tracks, SessionState State);
