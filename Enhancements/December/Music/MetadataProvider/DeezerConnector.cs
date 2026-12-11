namespace EnhancedZune.AlbumInfo.Worker;
internal sealed class DeezerConnector {
 readonly Func<Uri,Task<byte[]>> read;
 internal DeezerConnector(Func<Uri,Task<byte[]>> reader){read=reader??throw new ArgumentNullException(nameof(reader));}
 static string Id(string value){if(!Int64.TryParse(value,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out long id)||id<=0)throw new ArgumentException("Invalid Deezer identifier.");return id.ToString(System.Globalization.CultureInfo.InvariantCulture);}
 static string Query(string value){if(String.IsNullOrWhiteSpace(value)||value.Length>2048)throw new ArgumentException("Invalid Deezer search text.");return Uri.EscapeDataString(value);}
 static int Offset(int offset)=>offset>=0&&offset<=100000?offset:throw new ArgumentOutOfRangeException(nameof(offset));
 internal async Task<byte[]> SearchAlbums(string query,int offset=0)=>DeezerMetadataNormalizer.Search(await read(new Uri("https://api.deezer.com/search/album?q="+Query(query)+"&limit=25&index="+Offset(offset))),"albums");
 internal async Task<byte[]> SearchArtists(string query,int offset=0)=>DeezerMetadataNormalizer.Search(await read(new Uri("https://api.deezer.com/search/artist?q="+Query(query)+"&limit=25&index="+Offset(offset))),"artists");
 internal async Task<byte[]> ArtistAlbums(string id,int offset=0){string artist=Id(id);byte[] person=await read(new Uri("https://api.deezer.com/artist/"+artist));return DeezerMetadataNormalizer.ArtistAlbums(await read(new Uri("https://api.deezer.com/artist/"+artist+"/albums?limit=50&index="+Offset(offset))),person);}
 internal async Task<byte[]> Art(string id)=>DeezerMetadataNormalizer.Art(await read(new Uri("https://api.deezer.com/album/"+Id(id))));
 internal async Task<byte[]> Details(string id){string album=Id(id);byte[] first=await read(new Uri("https://api.deezer.com/album/"+album));List<byte[]> pages=new();byte[]? trackList=null;if(DeezerMetadataNormalizer.NeedsTrackList(first))trackList=await read(new Uri("https://api.deezer.com/album/"+album+"/tracks?limit=100"));string next=DeezerMetadataNormalizer.Next(trackList??first,trackList==null);HashSet<string> visited=new(StringComparer.Ordinal);
  while(next.Length>0){if(pages.Count>=20||!Uri.TryCreate(next,UriKind.Absolute,out var uri)||uri.Scheme!="https"||uri.Host!="api.deezer.com"||uri.AbsolutePath!="/album/"+album+"/tracks"||!visited.Add(uri.AbsoluteUri))throw new InvalidDataException("Deezer track pagination is invalid.");byte[] page=await read(uri);pages.Add(page);next=DeezerMetadataNormalizer.Next(page,false);}
  return DeezerMetadataNormalizer.Details(first,pages,trackList);
 }
}

