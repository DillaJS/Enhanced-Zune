using Zune.SmartDj.Core;
namespace Zune.SmartDj.Host;

public sealed class AnalysisCoordinator : IAsyncDisposable
{
    private sealed class Job
    {
        public required Guid Id;
        public required AnalysisPath Path;
        public required long[] TrackIds;
        public required string Key;
        private AnalysisJobStatus status;
        private string? diagnostic;
        public Action? Changed;
        public AnalysisJobStatus Status { get=>status; set { if(status!=value) { status=value; Changed?.Invoke(); } } }
        public string? Diagnostic { get=>diagnostic; set { if(diagnostic!=value) { diagnostic=value; Changed?.Invoke(); } } }
        public HashSet<long> Failures = new();
        public HashSet<long> Deferred = new();
        public Dictionary<long,TrackAnalysisFailure> FailureDetails = new();
        public int Attempt;
        public bool AttemptStartedHere;
        public bool InfrastructureFailure;
        public HashSet<long> RecoveriesThisAttempt = new();
    }
    private readonly object gate = new();
    private readonly IInventoryProvider inventoryProvider;
    private readonly ITrackAnalyzer analyzer;
    private readonly IAnalysisJournal store;
    private readonly Dictionary<long,AnalyzedTrack> cache;
    private Dictionary<long,InventoryItem> inventory = new();
    private readonly List<Job> jobs = new();
    private readonly SemaphoreSlim wake = new(0,1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task worker;
    private CancellationTokenSource? activeCancellation;
    private long? activeTrack;
    private bool automaticEnabled;
    private bool disposed;
    private long checkpointRevision=1;
    private long savedRevision;
    private long analysisRevision;
    private int? analyzedTrackCount;
    private long coverageProviderRevision;
    public long AnalysisRevision {get{lock(gate)return analysisRevision;}}
    public Task<(MixviewRelatedGroups Groups,long Revision)> RelatedCachedAsync(long artistId,AnalysisIdentity analysis,CancellationToken ct=default)
    {
        AnalyzedTrack[] snapshot;long revision;long[] excludedAlbums;
        lock(gate)
        {
            ThrowIfDisposed();
            revision=analysisRevision;
            excludedAlbums=inventory.Values.GroupBy(t=>t.AlbumId).Where(g=>g.Any(t=>t.ArtistId==artistId)||g.Select(t=>t.ArtistId).Distinct().Count()!=1).Select(g=>g.Key).ToArray();
            snapshot=inventory.Values.Where(t=>t.RequiredAnalysis==analysis&&Valid(t.TrackId)).Select(t=>cache[t.TrackId] with
                {ArtistId=t.ArtistId,AlbumId=t.AlbumId,Artist=t.Artist,Album=t.Album,Title=t.Title,Features=(float[])cache[t.TrackId].Features.Clone()}).ToArray();
        }
        return Task.Run(()=>(MixviewRelated.Rank(snapshot,artistId,ct,excludedAlbums),revision),ct);
    }

    public AnalysisCoordinator(IInventoryProvider inventoryProvider, ITrackAnalyzer analyzer, string storeDirectory)
        :this(inventoryProvider,analyzer,new AnalysisJournal(storeDirectory)) { }
    internal AnalysisCoordinator(IInventoryProvider inventoryProvider,ITrackAnalyzer analyzer,IAnalysisJournal journal)
    {
        this.inventoryProvider = inventoryProvider;
        this.analyzer = analyzer;
        store = journal;
        HostCheckpoint saved;
        try { cache = store.Replay(); saved = store.ReadCheckpoint(); }
        catch { store.Dispose(); throw; }
        automaticEnabled = saved.AutomaticEnabled;
        foreach (var j in saved.Jobs)
            jobs.Add(new Job { Id=j.Id, Path=j.Path, TrackIds=j.TrackIds.Distinct().ToArray(), Key=j.RequestKey,
                Status=j.Status is AnalysisJobStatus.Pending or AnalysisJobStatus.Running ? AnalysisJobStatus.Paused : j.Status,
                Diagnostic=j.Status is AnalysisJobStatus.Pending or AnalysisJobStatus.Running ? "interrupted_requires_explicit_resume" : j.Diagnostic,
                Attempt=j.Attempt, Deferred=(j.DeferredTrackIds??Array.Empty<long>()).ToHashSet(), InfrastructureFailure=j.Diagnostic?.StartsWith("infrastructure_failure:",StringComparison.Ordinal)==true, Failures=(j.Failures??Array.Empty<TrackAnalysisFailure>()).Select(f=>f.TrackId).ToHashSet(),
                FailureDetails=(j.Failures??Array.Empty<TrackAnalysisFailure>()).ToDictionary(f=>f.TrackId), Changed=()=>checkpointRevision++ });
        // Construction/opening never schedules work, even when auto was previously saved on.
        worker = Task.Run(RunAsync);
    }

    private static bool Same(InventoryItem a, InventoryItem b) => a.TrackId==b.TrackId && a.Generation==b.Generation &&
        a.Fingerprint==b.Fingerprint && a.RequiredAnalysis==b.RequiredAnalysis;
    private bool Valid(long id)
    {
        if(!inventory.TryGetValue(id,out var current)||!cache.TryGetValue(id,out var saved)||saved.Analysis!=current.RequiredAnalysis)return false;
        if(inventoryProvider is IInventoryCacheEvidence evidence)return evidence.EvidenceFor(current,saved)!=CacheValidationEvidence.Unknown;
        return saved.Fingerprint==current.Fingerprint&&(inventoryProvider is not IInventoryFingerprintTrust trust||trust.IsVerified(current));
    }
    private bool Runnable(Job job) => job.Status is AnalysisJobStatus.Pending or AnalysisJobStatus.Running;
    private bool Demanded(long id) => jobs.Any(j=>Runnable(j) && j.TrackIds.Contains(id) && !j.Failures.Contains(id));
    private void ThrowIfDisposed() { ObjectDisposedException.ThrowIf(disposed,this); }
    private void Signal() { if (wake.CurrentCount==0) wake.Release(); }
    private async Task RefreshInventoryAsync(CancellationToken ct)
    {
        var captured = await inventoryProvider.CaptureAsync(ct).ConfigureAwait(false);
        var replacement = captured.Tracks.ToDictionary(t=>t.TrackId);
        lock(gate) { ThrowIfDisposed(); inventory = replacement; analyzedTrackCount = null; UpdateJobs(); }
    }
    private HostCheckpoint Checkpoint()
    {
        var live = jobs.Where(j=>j.Status is AnalysisJobStatus.Pending or AnalysisJobStatus.Running or AnalysisJobStatus.Paused);
        var terminal = jobs.Where(j=>j.Status is AnalysisJobStatus.Completed or AnalysisJobStatus.Stopped or AnalysisJobStatus.Failed).TakeLast(64);
        return new(1,automaticEnabled,live.Concat(terminal).Select(j=>new PersistedJob(j.Id,j.Path,j.Status,j.TrackIds,j.Key,j.Diagnostic,j.Attempt,j.FailureDetails.Values.OrderBy(f=>f.TrackId).ToArray(),j.Deferred.Order().ToArray())).ToArray());
    }
    private void StoreFailed(AnalysisStoreException error,Job? affected)
    {
        foreach(var j in jobs.Where(j=>Runnable(j)||ReferenceEquals(j,affected)))
        {
            if(!j.InfrastructureFailure)j.Diagnostic="infrastructure_failure:"+error.ToString();
            j.InfrastructureFailure=true;j.Status=AnalysisJobStatus.Failed;
        }
    }
    private bool Save(Job? affected=null)
    {
        if(savedRevision==checkpointRevision)return true;
        try{store.SaveCheckpoint(Checkpoint());savedRevision=checkpointRevision;return true;}
        catch(AnalysisStoreException error)
        {
            StoreFailed(error,affected);
            // Persist terminal facts if storage recovered, but never schedule work.
            try{store.SaveCheckpoint(Checkpoint());savedRevision=checkpointRevision;}catch(AnalysisStoreException){}
            return false;
        }
    }
    private Guid Request(AnalysisPath path, long[] ids, string key)
    {
        var existing = jobs.FirstOrDefault(j=>j.Key==key && j.Status is AnalysisJobStatus.Pending or AnalysisJobStatus.Running or AnalysisJobStatus.Paused);
        if(existing is not null){if(Runnable(existing)){RetryDeferred(existing);UpdateJobs();Save(existing);Signal();}return existing.Id;}
        var job = new Job { Id=Guid.NewGuid(),Path=path,TrackIds=ids.Distinct().Order().ToArray(),Key=key,Attempt=1,AttemptStartedHere=true,Status=AnalysisJobStatus.Pending,Changed=()=>checkpointRevision++ };
        jobs.Add(job); checkpointRevision++; UpdateJobs(); Save(job); Signal(); return job.Id;
    }
    public async Task<Guid> StartManualAsync(CancellationToken ct=default)
    {
        await RefreshInventoryAsync(ct).ConfigureAwait(false);
        lock(gate) { ThrowIfDisposed(); return Request(AnalysisPath.Manual,inventory.Keys.ToArray(),"manual"); }
    }
    public async Task<Guid?> SaveAutomaticEnabledAsync(bool enabled, CancellationToken ct=default)
    {
        if(enabled) await RefreshInventoryAsync(ct).ConfigureAwait(false);
        lock(gate)
        {
            ThrowIfDisposed(); if(automaticEnabled!=enabled) checkpointRevision++; automaticEnabled=enabled;
            if(!enabled)
            {
                foreach(var j in jobs.Where(j=>j.Path==AnalysisPath.Automatic && Runnable(j))) j.Status=AnalysisJobStatus.Stopped;
                CancelIfUnneeded(); Save(); return null;
            }
            var paused=jobs.FirstOrDefault(j=>j.Path==AnalysisPath.Automatic && j.Status==AnalysisJobStatus.Paused);
            if(paused is not null)
            {
                paused.TrackIds=paused.TrackIds.Union(inventory.Keys).Order().ToArray(); checkpointRevision++;
                paused.Deferred.Clear(); paused.Failures.Clear(); paused.FailureDetails.Clear(); paused.RecoveriesThisAttempt.Clear(); paused.InfrastructureFailure=false; paused.Attempt++; paused.AttemptStartedHere=true; paused.Diagnostic=null; paused.Status=AnalysisJobStatus.Pending;
                UpdateJobs(); Save(paused); Signal(); return paused.Id;
            }
            Save(); return Request(AnalysisPath.Automatic,inventory.Keys.ToArray(),"auto");
        }
    }
    // Explicit composition call after verified saved policy and real inventory are ready.
    // Settings construction/binding must never call this; paused manual jobs are untouched.
    public Task<Guid?> InitializeAutomaticAsync(bool savedEnabled,CancellationToken ct=default)
        => SaveAutomaticEnabledAsync(savedEnabled,ct);
    // Caller invokes this for an actual inventory-change notification, not app-opening.
    public async Task<Guid?> NotifyInventoryChangedAsync(CancellationToken ct=default)
    {
        await RefreshInventoryAsync(ct).ConfigureAwait(false);
        lock(gate)
        {
            foreach(var pending in jobs.Where(Runnable))RetryDeferred(pending);
            UpdateJobs();Save();Signal();
            if(!automaticEnabled) return null;
            // Merge additions into the active automatic job rather than duplicate it.
            var existing=jobs.FirstOrDefault(j=>j.Path==AnalysisPath.Automatic && Runnable(j));
            if(existing is not null)
            {
                existing.TrackIds=existing.TrackIds.Union(inventory.Keys).Order().ToArray();
                checkpointRevision++;
                UpdateJobs(); Save(); Signal(); return existing.Id;
            }
            return Request(AnalysisPath.Automatic,inventory.Keys.ToArray(),"auto");
        }
    }
    private void ValidateSeed(SeedRequest seed)
    {
        if(seed.MemberTrackIds is null || seed.MemberTrackIds.Length==0 || seed.MemberTrackIds.Distinct().Count()!=seed.MemberTrackIds.Length || !Enum.IsDefined(seed.Scope))
            throw new ArgumentException("Invalid explicit seed membership.");
        foreach(long id in seed.MemberTrackIds)
        {
            if(!inventory.TryGetValue(id,out var item)) throw new ArgumentException("Seed member absent from supplied inventory.");
            if(seed.Scope==SeedScope.Song && (seed.MemberTrackIds.Length!=1 || id!=seed.NativeSeedId) ||
                seed.Scope==SeedScope.Album && item.AlbumId!=seed.NativeSeedId || seed.Scope==SeedScope.Artist && item.ArtistId!=seed.NativeSeedId)
                throw new ArgumentException("Seed identity/member mismatch.");
        }
    }
    // Call under the coordinator lock. Provider evidence can change independently
    // during file verification. A count made across that change is never cached.
    private int CountAnalyzedTracks()
    {
        var revisions = inventoryProvider as IInventoryCoverageRevision;
        if(revisions is null && (inventoryProvider is IInventoryCacheEvidence or IInventoryFingerprintTrust))
            return inventory.Keys.Count(Valid);

        long revision = revisions?.CoverageRevision ?? 0;
        if(analyzedTrackCount is int cached && coverageProviderRevision == revision)
            return cached;

        int count = inventory.Keys.Count(Valid);
        if((revisions?.CoverageRevision ?? 0) == revision)
        {
            coverageProviderRevision = revision;
            analyzedTrackCount = count;
        }
        return count;
    }

    private Coverage GetCoverage(long[] selected)
        => new(CountAnalyzedTracks(),inventory.Count,selected.Count(Valid),selected.Length);
    public async Task<MixStartResult> StartMixAsync(SeedRequest seed, QueryPolicy policy, CancellationToken ct=default)
    {
        ArgumentNullException.ThrowIfNull(seed); ArgumentNullException.ThrowIfNull(policy);
        if(!double.IsFinite(policy.AnchorWeight) || policy.AnchorWeight<0 || policy.AnchorWeight>1 || policy.ArtistGap<0 ||
            !Enum.IsDefined(policy.Aggregation) || !Enum.IsDefined(policy.ScoreSpace) || !Enum.IsDefined(policy.Similarity)) throw new ArgumentException("Invalid query policy.");
        await RefreshInventoryAsync(ct).ConfigureAwait(false);
        lock(gate)
        {
            ThrowIfDisposed(); ValidateSeed(seed);
            var coverage=GetCoverage(seed.MemberTrackIds);
            if(coverage.SelectedAnalyzed!=coverage.SelectedTotal)
            {
                string key=$"seed:{seed.Scope}:{seed.NativeSeedId}:"+string.Join(",",seed.MemberTrackIds.Order());
                Guid id=Request(AnalysisPath.OnDemand,seed.MemberTrackIds,key);
                return new(MixStartStatus.NeedsAnalysis,true,coverage,id,null);
            }
            // Reuse current native metadata rather than stale cached display IDs/names.
            var usable=inventory.Values.Where(t=>Valid(t.TrackId)).Select(t=>cache[t.TrackId] with {
                ArtistId=t.ArtistId,AlbumId=t.AlbumId,Artist=t.Artist,Album=t.Album,Title=t.Title });
            return new(MixStartStatus.Ready,false,coverage,null,new SmartDjCatalog(usable).Start(seed,policy));
        }
    }
    public async Task<CoordinatorView> InspectAsync(long[]? selected=null,CancellationToken ct=default)
    {
        await RefreshInventoryAsync(ct).ConfigureAwait(false);
        return InspectCached(selected);
    }
    // Progress polling can read this snapshot without calling the production inventory provider.
    public CoordinatorView InspectCached(long[]? selected=null)
    {
        lock(gate) { ThrowIfDisposed(); return new(automaticEnabled,activeTrack,GetCoverage(selected??Array.Empty<long>()),jobs.Select(View).ToArray()); }
    }
    public bool HasReusableAnalysis(long trackId){lock(gate){ThrowIfDisposed();return Valid(trackId);}}
    internal AnalyzedTrack[] RecoveredFor(long[] trackIds)
    {
        lock(gate)return trackIds.Where(Valid).Where(id=>cache[id].Recovery is not null).Select(id=>cache[id] with {Recovery=AnalysisJournal.ValidateRecovery(cache[id].Recovery)}).ToArray();
    }
    internal bool RecoveredThisAttempt(Guid id){lock(gate)return jobs.Single(j=>j.Id==id).RecoveriesThisAttempt.Count>0;}
    private int DeferredCount(Job j)=>j.TrackIds.Count(id=>j.Deferred.Contains(id)&&inventory.ContainsKey(id)&&!Valid(id));
    private bool WaitingForSource(Job j)=>Runnable(j)&&DeferredCount(j)>0&&!(activeTrack is long active&&j.TrackIds.Contains(active))&&
        !j.TrackIds.Any(id=>inventory.ContainsKey(id)&&!Valid(id)&&!j.Failures.Contains(id)&&!j.Deferred.Contains(id));
    private AnalysisJobView View(Job j) => new(j.Id,j.Path,j.Status,(long[])j.TrackIds.Clone(),j.TrackIds.Count(Valid),j.TrackIds.Length,
        activeTrack is long id && j.TrackIds.Contains(id) ? id : null,j.Diagnostic,j.Attempt,
        j.FailureDetails.Values.OrderBy(f=>f.TrackId).Select(f=>inventory.TryGetValue(f.TrackId,out var current)
            ? f with { Title=f.Title??current.Title, Path=f.Path??current.Fingerprint.PathKey } : f).ToArray(),j.AttemptStartedHere,DeferredCount(j),WaitingForSource(j));
    public Task PauseAsync(Guid jobId)
    {
        lock(gate)
        {
            ThrowIfDisposed(); var j=jobs.Single(j=>j.Id==jobId);
            if(Runnable(j)) j.Status=AnalysisJobStatus.Paused;
            CancelIfUnneeded(); Save(); return Task.CompletedTask;
        }
    }
    public async Task ResumeAsync(Guid jobId,CancellationToken ct=default)
    {
        await RefreshInventoryAsync(ct).ConfigureAwait(false);
        lock(gate)
        {
            ThrowIfDisposed(); var j=jobs.Single(j=>j.Id==jobId);
            if(j.Status!=AnalysisJobStatus.Paused && j.Status!=AnalysisJobStatus.Failed && !WaitingForSource(j)) return;
            if(j.Path==AnalysisPath.Manual){j.TrackIds=inventory.Keys.Order().ToArray();checkpointRevision++;}
            j.Deferred.Clear(); j.Failures.Clear(); j.FailureDetails.Clear(); j.RecoveriesThisAttempt.Clear(); j.InfrastructureFailure=false; j.Attempt++; j.AttemptStartedHere=true; j.Diagnostic=null; j.Status=AnalysisJobStatus.Pending;
            UpdateJobs(); Save(j); Signal();
        }
    }
    public Task StopAsync(Guid jobId)
    {
        lock(gate)
        {
            ThrowIfDisposed(); var j=jobs.Single(j=>j.Id==jobId);
            if(j.Status!=AnalysisJobStatus.Completed) j.Status=AnalysisJobStatus.Stopped;
            CancelIfUnneeded(); Save(); return Task.CompletedTask;
        }
    }
    private void CancelIfUnneeded()
    {
        if(activeTrack is long id && !Demanded(id)) activeCancellation?.Cancel();
    }
    private void RetryDeferred(Job job)
    {
        if(job.Deferred.Count==0)return;job.Deferred.Clear();job.Diagnostic=null;job.Status=AnalysisJobStatus.Pending;checkpointRevision++;
    }
    private void UpdateJobs()
    {
        foreach(var job in jobs)
        {
            if(job.Status is AnalysisJobStatus.Completed or AnalysisJobStatus.Stopped) continue;
            if(job.InfrastructureFailure&&job.Status==AnalysisJobStatus.Failed)continue;
            if(job.TrackIds.All(Valid)) { job.Status=AnalysisJobStatus.Completed; job.Diagnostic=null; continue; }
            if(job.Status is AnalysisJobStatus.Paused or AnalysisJobStatus.Failed) continue;
            bool work=job.TrackIds.Any(id=>inventory.ContainsKey(id) && !Valid(id) && !job.Failures.Contains(id));
            if(!work) { job.Status=AnalysisJobStatus.Failed; job.Diagnostic??="inventory_missing_or_analysis_failed"; }
            else if(activeTrack is long id && job.TrackIds.Contains(id)) job.Status=AnalysisJobStatus.Running;
            else if(job.Deferred.Count>0&&!job.TrackIds.Any(id=>inventory.ContainsKey(id)&&!Valid(id)&&!job.Failures.Contains(id)&&!job.Deferred.Contains(id)))
            {job.Status=AnalysisJobStatus.Pending;job.Diagnostic="source_unavailable_waiting_for_local";}
        }
    }
    private async Task RunAsync()
    {
        try
        {
            while(true)
            {
                await wake.WaitAsync(lifetime.Token).ConfigureAwait(false);
                while(true)
                {
                    InventoryItem work;
                    Job activeJob;
                    CancellationToken ct;
                    lock(gate)
                    {
                        UpdateJobs();
                        var job=jobs.Where(Runnable).OrderBy(j=>j.Path==AnalysisPath.OnDemand?0:j.Path==AnalysisPath.Manual?1:2)
                            .FirstOrDefault(j=>j.TrackIds.Any(id=>inventory.ContainsKey(id) && !Valid(id) && !j.Failures.Contains(id) && !j.Deferred.Contains(id)));
                        if(job is null) break;
                        activeJob=job;
                        long id=job.TrackIds.First(id=>inventory.ContainsKey(id) && !Valid(id) && !job.Failures.Contains(id) && !job.Deferred.Contains(id));
                        work=inventory[id]; activeTrack=id;
                        activeCancellation=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); ct=activeCancellation.Token;
                        UpdateJobs();
                        if(!Save(job)){activeTrack=null;activeCancellation.Dispose();activeCancellation=null;break;}
                    }
                    string? failure=null, failureDetail=null;
                    try
                    {
                        var current=await inventoryProvider.GetCurrentTrackAsync(work.TrackId,ct).ConfigureAwait(false);
                        if(current is null) throw new InvalidDataException("source_removed_before_analysis");
                        work=current;
                        bool alreadyValid;
                        lock(gate)
                        {
                            ct.ThrowIfCancellationRequested();
                            inventory[work.TrackId]=work;
                            analyzedTrackCount=null;
                            alreadyValid=Valid(work.TrackId);
                        }
                        // A metadata-only native snapshot may not yet have a known SHA.
                        // Once the job verifies the real file, reuse an exact existing row.
                        if(alreadyValid) continue;
                        var analysis=await analyzer.AnalyzeAsync(work,ct).ConfigureAwait(false);
                        var observed=await inventoryProvider.GetCurrentTrackAsync(work.TrackId,ct).ConfigureAwait(false);
                        if(observed is null || !Same(work,observed)) throw new InvalidDataException("source_generation_or_fingerprint_changed");
                        if(analysis.Identity!=work.RequiredAnalysis) throw new InvalidDataException("analysis_profile_mismatch");
                        var row=new AnalyzedTrack(work.TrackId,work.ArtistId,work.AlbumId,work.Artist,work.Album,work.Title,
                            work.Fingerprint,analysis.Identity,(float[])analysis.Features.Clone(),AnalysisJournal.ValidateRecovery(analysis.Recovery));
                        lock(gate)
                        {
                            ct.ThrowIfCancellationRequested();
                            if(!Demanded(work.TrackId)) throw new OperationCanceledException(ct);
                            // Refuse a result also superseded by a concurrent explicit inventory refresh.
                            if(!inventory.TryGetValue(work.TrackId,out var tracked) || !Same(work,tracked))
                                throw new InvalidDataException("inventory_generation_superseded");
                            store.Append(row); cache[row.TrackId]=row;analysisRevision++;
                            analyzedTrackCount=null;
                            if(row.Recovery is not null)foreach(var j in jobs.Where(j=>Runnable(j)&&j.TrackIds.Contains(row.TrackId)))j.RecoveriesThisAttempt.Add(row.TrackId);
                        }
                    }
                    catch(OperationCanceledException) when(ct.IsCancellationRequested) { }
                    catch(SourceUnavailableException)
                    {
                        lock(gate)foreach(var pending in jobs.Where(j=>Runnable(j)&&j.TrackIds.Contains(work.TrackId)))
                        {if(pending.Deferred.Add(work.TrackId))checkpointRevision++;pending.Diagnostic="source_unavailable_waiting_for_local";}
                    }
                    catch(AnalysisStoreException error){lock(gate)StoreFailed(error,activeJob);}
                    catch(Exception e) { failure=e.GetType().Name+":"+e.Message; failureDetail=e.ToString(); }
                    finally
                    {
                        lock(gate)
                        {
                            if(failure is not null)
                                foreach(var j in jobs.Where(j=>Runnable(j) && j.TrackIds.Contains(work.TrackId)))
                                { j.Failures.Add(work.TrackId); j.FailureDetails[work.TrackId]=new(work.TrackId,failureDetail??failure,work.Title,work.Fingerprint.PathKey); j.Diagnostic=failure; checkpointRevision++; }
                            activeTrack=null; activeCancellation?.Dispose(); activeCancellation=null;
                            UpdateJobs(); Save(activeJob);
                        }
                    }
                    lifetime.Token.ThrowIfCancellationRequested();
                }
            }
        }
        catch(OperationCanceledException) when(lifetime.IsCancellationRequested) { }
    }
    public async ValueTask DisposeAsync()
    {
        lock(gate) { if(disposed) return; disposed=true; lifetime.Cancel(); activeCancellation?.Cancel(); }
        try
        {
            await worker.ConfigureAwait(false);
            lock(gate)
            {
                foreach(var j in jobs.Where(Runnable)) j.Status=AnalysisJobStatus.Paused;
                Save();
            }
        }
        finally { lifetime.Dispose(); wake.Dispose(); store.Dispose(); }
    }
}

