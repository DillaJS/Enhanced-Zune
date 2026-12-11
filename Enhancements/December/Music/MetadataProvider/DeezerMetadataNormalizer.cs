using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
namespace EnhancedZune.AlbumInfo.Worker;
internal static class DeezerMetadataNormalizer {
 internal static JsonDocument Document(byte[] body){if(body.Length==0||body.Length>2*1024*1024)throw new InvalidDataException("Deezer metadata response size is invalid.");var document=JsonDocument.Parse(body,new JsonDocumentOptions{MaxDepth=64});if(document.RootElement.TryGetProperty("error",out _)){document.Dispose();throw new IOException("Deezer returned a metadata error.");}return document;}
 static string Text(JsonElement row,string key)=>row.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString()!:"";
 static string Name(JsonElement row,string key){string value=Text(row,key);return !String.IsNullOrWhiteSpace(value)?value:throw new InvalidDataException("Deezer metadata is missing "+key+".");}
 static JsonElement Object(JsonElement row,string key)=>row.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.Object?value:throw new InvalidDataException("Deezer metadata is missing "+key+".");
 static string Id(JsonElement row){if(!row.TryGetProperty("id",out var value)||!value.TryGetInt64(out long id)||id<=0)throw new InvalidDataException("Deezer identifier is invalid.");return id.ToString(CultureInfo.InvariantCulture);}
 static int? Count(JsonElement row,string key){if(!row.TryGetProperty(key,out var value)||value.ValueKind==JsonValueKind.Null)return null;if(!value.TryGetInt32(out int number)||number<0||number>10000)throw new InvalidDataException("Deezer count is invalid.");return number;}
 static string Date(JsonElement row){string date=Text(row,"release_date");if(date.Length==0||date=="0000-00-00")return "";if(!DateTime.TryParseExact(date,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var parsed)||parsed.Year<100)throw new InvalidDataException("Deezer release date is invalid.");return date;}
 static void Value(XmlWriter writer,string name,string value){if(value.Length>0)writer.WriteElementString(name,value);}
 static byte[] Wire(string kind,Action<XmlWriter> action){using var stream=new MemoryStream();using(var writer=XmlWriter.Create(stream,new XmlWriterSettings{Encoding=new UTF8Encoding(false),OmitXmlDeclaration=true})){writer.WriteStartElement("album-info");writer.WriteAttributeString("version","1");writer.WriteAttributeString("kind",kind);action(writer);writer.WriteEndElement();}return stream.ToArray();}
 static void Artist(XmlWriter writer,JsonElement artist,bool search){writer.WriteStartElement("artist");writer.WriteAttributeString("source","deezer");writer.WriteAttributeString("id",Id(artist));string name=Name(artist,"name");if(search)Value(writer,"name",name);else writer.WriteAttributeString("name",name);writer.WriteEndElement();}
 static void Track(XmlWriter writer,JsonElement track,JsonElement albumArtist,int position,bool manualOnly)
 {
  writer.WriteStartElement("track");
  writer.WriteAttributeString("id",Id(track));
  writer.WriteAttributeString("position",position.ToString(CultureInfo.InvariantCulture));
  if(manualOnly)
  {
   int? sourceNumber=SourceNumber(track,"track_position");
   if(sourceNumber.HasValue)
    writer.WriteAttributeString("source-track-number",sourceNumber.Value.ToString(CultureInfo.InvariantCulture));
   else
    writer.WriteAttributeString("number-known","false");
  }
  Value(writer,"title",Name(track,"title"));
  bool hasTrackArtist=track.TryGetProperty("artist",out var artist)&&artist.ValueKind==JsonValueKind.Object;
  Value(writer,"artist-display",Name(hasTrackArtist?artist:albumArtist,"name"));
  if(track.TryGetProperty("duration",out var duration)&&duration.ValueKind!=JsonValueKind.Null)
  {
   if(!duration.TryGetInt64(out long seconds)||seconds<0||seconds>Int64.MaxValue/1000)
    throw new InvalidDataException("Deezer duration is invalid.");
   Value(writer,"duration-ms",checked(seconds*1000).ToString(CultureInfo.InvariantCulture));
  }

  var credits=new TrackCredits("deezer");
  if(hasTrackArtist)
   credits.Add(artist,"main",performer:true);
  if(track.TryGetProperty("contributors",out var contributors)&&contributors.ValueKind==JsonValueKind.Array)
  {
   foreach(var person in contributors.EnumerateArray())
   {
    if(person.ValueKind!=JsonValueKind.Object)
     continue;
    string role=Text(person,"role").Trim().ToLowerInvariant();
    credits.Add(person,role,performer:role is "main" or "featured" or "performer");
   }
  }
  credits.Write(writer);
  writer.WriteEndElement();
 }
 static string Cover(JsonElement row){string cover=Text(row,"cover_xl");if(cover.Length>0&&(!Uri.TryCreate(cover,UriKind.Absolute,out var uri)||uri.Scheme!="https"||!uri.Host.EndsWith(".dzcdn.net",StringComparison.OrdinalIgnoreCase)||!uri.AbsolutePath.StartsWith("/images/cover/",StringComparison.Ordinal)))throw new InvalidDataException("Deezer cover URL is invalid.");return cover;}
 static string Genre(JsonElement album)
 {
  if(!album.TryGetProperty("genres",out var genres)||genres.ValueKind!=JsonValueKind.Object||
     !genres.TryGetProperty("data",out var labels)||labels.ValueKind!=JsonValueKind.Array)
   return "";
  string sole=labels.GetArrayLength()==1&&labels[0].ValueKind==JsonValueKind.Object?Text(labels[0],"name").Trim():"";
  if(!album.TryGetProperty("genre_id",out var id)||id.ValueKind!=JsonValueKind.Number||
     !id.TryGetInt64(out long primary)||primary<=0)
   return sole;
  string? matched=null;
  foreach(var label in labels.EnumerateArray())
  {
   if(label.ValueKind!=JsonValueKind.Object||!label.TryGetProperty("id",out var candidate)||
      candidate.ValueKind!=JsonValueKind.Number||!candidate.TryGetInt64(out long number)||number!=primary)
    continue;
   string name=Text(label,"name").Trim();
   if(name.Length==0||matched!=null&&!String.Equals(matched,name,StringComparison.Ordinal))
    return "";
   matched=name;
  }
  return matched??sole;
 }
 static void Album(XmlWriter writer,JsonElement row,JsonElement? artistOverride,IReadOnlyList<JsonElement>? tracks,bool manualOnly=false){
  writer.WriteStartElement("album");writer.WriteAttributeString("source","deezer");writer.WriteAttributeString("id",Id(row));if(tracks!=null)writer.WriteAttributeString("tracks-complete",manualOnly?"false":"true");if(manualOnly)writer.WriteAttributeString("manual-only","true");
  JsonElement artist=artistOverride??Object(row,"artist");Value(writer,"title",Name(row,"title"));Value(writer,"artist-display",Name(artist,"name"));Value(writer,"release-date",Date(row));Value(writer,"cover-url",Cover(row));Value(writer,"source-url",Text(row,"link"));
  writer.WriteStartElement("artists");Artist(writer,artist,false);writer.WriteEndElement();
  Value(writer,"genre",Genre(row));
  int? count=tracks?.Count??Count(row,"nb_tracks");if(count.HasValue)Value(writer,"track-count",count.Value.ToString(CultureInfo.InvariantCulture));
  if(tracks!=null){
   writer.WriteStartElement("media");writer.WriteStartElement("medium");writer.WriteAttributeString("position","1");writer.WriteAttributeString("disc-known","false");writer.WriteAttributeString("track-count",tracks.Count.ToString(CultureInfo.InvariantCulture));
   for(int i=0;i<tracks.Count;i++)Track(writer,tracks[i],artist,i+1,manualOnly);
   writer.WriteEndElement();writer.WriteEndElement();
  }
  writer.WriteEndElement();
 }
 internal static byte[] Search(byte[] body,string kind){using var document=Document(body);if(kind!="albums"&&kind!="artists")throw new ArgumentException("Invalid Deezer search kind.");return Wire(kind,writer=>{foreach(var row in document.RootElement.GetProperty("data").EnumerateArray()){if(kind=="albums")Album(writer,row,null,null);else Artist(writer,row,true);}});}
 internal static byte[] ArtistAlbums(byte[] albumsBody,byte[] artistBody){using var albums=Document(albumsBody);using var artist=Document(artistBody);return Wire("albums",writer=>{foreach(var row in albums.RootElement.GetProperty("data").EnumerateArray())Album(writer,row,artist.RootElement,null);});}
 internal static string Next(byte[] body,bool album){using var document=Document(body);JsonElement page=album?Object(document.RootElement,"tracks"):document.RootElement;return Text(page,"next");}
 internal static bool NeedsTrackList(byte[] albumBody){using var album=Document(albumBody);JsonElement tracks=Object(album.RootElement,"tracks");int? declared=Count(album.RootElement,"nb_tracks");return Text(tracks,"next").Length==0&&declared.HasValue&&tracks.GetProperty("data").GetArrayLength()<declared.Value;}
 static int? SourceNumber(JsonElement row,string key){if(!row.TryGetProperty(key,out var value)||value.ValueKind==JsonValueKind.Null)return null;if(value.ValueKind!=JsonValueKind.Number||!value.TryGetInt32(out int number)||number<1)throw new InvalidDataException("Deezer source track or disc number is invalid.");return number;}
 static void ValidatePartialPositions(IReadOnlyList<JsonElement> tracks){var positions=new HashSet<string>(StringComparer.Ordinal);var unknownDiscs=new HashSet<int>();var knownDiscs=new Dictionary<int,HashSet<int>>();foreach(var row in tracks){int? number=SourceNumber(row,"track_position"),disk=SourceNumber(row,"disk_number"),alternate=SourceNumber(row,"disc_number");if(disk.HasValue&&alternate.HasValue&&disk!=alternate)throw new InvalidDataException("Deezer source disc number is contradictory.");int? disc=disk??alternate;if(!number.HasValue)continue;if(!positions.Add((disc.HasValue?disc.Value.ToString(CultureInfo.InvariantCulture):"?")+":"+number.Value.ToString(CultureInfo.InvariantCulture)))throw new InvalidDataException("Deezer source track positions are duplicated.");if(!disc.HasValue){if(knownDiscs.ContainsKey(number.Value)||!unknownDiscs.Add(number.Value))throw new InvalidDataException("Deezer source disc position is ambiguous.");}else{if(unknownDiscs.Contains(number.Value))throw new InvalidDataException("Deezer source disc position is ambiguous.");if(!knownDiscs.TryGetValue(number.Value,out var discs))knownDiscs[number.Value]=discs=new();discs.Add(disc.Value);}}}
 internal static byte[] Details(byte[] albumBody,IReadOnlyList<byte[]> followingPages,byte[]? trackListBody=null){using var album=Document(albumBody);List<JsonDocument> pages=new();List<JsonElement> tracks=new();HashSet<string> identities=new(StringComparer.Ordinal);
  try{JsonElement first=Object(album.RootElement,"tracks");if(trackListBody!=null){var trackList=Document(trackListBody);pages.Add(trackList);first=trackList.RootElement;}foreach(var row in first.GetProperty("data").EnumerateArray()){if(!identities.Add(Id(row)))throw new InvalidDataException("Deezer track identity is duplicated.");tracks.Add(row);}string next=Text(first,"next");foreach(byte[] body in followingPages){if(next.Length==0)throw new InvalidDataException("Unexpected Deezer track page.");var page=Document(body);pages.Add(page);foreach(var row in page.RootElement.GetProperty("data").EnumerateArray()){if(!identities.Add(Id(row)))throw new InvalidDataException("Deezer track identity is duplicated.");tracks.Add(row);if(tracks.Count>10000)throw new InvalidDataException("Deezer album is oversized.");}next=Text(page.RootElement,"next");}int? declared=Count(album.RootElement,"nb_tracks"),pageDeclared=Count(first,"total");if(next.Length>0||tracks.Count==0)throw new InvalidDataException("Deezer album pages are incomplete or empty.");if(declared.HasValue&&declared.Value<tracks.Count||pageDeclared.HasValue&&pageDeclared.Value<tracks.Count)throw new InvalidDataException("Deezer declared count is smaller than available tracks.");bool manualOnly=declared.HasValue&&declared.Value>tracks.Count||pageDeclared.HasValue&&pageDeclared.Value>tracks.Count;if(manualOnly)ValidatePartialPositions(tracks);return Wire("details",writer=>Album(writer,album.RootElement,null,tracks,manualOnly));}
  finally{foreach(var page in pages)page.Dispose();}
 }
 internal static byte[] Art(byte[] albumBody){using var album=Document(albumBody);return Wire("art",writer=>{writer.WriteStartElement("album");writer.WriteAttributeString("source","deezer");writer.WriteAttributeString("id",Id(album.RootElement));Value(writer,"cover-url",Cover(album.RootElement));writer.WriteEndElement();});}
}


