using System.Globalization;using System.Text.Json;using System.Xml;using System.Xml.Linq;
namespace EnhancedZune.AlbumInfo.Worker;
internal sealed class MetadataService
{
 readonly Func<Uri,CancellationToken,Task<byte[]>> read,readDetails;
 readonly Func<Uri,byte[],Func<byte[],byte[]>,CancellationToken,Task<byte[]>>? readPost,readDetailsPost;
 readonly TimeSpan timeout;
 internal MetadataService(Func<Uri,Task<byte[]>> reader,Func<Uri,byte[],Func<byte[],byte[]>,Task<byte[]>>? post=null):this((uri,_)=>reader(uri),post==null?null:(uri,body,filter,_)=>post(uri,body,filter)){}
 internal MetadataService(Func<Uri,CancellationToken,Task<byte[]>> reader,
  Func<Uri,byte[],Func<byte[],byte[]>,CancellationToken,Task<byte[]>>? post=null,TimeSpan? sourceTimeout=null,
  Func<Uri,CancellationToken,Task<byte[]>>? detailsReader=null,
  Func<Uri,byte[],Func<byte[],byte[]>,CancellationToken,Task<byte[]>>? detailsPost=null)
 {
  read=reader;
  readPost=post;
  readDetails=detailsReader??reader;
  readDetailsPost=detailsPost??post;
  timeout=sourceTimeout??TimeSpan.FromSeconds(30);
  if(timeout<=TimeSpan.Zero||timeout>TimeSpan.FromSeconds(35))throw new ArgumentOutOfRangeException(nameof(sourceTimeout));
 }
 GeniusConnector Genius(CancellationToken cancel)=>new(uri=>read(uri,cancel));
 DeezerConnector Deezer(CancellationToken cancel,bool selectedDetails=false)=>new(uri=>(selectedDetails?readDetails:read)(uri,cancel));
 YouTubeMusicConnector Youtube(CancellationToken cancel,bool selectedDetails=false)
 {
  var post=selectedDetails?readDetailsPost:readPost;
  return post==null?throw new IOException("Selected metadata source is unavailable."):
   new((uri,body,filter)=>post(uri,body,filter,cancel));
 }
 internal sealed record Reference(string Source,string Kind,string Id,int Medium){
  internal static Reference Parse(string value,string expected){string[] parts=value.Split(':');if(parts.Length!=4||parts[0] is not ("ytmusic" or "genius" or "deezer")||parts[1]!=expected||!Int32.TryParse(parts[3],NumberStyles.None,CultureInfo.InvariantCulture,out int medium)||medium<0||medium>10000||expected!="album"&&medium!=0)throw new ArgumentException("Invalid source-qualified metadata reference.");if(parts[0]=="ytmusic")YouTubeMusicMetadataNormalizer.Id(parts[2],expected);else if(parts[2].Length==0||parts[2][0]=='0'||!Int64.TryParse(parts[2],NumberStyles.None,CultureInfo.InvariantCulture,out long id)||id<=0)throw new ArgumentException("Invalid source-native metadata identifier.");return new(parts[0],parts[1],parts[2],medium);}
 }
 static XDocument Document(byte[] bytes,string kind){using var stream=new MemoryStream(bytes);using var reader=XmlReader.Create(stream,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=2*1024*1024});var doc=XDocument.Load(reader);if(doc.Root?.Name!="album-info"||(string?)doc.Root.Attribute("version")!="1"||(string?)doc.Root.Attribute("kind")!=kind)throw new InvalidDataException("Invalid normalized search response.");return doc;}
 static bool SourceFailure(Exception error)=>error is IOException or InvalidDataException or HttpRequestException or JsonException or XmlException or KeyNotFoundException or FormatException or OperationCanceledException or InvalidOperationException or ArgumentException or OverflowException;
 async Task<XDocument?> SearchOne(string kind,Func<CancellationToken,Task<byte[]>> request){using var budget=new CancellationTokenSource(timeout);try{return Document(await request(budget.Token),kind);}catch(Exception error)when(SourceFailure(error)){return null;}}
 async Task<byte[]> Search(string kind,string value,int offset){
  List<Task<XDocument?>> requests=new();if(readPost!=null)requests.Add(SearchOne(kind,cancel=>kind=="albums"?Youtube(cancel).SearchAlbums(value,offset):Youtube(cancel).SearchArtists(value,offset)));
  int page=checked(offset/10+1);requests.Add(SearchOne(kind,cancel=>kind=="albums"?Genius(cancel).SearchAlbums(value,page):Genius(cancel).SearchArtists(value,page)));requests.Add(SearchOne(kind,cancel=>kind=="albums"?Deezer(cancel).SearchAlbums(value,offset):Deezer(cancel).SearchArtists(value,offset)));
  XDocument?[] responses=await Task.WhenAll(requests);if(responses.All(value=>value==null))throw new IOException("The album metadata sources are temporarily unavailable.");
  return MergeSearch(kind,responses,value);
 }
 internal static byte[] MergeSearch(string kind,IEnumerable<XDocument?> responses,string query=""){
  var root=new XElement("album-info",new XAttribute("version","1"),new XAttribute("kind",kind));HashSet<string> seen=new(StringComparer.Ordinal);List<XElement[]> sources=new();
  foreach(var response in responses){if(response==null)continue;List<XElement> rows=new();foreach(var item in response.Root!.Elements(kind=="albums"?"album":"artist")){string key=(string?)item.Attribute("source")+":"+(string?)item.Attribute("id");if(seen.Add(key))rows.Add(item);}sources.Add(kind=="albums"&&query.Length>0?rows.OrderByDescending(row=>TitleScore(row,query)).ToArray():rows.ToArray());}
  for(int rank=0;sources.Any(rows=>rank<rows.Length);rank++)foreach(var rows in sources)if(rank<rows.Length)root.Add(new XElement(rows[rank]));
  return System.Text.Encoding.UTF8.GetBytes(new XDocument(root).ToString(SaveOptions.DisableFormatting));
 }
 internal static string ScoreText(string value){var text=new System.Text.StringBuilder();bool space=true;foreach(char c in value.Normalize(System.Text.NormalizationForm.FormD)){if(CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)continue;if(Char.IsLetterOrDigit(c)){text.Append(Char.ToLowerInvariant(c));space=false;}else if(!space){text.Append(' ');space=true;}if(text.Length>=256)break;}return text.ToString().Trim();}
 static int Similarity(string title,string query){if(title.Length==0||query.Length==0)return 0;int[] previous=Enumerable.Range(0,query.Length+1).ToArray(),current=new int[query.Length+1];for(int i=1;i<=title.Length;i++){current[0]=i;for(int j=1;j<=query.Length;j++)current[j]=Math.Min(Math.Min(previous[j]+1,current[j-1]+1),previous[j-1]+(title[i-1]==query[j-1]?0:1));(previous,current)=(current,previous);}int length=Math.Max(title.Length,query.Length);return (length-previous[query.Length])*1000000/length;}
 static int TitleScore(XElement row,string value){string query=ScoreText(value);List<string> queries=new(){query};IEnumerable<string> artists=new[]{(string?)row.Element("artist-display")??""}.Concat(row.Element("artist-aliases")?.Elements("alias").Take(16).Select(alias=>alias.Value)??Enumerable.Empty<string>());foreach(string valueArtist in artists){string artist=ScoreText(valueArtist);if(artist.Length>0){string withoutArtist=ScoreText((" "+query+" ").Replace(" "+artist+" "," ",StringComparison.Ordinal));if(withoutArtist.Length>0)queries.Add(withoutArtist);}}int score=0;IEnumerable<string> titles=new[]{(string?)row.Element("title")??""}.Concat(row.Element("title-aliases")?.Elements("alias").Take(16).Select(alias=>alias.Value)??Enumerable.Empty<string>());foreach(string title in titles){string normalized=ScoreText(title);foreach(string candidate in queries){score=Math.Max(score,Similarity(normalized,candidate));if(normalized.Length>0&&(" "+candidate+" ").Contains(" "+normalized+" ",StringComparison.Ordinal))score=Math.Max(score,900000+normalized.Length*100000/candidate.Length);}}return score;}
 internal async Task<byte[]> Execute(string command,string value,int offset){
  if(value.Length==0||value.Length>2048||offset<0||offset>100000)throw new ArgumentException("Invalid metadata query.");
  if(command=="ALBUMS")return await Search("albums",value,offset);if(command=="ARTISTS")return await Search("artists",value,offset);
  if(command is "ITUNESALBUMS" or "ITUNESDETAILS")
  {
   if(offset!=0)throw new ArgumentException("iTunes metadata does not accept an offset.");
   using var appleBudget=new CancellationTokenSource(TimeSpan.FromSeconds(Math.Min(16,timeout.TotalSeconds)));
   var apple=new ITunesConnector(read);
   return command=="ITUNESALBUMS"?await apple.Search(value,appleBudget.Token):await apple.Details(value,appleBudget.Token);
  }
  if(command=="TRACKCREDITS")
  {
   using var creditsBudget=new CancellationTokenSource(TimeSpan.FromSeconds(Math.Min(6,timeout.TotalSeconds)));
   return await YouTubeTrackExtraCredits.ReadCommand(value,offset,Youtube(creditsBudget.Token).TrackExtraCredits);
  }
  var reference=Reference.Parse(value,command=="ARTISTALBUMS"?"artist":"album");
  using var budget=new CancellationTokenSource(timeout);CancellationToken cancel=budget.Token;
  return command switch{
   "ARTISTALBUMS"=>reference.Source switch{"ytmusic"=>await Youtube(cancel).ArtistAlbums(reference.Id,offset),"genius"=>await Genius(cancel).ArtistAlbums(reference.Id,checked(offset/50+1)),"deezer"=>await Deezer(cancel).ArtistAlbums(reference.Id,offset),_=>throw new IOException("Selected metadata source is unavailable.")},
   "DETAILS" when offset==0=>reference.Source switch{"ytmusic"=>await Youtube(cancel,selectedDetails:true).Details(reference.Id),"genius"=>await Genius(cancel).Details(reference.Id),"deezer"=>await Deezer(cancel,selectedDetails:true).Details(reference.Id),_=>throw new IOException("Selected metadata source is unavailable.")},
   "ART" when offset==0=>reference.Source switch{"ytmusic"=>await Youtube(cancel).Art(reference.Id),"genius"=>await Genius(cancel).Art(reference.Id),"deezer"=>await Deezer(cancel).Art(reference.Id),_=>throw new IOException("Selected metadata source is unavailable.")},
   _=>throw new ArgumentException("Unknown metadata command or invalid offset.")};
 }
}
