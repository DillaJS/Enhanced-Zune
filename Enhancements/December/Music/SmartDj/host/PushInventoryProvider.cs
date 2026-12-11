namespace Zune.SmartDj.Host;

// Explicit native snapshots only. No filesystem enumeration or Collection reader.
public sealed record NativeTrackMetadata(InventoryItem Item,int DurationSeconds,Guid ServiceId);
public sealed class PushInventoryProvider : IInventoryProvider
{
    private readonly object gate=new();
    private string generation="uninitialized";
    private bool initialized;
    private Dictionary<long,NativeTrackMetadata> tracks=new();
    public string Generation { get {lock(gate) return generation;} }
    public NativeTrackMetadata[] Snapshot() {lock(gate) return tracks.Values.ToArray();}
    public bool Replace(string generation,IEnumerable<NativeTrackMetadata> metadata)
    {
        if(string.IsNullOrWhiteSpace(generation)) throw new ArgumentException("Missing inventory generation.");
        var replacement=metadata.ToDictionary(t=>t.Item.TrackId);
        if(replacement.Values.Any(t=>t.DurationSeconds<0 || string.IsNullOrWhiteSpace(t.Item.Generation)))
            throw new ArgumentException("Missing native duration/generation.");
        lock(gate)
        {
            if(initialized&&this.generation==generation)
            {
                if(tracks.Count!=replacement.Count||replacement.Any(p=>!tracks.TryGetValue(p.Key,out var old)||old!=p.Value))
                    throw new InvalidDataException("inventory_generation_reused");
                return false;
            }
            this.generation=generation;tracks=replacement;initialized=true;return true;
        }
    }
    public Task<InventorySnapshot> CaptureAsync(CancellationToken ct)
    {ct.ThrowIfCancellationRequested();lock(gate) return Task.FromResult(new InventorySnapshot(generation,tracks.Values.Select(t=>t.Item).ToArray()));}
    public Task<InventoryItem?> GetCurrentTrackAsync(long trackId,CancellationToken ct)
    {ct.ThrowIfCancellationRequested();lock(gate) return Task.FromResult(tracks.TryGetValue(trackId,out var t)?t.Item:null);}
}
public sealed class UnavailableTrackAnalyzer : ITrackAnalyzer
{
    public Task<TrackAnalysis> AnalyzeAsync(InventoryItem track,CancellationToken ct)
        => Task.FromException<TrackAnalysis>(new NotSupportedException("production_pcm_provider_unavailable"));
}
