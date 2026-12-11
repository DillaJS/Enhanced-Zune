using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Zune.SmartDj.Core;
namespace Zune.SmartDj.Host;

public static class XmlLineCodec
{
    public const int MaximumEncodedLine=16*1024*1024;
    public static string Encode(XElement value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value.ToString(SaveOptions.DisableFormatting)));
    public static XElement Decode(string line)
    {
        if(line.Length>MaximumEncodedLine) throw new InvalidDataException("protocol_line_too_large");
        byte[] bytes=Convert.FromBase64String(line);
        using var input=new MemoryStream(bytes);
        using var reader=XmlReader.Create(input,new XmlReaderSettings {DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=MaximumEncodedLine});
        return XElement.Load(reader,LoadOptions.None);
    }
}

// Transport dispatcher. Default unavailable is deliberate: a supplied native snapshot
// is not by itself a qualified decoder/inventory/fingerprint provider implementation.
public sealed class XmlProtocol : IAsyncDisposable
{
    private sealed class Session
    {
        public required SmartDjSession Core;
        public required string Generation;
        public required string Signature;
        public required SeedRequest Seed;
        public Queue<Recommendation> Preview=new();
        public bool Busy;
        public long AnalysisRevision;
        public long SavedPlaylistId;
    }
    private sealed class Operation
    {
        public required Guid Id;
        public required string Token;
        public required string SessionId;
        public required Session Session;
        public required int LimitType;
        public required uint Limit;
        public bool SavedRefresh;
        public long[] Recent=Array.Empty<long>();
        public bool Done;
    }
    private sealed class InventoryTransfer(Guid token,string generation,int total)
    {
        public Guid Token { get; } = token;
        public string Generation { get; } = generation;
        public int Total { get; } = total;
        public Dictionary<long,NativeTrackMetadata> Tracks { get; } = new();
    }
    private readonly object gate=new();
    private readonly AnalysisCoordinator coordinator;
    private readonly PushInventoryProvider inventory;
    private readonly bool providerAvailable;
    private readonly string mode;
    private readonly Func<string,Task> writeLine;
    private readonly Dictionary<string,Session> sessions=new();
    private readonly Dictionary<long,Session> savedSessions=new();
    private readonly LinkedList<long> savedOrder=new();
    private readonly HashSet<Guid> savedCompleted=new();
    private readonly Queue<Guid> savedCompletedOrder=new();
    private void RemoveSavedAliases(Session retired)
    {
        foreach(var alias in sessions.Where(p=>ReferenceEquals(p.Value,retired)).Select(p=>p.Key).ToArray())sessions.Remove(alias);
        foreach(var operation in operations.Where(p=>p.Value.Done&&ReferenceEquals(p.Value.Session,retired)).Select(p=>p.Key).ToArray())operations.Remove(operation);
    }
    private readonly Dictionary<Guid,Operation> operations=new();
    private readonly HashSet<Task> tasks=new();
    private readonly SemaphoreSlim querySerial=new(1,1);
    private readonly Dictionary<string,(string Request,string Response)> replies=new();
    private readonly Queue<string> replyOrder=new();
    private InventoryTransfer? pendingInventory;
    private bool disposed;
    public bool QuitRequested {get;private set;}
    public XmlProtocol(AnalysisCoordinator coordinator,PushInventoryProvider inventory,bool providerAvailable,Func<string,Task> writeLine,string mode="Injected")
    {this.coordinator=coordinator;this.inventory=inventory;this.providerAvailable=providerAvailable;this.writeLine=writeLine;this.mode=mode;}
    private static string A(XElement e,string name) => (string?)e.Attribute(name)??throw new ArgumentException("missing_"+name);
    private static long L(XElement e,string name) => long.Parse(A(e,name),CultureInfo.InvariantCulture);
    private static int I(XElement e,string name) => int.Parse(A(e,name),CultureInfo.InvariantCulture);
    private static uint U(XElement e,string name)=>uint.Parse(A(e,name),CultureInfo.InvariantCulture);
    private static bool B(XElement e,string name) => XmlConvert.ToBoolean(A(e,name));
    private static XElement Key(AnalysisIdentity a) => new("analysis",new XAttribute("version",a.FeaturesVersion),new XAttribute("revision",a.EngineRevision),new XAttribute("profile",a.ExtractionProfile));
    private static AnalysisIdentity ReadKey(XElement e)
    {
        var key=new AnalysisIdentity(I(e,"version"),A(e,"revision"),A(e,"profile"));
        if(key.FeaturesVersion!=2||string.IsNullOrWhiteSpace(key.EngineRevision)||string.IsNullOrWhiteSpace(key.ExtractionProfile))throw new ArgumentException("invalid_analysis_key");
        return key;
    }
    private static XElement CoverageElement(Coverage c) => new("coverage",new XAttribute("analyzed",c.AnalyzedTracks),new XAttribute("total",c.TotalTracks),new XAttribute("selectedAnalyzed",c.SelectedAnalyzed),new XAttribute("selectedTotal",c.SelectedTotal));
    private static XElement Error(string code,int hr=unchecked((int)0x80004005)) => new("error",new XAttribute("code",code),new XAttribute("hresult",hr));
    private static int StatusError(string status) => status=="Unavailable"?unchecked((int)0x80004001):status=="NeedsAnalysis"?unchecked((int)0x8000000a):unchecked((int)0x80004005);
    private async Task Emit(XElement value) => await writeLine(XmlLineCodec.Encode(value)).ConfigureAwait(false);
    public async Task HandleLineAsync(string line)
    {
        string id="";
        string replayKey=line;
        XElement response;
        Action? afterResponse=null;
        try
        {
            var request=XmlLineCodec.Decode(line);
            if(request.Name!="request" || A(request,"version")!="1") throw new ArgumentException("unsupported_protocol_version");
            id=A(request,"id"); if(id.Length==0 || id.Length>128) throw new ArgumentException("invalid_request_id");
            // Inventory requests can be large. Remember their exact wire identity
            // without retaining their entire Base64 strings between requests.
            if((string?)request.Attribute("operation")=="inventory")
                replayKey="#"+Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(line.AsSpan())));
            if(replies.TryGetValue(id,out var old))
            {
                if(old.Request!=replayKey) throw new ArgumentException("request_id_reused_with_different_payload");
                await writeLine(old.Response).ConfigureAwait(false);return;
            }
            (response,afterResponse)=await DispatchAsync(request).ConfigureAwait(false);
        }
        catch(Exception e) when(e is ArgumentException or InvalidDataException or FormatException or OverflowException or XmlException or KeyNotFoundException or InvalidOperationException)
        {response=new("result",new XAttribute("status","Failed"),Error(e.Message,unchecked((int)0x80070057)));}
        var envelope=new XElement("response",new XAttribute("version",1),new XAttribute("id",id),response);
        string encoded=XmlLineCodec.Encode(envelope);
        if(id.Length>0)
        {
            replies[id]=(replayKey,encoded);replyOrder.Enqueue(id);
            while(replyOrder.Count>256) replies.Remove(replyOrder.Dequeue());
        }
        await writeLine(encoded).ConfigureAwait(false);
        afterResponse?.Invoke();
    }
    // Called under gate. Publishing remains the responsibility of the inventory
    // handler so a partial or rejected transfer cannot retire the active snapshot.
    private (NativeTrackMetadata[]? Complete,int NextOffset) ReceiveInventoryChunk(
        XElement snapshot,string generation,NativeTrackMetadata[] chunk)
    {
        if(!Guid.TryParseExact(A(snapshot,"transfer"),"N",out Guid token) || string.IsNullOrWhiteSpace(generation))
            throw new ArgumentException("invalid_inventory_transfer");
        int offset=I(snapshot,"offset"),total=I(snapshot,"total");
        if(offset<0 || offset>=total || chunk.Length==0 || chunk.Length>total-offset)
            throw new ArgumentException("invalid_inventory_chunk_range");

        InventoryTransfer transfer;
        if(offset==0)
            transfer=new InventoryTransfer(token,generation,total);
        else
        {
            if(pendingInventory is not { } pending || pending.Token!=token ||
                pending.Generation!=generation || pending.Total!=total || pending.Tracks.Count!=offset)
                throw new InvalidDataException("inventory_transfer_mismatch");
            transfer=pending;
        }

        var chunkIds=new HashSet<long>();
        foreach(var track in chunk)
        {
            if(track.DurationSeconds<0 || string.IsNullOrWhiteSpace(track.Item.Generation))
                throw new ArgumentException("Missing native duration/generation.");
            long id=track.Item.TrackId;
            if(!chunkIds.Add(id) || transfer.Tracks.ContainsKey(id))
                throw new ArgumentException("duplicate_inventory_track_id");
        }

        int next=offset+chunk.Length;
        if(next==total)
            return (offset==0?chunk:transfer.Tracks.Values.Concat(chunk).ToArray(),next);

        foreach(var track in chunk)
            transfer.Tracks.Add(track.Item.TrackId,track);
        pendingInventory=transfer;
        return (null,next);
    }
    private (SeedRequest Seed,AnalysisIdentity Analysis,string Signature) Seed(XElement element)
    {
        if(A(element,"generation")!=inventory.Generation) throw new InvalidDataException("stale_inventory_generation");
        var scope=Enum.Parse<SeedScope>(A(element,"scope"),true);
        if(!Enum.IsDefined(scope))throw new ArgumentException("invalid_seed_scope");
        long native=L(element,"nativeId");
        var metadata=inventory.Snapshot().ToDictionary(t=>t.Item.TrackId);
        long[] members=element.Elements("member").Select(m=>L(m,"trackId")).ToArray();
        if(members.Length==0 || members.Distinct().Count()!=members.Length) throw new ArgumentException("invalid_seed_membership");
        foreach(long track in members)
        {
            if(!metadata.TryGetValue(track,out var item)) throw new ArgumentException("seed_member_not_in_inventory");
            if(scope==SeedScope.Song && (members.Length!=1||track!=native) || scope==SeedScope.Album && item.Item.AlbumId!=native || scope==SeedScope.Artist && item.Item.ArtistId!=native)
                throw new ArgumentException("seed_identity_mismatch");
        }
        var key=ReadKey(element.Element("analysis")??throw new ArgumentException("missing_analysis_key"));
        if(members.Any(m=>metadata[m].Item.RequiredAnalysis!=key)) throw new InvalidDataException("seed_analysis_key_mismatch");
        var seed=new SeedRequest(scope,native,members);
        return (seed,key,$"{scope}:{native}:{string.Join(',',members.Order())}:{key}");
    }
    private XElement State(SeedRequest? seed=null)
    {
        var view=coordinator.InspectCached(seed?.MemberTrackIds);
        string status=!providerAvailable?"Unavailable":seed is not null && view.Coverage.SelectedAnalyzed<view.Coverage.SelectedTotal?"NeedsAnalysis":"Ready";
        return new("result",new XAttribute("status",status),new XAttribute("automaticEnabled",view.AutomaticEnabled),
            new XAttribute("generation",inventory.Generation),new XAttribute("analysisRevision",coordinator.AnalysisRevision),new XAttribute("providerAvailable",providerAvailable),CoverageElement(view.Coverage),
            view.Jobs.Select(j=>new XElement("job",new XAttribute("id",j.Id),new XAttribute("path",j.Path),new XAttribute("status",j.Status),
                new XAttribute("completed",j.CompletedTracks),new XAttribute("total",j.TotalTracks),new XAttribute("attempt",j.Attempt),new XAttribute("attemptStartedHere",j.AttemptStartedHere),new XAttribute("recoveryPerformedHere",coordinator.RecoveredThisAttempt(j.Id)),new XAttribute("deferred",j.DeferredTracks),new XAttribute("waitingForSource",j.WaitingForSource),j.ActiveTrackId is long t?new XAttribute("activeTrackId",t):null,
                j.Diagnostic is null?null:new XElement("diagnostic",j.Diagnostic),
                (j.Failures??Array.Empty<TrackAnalysisFailure>()).Select(f=>new XElement("failure",new XAttribute("trackId",f.TrackId),
                    f.Title is null?null:new XAttribute("title",f.Title),f.Path is null?null:new XAttribute("path",f.Path),new XElement("diagnostic",f.Diagnostic))),
                coordinator.RecoveredFor(j.TrackIds).Select(t=>new XElement("recovery",new XAttribute("trackId",t.TrackId),new XAttribute("title",t.Title),new XAttribute("path",t.Fingerprint.PathKey),
                    new XAttribute("sourceEstimatedSeconds",t.Recovery!.SourceEstimatedSeconds),new XAttribute("decodedSeconds",t.Recovery.DecodedSeconds),new XAttribute("durationPrecision",t.Recovery.DurationPrecision),
                    t.Recovery.Packets.Select(p=>new XElement("packet",new XAttribute("position",p.Position),new XAttribute("bytes",p.Bytes),new XAttribute("duration",p.Duration),new XAttribute("timebaseNumerator",p.TimebaseNumerator),new XAttribute("timebaseDenominator",p.TimebaseDenominator),new XAttribute("operation",p.Operation),new XAttribute("nativeCode",p.NativeCode))))))),
            !providerAvailable?Error("production_providers_unavailable",StatusError("Unavailable")):null);
    }
    private void RequireProvider() {if(!providerAvailable) throw new NotSupportedException("production_providers_unavailable");}
    private async Task<(XElement,Action?)> DispatchAsync(XElement request)
    {
        string op=A(request,"operation");
        if(op=="hello") return (new XElement("result",new XAttribute("status",providerAvailable?"Ready":"Unavailable"),new XAttribute("protocol",1),
            new XAttribute("providerAvailable",providerAvailable),new XAttribute("mode",mode),new XAttribute("countLimitType",2),new XAttribute("durationLimitType",1),new XAttribute("durationSupported",true),
            mode=="Production"?Key(new(2,AnalysisIdentity.PinnedBlissRevision,FfmpegAnalysisRuntime.ExtractionProfile)):null),null);
        if(op=="quit") {QuitRequested=true;return(new("result",new XAttribute("status","Closed")),null);}
        if(op=="inventory")
        {
            var snapshot=request.Element("inventory")??throw new ArgumentException("missing_inventory");
            var tracks=snapshot.Elements("track").Select(t=>
            {
                var key=ReadKey(t.Element("analysis")??throw new ArgumentException("missing_analysis"));
                var f=t.Element("fingerprint")??throw new ArgumentException("missing_fingerprint");
                var item=new InventoryItem(L(t,"id"),L(t,"artistId"),L(t,"albumId"),A(t,"artist"),A(t,"album"),A(t,"title"),
                    new(A(f,"pathKey"),L(f,"size"),L(f,"writtenUtcTicks"),(string?)f.Attribute("sha256")),key,A(t,"generation"));
                return new NativeTrackMetadata(item,I(t,"durationSeconds"),Guid.Parse(A(t,"serviceId")));
            }).ToArray();
            string generation=A(snapshot,"generation");
            lock(gate)
            {
                if(snapshot.Attribute("transfer") is not null ||
                    snapshot.Attribute("offset") is not null || snapshot.Attribute("total") is not null)
                {
                    var upload=ReceiveInventoryChunk(snapshot,generation,tracks);
                    if(upload.Complete is null)
                        return(new XElement("result",new XAttribute("status","InventoryPartial"),
                            new XAttribute("generation",generation),new XAttribute("nextOffset",upload.NextOffset)),null);
                    tracks=upload.Complete;
                }
                var previous=inventory.Snapshot();
                var replacement=tracks.ToDictionary(t=>t.Item.TrackId);
                bool appendOnly=previous.All(t=>replacement.TryGetValue(t.Item.TrackId,out var current)&&current==t);
                bool changed=inventory.Replace(generation,tracks);
                pendingInventory=null;
                if(changed)
                {
                    foreach(var retired in savedSessions.Values.Distinct().ToArray())
                    {
                        foreach(var operation in operations.Values.Where(o=>o.Session==retired&&!o.Done).ToArray())_=CompleteAsync(operation,"Failed",Array.Empty<Recommendation>(),"inventory_generation_replaced");
                        RemoveSavedAliases(retired);
                    }
                    savedSessions.Clear();savedOrder.Clear();
                    foreach(var pair in sessions.ToArray())
                    {
                        var session=pair.Value;
                        var seed=session.Seed;
                        var members=tracks.Where(t=>seed.Scope==SeedScope.Song?t.Item.TrackId==seed.NativeSeedId:
                            seed.Scope==SeedScope.Album?t.Item.AlbumId==seed.NativeSeedId:t.Item.ArtistId==seed.NativeSeedId).Select(t=>t.Item.TrackId).Order();
                        if(appendOnly&&members.SequenceEqual(seed.MemberTrackIds.Order()))
                            session.Generation=generation; // Stable catalog/preview; additions join only a fresh mix.
                        else
                        {
                            foreach(var operation in operations.Values.Where(o=>o.Session==session&&!o.Done).ToArray())_=CompleteAsync(operation,"Failed",Array.Empty<Recommendation>(),"inventory_generation_replaced");
                            sessions.Remove(pair.Key);
                        }
                    }
                }
            }
            await coordinator.InspectAsync().ConfigureAwait(false); // Refresh only; does not start automatic jobs.
            return(State(),null);
        }
        if(op=="inspect" || op=="resolveSeed")
        {
            var seedElement=request.Element("seed");
            if(seedElement is null) return(State(),null);
            var resolved=Seed(seedElement); var result=State(resolved.Seed);
            result.Add(new XElement(seedElement));return(result,null);
        }
        if(op=="mixviewRelated")
        {
            string generation=A(request,"generation");long artistId=L(request,"artistId");
            if(artistId<=0)throw new ArgumentException("invalid_related_artist");
            if(generation!=inventory.Generation)throw new InvalidDataException("stale_inventory_generation");
            var analysis=ReadKey(request.Element("analysis")??throw new ArgumentException("missing_analysis_key"));
            var members=inventory.Snapshot().Where(t=>t.Item.ArtistId==artistId).ToArray();
            if(members.Length==0)throw new ArgumentException("related_artist_not_in_inventory");
            if(members.Any(t=>t.Item.RequiredAnalysis!=analysis))throw new InvalidDataException("related_analysis_key_mismatch");
            var cached=await coordinator.RelatedCachedAsync(artistId,analysis).ConfigureAwait(false);var related=cached.Groups;
            if(generation!=inventory.Generation)throw new InvalidDataException("stale_inventory_generation");
            return(new XElement("result",new XAttribute("status",related.HasSeedAnalysis?"Ready":"Empty"),
                new XAttribute("artistId",artistId),new XAttribute("generation",generation),new XAttribute("analysisRevision",cached.Revision),
                related.Artists.Select(t=>new XElement("artist",new XAttribute("id",t.NativeId),new XAttribute("distance",t.Distance))),
                related.Albums.Select(t=>new XElement("album",new XAttribute("id",t.NativeId),new XAttribute("artistId",t.ArtistId),new XAttribute("distance",t.Distance)))),null);
        }
        if(op=="sessionDisposed")
        {
            string sessionId=A(request,"sessionId");
            lock(gate)
            {
                foreach(var operation in operations.Values.Where(o=>o.SessionId==sessionId&&!o.Done).ToArray()) _=CompleteAsync(operation,"Canceled",Array.Empty<Recommendation>(),"session_disposed");
                sessions.Remove(sessionId);
            }
            return(new("result",new XAttribute("status","Closed")),null);
        }
        if(op=="cancel")
        {
            Guid operationId=Guid.Parse(A(request,"operationId"));Operation? operation;
            lock(gate) operations.TryGetValue(operationId,out operation);
            if(operation is not null) await CompleteAsync(operation,"Canceled",Array.Empty<Recommendation>(),"canceled").ConfigureAwait(false);
            return(new("result",new XAttribute("status","Acknowledged"),new XAttribute("operationId",operationId)),null);
        }
        if(!providerAvailable) return(new("result",new XAttribute("status","Unavailable"),Error("production_providers_unavailable",StatusError("Unavailable"))),null);
        if(op=="manual") return(new("result",new XAttribute("status","Accepted"),new XAttribute("jobId",await coordinator.StartManualAsync().ConfigureAwait(false))),null);
        if(op=="setAutomatic")
        {
            if(!B(request,"committedSave")) throw new ArgumentException("automatic_requires_committed_save");
            Guid? id=await coordinator.SaveAutomaticEnabledAsync(B(request,"enabled")).ConfigureAwait(false);
            var result=State();if(id is Guid job)result.Add(new XAttribute("jobId",job));return(result,null);
        }
        if(op=="initializeAutomatic")
        {
            if(A(request,"inventoryGeneration")!=inventory.Generation)throw new InvalidDataException("stale_inventory_generation");
            Guid? id=await coordinator.InitializeAutomaticAsync(B(request,"enabled")).ConfigureAwait(false);
            var result=State();if(id is Guid job)result.Add(new XAttribute("jobId",job));return(result,null);
        }
        if(op=="inventoryChanged") {await coordinator.NotifyInventoryChangedAsync().ConfigureAwait(false);return(State(),null);}
        if(op is "pause" or "resume" or "stop")
        {
            Guid id=Guid.Parse(A(request,"jobId"));
            if(op=="pause")await coordinator.PauseAsync(id).ConfigureAwait(false);
            else if(op=="resume")await coordinator.ResumeAsync(id).ConfigureAwait(false);else await coordinator.StopAsync(id).ConfigureAwait(false);
            return(State(),null);
        }
        if(op=="analyzeSeed")
        {
            var resolved=Seed(request.Element("seed")??throw new ArgumentException("missing_seed"));
            var prepared=await coordinator.StartMixAsync(resolved.Seed,QueryPolicy.ProductionWholeSeed).ConfigureAwait(false);
            var result=State(resolved.Seed);if(prepared.AnalysisJobId is Guid id)result.Add(new XAttribute("jobId",id));return(result,null);
        }
        if(op=="startBatch")
        {
            int limitType=I(request,"limitType");uint limit=U(request,"limit");
            if(limitType is not (1 or 2))throw new ArgumentException("unknown_limit_type");
            if(limit==0)throw new ArgumentException(limitType==1?"duration_limit_must_be_positive":"count_limit_out_of_range");
            if(limitType==2&&limit>4096)throw new ArgumentException("count_limit_out_of_range");
            var similarity = (string?)request.Attribute("similarity") switch
            {
                null or "0" => MixSimilarity.Broad,
                "1" => MixSimilarity.Close,
                "2" => MixSimilarity.VeryClose,
                _ => throw new ArgumentException("invalid_similarity")
            };
            var resolved=Seed(request.Element("seed")??throw new ArgumentException("missing_seed"));
            var readiness=State(resolved.Seed);if(A(readiness,"status")!="Ready")return(readiness,null);
            string sessionId=A(request,"sessionId"),token=A(request,"token");Guid operationId=Guid.Parse(A(request,"operationId"));
            bool refresh=B(request,"refresh");long savedId=request.Attribute("savedPlaylistId") is null?0:L(request,"savedPlaylistId");
            long[] recent=request.Elements("recent").Select(e=>L(e,"trackId")).ToArray();
            if(savedId<0||savedId>int.MaxValue||savedId!=0&&!refresh||recent.Length>100000||recent.Any(t=>t<=0||t>int.MaxValue)||recent.Distinct().Count()!=recent.Length||savedId==0&&recent.Length>0)
                throw new ArgumentException("invalid_saved_refresh_history");
            bool savedRefresh=savedId>0;
            var policy = QueryPolicy.ProductionWholeSeed with
            {
                IncludeOpeningSeed = B(request, "includeOpeningSeed"),
                AllowOtherSeedMembers = B(request, "allowOtherSeedMembers"),
                RandomizeCloseChoices = !savedRefresh,
                Similarity = similarity
            };
            Session? session;
            lock(gate)
            {
                if(operations.ContainsKey(operationId)||savedCompleted.Contains(operationId))throw new ArgumentException("operation_id_reused");
                sessions.TryGetValue(sessionId,out session);
                if(session is not null && session.Busy)throw new InvalidOperationException("session_busy");
                if(savedRefresh)
                {
                    savedSessions.TryGetValue(savedId,out session);
                    if(session is not null&&session.Busy)throw new InvalidOperationException("saved_playlist_busy");
                    if(session is not null)RemoveSavedAliases(session);
                    if(session is not null&&(session.Generation!=inventory.Generation||session.Signature!=resolved.Signature+policy||session.AnalysisRevision!=coordinator.AnalysisRevision))
                    {RemoveSavedAliases(session);session=null;}
                }
                else if(refresh)session=null;
                if(session is not null && (session.Generation!=inventory.Generation||session.Signature!=resolved.Signature+policy))throw new InvalidDataException("session_seed_or_policy_changed");
            }
            if(session is null)
            {
                long analysisRevision=coordinator.AnalysisRevision;
                var prepared=await coordinator.StartMixAsync(resolved.Seed,policy).ConfigureAwait(false);
                if(prepared.Status!=MixStartStatus.Ready)return(State(resolved.Seed),null);
                session=new Session{Core=prepared.Session!,Generation=inventory.Generation,Signature=resolved.Signature+policy,Seed=resolved.Seed,AnalysisRevision=analysisRevision,SavedPlaylistId=savedId};
            }
            var operation=new Operation{Id=operationId,Token=token,SessionId=sessionId,Session=session,LimitType=limitType,Limit=limit,SavedRefresh=savedRefresh,Recent=recent};
            lock(gate)
            {
                if(savedRefresh){savedSessions[savedId]=session;savedOrder.Remove(savedId);savedOrder.AddLast(savedId);while(savedOrder.Count>64){long retired=savedOrder.First!.Value;savedOrder.RemoveFirst();RemoveSavedAliases(savedSessions[retired]);savedSessions.Remove(retired);}}
                sessions[sessionId]=session;session.Busy=true;operations.Add(operationId,operation);
            }
            return(new XElement("result",new XAttribute("status","Accepted"),new XAttribute("operationId",operationId),new XAttribute("token",token)),()=>
            {
                Task task=RunBatchAsync(operation);lock(gate)tasks.Add(task);
                _=task.ContinueWith(_=>{lock(gate)tasks.Remove(task);},TaskScheduler.Default);
            });
        }
        throw new ArgumentException("unknown_operation");
    }
    private async Task RunBatchAsync(Operation operation)
    {
        await querySerial.WaitAsync().ConfigureAwait(false);
        try
        {
            lock(gate) {if(operation.Done)return;}
            var session=operation.Session;
            Recommendation[] selected;
            if(operation.LimitType==2)
            {
                int count=checked((int)operation.Limit),missing=Math.Max(0,count-session.Preview.Count);
                // Core query is synchronous. A separate task keeps the control channel responsive.
                if(missing>0)
                {
                    var added=await Task.Run(()=>operation.SavedRefresh?session.Core.NextFreshBatch(missing,operation.Recent,session.Preview.Select(t=>t.TrackId)).Tracks:session.Core.NextBatch(missing).Tracks).ConfigureAwait(false);
                    lock(gate)foreach(var t in added)session.Preview.Enqueue(t);
                }
                selected=session.Preview.Take(count).ToArray();
            }
            else
            {
                var metadata=inventory.Snapshot().ToDictionary(t=>t.Item.TrackId,t=>t.DurationSeconds);
                List<Recommendation> preview;lock(gate)preview=session.Preview.ToList();
                var budget=new NativeDurationBudget(operation.Limit);
                while(!budget.Reached)
                {
                    lock(gate)if(operation.Done)return;
                    if(budget.TrackCount==preview.Count)
                    {
                        if(!operation.SavedRefresh&&session.Core.State.Status==SessionStatus.Exhausted)break;
                        var added=await Task.Run(()=>operation.SavedRefresh?session.Core.NextFreshBatch(1,operation.Recent,preview.Select(t=>t.TrackId)).Tracks:session.Core.NextBatch(1).Tracks).ConfigureAwait(false);
                        lock(gate)foreach(var t in added){session.Preview.Enqueue(t);preview.Add(t);}
                        if(added.Length==0)break;
                    }
                    // The native adapter's owned fact envelope supports4096records.
                    // Fail without committing/dropping preview if a time request needs more.
                    if(budget.TrackCount==4096)throw new InvalidDataException("duration_batch_fact_capacity_exceeded");
                    budget.AppendWholeTrack(metadata[preview[budget.TrackCount].TrackId]);
                }
                selected=preview.Take(budget.TrackCount).ToArray();
            }
            await CompleteAsync(operation,"Ready",selected,null).ConfigureAwait(false);
        }
        catch(Exception e){await CompleteAsync(operation,"Failed",Array.Empty<Recommendation>(),e.Message).ConfigureAwait(false);}
        finally {querySerial.Release();}
    }
    private Task CompleteAsync(Operation operation,string status,Recommendation[] tracks,string? diagnostic)
    {
        XElement message;
        lock(gate)
        {
            if(operation.Done)return Task.CompletedTask;
            operation.Done=true;operation.Session.Busy=false;
            var metadata=inventory.Snapshot().ToDictionary(t=>t.Item.TrackId);
            if(status=="Ready"&&(operation.Session.Generation!=inventory.Generation||tracks.Any(t=>!metadata.ContainsKey(t.TrackId)||!coordinator.HasReusableAnalysis(t.TrackId))))
            {status="Failed";tracks=Array.Empty<Recommendation>();diagnostic="stale_inventory_generation";}
            if(status=="Ready")foreach(var _ in tracks)operation.Session.Preview.Dequeue();
            int hr=status=="Canceled"?unchecked((int)0x80004004):status=="Ready"?0:unchecked((int)0x80004005);
            message=new XElement("event",new XAttribute("version",1),new XAttribute("type","batchComplete"),new XAttribute("operationId",operation.Id),new XAttribute("token",operation.Token),
                new XAttribute("sessionId",operation.SessionId),new XAttribute("status",status),new XAttribute("hresult",hr),
                new XAttribute("exhausted",operation.Session.Core.State.Status==SessionStatus.Exhausted&&operation.Session.Preview.Count==0),
                diagnostic is null?null:new XElement("diagnostic",diagnostic),tracks.Select(t=>
                {
                    var m=metadata[t.TrackId];return new XElement("track",new XAttribute("id",t.TrackId),new XAttribute("durationSeconds",m.DurationSeconds),new XAttribute("title",m.Item.Title),
                        new XAttribute("artist",m.Item.Artist),new XAttribute("serviceId",m.ServiceId),new XAttribute("hasValidAnalysis",true),new XAttribute("generation",inventory.Generation),Key(m.Item.RequiredAnalysis));
                }));
            if(operation.Session.SavedPlaylistId>0)
            {
                if(savedCompleted.Add(operation.Id))savedCompletedOrder.Enqueue(operation.Id);
                while(savedCompletedOrder.Count>256)savedCompleted.Remove(savedCompletedOrder.Dequeue());
                if(!savedSessions.Values.Contains(operation.Session))operations.Remove(operation.Id);
            }
        }
        return Emit(message);
    }
    public async ValueTask DisposeAsync()
    {
        Task[] outstanding;
        lock(gate)
        {
            if(disposed)return;disposed=true;
            foreach(var operation in operations.Values.Where(o=>!o.Done).ToArray())_=CompleteAsync(operation,"Canceled",Array.Empty<Recommendation>(),"host_closing");
            outstanding=tasks.ToArray();
        }
        await Task.WhenAll(outstanding).ConfigureAwait(false);querySerial.Dispose();
        lock(gate){savedSessions.Clear();savedOrder.Clear();savedCompleted.Clear();savedCompletedOrder.Clear();sessions.Clear();operations.Clear();tasks.Clear();}
    }
}
