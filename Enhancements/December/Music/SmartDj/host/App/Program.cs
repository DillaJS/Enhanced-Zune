using System.Diagnostics;
using System.Text;
using Zune.SmartDj.Core;
using Zune.SmartDj.Host;

internal static class Program
{
    private static Dictionary<string,string> Options(string[] args)
    {
        if(args.Length%2!=0)throw new ArgumentException("Each argument requires an explicit value.");
        var options=new Dictionary<string,string>(StringComparer.Ordinal);
        for(int i=0;i<args.Length;i+=2)
            if(!new[]{"--parent","--store","--production","--native-directory","--worker","--temporary","--owned-test-root","--owned-fixture","--owned-start-empty","--owned-analysis-delay-ms"}.Contains(args[i])||!options.TryAdd(args[i],args[i+1]))
                throw new ArgumentException("Unknown or repeated argument.");
        return options;
    }
    private static string Inside(string path,string root)
    {
        string full=Path.GetFullPath(path),prefix=Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
        if(!full.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))throw new ArgumentException("Owned fixture/store path must be inside the explicit owned test root.");
        return full;
    }
    private static async Task<int> Main(string[] args)
    {
        try
        {
            var options=Options(args);
            if(!options.TryGetValue("--parent",out string? parentText)||!int.TryParse(parentText,out int parent)||parent<=0||!options.TryGetValue("--store",out string? store))return 2;
            using(var check=Process.GetProcessById(parent))if(check.HasExited)return 2;
            using(var current=Process.GetCurrentProcess())current.PriorityClass=ProcessPriorityClass.BelowNormal;
            bool owned=options.TryGetValue("--owned-test-root",out string? root);
            bool production=options.TryGetValue("--production",out var productionText)&&bool.Parse(productionText);
            if(owned&&production)throw new ArgumentException("Production and owned fake-provider modes cannot be combined.");
            string Required(string key)=>options.TryGetValue(key,out var value)?value:throw new ArgumentException("Missing "+key);
            var inventory=new PushInventoryProvider();
            IInventoryProvider inventoryProvider=production?new FileFingerprintInventoryProvider(inventory):inventory;
            using var resourceBudget=production?AnalysisWorkerBudget.FromAvailableMemory():null;
            var pcmProvider=production?new FfmpegPcmProvider(Required("--native-directory"),Required("--temporary"),new(null,null)):null;
            await using var realAnalyzer=production?new BlissProcessAnalyzer(pcmProvider!,Required("--worker"),FfmpegAnalysisRuntime.WorkerSha256,long.MaxValue/sizeof(float),resourceBudget!.ConfigureWorker):null;
            ITrackAnalyzer analyzer=realAnalyzer??(ITrackAnalyzer)new UnavailableTrackAnalyzer();
            if(owned)
            {
                if(!options.TryGetValue("--owned-fixture",out var fixturePath)||!Directory.Exists(root)||File.ReadAllText(Path.Combine(root!,".smartdj-owned-fixture"))!="owned-smartdj-fixture-v1")
                    throw new ArgumentException("Explicit owned fixture root marker and fixture are required.");
                store=Inside(store,root!);fixturePath=Inside(fixturePath,root!);
                var fixture=AnalysisCache.Load(fixturePath).Tracks;
                int delay=options.TryGetValue("--owned-analysis-delay-ms",out var delayText)?int.Parse(delayText):0;
                if(delay<0||delay>5000)throw new ArgumentException("Invalid owned-test delay.");
                analyzer=new OwnedFixtureAnalyzer(fixture,delay);
                if(!options.TryGetValue("--owned-start-empty",out var empty)||!bool.Parse(empty))
                {
                    using var journal=new AnalysisJournal(store);
                    var prior=journal.Replay();
                    foreach(var track in fixture)if(!prior.TryGetValue(track.TrackId,out var old)||old.Fingerprint!=track.Fingerprint||old.Analysis!=track.Analysis)journal.Append(track);
                }
            }
            else if(options.Keys.Any(k=>k.StartsWith("--owned-",StringComparison.Ordinal)))throw new ArgumentException("Owned test flags require an explicit owned root.");
            if(!production&&options.Keys.Any(k=>k is "--native-directory" or "--worker" or "--temporary"))throw new ArgumentException("Production resource paths require explicit --production true.");
            Console.InputEncoding=new UTF8Encoding(false);Console.OutputEncoding=new UTF8Encoding(false);
            using var closing=new CancellationTokenSource();
            using var outputLock=new SemaphoreSlim(1,1);
            async Task WriteLine(string line)
            {
                await outputLock.WaitAsync();try {await Console.Out.WriteLineAsync(line);await Console.Out.FlushAsync();}finally{outputLock.Release();}
            }
            await using var coordinator=new AnalysisCoordinator(inventoryProvider,analyzer,store);
            await using var protocol=new XmlProtocol(coordinator,inventory,owned||production,WriteLine,production?"Production":owned?"OwnedFixture":"Unavailable");
            var watcher=Task.Run(async()=>
            {
                while(!closing.IsCancellationRequested)
                {
                    try {using var process=Process.GetProcessById(parent);if(process.HasExited){closing.Cancel();return;}}
                    catch(ArgumentException){closing.Cancel();return;}
                    try {await Task.Delay(500,closing.Token);}catch(OperationCanceledException){return;}
                }
            });
            try
            {
                while(!closing.IsCancellationRequested&&!protocol.QuitRequested)
                {
                    string? line=await Console.In.ReadLineAsync(closing.Token);
                    if(line is null)break;
                    await protocol.HandleLineAsync(line);
                }
            }
            catch(OperationCanceledException)when(closing.IsCancellationRequested) { }
            finally {closing.Cancel();await watcher;}
            return 0;
        }
        catch(Exception e){await Console.Error.WriteLineAsync("smartdj_host_failed:"+e.GetBaseException().Message);return 1;}
    }
    // This implementation is reachable only through explicit owned-fixture CLI flags.
    // It reuses saved JSON vectors and never opens audio or performs extraction.
    private sealed class OwnedFixtureAnalyzer : ITrackAnalyzer
    {
        private readonly Dictionary<long,AnalyzedTrack> tracks;
        private readonly int delay;
        public OwnedFixtureAnalyzer(IEnumerable<AnalyzedTrack> tracks,int delay){this.tracks=tracks.ToDictionary(t=>t.TrackId);this.delay=delay;}
        public async Task<TrackAnalysis> AnalyzeAsync(InventoryItem item,CancellationToken ct)
        {
            if(delay>0)await Task.Delay(delay,ct);ct.ThrowIfCancellationRequested();
            if(!tracks.TryGetValue(item.TrackId,out var saved)||saved.Analysis!=item.RequiredAnalysis||saved.Fingerprint!=item.Fingerprint)
                throw new InvalidDataException("owned_fixture_identity_mismatch");
            return new(saved.Analysis,(float[])saved.Features.Clone());
        }
    }
}
