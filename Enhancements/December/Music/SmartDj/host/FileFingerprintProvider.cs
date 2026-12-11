using System.Security.Cryptography;
using Zune.SmartDj.Core;
namespace Zune.SmartDj.Host;

public sealed class SourceFileLease : IAsyncDisposable
{
    private readonly FileStream input;
    private readonly InventoryItem expected;
    private readonly IAnalysisSourceAvailability availability;
    public string SourcePath {get;}
    public FileFingerprint Fingerprint {get;private set;} = null!;
    private SourceFileLease(InventoryItem expected,string path,FileStream input,IAnalysisSourceAvailability availability){this.expected=expected;SourcePath=path;this.input=input;this.availability=availability;}
    public static string ResolveFilePath(string source)
    {
        string supplied=source;
        if(Uri.TryCreate(supplied,UriKind.Absolute,out var uri))
        {
            if(!uri.IsFile)throw new ArgumentException("A file source is required.");
            supplied=uri.LocalPath;
        }
        if(!Path.IsPathRooted(supplied))throw new ArgumentException("A rooted file source is required.");
        return Path.GetFullPath(supplied);
    }
    public static Task<SourceFileLease> AcquireAsync(InventoryItem expected,CancellationToken ct,IAnalysisSourceAvailability? availability=null)
        =>AcquireCoreAsync(expected,ct,availability??WindowsAnalysisSourceAvailability.Default,static path=>new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,131072,FileOptions.Asynchronous|FileOptions.SequentialScan));
    internal static async Task<SourceFileLease> AcquireCoreAsync(InventoryItem expected,CancellationToken ct,IAnalysisSourceAvailability availability,Func<string,FileStream> openSource)
    {
        ct.ThrowIfCancellationRequested();
        string path=ResolveFilePath(expected.Fingerprint.PathKey);
        availability.EnsureAvailable(path);
        var input=openSource(path);
        var lease=new SourceFileLease(expected,path,input,availability);
        try
        {
            lease.Fingerprint=await lease.MeasureAsync(ct).ConfigureAwait(false);
            if(expected.Fingerprint.Sha256 is string hash&&!hash.Equals(lease.Fingerprint.Sha256,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("native_source_sha256_mismatch");
            return lease;
        }
        catch {await lease.DisposeAsync();throw;}
    }
    private (long Size,long Written) Metadata()
    {
        var info=new FileInfo(SourcePath);info.Refresh();
        if(!info.Exists||info.Length!=expected.Fingerprint.SizeBytes||info.LastWriteTimeUtc.Ticks!=expected.Fingerprint.LastWriteUtcTicks)
            throw new InvalidDataException("native_source_size_or_time_mismatch");
        return(info.Length,info.LastWriteTimeUtc.Ticks);
    }
    private async Task<FileFingerprint> MeasureAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();EnsureAvailable();var before=Metadata();input.Position=0;
        string hash=Convert.ToHexString(await SHA256.HashDataAsync(input,ct).ConfigureAwait(false)).ToLowerInvariant();
        var after=Metadata();if(before!=after||input.Length!=after.Size)throw new InvalidDataException("source_changed_during_fingerprint");
        return new(expected.Fingerprint.PathKey,after.Size,after.Written,hash);
    }
    public void EnsureAvailable()=>availability.EnsureAvailable(SourcePath);
    public async Task VerifyUnchangedAsync(CancellationToken ct)
    {
        var current=await MeasureAsync(ct).ConfigureAwait(false);
        if(current!=Fingerprint)throw new InvalidDataException("source_changed_during_decode");
    }
    public ValueTask DisposeAsync()=>input.DisposeAsync();
}

// Native metadata is captured passively. Real file reads occur only when an explicit
// analysis/verification job calls GetCurrentTrackAsync, never while opening Settings.
public sealed class FileFingerprintInventoryProvider : IInventoryProvider,IInventoryFingerprintTrust,IInventoryCacheEvidence,IInventoryCoverageRevision
{
    private sealed record Proof(InventoryItem Native,InventoryItem Verified);
    private readonly IInventoryProvider native;
    private readonly IAnalysisSourceAvailability availability;
    private readonly object gate=new();
    private readonly Dictionary<long,Proof> proofs=new();
    private Dictionary<long,InventoryItem?> observations=new();
    private string? snapshotGeneration;
    private long coverageRevision;
    long IInventoryCoverageRevision.CoverageRevision => Interlocked.Read(ref coverageRevision);
    public FileFingerprintInventoryProvider(IInventoryProvider native,IAnalysisSourceAvailability? availability=null){this.native=native;this.availability=availability??WindowsAnalysisSourceAvailability.Default;}
    private static bool SameMetadata(FileFingerprint a,FileFingerprint b)=>a.PathKey==b.PathKey&&a.SizeBytes==b.SizeBytes&&a.LastWriteUtcTicks==b.LastWriteUtcTicks;
    private static bool SameNative(InventoryItem a,InventoryItem b)=>a.TrackId==b.TrackId&&a.Generation==b.Generation&&SameMetadata(a.Fingerprint,b.Fingerprint)&&a.RequiredAnalysis==b.RequiredAnalysis;
    private static InventoryItem Stat(InventoryItem item,bool keepExpectedHash=false)
    {
        var info=new FileInfo(SourceFileLease.ResolveFilePath(item.Fingerprint.PathKey));info.Refresh();
        if(!info.Exists)throw new FileNotFoundException("Source missing or inaccessible.",item.Fingerprint.PathKey);
        return item with{Fingerprint=new(item.Fingerprint.PathKey,info.Length,info.LastWriteTimeUtc.Ticks,keepExpectedHash?item.Fingerprint.Sha256:null)};
    }
    public async Task<InventorySnapshot> CaptureAsync(CancellationToken ct)
    {
        var snapshot=await native.CaptureAsync(ct).ConfigureAwait(false);
        var metadata=await Task.Run(()=>snapshot.Tracks.ToDictionary(t=>t.TrackId,t=>
        {
            ct.ThrowIfCancellationRequested();
            try{return Stat(t);}
            catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException){return null;}
        }),ct).ConfigureAwait(false);
        lock(gate)
        {
            if(snapshotGeneration!=snapshot.Generation){proofs.Clear();snapshotGeneration=snapshot.Generation;}
            observations=metadata;
            Interlocked.Increment(ref coverageRevision);
            return snapshot with {Tracks=snapshot.Tracks.Select(t=>metadata[t.TrackId] is not InventoryItem observed?t:
                proofs.TryGetValue(t.TrackId,out var p)&&SameNative(observed,p.Native)?observed with {Fingerprint=p.Verified.Fingerprint}:observed).ToArray()};
        }
    }
    public async Task<InventoryItem?> GetCurrentTrackAsync(long id,CancellationToken ct)
    {
        var raw=await native.GetCurrentTrackAsync(id,ct).ConfigureAwait(false);if(raw is null)return null;
        var item=Stat(raw,true);
        await using var file=await SourceFileLease.AcquireAsync(item,ct,availability).ConfigureAwait(false);
        var after=await native.GetCurrentTrackAsync(id,ct).ConfigureAwait(false);
        if(after is null||!SameNative(item,Stat(after,true)))throw new InvalidDataException("native_generation_changed_during_fingerprint");
        var verified=item with {Fingerprint=file.Fingerprint};
        lock(gate)
        {
            proofs[id]=new(item,verified);
            observations[id]=item with{Fingerprint=item.Fingerprint with{Sha256=null}};
            Interlocked.Increment(ref coverageRevision);
        }
        return verified;
    }
    public bool IsVerified(InventoryItem item)
    {
        lock(gate)return proofs.TryGetValue(item.TrackId,out var p)&&item.Generation==p.Verified.Generation&&
            item.Fingerprint==p.Verified.Fingerprint&&item.RequiredAnalysis==p.Verified.RequiredAnalysis&&item.Fingerprint.Sha256 is not null;
    }
    public CacheValidationEvidence EvidenceFor(InventoryItem current,AnalyzedTrack saved)
    {
        lock(gate)
        {
            if(!observations.TryGetValue(current.TrackId,out var observed)||observed is null||!SameNative(current,observed)||
                saved.Analysis!=current.RequiredAnalysis||!SameMetadata(current.Fingerprint,saved.Fingerprint)||
                saved.Fingerprint.Sha256 is not string previousHash||previousHash.Length!=64||!previousHash.All(Uri.IsHexDigit))return CacheValidationEvidence.Unknown;
            if(current.Fingerprint.Sha256 is string hash)
                return IsVerified(current)&&hash.Equals(previousHash,StringComparison.OrdinalIgnoreCase)?CacheValidationEvidence.HashVerifiedThisGeneration:CacheValidationEvidence.Unknown;
            // Honest cheap reuse: current file metadata matches the persisted analysis.
            // The old SHA is retained only in the saved row, never invented as current proof.
            return CacheValidationEvidence.MetadataMatched;
        }
    }
}
