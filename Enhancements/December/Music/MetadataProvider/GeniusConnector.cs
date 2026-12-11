namespace EnhancedZune.AlbumInfo.Worker;

// The combined worker supplies its existing bounded, paced, cached HTTPS reader.
// This connector never sends credentials and never requests song/lyric pages.
internal sealed class GeniusConnector
{
 readonly Func<Uri,Task<byte[]>> read;
 internal GeniusConnector(Func<Uri,Task<byte[]>> reader){read=reader??throw new ArgumentNullException(nameof(reader));}
 static string Id(string value){if(!Int64.TryParse(value,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out long id)||id<=0)throw new ArgumentException("Invalid Genius identifier.");return id.ToString(System.Globalization.CultureInfo.InvariantCulture);}
 static string Query(string value){if(String.IsNullOrWhiteSpace(value)||value.Length>2048)throw new ArgumentException("Invalid Genius search text.");return Uri.EscapeDataString(value);}
 static int Page(int page)=>page>=1&&page<=100?page:throw new ArgumentOutOfRangeException(nameof(page));
 internal async Task<byte[]> SearchAlbums(string query,int page=1)=>GeniusMetadataNormalizer.Search(await read(new Uri("https://genius.com/api/search/album?q="+Query(query)+"&page="+Page(page))),"albums");
 internal async Task<byte[]> SearchArtists(string query,int page=1)=>GeniusMetadataNormalizer.Search(await read(new Uri("https://genius.com/api/search/artist?q="+Query(query)+"&page="+Page(page))),"artists");
 internal async Task<byte[]> ArtistAlbums(string id,int page=1)=>GeniusMetadataNormalizer.ArtistAlbums(await read(new Uri("https://genius.com/api/artists/"+Id(id)+"/albums?per_page=50&page="+Page(page))));
 internal async Task<byte[]> Art(string id)=>GeniusMetadataNormalizer.Art(await read(new Uri("https://genius.com/api/albums/"+Id(id))));
 internal async Task<byte[]> Details(string id){
  string nativeId=Id(id);byte[] album=await read(new Uri("https://genius.com/api/albums/"+nativeId));List<byte[]> pages=new();int page=1;
  while(true){if(pages.Count==20)throw new InvalidDataException("Genius track list exceeds the supported page limit.");byte[] response=await read(new Uri("https://genius.com/api/albums/"+nativeId+"/tracks?per_page=50&page="+page));pages.Add(response);int? next=GeniusMetadataNormalizer.NextPage(response);if(!next.HasValue)break;if(next!=page+1)throw new InvalidDataException("Genius track pagination is invalid.");page=next.Value;}
  return GeniusMetadataNormalizer.Details(album,pages);
 }
}
