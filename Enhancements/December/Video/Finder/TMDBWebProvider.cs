using System;using System.Collections.Generic;using System.Globalization;using System.IO;using System.Text;using System.Text.RegularExpressions;using System.Threading;
namespace EnhancedZune.VideoInfo {
 public static class TMDBWebProvider {
  const int MaximumBytes=2097152,MaximumCacheCharacters=12582912;
  static readonly object cacheGate=new object(),networkGate=new object();static readonly Dictionary<string,CacheEntry> cache=new Dictionary<string,CacheEntry>(StringComparer.Ordinal);static DateTime nextRequest=DateTime.MinValue;static readonly Dictionary<int,string> knownPaths=new Dictionary<int,string>();
  internal static int NetworkRequests;sealed class CacheEntry{internal string Html;internal DateTime Expiry,Used;}
  static void Check(CancellationState c){if(c!=null)c.ThrowIfCancellationRequested();}
  static void Wait(int ms,CancellationState cancel){DateTime until=DateTime.UtcNow.AddMilliseconds(ms);while(DateTime.UtcNow<until){Check(cancel);Thread.Sleep(Math.Min(50,Math.Max(1,(int)(until-DateTime.UtcNow).TotalMilliseconds)));}Check(cancel);}
  public static MovieCandidate[] Search(string query,CancellationState cancel){Check(cancel);query=SearchQuery(query);if(query.Length==0)return new MovieCandidate[0];MovieCandidate[] result=ParseSearch(Get("/search/movie?query="+Uri.EscapeDataString(query),false,cancel));lock(cacheGate){foreach(MovieCandidate movie in result){if(knownPaths.Count>=256)knownPaths.Clear();knownPaths[movie.Id]=new Uri(movie.Url).AbsolutePath;}}Check(cancel);return result;}
  public static MovieCandidate GetMovie(int id,CancellationState cancel){Check(cancel);if(id<=0)throw new ArgumentOutOfRangeException("id");string path;lock(cacheGate){if(!knownPaths.TryGetValue(id,out path))path="/movie/"+id.ToString(CultureInfo.InvariantCulture);}MovieCandidate result=ParseMovie(Get(path,true,cancel),id);Check(cancel);return result;}
  // Ordinary movies carry the Search date forward. Japanese animation uses the primary
  // date from the identified movie, since a regional card can describe a later digital release.
  internal static MovieCandidate GetMovie(MovieCandidate selected,CancellationState cancel){
   Check(cancel);if(selected==null||selected.Id<=0)throw new ArgumentException("Select a movie search result.","selected");
   if(!String.IsNullOrEmpty(selected.Url)&&PageId(selected.Url)!=selected.Id)throw new ArgumentException("The selected movie page does not match its identity.","selected");
   if(!selected.IsSearchResult)return selected;
   MovieCandidate detail=GetMovie(selected.Id,cancel);Check(cancel);if(detail==null||detail.Id!=selected.Id)throw new FormatException("Selected movie information did not match.");
   detail.OriginalTitle=detail.OriginalTitle??selected.OriginalTitle;
   if(!detail.IsJapaneseAnimation){
    detail.ReleaseDateIso=Date(selected.ReleaseDateIso);
    detail.Year=detail.ReleaseDateIso!=null?Year(detail.ReleaseDateIso,null):selected.Year;
   }
   return detail;
  }
  internal static string SearchQuery(string value){if(value==null)return "";value=value.Trim();if(value.IndexOfAny(new char[]{'\\','\0','\r','\n'})>=0||value.StartsWith("/",StringComparison.Ordinal)||value.IndexOf("://",StringComparison.Ordinal)>=0||Regex.IsMatch(value,@"^[A-Za-z]:"))throw new ArgumentException("Enter a movie name rather than a file path.");value=Regex.Replace(value,@"\s+"," ");if(value.Length>160)throw new ArgumentException("The movie name is too long.");return value;}
  static string Get(string path,bool detail,CancellationState cancel){
   Check(cancel);lock(cacheGate){CacheEntry e;if(cache.TryGetValue(path,out e)&&e.Expiry>DateTime.UtcNow){e.Used=DateTime.UtcNow;return e.Html;}}
   while(!Monitor.TryEnter(networkGate,100))Check(cancel);
   try {
    Check(cancel);lock(cacheGate){CacheEntry e;if(cache.TryGetValue(path,out e)&&e.Expiry>DateTime.UtcNow){e.Used=DateTime.UtcNow;return e.Html;}}
    int delay=(int)Math.Ceiling((nextRequest-DateTime.UtcNow).TotalMilliseconds);if(delay>0)Wait(delay,cancel);nextRequest=DateTime.UtcNow.AddMilliseconds(650);
    MovieWebTransport.Response response;try{Interlocked.Increment(ref NetworkRequests);response=MovieWebTransport.Get("www.themoviedb.org",path,MaximumBytes,"text/html",cancel);}catch(System.ComponentModel.Win32Exception e){Check(cancel);throw new IOException("Movie information could not be retrieved. Try again later.",e);}
    Check(cancel);if(detail&&(response.Status==301||response.Status==302||response.Status==307||response.Status==308)){int? original=PageId(path),redirect=PageId(response.Location);if(original.HasValue&&redirect==original){string canonical=response.Location.StartsWith("/",StringComparison.Ordinal)?response.Location:new Uri(response.Location).AbsolutePath;Wait(650,cancel);Interlocked.Increment(ref NetworkRequests);response=MovieWebTransport.Get("www.themoviedb.org",canonical,MaximumBytes,"text/html",cancel);Check(cancel);}}
    if(response.Status!=200)throw new IOException("Movie information is unavailable (HTTP "+response.Status.ToString(CultureInfo.InvariantCulture)+"). Try again later.");
    if(response.ContentType==null||response.ContentType.IndexOf("text/html",StringComparison.OrdinalIgnoreCase)<0)throw new IOException("The movie website returned an unexpected response.");
    string source=new UTF8Encoding(false,true).GetString(response.Bytes);if(source.Length==0)throw new IOException("The movie website returned an empty page.");
    lock(cacheGate){CacheEntry e=new CacheEntry();e.Html=source;e.Used=DateTime.UtcNow;e.Expiry=e.Used.AddMinutes(detail?60:15);cache[path]=e;while(cache.Count>24||CacheSize()>MaximumCacheCharacters){string key=null;DateTime oldest=DateTime.MaxValue;foreach(KeyValuePair<string,CacheEntry> p in cache)if(p.Value.Used<oldest){oldest=p.Value.Used;key=p.Key;}if(key==null)break;cache.Remove(key);}}
    return source;
   }finally{Monitor.Exit(networkGate);}
  }
  static int CacheSize(){int size=0;foreach(CacheEntry e in cache.Values)size+=e.Html.Length;return size;}
  internal static void ClearCacheForOwnedTests(){lock(cacheGate){cache.Clear();knownPaths.Clear();}NetworkRequests=0;}

  // A bounded, non-executing HTML tokenizer. Only public result cards and schema.org Movie JSON-LD are consumed.
  internal sealed class HtmlNode {
   internal string Tag;internal Dictionary<string,string> Attrs;internal List<object> Children=new List<object>();
   internal HtmlNode(string tag,Dictionary<string,string> attrs){Tag=tag;Attrs=attrs;}
   internal string Attr(string name){string value;return Attrs.TryGetValue(name,out value)?value:"";}
   internal bool HasClass(string name){foreach(string s in Attr("class").Split(new char[]{' ','\t','\r','\n'},StringSplitOptions.RemoveEmptyEntries))if(s==name)return true;return false;}
   internal string Text(){StringBuilder text=new StringBuilder();Append(text);return text.ToString();}
   void Append(StringBuilder text){foreach(object child in Children){HtmlNode node=child as HtmlNode;if(node!=null)node.Append(text);else text.Append((string)child);}}
  }
  static readonly Regex tagPattern=new Regex("<(?<end>/)?(?<name>[A-Za-z][A-Za-z0-9:-]*)(?<attrs>(?:\"[^\"]*\"|'[^']*'|[^'\">])*)>",RegexOptions.CultureInvariant);
  static readonly Regex attrPattern=new Regex("(?<name>[A-Za-z_:][A-Za-z0-9_:.-]*)\\s*(?:=\\s*(?:\"(?<double>[^\"]*)\"|'(?<single>[^']*)'|(?<bare>[^\\s>]+)))?",RegexOptions.CultureInvariant);
  static bool VoidTag(string tag){return tag=="area"||tag=="base"||tag=="br"||tag=="col"||tag=="embed"||tag=="hr"||tag=="img"||tag=="input"||tag=="link"||tag=="meta"||tag=="param"||tag=="source"||tag=="track"||tag=="wbr";}
  static HtmlNode Html(string source){
   if(source==null||source.Length>MaximumBytes)throw new FormatException("Movie page is too large.");
   HtmlNode root=new HtmlNode("root",new Dictionary<string,string>());List<HtmlNode> stack=new List<HtmlNode>();stack.Add(root);int at=0,count=0;
   foreach(Match match in tagPattern.Matches(source)){
    if(match.Index<at)continue;if(match.Index>at)stack[stack.Count-1].Children.Add(source.Substring(at,match.Index-at));at=match.Index+match.Length;
    string tag=match.Groups["name"].Value.ToLowerInvariant();if(match.Groups["end"].Success){for(int n=stack.Count-1;n>0;n--)if(stack[n].Tag==tag){stack.RemoveRange(n,stack.Count-n);break;}continue;}
    if(++count>60000||stack.Count>100)throw new FormatException("Movie page structure is too large.");Dictionary<string,string> attrs=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
    foreach(Match attr in attrPattern.Matches(match.Groups["attrs"].Value)){string key=attr.Groups["name"].Value;if(!attrs.ContainsKey(key))attrs.Add(key,Decode(attr.Groups["double"].Success?attr.Groups["double"].Value:attr.Groups["single"].Success?attr.Groups["single"].Value:attr.Groups["bare"].Value));}
    HtmlNode node=new HtmlNode(tag,attrs);stack[stack.Count-1].Children.Add(node);
    if(tag=="script"||tag=="style"){
     int end=source.IndexOf("</"+tag,at,StringComparison.OrdinalIgnoreCase);if(end<0)break;node.Children.Add(source.Substring(at,end-at));int close=source.IndexOf('>',end);at=close<0?source.Length:close+1;continue;
    }
    if(!VoidTag(tag)&&!match.Value.EndsWith("/>",StringComparison.Ordinal))stack.Add(node);
   }
   if(at<source.Length)stack[stack.Count-1].Children.Add(source.Substring(at));return root;
  }
  static IEnumerable<HtmlNode> All(HtmlNode root){yield return root;foreach(object child in root.Children){HtmlNode node=child as HtmlNode;if(node!=null)foreach(HtmlNode item in All(node))yield return item;}}
  static HtmlNode First(HtmlNode root,string tag,string className){foreach(HtmlNode node in All(root))if((tag==null||node.Tag==tag)&&(className==null||node.HasClass(className)))return node;return null;}
  static string Clean(string text){return Regex.Replace(Decode(text??""),@"\s+"," ").Trim();}
  static string Description(string text){text=Clean(text);if(text.Length<=1000)return text;int length=1000;if(Char.IsHighSurrogate(text[length-1]))length--;return text.Substring(0,length).TrimEnd();}
  internal static string Decode(string text){
   if(text==null)return null;return Regex.Replace(text,@"&(#x[0-9a-fA-F]+|#[0-9]+|[A-Za-z]+);",delegate(Match m){string entity=m.Groups[1].Value;int code;
    if(entity.StartsWith("#x",StringComparison.OrdinalIgnoreCase)){if(!Int32.TryParse(entity.Substring(2),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out code))return m.Value;}
    else if(entity.StartsWith("#",StringComparison.Ordinal)){if(!Int32.TryParse(entity.Substring(1),NumberStyles.None,CultureInfo.InvariantCulture,out code))return m.Value;}
    else{switch(entity){case "amp":return "&";case "lt":return "<";case "gt":return ">";case "quot":return "\"";case "apos":return "'";case "nbsp":return " ";case "hellip":return "\u2026";case "ndash":return "\u2013";case "mdash":return "\u2014";case "lsquo":return "\u2018";case "rsquo":return "\u2019";case "ldquo":return "\u201c";case "rdquo":return "\u201d";default:return m.Value;}}
    return code>0&&code<=0x10FFFF&&(code<0xD800||code>0xDFFF)?Char.ConvertFromUtf32(code):m.Value;});
  }
  static int? PageId(string path){if(String.IsNullOrEmpty(path))return null;Uri absolute;if(Uri.TryCreate(path,UriKind.Absolute,out absolute)){if(absolute.Scheme!="https"||absolute.Host!="www.themoviedb.org"||absolute.UserInfo.Length!=0||!absolute.IsDefaultPort)return null;path=absolute.PathAndQuery;}
   Match match=Regex.Match(path,@"^/movie/([1-9][0-9]*)(?:-[^/?#]+)?/?$",RegexOptions.CultureInvariant);int id;return match.Success&&Int32.TryParse(match.Groups[1].Value,NumberStyles.None,CultureInfo.InvariantCulture,out id)&&id>0?(int?)id:null;}
  static string Date(string value){DateTime date;return value!=null&&Regex.IsMatch(value,@"^[0-9]{4}-[0-9]{2}-[0-9]{2}$")&&DateTime.TryParseExact(value,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out date)?value:null;}
  static string DisplayDate(string value){DateTime date;return DateTime.TryParseExact(Clean(value),new string[]{"MMMM d, yyyy","MMMM dd, yyyy","yyyy-MM-dd"},CultureInfo.InvariantCulture,DateTimeStyles.None,out date)?date.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture):null;}
  static int? Year(string date,string display){int year;if(!String.IsNullOrEmpty(date)&&Int32.TryParse(date.Substring(0,4),out year))return year;return Regex.IsMatch(display??"",@"^[0-9]{4}$")&&Int32.TryParse(display,out year)&&year>=1&&year<=9999?(int?)year:null;}
  internal static string PosterLink(string value){Uri uri;return Uri.TryCreate(value,UriKind.Absolute,out uri)&&uri.Scheme=="https"&&uri.Host=="image.tmdb.org"&&uri.IsDefaultPort&&uri.UserInfo.Length==0&&uri.AbsolutePath.StartsWith("/t/p/",StringComparison.Ordinal)&&uri.Query.Length==0&&uri.Fragment.Length==0?uri.AbsoluteUri:null;}
  static string CardPoster(string value){Uri uri;if(Uri.TryCreate(value,UriKind.Absolute,out uri)&&uri.Scheme=="https"&&uri.Host=="media.themoviedb.org"&&uri.IsDefaultPort&&uri.UserInfo.Length==0&&uri.AbsolutePath.StartsWith("/t/p/",StringComparison.Ordinal)&&uri.Query.Length==0&&uri.Fragment.Length==0)value="https://image.tmdb.org"+uri.AbsolutePath;
   string allowed=PosterLink(value);if(allowed==null)return null;string path=new Uri(allowed).AbsolutePath;int separator=path.IndexOf('/',5);if(separator<0||separator==path.Length-1||path.IndexOf('/',separator+1)>=0)return null;
   return "https://image.tmdb.org/t/p/w500/"+path.Substring(separator+1);
  }
  internal static MovieCandidate[] ParseSearch(string source){
   HtmlNode root=Html(source);List<MovieCandidate> result=new List<MovieCandidate>();Dictionary<int,bool> seen=new Dictionary<int,bool>();
   foreach(HtmlNode card in All(root)){if(!card.HasClass("comp:media-card"))continue;int? id=null;string page=null;foreach(HtmlNode a in All(card))if(a.Tag=="a"&&a.Attr("data-media-type")=="movie"){id=PageId(a.Attr("href"));if(id.HasValue){page=a.Attr("href");break;}}if(!id.HasValue||seen.ContainsKey(id.Value))continue;
    HtmlNode title=First(card,"h2",null),image=First(card,"img","poster"),date=First(card,null,"release_date"),description=First(card,"p",null);HtmlNode mainTitle=title!=null?First(title,"span",null):null;string name=Clean(mainTitle!=null?mainTitle.Text():title!=null?title.Text():image!=null?image.Attr("alt"):null);if(name.Length==0)continue;
    MovieCandidate movie=new MovieCandidate();movie.Id=id.Value;movie.Title=name;if(title!=null){foreach(HtmlNode span in All(title))if(span.Tag=="span"&&span.HasClass("font-light")){string original=Clean(span.Text()).Trim(' ','(',')');if(original.Length>0)movie.OriginalTitle=original;break;}}movie.Url="https://www.themoviedb.org"+page;string shown=date!=null?Clean(date.Text()):null;movie.ReleaseDateIso=DisplayDate(shown);movie.Year=Year(movie.ReleaseDateIso,shown);movie.Description=description!=null?Description(description.Text()):null;movie.PosterUrl=image!=null?CardPoster(image.Attr("src")):null;
    movie.IsSearchResult=true;
    result.Add(movie);seen.Add(movie.Id,true);if(result.Count>=50)break;
   }
   if(result.Count==0&&source.IndexOf("comp:media-card",StringComparison.Ordinal)<0&&source.IndexOf("search_results",StringComparison.OrdinalIgnoreCase)<0&&source.IndexOf("results flex",StringComparison.Ordinal)<0)throw new FormatException("Movie search page could not be read.");return result.ToArray();
  }
  static object Value(Dictionary<string,object> data,string key){object value;return data!=null&&data.TryGetValue(key,out value)?value:null;}
  static string Text(Dictionary<string,object> data,string key){return Value(data,key)as string;}
  static IEnumerable<Dictionary<string,object>> Objects(object value){Dictionary<string,object> d=value as Dictionary<string,object>;if(d!=null){yield return d;foreach(object child in d.Values)foreach(Dictionary<string,object> item in Objects(child))yield return item;}List<object> list=value as List<object>;if(list!=null)foreach(object child in list)foreach(Dictionary<string,object> item in Objects(child))yield return item;}
  static string[] ReadGenres(HtmlNode root,object structuredGenres){
   string[] genres=VideoGenres.ReadProviderValues(structuredGenres);
   if(genres.Length!=0)return genres;
   List<object> names=new List<object>();
   foreach(HtmlNode item in All(root)){
    if(!item.HasClass("genres"))continue;
    foreach(HtmlNode link in All(item)){
     if(link.Tag=="a"&&Regex.IsMatch(link.Attr("href")??"",@"^/genre/[1-9][0-9]*-[^/?#]+/movie(?:[/?#]|$)",RegexOptions.CultureInvariant))
      names.Add(Clean(link.Text()));
    }
    if(names.Count!=0)break;
   }
   return VideoGenres.ReadProviderValues(names);
  }
  static bool IsMovie(Dictionary<string,object> data){object kind=Value(data,"@type");if(kind as string=="Movie")return true;List<object> list=kind as List<object>;if(list!=null)foreach(object s in list)if(s as string=="Movie")return true;return false;}
  static bool IsJapaneseAnimation(string[] genres,object countries){
   if(Array.IndexOf(genres,"Animation")<0&&Array.IndexOf(genres,"Anime")<0)return false;
   foreach(Dictionary<string,object> country in Objects(countries))
    if(String.Equals(Text(country,"name"),"Japan",StringComparison.OrdinalIgnoreCase))return true;
   return false;
  }
  internal static MovieCandidate ParseMovie(string source,int selectedId){
   if(selectedId<=0)throw new ArgumentOutOfRangeException("selectedId");HtmlNode root=Html(source);
   foreach(HtmlNode node in All(root)){if(node.Tag!="script"||!String.Equals(node.Attr("type"),"application/ld+json",StringComparison.OrdinalIgnoreCase))continue;object json;try{json=VideoInfoJson.Parse(node.Text());}catch(FormatException){continue;}
    foreach(Dictionary<string,object> data in Objects(json)){if(!IsMovie(data))continue;int? id=PageId(Text(data,"url"));if(!id.HasValue||id.Value!=selectedId)continue;string name=Clean(Text(data,"name"));if(name.Length==0)continue;
     MovieCandidate movie=new MovieCandidate();movie.Id=id.Value;movie.Title=name;movie.OriginalTitle=Clean(Text(data,"alternateName"));if(movie.OriginalTitle.Length==0)movie.OriginalTitle=null;movie.Url="https://www.themoviedb.org/movie/"+movie.Id.ToString(CultureInfo.InvariantCulture);movie.ReleaseDateIso=Date(Text(data,"datePublished"));movie.Year=Year(movie.ReleaseDateIso,null);movie.Description=Description(Text(data,"description"));
     movie.Genres=ReadGenres(root,Value(data,"genre"));
     movie.IsJapaneseAnimation=IsJapaneseAnimation(movie.Genres,Value(data,"countryOfOrigin"));
     object poster=Value(data,"image");Dictionary<string,object> image=poster as Dictionary<string,object>;movie.PosterUrl=PosterLink(image!=null?(Text(image,"url")??Text(image,"contentUrl")):poster as string);return movie;
    }
   }throw new FormatException("Selected movie information could not be read.");
  }
 }
}
