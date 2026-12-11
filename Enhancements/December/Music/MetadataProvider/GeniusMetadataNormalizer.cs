using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;

namespace EnhancedZune.AlbumInfo.Worker;

// Public website metadata only. No lyric, annotation or description fields are read.
internal static class GeniusMetadataNormalizer
{
 const int MaximumBody=2*1024*1024;
 static bool DefaultCover(string value)=>String.Equals(value,"https://assets.genius.com/images/default_cover_image.png",StringComparison.Ordinal);
 internal static JsonDocument Document(byte[] bytes){if(bytes.Length==0||bytes.Length>MaximumBody)throw new InvalidDataException("Genius metadata response size is invalid.");return JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=64});}
 static JsonElement Response(JsonElement root){if(!root.TryGetProperty("response",out var value)||value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Genius metadata response is absent.");return value;}
 static string Text(JsonElement value,string name){return value.TryGetProperty(name,out var field)&&field.ValueKind==JsonValueKind.String?field.GetString()!:"";}
 static string RequiredText(JsonElement value,string name){string text=Text(value,name);if(String.IsNullOrWhiteSpace(text))throw new InvalidDataException("Genius metadata is missing "+name+".");return text;}
 static JsonElement Object(JsonElement value,string name){if(!value.TryGetProperty(name,out var child)||child.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Genius metadata is missing "+name+".");return child;}
 static string Id(JsonElement value){if(!value.TryGetProperty("id",out var id)||!id.TryGetInt64(out long number)||number<=0)throw new InvalidDataException("Genius identifier is invalid.");return number.ToString(CultureInfo.InvariantCulture);}
 static int? Part(JsonElement value,string name){return value.TryGetProperty(name,out var field)&&field.ValueKind!=JsonValueKind.Null?field.GetInt32():null;}
 static string Date(JsonElement value){
  if(!value.TryGetProperty("release_date_components",out var parts)||parts.ValueKind!=JsonValueKind.Object)return "";
  int? year=Part(parts,"year"),month=Part(parts,"month"),day=Part(parts,"day");if(!year.HasValue)return "";
  if(year<100||year>9999||(!month.HasValue&&day.HasValue)||month<1||month>12)throw new InvalidDataException("Genius release date is invalid.");
  string result=year.Value.ToString("D4",CultureInfo.InvariantCulture);if(!month.HasValue)return result;
  result+="-"+month.Value.ToString("D2",CultureInfo.InvariantCulture);if(!day.HasValue)return result;
  _=new DateTime(year.Value,month.Value,day.Value);return result+"-"+day.Value.ToString("D2",CultureInfo.InvariantCulture);
 }
 static bool Arabic(char c)=>c>='\u0600'&&c<='\u06ff'||c>='\u0750'&&c<='\u077f'||c>='\u08a0'&&c<='\u08ff'||c>='\ufb50'&&c<='\ufdff'||c>='\ufe70'&&c<='\ufeff';
 static bool Latin(char c)=>c>='A'&&c<='Z'||c>='a'&&c<='z'||c>='\u00c0'&&c<='\u024f'||c>='\u1e00'&&c<='\u1eff';
 static (bool Arabic,bool Latin) Scripts(string text){bool a=false,l=false;foreach(char c in text){if(!Char.IsLetter(c))continue;a|=Arabic(c);l|=Latin(c);}return(a,l);}
 internal static string[] MatchingAliases(string text){
  string[] parts=text.Split(" - ",StringSplitOptions.None);if(parts.Length!=2)return Array.Empty<string>();
  string first=parts[0].Trim(),second=parts[1].Trim();var a=Scripts(first);var b=Scripts(second);
  if(!(a.Latin&&!a.Arabic&&b.Arabic&&!b.Latin||b.Latin&&!b.Arabic&&a.Arabic&&!a.Latin))return Array.Empty<string>();
  return new[]{text,first,second};
 }
 static void Value(XmlWriter writer,string name,string value){if(value.Length>0)writer.WriteElementString(name,value);}
 static void Aliases(XmlWriter writer,string name,string value){string[] aliases=MatchingAliases(value);if(aliases.Length==0)return;writer.WriteStartElement(name);foreach(string alias in aliases)Value(writer,"alias",alias);writer.WriteEndElement();}
 static byte[] Wire(string kind,Action<XmlWriter> content){using var output=new MemoryStream();using(var writer=XmlWriter.Create(output,new XmlWriterSettings{Encoding=new UTF8Encoding(false),OmitXmlDeclaration=true})){writer.WriteStartElement("album-info");writer.WriteAttributeString("version","1");writer.WriteAttributeString("kind",kind);content(writer);writer.WriteEndElement();}return output.ToArray();}
 static void Artist(XmlWriter writer,JsonElement artist,bool search){writer.WriteStartElement("artist");writer.WriteAttributeString("source","genius");writer.WriteAttributeString("id",Id(artist));string name=RequiredText(artist,"name");if(search)Value(writer,"name",name);else writer.WriteAttributeString("name",name);Aliases(writer,"name-aliases",name);writer.WriteEndElement();}
 static void Track(XmlWriter writer,JsonElement row,int position,bool manualOnly)
 {
  var song=Object(row,"song");
  writer.WriteStartElement("track");
  writer.WriteAttributeString("id",Id(song));
  writer.WriteAttributeString("position",position.ToString(CultureInfo.InvariantCulture));
  var sourceNumber=row.GetProperty("number");
  if(sourceNumber.ValueKind==JsonValueKind.Null)
   writer.WriteAttributeString("number-known","false");
  else if(manualOnly)
   writer.WriteAttributeString("source-track-number",sourceNumber.GetInt32().ToString(CultureInfo.InvariantCulture));

  string title=RequiredText(song,"title");
  var primary=Object(song,"primary_artist");
  string artist=RequiredText(primary,"name");
  Value(writer,"title",title);
  Aliases(writer,"title-aliases",title);
  Value(writer,"artist-display",artist);
  Aliases(writer,"artist-aliases",artist);

  var credits=new TrackCredits("genius");
  credits.AddFrom(song,"primary_artists","main",performer:true);
  if(!credits.HasPerformers)
   credits.Add(primary,"main",performer:true);
  credits.AddFrom(song,"featured_artists","featured",performer:true);
  credits.AddFrom(song,"composer_artists","composer",performer:false);
  credits.AddFrom(song,"conductor_artists","conductor",performer:false);
  credits.AddFrom(song,"writer_artists","writer",performer:false);
  credits.AddFrom(song,"producer_artists","producer",performer:false);
  credits.Write(writer,(creditWriter,name)=>Aliases(creditWriter,"name-aliases",name));
  writer.WriteEndElement();
 }
 static void Album(XmlWriter writer,JsonElement album,IReadOnlyList<JsonElement>? tracks,bool manualOnly=false){
  writer.WriteStartElement("album");writer.WriteAttributeString("source","genius");writer.WriteAttributeString("id",Id(album));if(tracks!=null)writer.WriteAttributeString("tracks-complete",manualOnly?"false":"true");if(manualOnly)writer.WriteAttributeString("manual-only","true");
  string title=RequiredText(album,"name");JsonElement artist=Object(album,"artist");string name=RequiredText(artist,"name");
  Value(writer,"title",title);Aliases(writer,"title-aliases",title);Value(writer,"artist-display",name);Aliases(writer,"artist-aliases",name);Value(writer,"release-date",Date(album));
  string cover=Text(album,"cover_art_url");if(cover.Length>0&&!DefaultCover(cover)){if(!Uri.TryCreate(cover,UriKind.Absolute,out var uri)||uri.Scheme!="https"||uri.Host!="images.genius.com")throw new InvalidDataException("Genius cover host is invalid.");Value(writer,"cover-url",cover);}
  Value(writer,"source-url",Text(album,"url"));writer.WriteStartElement("artists");Artist(writer,artist,false);writer.WriteEndElement();
  if(tracks!=null){
   Value(writer,"track-count",tracks.Count.ToString(CultureInfo.InvariantCulture));writer.WriteStartElement("media");writer.WriteStartElement("medium");writer.WriteAttributeString("position","1");writer.WriteAttributeString("disc-known","false");writer.WriteAttributeString("track-count",tracks.Count.ToString(CultureInfo.InvariantCulture));
   for(int index=0;index<tracks.Count;index++)Track(writer,tracks[index],index+1,manualOnly);
   writer.WriteEndElement();writer.WriteEndElement();
  }
  writer.WriteEndElement();
 }
 internal static byte[] Search(byte[] response,string kind){using var document=Document(response);JsonElement data=Response(document.RootElement);if(kind!="albums"&&kind!="artists")throw new ArgumentException("Invalid Genius search kind.");return Wire(kind,writer=>{foreach(var section in data.GetProperty("sections").EnumerateArray()){if(Text(section,"type")!=(kind=="albums"?"album":"artist"))continue;foreach(var hit in section.GetProperty("hits").EnumerateArray()){var item=Object(hit,"result");if(kind=="albums")Album(writer,item,null);else Artist(writer,item,true);}}});}
 internal static byte[] ArtistAlbums(byte[] response){using var document=Document(response);JsonElement data=Response(document.RootElement);return Wire("albums",writer=>{foreach(var album in data.GetProperty("albums").EnumerateArray())Album(writer,album,null);});}
 internal static byte[] Art(byte[] response){using var document=Document(response);var album=Object(Response(document.RootElement),"album");return Wire("art",writer=>{writer.WriteStartElement("album");writer.WriteAttributeString("source","genius");writer.WriteAttributeString("id",Id(album));string cover=Text(album,"cover_art_url");if(cover.Length>0&&!DefaultCover(cover)){ImageCache.ValidateUri(cover);Value(writer,"cover-url",cover);}writer.WriteEndElement();});}
 internal static int? NextPage(byte[] response){using var document=Document(response);var data=Response(document.RootElement);int? next=Part(data,"next_page");if(next<=0)throw new InvalidDataException("Genius pagination is invalid.");return next;}
 internal static byte[] Details(byte[] albumResponse,IReadOnlyList<byte[]> pages){
  if(pages.Count==0||pages.Count>20)throw new InvalidDataException("Genius track pages are incomplete.");using var album=Document(albumResponse);List<JsonDocument> documents=new();List<JsonElement> tracks=new();HashSet<int> positions=new();List<JsonElement> unnumbered=new();HashSet<string> songIds=new(StringComparer.Ordinal);
  try{for(int i=0;i<pages.Count;i++){var document=Document(pages[i]);documents.Add(document);var data=Response(document.RootElement);int? next=Part(data,"next_page");if(i==pages.Count-1?next.HasValue:next!=i+2)throw new InvalidDataException("Genius track pages are incomplete or out of order.");foreach(var row in data.GetProperty("tracks").EnumerateArray()){if(!row.TryGetProperty("number",out var number))throw new InvalidDataException("Genius track number is missing.");if(!songIds.Add(Id(Object(row,"song"))))throw new InvalidDataException("Genius track identity is duplicated.");if(number.ValueKind==JsonValueKind.Null)unnumbered.Add(row);else{if(number.ValueKind!=JsonValueKind.Number||!number.TryGetInt32(out int position)||position<=0||!positions.Add(position))throw new InvalidDataException("Genius track numbers are invalid or ambiguous.");tracks.Add(row);}if(tracks.Count+unnumbered.Count>1000)throw new InvalidDataException("Genius album has too many tracks.");}}if(tracks.Count+unnumbered.Count==0)throw new InvalidDataException("Genius album track list is empty.");tracks.Sort((a,b)=>a.GetProperty("number").GetInt32().CompareTo(b.GetProperty("number").GetInt32()));bool manualOnly=false;for(int i=0;i<tracks.Count;i++)if(tracks[i].GetProperty("number").GetInt32()!=i+1)manualOnly=true;tracks.AddRange(unnumbered);return Wire("details",writer=>Album(writer,Object(Response(album.RootElement),"album"),tracks,manualOnly));}
  finally{foreach(var document in documents)document.Dispose();}
 }
}
