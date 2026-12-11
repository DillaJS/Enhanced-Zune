using Zune.SmartDj.Core;
namespace Zune.SmartDj.Host;

// Caller must supply a budget deliberately. Null fields mean explicitly unbounded;
// no development15minute duration policy is inherited here and nothing is clipped.
public sealed record PcmResourceBudget(long? MaximumSamples,long? MaximumPcmBytes);
public sealed class FfmpegPcmProvider : IPcmProvider
{
    private readonly string tempDirectory;
    private readonly PcmResourceBudget budget;
    public FfmpegPcmProvider(string nativeDirectory,string tempDirectory,PcmResourceBudget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        if(budget.MaximumSamples is <=0||budget.MaximumPcmBytes is <=0)throw new ArgumentOutOfRangeException(nameof(budget));
        if(!BitConverter.IsLittleEndian)throw new PlatformNotSupportedException("Canonical PCM requires little-endian float32.");
        FfmpegAnalysisRuntime.Initialize(nativeDirectory);
        this.tempDirectory=Path.GetFullPath(tempDirectory);Directory.CreateDirectory(this.tempDirectory);this.budget=budget;
    }
    public async Task<IPreparedPcm> PrepareAsync(InventoryItem track,CancellationToken ct)
    {
        if(track.RequiredAnalysis!=new AnalysisIdentity(2,AnalysisIdentity.PinnedBlissRevision,FfmpegAnalysisRuntime.ExtractionProfile))
            throw new InvalidDataException("Full-source FFmpeg analysis profile mismatch.");
        if(string.IsNullOrWhiteSpace(track.Fingerprint.Sha256))throw new InvalidDataException("Source requires real SHA256 verification before decode.");
        SourceFileLease? source=null;string partial=Path.Combine(tempDirectory,Guid.NewGuid().ToString("N")+".partial"),final=Path.ChangeExtension(partial,"f32");
        try
        {
            source=await SourceFileLease.AcquireAsync(track,ct).ConfigureAwait(false);
            long samples=0;float[] pcm=new float[8192];byte[] bytes=new byte[8192*sizeof(float)];
            Mp3MetadataLayout? metadataLayout=null;
            AudioRecoveryReport? recovery=null;
            while(true)
            {
            try
            {
            source.EnsureAvailable();
            using var decoder=new FfmpegMonoDecoder(source.SourcePath,source.Fingerprint.SizeBytes,ct,metadataLayout);
            await using(var output=new FileStream(partial,FileMode.CreateNew,FileAccess.Write,FileShare.Read,131072,FileOptions.Asynchronous|FileOptions.SequentialScan))
            {
                while(true)
                {
                    ct.ThrowIfCancellationRequested();int read=decoder.Read(pcm);if(read==0)break;
                    long next=checked(samples+read),size=checked(next*sizeof(float));
                    if(budget.MaximumSamples is long sampleLimit&&next>sampleLimit||budget.MaximumPcmBytes is long byteLimit&&size>byteLimit)
                        throw new InvalidDataException("Explicit PCM resource budget exceeded; source was not truncated.");
                    for(int i=0;i<read;i++)if(!float.IsFinite(pcm[i]))throw new InvalidDataException("Nonfinite decoded audio sample.");
                    Buffer.BlockCopy(pcm,0,bytes,0,read*sizeof(float));
                    await output.WriteAsync(bytes.AsMemory(0,read*sizeof(float)),ct).ConfigureAwait(false);samples=next;
                }
                await output.FlushAsync(ct).ConfigureAwait(false);output.Flush(true);
                recovery=decoder.Recovery;
            }
            break;
            }
            catch(KnownMp3MetadataException metadata)when(metadataLayout is null)
            {
                // Discard the entire failed extraction before starting again.
                // Every audio byte is retained by the verified metadata view.
                await DeleteOwnedFileAsync(partial).ConfigureAwait(false);samples=0;metadataLayout=metadata.Layout;
                await source.VerifyUnchangedAsync(ct).ConfigureAwait(false);
            }
            }
            await source.VerifyUnchangedAsync(ct).ConfigureAwait(false);ct.ThrowIfCancellationRequested();
            File.Move(partial,final);
            var lease=new PcmLease(final,samples,track.RequiredAnalysis,source,recovery);source=null;return lease;
        }
        catch(Exception error)
        {
            if(source is not null)await source.DisposeAsync().ConfigureAwait(false);
            await DeleteOwnedFileAsync(partial).ConfigureAwait(false);await DeleteOwnedFileAsync(final).ConfigureAwait(false);
            if(error is InvalidDataException)throw new InvalidDataException($"trackId={track.TrackId}; {error.Message}",error);
            throw;
        }
    }
    private static async Task DeleteOwnedFileAsync(string path)
    {
        for(int i=0;;i++)
        {
            try {File.Delete(path);return;}
            catch(IOException)when(i<20){await Task.Delay(20).ConfigureAwait(false);}
        }
    }
    private sealed class PcmLease : IPreparedPcm,IRecoveredPcm
    {
        public string Path {get;}
        public long SampleCount {get;}
        public AnalysisIdentity Identity {get;}
        public AudioRecoveryReport? Recovery {get;}
        private SourceFileLease? source;
        public PcmLease(string path,long count,AnalysisIdentity identity,SourceFileLease source,AudioRecoveryReport? recovery){Path=path;SampleCount=count;Identity=identity;this.source=source;Recovery=recovery;}
        public async ValueTask DisposeAsync()
        {
            var current=Interlocked.Exchange(ref source,null);if(current is null)return;
            try {await DeleteOwnedFileAsync(Path).ConfigureAwait(false);}
            finally {await current.DisposeAsync().ConfigureAwait(false);}
        }
    }
}
