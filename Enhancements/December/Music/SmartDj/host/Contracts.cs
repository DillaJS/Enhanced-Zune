using Zune.SmartDj.Core;
namespace Zune.SmartDj.Host;

public enum AnalysisPath { Automatic, Manual, OnDemand }
public enum AnalysisJobStatus { Pending, Running, Paused, Completed, Stopped, Failed }
public enum MixStartStatus { Ready, NeedsAnalysis }
public sealed record InventoryItem(long TrackId, long ArtistId, long AlbumId, string Artist, string Album,
    string Title, FileFingerprint Fingerprint, AnalysisIdentity RequiredAnalysis, string Generation);
public sealed record InventorySnapshot(string Generation, InventoryItem[] Tracks);
public sealed record TrackAnalysis(AnalysisIdentity Identity, float[] Features,AudioRecoveryReport? Recovery=null);
public interface IInventoryProvider
{
    Task<InventorySnapshot> CaptureAsync(CancellationToken cancellationToken);
    Task<InventoryItem?> GetCurrentTrackAsync(long trackId, CancellationToken cancellationToken);
}
public interface ITrackAnalyzer
{
    Task<TrackAnalysis> AnalyzeAsync(InventoryItem track, CancellationToken cancellationToken);
}
// Implemented by real-file verification providers. Unknown fingerprints cannot
// qualify a cache row merely because two nullable hash fields compare equal.
public interface IInventoryFingerprintTrust
{
    bool IsVerified(InventoryItem item);
}
public enum CacheValidationEvidence { Unknown, MetadataMatched, HashVerifiedThisGeneration }
public interface IInventoryCacheEvidence
{
    CacheValidationEvidence EvidenceFor(InventoryItem current,AnalyzedTrack saved);
}
internal interface IInventoryCoverageRevision
{
    long CoverageRevision { get; }
}
public sealed record Coverage(int AnalyzedTracks, int TotalTracks, int SelectedAnalyzed, int SelectedTotal);
public sealed record TrackAnalysisFailure(long TrackId, string Diagnostic, string? Title = null, string? Path = null);
public sealed record AnalysisJobView(Guid Id, AnalysisPath Path, AnalysisJobStatus Status, long[] TrackIds,
    int CompletedTracks, int TotalTracks, long? ActiveTrackId, string? Diagnostic,
    int Attempt = 0, TrackAnalysisFailure[]? Failures = null, bool AttemptStartedHere = false, int DeferredTracks = 0, bool WaitingForSource = false);
public sealed record CoordinatorView(bool AutomaticEnabled, long? ActiveTrackId, Coverage Coverage, AnalysisJobView[] Jobs);
public sealed record MixStartResult(MixStartStatus Status, bool RequiresIncompleteModal, Coverage Coverage,
    Guid? AnalysisJobId, SmartDjSession? Session);
public sealed record PersistedJob(Guid Id, AnalysisPath Path, AnalysisJobStatus Status, long[] TrackIds,
    string RequestKey, string? Diagnostic, int Attempt = 0, TrackAnalysisFailure[]? Failures = null, long[]? DeferredTrackIds = null);
public sealed record HostCheckpoint(int SchemaVersion, bool AutomaticEnabled, PersistedJob[] Jobs);
