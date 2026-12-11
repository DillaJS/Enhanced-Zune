using System.Text;
using System.Text.Json;
using Zune.SmartDj.Core;
namespace Zune.SmartDj.Host;

internal sealed class AnalysisStoreException : IOException
{
    internal AnalysisStoreException(string operation,Exception inner):base("analysis_store_"+operation+": "+inner.Message,inner) { }
}
internal interface IAnalysisJournal : IDisposable
{
    Dictionary<long,AnalyzedTrack> Replay();
    HostCheckpoint ReadCheckpoint();
    void Append(AnalyzedTrack track);
    void SaveCheckpoint(HostCheckpoint state);
}

// One coordinator owns a store directory. Appending one completed row never rewrites
// the catalog; startup replays latest row per stable ID. Compaction is explicit only.
public sealed class AnalysisJournal : IAnalysisJournal
{
    private sealed record Entry(int SchemaVersion, AnalyzedTrack Track);
    private readonly string directory;
    private readonly string journal;
    private readonly FileStream owner;
    private readonly Action<FileStream,byte[]>? appendWriter;
    private bool appendPoisoned;
    public AnalysisJournal(string directory):this(directory,null) { }
    internal AnalysisJournal(string directory,Action<FileStream,byte[]>? appendWriter)
    {
        this.directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(this.directory);
        owner = new FileStream(Path.Combine(this.directory,"owner.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        journal = Path.Combine(this.directory, "analysis.jsonl");
        this.appendWriter=appendWriter;
    }
    public Dictionary<long, AnalyzedTrack> Replay()
    {
        var result = new Dictionary<long, AnalyzedTrack>();
        if (!File.Exists(journal)) return result;
        byte[] bytes = File.ReadAllBytes(journal);
        int start = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != (byte)'\n') continue;
            if (i > start)
            {
                var entry = JsonSerializer.Deserialize<Entry>(bytes.AsSpan(start, i-start)) ?? throw new InvalidDataException("Empty journal entry.");
                if (entry.SchemaVersion != 1) throw new InvalidDataException("Unsupported journal schema.");
                _ = new SmartDjCatalog(new[] {entry.Track});
                result[entry.Track.TrackId] = entry.Track with {Recovery=ValidateRecovery(entry.Track.Recovery)};
            }
            start = i+1;
        }
        // An unterminated final write is uncommitted, even if its JSON parses.
        // Truncate only this tail before appending; complete corrupt lines fail explicitly.
        if (start != bytes.Length)
        {
            using var output = new FileStream(journal, FileMode.Open, FileAccess.Write, FileShare.Read);
            output.SetLength(start); output.Flush(true);
        }
        return result;
    }
    public void Append(AnalyzedTrack track)
    {
        if(appendPoisoned)throw new AnalysisStoreException("append_rollback_failed_requires_reopen",new IOException("Journal append remains blocked after unverified rollback."));
        _ = new SmartDjCatalog(new[] {track});
        track=track with {Recovery=ValidateRecovery(track.Recovery)};
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Entry(1, track))+"\n");
        try
        {
            // Deny concurrent writers while checking/rolling back only this append.
            // No managed write buffer: a failed write cannot be flushed after rollback.
            using var output = new FileStream(journal,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.Read,1,FileOptions.WriteThrough);
            long before=output.Length;output.Position=before;
            try
            {
                if(appendWriter is null)output.Write(bytes);else appendWriter(output,bytes);
                output.Flush(true);
            }
            catch(Exception error)when(error is IOException or UnauthorizedAccessException)
            {
                try
                {
                    long count=output.Length-before;
                    if(count<0||count>bytes.Length)throw new InvalidDataException("Journal tail is not this operation's append.");
                    output.Position=before;byte[] tail=new byte[(int)count];output.ReadExactly(tail);
                    if(!tail.AsSpan().SequenceEqual(bytes.AsSpan(0,(int)count)))throw new InvalidDataException("Journal tail differs from this operation's bytes.");
                    output.SetLength(before);output.Flush(true);
                }
                catch(Exception rollback)
                {
                    appendPoisoned=true;
                    throw new AnalysisStoreException("append_rollback_failed",new AggregateException(error,rollback));
                }
                throw new AnalysisStoreException("append",error);
            }
        }
        catch(AnalysisStoreException){throw;}
        catch(Exception error)when(error is IOException or UnauthorizedAccessException){throw new AnalysisStoreException("append",error);}
    }
    public HostCheckpoint ReadCheckpoint()
    {
        string path = Path.Combine(directory,"host-state.json");
        if (!File.Exists(path)) return new(1,false,Array.Empty<PersistedJob>());
        var state = JsonSerializer.Deserialize<HostCheckpoint>(File.ReadAllBytes(path)) ?? throw new InvalidDataException("Empty host checkpoint.");
        if (state.SchemaVersion != 1 || state.Jobs is null) throw new InvalidDataException("Unsupported host checkpoint.");
        // Schema1 remains readable: older checkpoints have no attempt/per-track ledger.
        var jobs = state.Jobs.Select(j => j with { Failures = j.Failures ?? Array.Empty<TrackAnalysisFailure>() }).ToArray();
        foreach (var job in jobs)
            if (job.Attempt < 0 || job.Failures!.Any(f => f.TrackId <= 0 || f.Diagnostic is null || !job.TrackIds.Contains(f.TrackId)) ||
                job.Failures!.Select(f => f.TrackId).Distinct().Count() != job.Failures!.Length)
                throw new InvalidDataException("Invalid analysis failure checkpoint.");
        return state with { Jobs = jobs };
    }
    public void SaveCheckpoint(HostCheckpoint state)
    {
        string path = Path.Combine(directory,"host-state.json"), temp = path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using (var output = new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            { JsonSerializer.Serialize(output,state); output.Flush(true); }
            if (File.Exists(path)) File.Replace(temp,path,null); else File.Move(temp,path);
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException){throw new AnalysisStoreException("checkpoint",error);}
        finally { if (File.Exists(temp)) {try{File.Delete(temp);}catch(IOException){}catch(UnauthorizedAccessException){}} }
    }
    public void Dispose() => owner.Dispose();
    internal static AudioRecoveryReport? ValidateRecovery(AudioRecoveryReport? report)
    {
        if(report is null)return null;
        if(report.DurationPrecision!="source-reported estimates"||report.Packets is null)throw new InvalidDataException("Invalid recovery precision or packet facts.");
        return RecoveryAcceptance.Validate(report.SourceEstimatedSeconds,report.DecodedSeconds,report.Packets,true);
    }
}
