using System.Text.Json;using System.Text.Json.Nodes;using System.Text;
namespace EnhancedZune.AlbumInfo.Worker;

// Cache only the artist/album/track facts used by the adapter. Description,
// annotation, lyric and audio-preview fields never enter the owned cache.
internal static class SourceMetadataFilter
{
 static JsonObject Pick(JsonObject source,params string[] fields){JsonObject result=new();foreach(string field in fields)if(source.TryGetPropertyValue(field,out var value))result[field]=value?.DeepClone();return result;}
 static JsonObject Object(JsonNode? value)=>value as JsonObject??throw new InvalidDataException("Source metadata object is missing.");
 static JsonArray Array(JsonNode? value)=>value as JsonArray??throw new InvalidDataException("Source metadata list is missing.");
 static JsonObject GeniusArtist(JsonObject value)=>Pick(value,"id","name","url");
 static JsonObject GeniusAlbum(JsonObject value){var result=Pick(value,"id","name","url","cover_art_url");if(value["release_date_components"] is JsonObject date)result["release_date_components"]=Pick(date,"year","month","day");if(value["artist"] is JsonObject artist)result["artist"]=GeniusArtist(artist);return result;}
 static void CopyCredits(JsonObject source,JsonObject target,string key,Func<JsonObject,JsonObject> select)
 {
  if(source[key] is not JsonArray rows)return;
  var credits=new JsonArray();
  foreach(var row in rows.OfType<JsonObject>())credits.Add(select(row));
  target[key]=credits;
 }
 static JsonObject GeniusSong(JsonObject value)
 {
  var result=Pick(value,"id","title");
  if(value["primary_artist"] is JsonObject artist)result["primary_artist"]=GeniusArtist(artist);
  foreach(var key in new[]{"primary_artists","featured_artists","writer_artists","producer_artists","composer_artists","conductor_artists"})
   CopyCredits(value,result,key,GeniusArtist);
  return result;
 }
 static JsonObject Genius(JsonObject root,Uri uri){
  if(root["meta"] is JsonObject meta&&meta["status"]?.GetValue<int>()!=200)throw new InvalidDataException("Genius metadata request failed.");
  var response=Object(root["response"]);JsonObject result=Pick(response,"next_page");
  if(uri.AbsolutePath.StartsWith("/api/search/",StringComparison.Ordinal)){
   string expected=uri.AbsolutePath.EndsWith("/album",StringComparison.Ordinal)?"album":uri.AbsolutePath.EndsWith("/artist",StringComparison.Ordinal)?"artist":throw new InvalidDataException("Unsupported Genius search route.");JsonArray sections=new();
   foreach(var node in Array(response["sections"])){var section=Object(node);if(section["type"]?.GetValue<string>()!=expected)continue;JsonArray hits=new();foreach(var hitNode in Array(section["hits"])){var hit=Object(hitNode);var item=Object(hit["result"]);hits.Add(new JsonObject{["type"]=expected,["result"]=expected=="album"?GeniusAlbum(item):GeniusArtist(item)});}sections.Add(new JsonObject{["type"]=expected,["hits"]=hits});}result["sections"]=sections;
  }else if(uri.AbsolutePath.EndsWith("/tracks",StringComparison.Ordinal)){JsonArray tracks=new();foreach(var node in Array(response["tracks"])){var row=Object(node);var copy=Pick(row,"number");copy["song"]=GeniusSong(Object(row["song"]));tracks.Add(copy);}result["tracks"]=tracks;
  }else if(uri.AbsolutePath.StartsWith("/api/artists/",StringComparison.Ordinal)&&uri.AbsolutePath.EndsWith("/albums",StringComparison.Ordinal)){JsonArray albums=new();foreach(var node in Array(response["albums"]))albums.Add(GeniusAlbum(Object(node)));result["albums"]=albums;
  }else if(uri.AbsolutePath.StartsWith("/api/albums/",StringComparison.Ordinal))result["album"]=GeniusAlbum(Object(response["album"]));
  else throw new InvalidDataException("Unsupported Genius metadata route.");
  return new JsonObject{["response"]=result};
 }
 static JsonObject DeezerArtist(JsonObject value)=>Pick(value,"id","name","link");
 static JsonObject DeezerTrack(JsonObject value)
 {
  var result=Pick(value,"id","title","title_short","title_version","duration","track_position","disk_number","disc_number","link");
  if(value["artist"] is JsonObject artist)result["artist"]=DeezerArtist(artist);
  CopyCredits(value,result,"contributors",credit=>Pick(credit,"id","name","link","role"));
  return result;
 }
 static JsonObject DeezerAlbum(JsonObject value){
  var result=Pick(value,"id","title","cover","cover_small","cover_medium","cover_big","cover_xl","nb_tracks","release_date","link","tracklist","record_type","genre_id");if(value["artist"] is JsonObject artist)result["artist"]=DeezerArtist(artist);
  if(value["genres"] is JsonObject genres&&genres["data"] is JsonArray values){var copy=new JsonArray();foreach(var genre in values)copy.Add(Pick(Object(genre),"id","name"));result["genres"]=new JsonObject{["data"]=copy};}
  if(value["contributors"] is JsonArray credits){var copy=new JsonArray();foreach(var credit in credits)copy.Add(DeezerArtist(Object(credit)));result["contributors"]=copy;}
  if(value["tracks"] is JsonObject tracks){var copy=Pick(tracks,"next","total");var data=new JsonArray();foreach(var track in Array(tracks["data"]))data.Add(DeezerTrack(Object(track)));copy["data"]=data;result["tracks"]=copy;}return result;
 }
 static JsonObject Deezer(JsonObject root,Uri uri){
  if(root["error"]!=null)throw new InvalidDataException("Deezer metadata request failed.");
  if(root["data"] is JsonArray rows){var result=Pick(root,"next","total");var data=new JsonArray();bool artists=uri.AbsolutePath=="/search/artist";bool tracks=uri.AbsolutePath.EndsWith("/tracks",StringComparison.Ordinal);foreach(var row in rows)data.Add(artists?DeezerArtist(Object(row)):tracks?DeezerTrack(Object(row)):DeezerAlbum(Object(row)));result["data"]=data;return result;}
  return uri.AbsolutePath.StartsWith("/artist/",StringComparison.Ordinal)?DeezerArtist(root):DeezerAlbum(root);
 }
 static JsonObject ITunes(JsonObject root)
 {
  var rows=Array(root["results"]);if(rows.Count>201)throw new InvalidDataException("iTunes metadata is too large.");
  var results=new JsonArray();
  foreach(var row in rows.OfType<JsonObject>())
   results.Add(Pick(row,"wrapperType","collectionType","kind","collectionId","collectionName",
    "artistId","artistName","trackId","trackName","discNumber","trackNumber","trackCount",
    "trackTimeMillis","releaseDate","primaryGenreName"));
  return new JsonObject{["results"]=results};
 }
 internal static byte[] Apply(Uri uri,byte[] bytes){if(bytes.Length>2*1024*1024)throw new InvalidDataException("Source metadata is too large.");JsonObject root=Object(JsonNode.Parse(bytes,documentOptions:new JsonDocumentOptions{MaxDepth=64}));JsonObject result=uri.Host switch{"genius.com"=>Genius(root,uri),"api.deezer.com"=>Deezer(root,uri),"itunes.apple.com"=>ITunes(root),_=>throw new ArgumentException("Unsupported metadata source.")};return Encoding.UTF8.GetBytes(result.ToJsonString());}
}
