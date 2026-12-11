using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace EnhancedZune.AlbumInfo.Worker;
internal static class YouTubeMusicMetadataNormalizer
{
 internal static string Id(string value,string kind){string pattern=kind switch{"album"=>@"^MPRE[A-Za-z0-9_-]{1,120}$","artist"=>@"^UC[A-Za-z0-9_-]{22}$","track"=>@"^[A-Za-z0-9_-]{11}$",_=>"(?!)"};if(!Regex.IsMatch(value??"",pattern,RegexOptions.CultureInvariant))throw new InvalidDataException("Invalid YouTube Music identifier.");return value!;}
 internal static bool IsId(string? value,string kind){try{Id(value??"",kind);return true;}catch(InvalidDataException){return false;}}
 internal static bool Cover(Uri u)=>u.Scheme=="https"&&u.IsDefaultPort&&u.UserInfo.Length==0&&u.Fragment.Length==0&&u.AbsolutePath.Length>1&&(u.Host=="yt3.googleusercontent.com"||u.Host=="lh3.googleusercontent.com");
 static string Str(JsonNode? n)=>n is JsonValue v&&v.TryGetValue<string>(out var s)?s:"";
 static int? Num(JsonNode? n){if(n is JsonValue v&&v.TryGetValue<int>(out int i)&&i>=0)return i;return null;}
 internal static JsonObject Parse(byte[] raw){if(raw.Length>8*1024*1024)throw new InvalidDataException("YouTube Music metadata is oversized.");return JsonNode.Parse(raw,documentOptions:new JsonDocumentOptions{MaxDepth=64}) as JsonObject??throw new InvalidDataException("Invalid YouTube Music metadata.");}
 static JsonNode? At(JsonNode? n,params string[] path){foreach(string p in path){n=n is JsonObject o?o[p]:null;if(n==null)break;}return n;}
 static IEnumerable<JsonObject> Nodes(JsonNode? n,string key){if(n is JsonObject o){foreach(var pair in o){if(pair.Key==key&&pair.Value is JsonObject hit)yield return hit;foreach(var found in Nodes(pair.Value,key))yield return found;}}else if(n is JsonArray a)foreach(var child in a)foreach(var found in Nodes(child,key))yield return found;}
 static string Text(JsonNode? node){if(node==null)return "";if(node["runs"] is JsonArray a)return String.Join("",a.Select(r=>Str(r?["text"])));return Str(node["simpleText"]);}
 static string SafeText(string s){if(s.Length>4096)throw new InvalidDataException("YouTube Music text is oversized.");return s;}
 static JsonNode? MainContents(JsonObject d)=>d["contents"]??d["continuationContents"]??d["onResponseReceivedActions"];
 static JsonObject? Endpoint(JsonNode? node)=>At(node,"navigationEndpoint","browseEndpoint") as JsonObject;
 static string BrowseId(JsonNode? node)=>Str(Endpoint(node)?["browseId"]);
 static string PageType(JsonNode? node)=>Str(At(Endpoint(node),"browseEndpointContextSupportedConfigs","browseEndpointContextMusicConfig","pageType"));
 static string Flex(JsonObject row,int index){if(row["flexColumns"] is not JsonArray a||index>=a.Count)return "";return Text(At(a[index],"musicResponsiveListItemFlexColumnRenderer","text"));}
 static JsonNode? FlexText(JsonObject row,int index){if(row["flexColumns"] is not JsonArray a||index>=a.Count)return null;return At(a[index],"musicResponsiveListItemFlexColumnRenderer","text");}
 static JsonArray Artists(JsonNode? text){JsonArray list=new();if(text?["runs"] is not JsonArray runs)return list;HashSet<string> seen=new(StringComparer.Ordinal);foreach(var run in runs){string id=BrowseId(run),name=Str(run?["text"]);if(IsId(id,"artist")&&name.Length>0&&seen.Add(id))list.Add(new JsonObject{["id"]=id,["name"]=SafeText(name)});}return list;}
 static string Display(JsonArray artists)=>String.Join(", ",artists.Select(a=>Str(a?["name"])));
 static string Year(JsonNode? text){if(text?["runs"] is JsonArray runs)foreach(var r in runs){string s=Str(r?["text"]);if(Regex.IsMatch(s,@"^[12][0-9]{3}$",RegexOptions.CultureInvariant))return s;}return "";}
 static string Image(JsonNode? thumbnail){string result="";long largest=-1;foreach(JsonObject item in Nodes(thumbnail,"thumbnail"))if(item["thumbnails"] is JsonArray thumbnails)foreach(var t in thumbnails){if(t is not JsonObject)continue;string u=Str(t["url"]);long area=(long)(Num(t["width"])??0)*(Num(t["height"])??0);if(Uri.TryCreate(u,UriKind.Absolute,out var uri)&&Cover(uri)&&area>largest){largest=area;result=uri.AbsoluteUri;}}return result;}
 static JsonObject AlbumRow(JsonObject row,bool twoRow=false){string id=BrowseId(row);Id(id,"album");JsonNode? subtitle=twoRow?row["subtitle"]:FlexText(row,1);JsonArray artists=Artists(subtitle);return new JsonObject{["id"]=id,["title"]=SafeText(twoRow?Text(row["title"]):Flex(row,0)),["artistDisplay"]=Display(artists),["artists"]=artists,["year"]=Year(subtitle),["coverUrl"]=Image(row[twoRow?"thumbnailRenderer":"thumbnail"])};}
 static string Next(JsonNode? root){if(root==null)return "";foreach(JsonObject d in Nodes(root,"nextContinuationData")){string token=Str(d["continuation"]);if(token.Length>0)return Cursor(token);}foreach(JsonObject d in Nodes(root,"continuationCommand")){string token=Str(d["token"]);if(token.Length>0)return Cursor(token);}return "";}
 internal static string Cursor(string s){if(s.Length==0||s.Length>8192||s.Any(Char.IsControl))throw new InvalidDataException("Invalid YouTube Music continuation.");return s;}
 static byte[] Bytes(JsonNode node)=>Encoding.UTF8.GetBytes(node.ToJsonString());
 internal static byte[] FilterSearch(byte[] raw,string kind){JsonObject doc=Parse(raw);JsonArray items=new();JsonNode? root=MainContents(doc);foreach(JsonObject row in Nodes(root,"musicResponsiveListItemRenderer")){string id=BrowseId(row);if(kind=="albums"){if(!IsId(id,"album")||PageType(row)!="MUSIC_PAGE_TYPE_ALBUM")continue;items.Add(AlbumRow(row));}else if(kind=="artists"&&IsId(id,"artist")&&PageType(row)=="MUSIC_PAGE_TYPE_ARTIST"){items.Add(new JsonObject{["id"]=id,["name"]=SafeText(Flex(row,0))});}}return Bytes(new JsonObject{["kind"]=kind,["items"]=items,["next"]=Next(root)});}
 internal static byte[] FilterArtist(byte[] raw){JsonObject doc=Parse(raw);JsonNode? root=MainContents(doc);JsonObject? header=Nodes(doc["header"],"musicImmersiveHeaderRenderer").FirstOrDefault()??Nodes(doc["header"],"musicVisualHeaderRenderer").FirstOrDefault();string name=Text(header?["title"]);JsonArray items=new(),groups=new();HashSet<string> seen=new(StringComparer.Ordinal);foreach(JsonObject carousel in Nodes(root,"musicCarouselShelfRenderer")){foreach(JsonObject row in Nodes(carousel["contents"],"musicTwoRowItemRenderer")){string id=BrowseId(row);if(IsId(id,"album")&&PageType(row)=="MUSIC_PAGE_TYPE_ALBUM"&&seen.Add(id)){JsonObject item=AlbumRow(row,true);if(Str(item["artistDisplay"]).Length==0)item["artistDisplay"]=name;items.Add(item);}}foreach(JsonObject endpoint in Nodes(carousel["header"],"browseEndpoint")){string id=Str(endpoint["browseId"]),p=Str(endpoint["params"]);if(id.StartsWith("MPAD",StringComparison.Ordinal)&&IsId(id.Substring(4),"artist")&&p.Length>0){groups.Add(new JsonObject{["id"]=id,["params"]=Cursor(p)});break;}}}return Bytes(new JsonObject{["kind"]="artist-albums",["name"]=SafeText(name),["items"]=items,["groups"]=groups});}
 internal static byte[] FilterArtistPage(byte[] raw){JsonObject doc=Parse(raw);JsonArray items=new();JsonNode? root=MainContents(doc);foreach(JsonObject row in Nodes(root,"musicTwoRowItemRenderer")){string id=BrowseId(row);if(IsId(id,"album")&&PageType(row)=="MUSIC_PAGE_TYPE_ALBUM")items.Add(AlbumRow(row,true));}return Bytes(new JsonObject{["kind"]="albums",["items"]=items,["next"]=Next(root)});}
 static JsonObject? PrimaryTrackShelf(JsonNode? root){if(root is not JsonObject obj)return null;foreach(string key in new[]{"musicShelfContinuation","musicPlaylistShelfContinuation"})if(obj[key] is JsonObject continuation)return continuation;JsonNode? sections=At(root,"sectionListRenderer","contents");if(sections==null&&obj["tabs"] is JsonArray tabs&&tabs.Count>0)sections=At(tabs[0],"tabRenderer","content","sectionListRenderer","contents");if(sections is JsonArray items)foreach(JsonNode? item in items){if(item is not JsonObject section)continue;if(section["musicShelfRenderer"] is JsonObject shelf)return shelf;if(section["musicPlaylistShelfRenderer"] is JsonObject playlist)return playlist;}return null;}
 internal static byte[] FilterAlbum(byte[] raw){JsonObject doc=Parse(raw);JsonNode? root=MainContents(doc);JsonObject? header=Nodes(root,"musicResponsiveHeaderRenderer").FirstOrDefault()??Nodes(doc["header"],"musicDetailHeaderRenderer").FirstOrDefault();JsonNode? creditText=header?["straplineTextOne"]??header?["subtitle"];JsonArray artists=Artists(creditText);JsonObject album=new(){["title"]=SafeText(Text(header?["title"])),["artistDisplay"]=Display(artists),["artists"]=artists,["year"]=Year(header?["subtitle"]),["coverUrl"]=Image(header?["thumbnail"])};
  string totalText=Text(header?["secondSubtitle"]);Match total=Regex.Match(totalText,@"(?:^|\s)([0-9][0-9,]*) songs?\b",RegexOptions.CultureInvariant);if(total.Success&&Int32.TryParse(total.Groups[1].Value.Replace(",",""),NumberStyles.None,CultureInfo.InvariantCulture,out int count))album["trackCount"]=count;
  JsonArray tracks=new();JsonNode? tracksRoot=At(root,"twoColumnBrowseResultsRenderer","secondaryContents")??At(root,"singleColumnBrowseResultsRenderer")??root;
  JsonObject? trackShelf=PrimaryTrackShelf(tracksRoot);JsonNode? trackRows=trackShelf?["contents"];foreach(JsonObject row in Nodes(trackRows,"musicResponsiveListItemRenderer")){string index=Text(row["index"]);if(!Int32.TryParse(index,NumberStyles.None,CultureInfo.InvariantCulture,out int pos)||pos<1)throw new InvalidDataException("YouTube Music album track index is missing or unsupported.");string title=Flex(row,0);if(title.Length==0)throw new InvalidDataException("YouTube Music track title is missing.");string id=Str(At(row,"playlistItemData","videoId"));if(id.Length==0){JsonObject? watch=Nodes(FlexText(row,0),"watchEndpoint").FirstOrDefault();id=Str(watch?["videoId"]);}if(id.Length>0)Id(id,"track");string duration="";if(row["fixedColumns"] is JsonArray columns&&columns.Count>0)duration=Text(At(columns[0],"musicResponsiveListItemFixedColumnRenderer","text"));JsonArray credits=Artists(FlexText(row,1));JsonObject track=new(){["id"]=id,["position"]=pos,["title"]=SafeText(title),["artistDisplay"]=Display(credits),["artists"]=credits};if(Duration(duration) is long ms)track["durationMs"]=ms;if(YouTubeTrackExtraCredits.MenuId(row) is string creditsId)track["creditsId"]=creditsId;tracks.Add(track);}
  album["tracks"]=tracks;album["next"]=Next(trackShelf);return Bytes(album);
 }
 static long? Duration(string s){string[] pieces=s.Split(':');if(pieces.Length<2||pieces.Length>3)return null;long seconds=0;for(int i=0;i<pieces.Length;i++){if(!Int32.TryParse(pieces[i],NumberStyles.None,CultureInfo.InvariantCulture,out int n)||n<0||i>0&&n>=60)return null;seconds=checked(seconds*60+n);}return checked(seconds*1000);}
 static void Element(XElement p,string name,string? value){if(!String.IsNullOrEmpty(value))p.Add(new XElement(name,value));}
 static void AddTrackArtists(XElement track,JsonNode? value)
 {
  if(value is not JsonArray people)return;
  XElement credits=new("artists");
  HashSet<string> seen=new(StringComparer.Ordinal);
  foreach(var person in people.OfType<JsonObject>())
  {
   string id=Str(person["id"]),name=Str(person["name"]);
   if(IsId(id,"artist")&&!String.IsNullOrWhiteSpace(name)&&seen.Add(id))
    credits.Add(new XElement("artist",new XAttribute("source","ytmusic"),new XAttribute("id",id),new XAttribute("name",name),new XAttribute("role","performer")));
  }
  if(credits.HasElements)track.Add(credits);
 }
 static XElement Album(JsonObject o,string id){Id(id,"album");XElement a=new("album",new XAttribute("source","ytmusic"),new XAttribute("id",id));Element(a,"title",Str(o["title"]));Element(a,"artist-display",Str(o["artistDisplay"]));string year=Str(o["year"]);if(year.Length>0&&!Regex.IsMatch(year,@"^[12][0-9]{3}$",RegexOptions.CultureInvariant))throw new InvalidDataException("Invalid YouTube Music year.");Element(a,"release-date",year);if(Num(o["trackCount"]) is int count)a.Add(new XElement("track-count",count));string cover=Str(o["coverUrl"]);if(cover.Length>0&&(!Uri.TryCreate(cover,UriKind.Absolute,out var u)||!Cover(u)))throw new InvalidDataException("Invalid YouTube Music cover.");Element(a,"cover-url",cover);a.Add(new XElement("source-url","https://music.youtube.com/browse/"+id));if(o["artists"] is JsonArray credits&&credits.Count>0){XElement x=new("artists");foreach(var c in credits){string aid=Str(c?["id"]);Id(aid,"artist");x.Add(new XElement("artist",new XAttribute("source","ytmusic"),new XAttribute("id",aid),new XAttribute("name",Str(c?["name"]))));}a.Add(x);}return a;}
 static byte[] Xml(XElement root)=>Encoding.UTF8.GetBytes(new XDocument(root).ToString(SaveOptions.DisableFormatting));
 internal static byte[] Search(IEnumerable<JsonObject> items,string kind,int offset){XElement root=new("album-info",new XAttribute("version","1"),new XAttribute("kind",kind),new XAttribute("offset",offset));foreach(JsonObject o in items){string id=Str(o["id"]);if(kind=="albums")root.Add(Album(o,id));else{Id(id,"artist");root.Add(new XElement("artist",new XAttribute("source","ytmusic"),new XAttribute("id",id),new XElement("name",Str(o["name"]))));}}return Xml(root);}
 internal static byte[] Details(JsonObject data,string id,IReadOnlyList<JsonObject> tracks){
  if(String.IsNullOrWhiteSpace(Str(data["title"]))||tracks.Count==0||Str(data["next"]).Length>0)throw new InvalidDataException("Complete YouTube Music page retrieval is required.");
  int? expected=Num(data["trackCount"]);if(data.ContainsKey("trackCount")&&!expected.HasValue)throw new InvalidDataException("Invalid YouTube Music declared track count.");if(expected.HasValue&&expected.Value<tracks.Count)throw new InvalidDataException("YouTube Music declared count is smaller than available rows.");
  bool manualOnly=expected.HasValue&&expected.Value>tracks.Count;HashSet<int> positions=new();int previous=0;
  for(int index=0;index<tracks.Count;index++){if(String.IsNullOrWhiteSpace(Str(tracks[index]["title"])))throw new InvalidDataException("YouTube Music track title is missing.");int pos=Num(tracks[index]["position"])??0;if(pos<1||!positions.Add(pos)||pos<=previous)throw new InvalidDataException("Ambiguous YouTube Music source track order.");if(pos!=index+1)manualOnly=true;previous=pos;}
  data["trackCount"]=tracks.Count;XElement album=Album(data,id);album.Add(new XAttribute("tracks-complete",manualOnly?"false":"true"));if(manualOnly)album.Add(new XAttribute("manual-only","true"));XElement medium=new("medium",new XAttribute("position","1"),new XAttribute("disc-known","false"),new XAttribute("track-count",tracks.Count));
  for(int index=0;index<tracks.Count;index++)
  {
   JsonObject row=tracks[index];
   int sourcePosition=Num(row["position"])!.Value;
   XElement track=new("track",new XAttribute("position",index+1));
   if(manualOnly)track.Add(new XAttribute("source-track-number",sourcePosition));
   string trackId=Str(row["id"]);
   if(trackId.Length>0)
   {
    Id(trackId,"track");
    track.Add(new XAttribute("id",trackId));
   }
   Element(track,"title",Str(row["title"]));
   string display=Str(row["artistDisplay"]);
   Element(track,"artist-display",display.Length>0?display:Str(data["artistDisplay"]));
   if(row["durationMs"] is JsonValue val&&val.TryGetValue<long>(out long duration)&&duration>=0)
    track.Add(new XElement("duration-ms",duration));
   AddTrackArtists(track,row["artists"]);
   Element(track,"credits-reference",Str(row["creditsId"]));
   medium.Add(track);
  }
  album.Add(new XElement("media",medium));
  return Xml(new XElement("album-info",new XAttribute("version","1"),new XAttribute("kind","details"),album));
 }

 internal static byte[] Art(JsonObject data,string id)=>Xml(new XElement("album-info",new XAttribute("version","1"),new XAttribute("kind","art"),Album(data,id)));
}

