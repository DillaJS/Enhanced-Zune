using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Zune.SmartDj.Core;
namespace Zune.SmartDj.Host;

// Decoder binding is intentionally injected. The production implementation must provide
// completed canonical float32 LE mono22050 PCM and an honest decoder/span profile.
public interface IPreparedPcm : IAsyncDisposable
{
    string Path { get; }
    long SampleCount { get; }
    AnalysisIdentity Identity { get; }
}
public interface IPcmProvider
{
    Task<IPreparedPcm> PrepareAsync(InventoryItem track,CancellationToken cancellationToken);
}
public interface IRecoveredPcm
{
    AudioRecoveryReport? Recovery {get;}
}

public sealed class BlissProcessAnalyzer : ITrackAnalyzer,IAsyncDisposable
{
    private readonly IPcmProvider pcmProvider;
    private readonly string executable;
    private readonly long maximumSamples;
    private readonly Action<Process>? configureWorker;
    private readonly SemaphoreSlim serial = new(1,1);
    private Process? process;
    private Task? diagnosticsDrain;
    private string? lastDiagnostic;
    private bool disposed;
    private int workerId;
    private int outstanding;
    public int? WorkerProcessId=>Volatile.Read(ref workerId) is int id&&id!=0?id:null;
    public bool HasOutstandingRequest=>Volatile.Read(ref outstanding)!=0;
    public BlissProcessAnalyzer(IPcmProvider pcmProvider,string executable,string expectedSha256,long maximumSamples,Action<Process>? configureWorker=null)
    {
        this.pcmProvider=pcmProvider; this.executable=System.IO.Path.GetFullPath(executable); this.maximumSamples=maximumSamples;this.configureWorker=configureWorker;
        if(maximumSamples<=0) throw new ArgumentOutOfRangeException(nameof(maximumSamples));
        if(!Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(this.executable))).Equals(expectedSha256,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Worker executable pin mismatch.");
    }
    private void Start()
    {
        if(process is not null && !process.HasExited) return;
        Reset();
        var start=new ProcessStartInfo(executable) { UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
            StandardInputEncoding=new UTF8Encoding(false),StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8 };
        start.ArgumentList.Add(maximumSamples.ToString(System.Globalization.CultureInfo.InvariantCulture));
        process=Process.Start(start)??throw new InvalidOperationException("Cannot start Bliss worker.");
        process.PriorityClass=ProcessPriorityClass.BelowNormal;
        configureWorker?.Invoke(process); // Explicit composition-owned resource job, before any request.
        Volatile.Write(ref workerId,process.Id);
        var running=process;
        diagnosticsDrain=Task.Run(async()=>
        {
            try { while(await running.StandardError.ReadLineAsync().ConfigureAwait(false) is string line) lastDiagnostic=line; }
            catch(ObjectDisposedException) { }
            catch(IOException) { }
        });
    }
    private void Reset()
    {
        if(process is null) return;
        try { if(!process.HasExited) process.Kill(entireProcessTree:true); } catch(InvalidOperationException) { }
        process.Dispose(); process=null;Volatile.Write(ref workerId,0);
    }
    public async Task<TrackAnalysis> AnalyzeAsync(InventoryItem track,CancellationToken ct)
    {
        await serial.WaitAsync(ct).ConfigureAwait(false);
        IPreparedPcm? pcm=null;
        try
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            pcm=await pcmProvider.PrepareAsync(track,ct).ConfigureAwait(false);
            if(pcm.Identity!=track.RequiredAnalysis) throw new InvalidDataException("PCM analysis profile mismatch.");
            if(pcm.SampleCount<0) throw new InvalidDataException("Invalid PCM sample count.");
            Start();
            var running=process!;
            using var registration=ct.Register(()=> { try { if(!running.HasExited) running.Kill(entireProcessTree:true); } catch(InvalidOperationException) { } });
            string requestId=Guid.NewGuid().ToString("N");
            string request=JsonSerializer.Serialize(new {request_id=requestId,track_id=track.TrackId,fingerprint=track.Fingerprint,
                pcm_path=pcm.Path,sample_rate=22050,channels=1});
            if(Encoding.UTF8.GetByteCount(request)>32768) throw new InvalidDataException("Worker request too large.");
            await running.StandardInput.WriteLineAsync(request.AsMemory(),ct).ConfigureAwait(false);
            await running.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            Volatile.Write(ref outstanding,1);
            string line=await running.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) ?? throw new IOException("Worker ended without result: "+lastDiagnostic);
            using var document=JsonDocument.Parse(line);
            var r=document.RootElement;
            if(r.GetProperty("request_id").GetString()!=requestId || r.GetProperty("track_id").GetInt64()!=track.TrackId ||
                r.GetProperty("fingerprint").Deserialize<FileFingerprint>()!=track.Fingerprint)
                throw new InvalidDataException("Worker identity echo mismatch.");
            if(r.GetProperty("status").GetString()!="ok") throw new InvalidDataException("Bliss worker status: "+r.GetProperty("status").GetString());
            if(r.GetProperty("features_version").GetInt32()!=2 || r.GetProperty("sample_count").GetInt64()!=pcm.SampleCount)
                throw new InvalidDataException("Worker result format mismatch.");
            float[] features=r.GetProperty("features").EnumerateArray().Select(v=>v.GetSingle()).ToArray();
            if(features.Length!=23 || features.Any(v=>!float.IsFinite(v))) throw new InvalidDataException("Invalid worker features.");
            ct.ThrowIfCancellationRequested();
            return new(pcm.Identity,features,(pcm as IRecoveredPcm)?.Recovery);
        }
        catch
        {
            Reset();
            ct.ThrowIfCancellationRequested();
            throw;
        }
        finally
        {
            Volatile.Write(ref outstanding,0);
            try {if(pcm is not null)await pcm.DisposeAsync().ConfigureAwait(false);}
            finally {serial.Release();}
        }
    }
    public async ValueTask DisposeAsync()
    {
        await serial.WaitAsync().ConfigureAwait(false);
        try { if(disposed) return; disposed=true; Reset(); }
        finally { serial.Release(); }
        if(diagnosticsDrain is not null) await diagnosticsDrain.ConfigureAwait(false);
    }
}
