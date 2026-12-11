namespace Zune.SmartDj.Core;

public sealed record RelatedGroup(long NativeId,long ArtistId,double Distance);
public sealed record MixviewRelatedGroups(RelatedGroup[] Artists,RelatedGroup[] Albums,bool HasSeedAnalysis);

// Independent cache-only ranking: no playlist/session state or preparation.
public static class MixviewRelated
{
    public static MixviewRelatedGroups Rank(IEnumerable<AnalyzedTrack> snapshot,long artistId,CancellationToken ct=default,IEnumerable<long>? excludedAlbumIds=null)
    {
        if(artistId<=0)throw new ArgumentOutOfRangeException(nameof(artistId));
        var tracks=snapshot.OrderBy(t=>t.TrackId).ToArray();
        foreach(var track in tracks)BlissMetric.Validate(track);
        if(tracks.Select(t=>t.TrackId).Distinct().Count()!=tracks.Length||tracks.Select(t=>t.Analysis).Distinct().Count()>1)
            throw new ArgumentException("invalid_related_cache_snapshot");
        var seeds=tracks.Where(t=>t.ArtistId==artistId).ToArray();
        if(seeds.Length==0)return new([],[],false);
        var scored=new List<(AnalyzedTrack Track,double Distance)>();
        foreach(var track in tracks.Where(t=>t.ArtistId>0&&t.ArtistId!=artistId))
        {
            ct.ThrowIfCancellationRequested();double sum=0;
            foreach(var seed in seeds){ct.ThrowIfCancellationRequested();sum+=BlissMetric.Distance(seed.Features,track.Features);}
            double distance=sum/seeds.Length;if(!double.IsFinite(distance))throw new ArgumentException("nonfinite_related_distance");
            scored.Add((track,distance));
        }
        var artists=scored.GroupBy(t=>t.Track.ArtistId).Select(g=>new RelatedGroup(g.Key,g.Key,g.Average(t=>t.Distance)))
            .OrderBy(g=>g.Distance).ThenBy(g=>g.NativeId).Take(7).ToArray();
        var ownAlbums=tracks.Where(t=>t.ArtistId==artistId).Select(t=>t.AlbumId).ToHashSet();
        if(excludedAlbumIds is not null)ownAlbums.UnionWith(excludedAlbumIds);
        var albums=scored.Where(t=>t.Track.AlbumId>0&&!ownAlbums.Contains(t.Track.AlbumId)).GroupBy(t=>t.Track.AlbumId)
            .Where(g=>g.Select(t=>t.Track.ArtistId).Distinct().Count()==1)
            .Select(g=>new RelatedGroup(g.Key,g.First().Track.ArtistId,g.Average(t=>t.Distance)))
            .OrderBy(g=>g.Distance).ThenBy(g=>g.NativeId).Take(7).ToArray();
        return new(artists,albums,true);
    }
}
