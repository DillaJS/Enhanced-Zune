using System;using System.Collections.Generic;using System.ComponentModel;using System.Globalization;using System.IO;using System.Runtime.InteropServices;using System.Text;using System.Text.RegularExpressions;using System.Threading;
namespace EnhancedZune.VideoInfo {
 public static partial class TVmazeProvider {
  const int MaximumBytes=4194304,MaximumCacheCharacters=8388608;
  static readonly object cacheGate=new object(),networkGate=new object();static readonly Dictionary<string,CacheEntry> cache=new Dictionary<string,CacheEntry>(StringComparer.Ordinal);static DateTime nextRequest=DateTime.MinValue;
  internal static int NetworkRequests;sealed class CacheEntry{internal string Json;internal DateTime Expiry,Used;}
  public static ShowCandidate[] Search(string query,CancellationState cancel){Check(cancel);query=SearchQuery(query);if(query.Length==0)return new ShowCandidate[0];string text=Get("/search/shows?q="+Uri.EscapeDataString(query),false,cancel);ShowCandidate[] result=ParseSearch(text);Check(cancel);return result;}
  public static EpisodeCandidate[] GetEpisodes(int showId,CancellationState cancel){Check(cancel);if(showId<=0)throw new ArgumentOutOfRangeException("showId");EpisodeCandidate[] result=ParseEpisodes(Get("/shows/"+showId.ToString(CultureInfo.InvariantCulture)+"/episodes?specials=1",true,cancel),showId);Check(cancel);return result;}
  internal static string[] GetAliases(int showId,CancellationState cancel){
   Check(cancel);
   if(showId<=0)throw new ArgumentOutOfRangeException("showId");
   string json=Get("/shows/"+showId.ToString(CultureInfo.InvariantCulture)+"/akas",true,cancel);
   List<object> results=VideoInfoJson.Parse(json)as List<object>;
   if(results==null)throw new FormatException("TVmaze alternate titles were invalid.");
   List<string> names=new List<string>();
   foreach(object item in results){string name=Text(Obj(item),"name");if(!String.IsNullOrEmpty(name))names.Add(name);}
   Check(cancel);
   return names.ToArray();
  }
  static void Check(CancellationState c){if(c!=null)c.ThrowIfCancellationRequested();}
  internal static string SearchQuery(string value){if(value==null)return "";value=value.Trim();if(value.IndexOfAny(new char[]{'\\','\0','\r','\n'})>=0||value.StartsWith("/",StringComparison.Ordinal)||value.IndexOf("://",StringComparison.Ordinal)>=0||Regex.IsMatch(value,@"^[A-Za-z]:"))throw new ArgumentException("Enter a series name rather than a file path.");value=Regex.Replace(value,@"\s+"," ");if(value.Length>160)throw new ArgumentException("The series name is too long.");return value;}
  static void Wait(int milliseconds,CancellationState cancel){DateTime until=DateTime.UtcNow.AddMilliseconds(milliseconds);while(DateTime.UtcNow<until){Check(cancel);Thread.Sleep(Math.Min(50,Math.Max(1,(int)(until-DateTime.UtcNow).TotalMilliseconds)));}Check(cancel);}
  static string Get(string endpoint,bool episodes,CancellationState cancel){Check(cancel);DateTime now=DateTime.UtcNow;lock(cacheGate){CacheEntry e;if(cache.TryGetValue(endpoint,out e)&&e.Expiry>now){e.Used=now;return e.Json;}}
   while(!Monitor.TryEnter(networkGate,100))Check(cancel);try{Check(cancel);lock(cacheGate){CacheEntry e;if(cache.TryGetValue(endpoint,out e)&&e.Expiry>DateTime.UtcNow){e.Used=DateTime.UtcNow;return e.Json;}}
    for(int attempt=0;attempt<3;attempt++){Check(cancel);int delay=(int)Math.Ceiling((nextRequest-DateTime.UtcNow).TotalMilliseconds);if(delay>0)Wait(delay,cancel);nextRequest=DateTime.UtcNow.AddMilliseconds(600);HttpResponse response;
     try{Interlocked.Increment(ref NetworkRequests);response=Download(endpoint,cancel);}catch(Win32Exception e){Check(cancel);if(attempt<1&&(e.NativeErrorCode==12002||e.NativeErrorCode==12029||e.NativeErrorCode==12030)){Wait(1000,cancel);continue;}throw new IOException("TVmaze could not be reached securely through Windows. Try again later.",e);}
     Check(cancel);if(response.Status==200){Cache(endpoint,response.Json,episodes);return response.Json;}
     if((response.Status==429||response.Status==502||response.Status==503||response.Status==504)&&attempt<2){int backoff=Math.Min(8000,Math.Max(1000,response.RetryAfterSeconds*1000));if(response.RetryAfterSeconds<=0)backoff=(attempt+1)*1500;Wait(backoff,cancel);continue;}
     throw new IOException(response.Status==429?"TVmaze is busy. Wait a moment and search again.":"TVmaze returned HTTP "+response.Status.ToString(CultureInfo.InvariantCulture)+".");
    }throw new IOException("TVmaze is unavailable.");
   }finally{Monitor.Exit(networkGate);}
  }
  static void Cache(string key,string json,bool episodes){lock(cacheGate){CacheEntry e=new CacheEntry();e.Json=json;e.Used=DateTime.UtcNow;e.Expiry=e.Used.AddMinutes(episodes?60:15);cache[key]=e;while(cache.Count>24||CacheSize()>MaximumCacheCharacters){string oldest=null;DateTime time=DateTime.MaxValue;foreach(KeyValuePair<string,CacheEntry> p in cache)if(p.Value.Used<time){time=p.Value.Used;oldest=p.Key;}if(oldest==null)break;cache.Remove(oldest);}}}
  static int CacheSize(){int n=0;foreach(CacheEntry e in cache.Values)n+=e.Json.Length;return n;}
  internal static void ClearCacheForOwnedTests(){lock(cacheGate){cache.Clear();}NetworkRequests=0;}
  sealed class HttpResponse{internal int Status,RetryAfterSeconds;internal string Json;}
  sealed class RequestLifetime:IDisposable {IntPtr handle;readonly object gate=new object();readonly CancellationState cancel;Timer timer;internal RequestLifetime(IntPtr h,CancellationState c){handle=h;cancel=c;timer=new Timer(Poll,null,100,100);}void Poll(object unused){if(cancel!=null&&cancel.IsCancellationRequested)Close();}internal IntPtr Handle{get{lock(gate){return handle;}}}void Close(){IntPtr h;lock(gate){h=handle;handle=IntPtr.Zero;}if(h!=IntPtr.Zero)WinHttpCloseHandle(h);}public void Dispose(){Timer t=timer;timer=null;if(t!=null)t.Dispose();Close();}}
  static void Success(bool value){if(!value)throw new Win32Exception(Marshal.GetLastWin32Error());}
  static HttpResponse Download(string endpoint,CancellationState cancel){IntPtr session=IntPtr.Zero,connection=IntPtr.Zero;RequestLifetime request=null;try{
   session=WinHttpOpen("EnhancedZune-FindVideoInfo/0.1 (+https://www.tvmaze.com/api)",0,null,null,0);if(session==IntPtr.Zero)throw new Win32Exception();Success(WinHttpSetTimeouts(session,5000,5000,5000,7000));
   connection=WinHttpConnect(session,"api.tvmaze.com",443,0);if(connection==IntPtr.Zero)throw new Win32Exception();IntPtr h=WinHttpOpenRequest(connection,"GET",endpoint,null,null,IntPtr.Zero,0x00800000);if(h==IntPtr.Zero)throw new Win32Exception();request=new RequestLifetime(h,cancel);
   uint redirect=0;Success(WinHttpSetOption(h,88,ref redirect,4)); // No redirects outside the fixed HTTPS API origin.
   uint autoLogon=2;Success(WinHttpSetOption(h,77,ref autoLogon,4)); // Never send the Windows user's credentials.
   Check(cancel);Success(WinHttpSendRequest(h,"Accept: application/json\r\n",0xFFFFFFFF,IntPtr.Zero,0,0,UIntPtr.Zero));Success(WinHttpReceiveResponse(h,IntPtr.Zero));
   uint status=0,length=4,index=0;Success(WinHttpQueryHeaders(h,19|0x20000000,null,ref status,ref length,ref index));HttpResponse result=new HttpResponse();result.Status=(int)status;
   StringBuilder retry=new StringBuilder(64);uint bytes=128;index=0;if(WinHttpQueryHeadersText(h,0x0000FFFF,"Retry-After",retry,ref bytes,ref index)){int seconds;if(Int32.TryParse(retry.ToString(),out seconds)&&seconds>0)result.RetryAfterSeconds=Math.Min(8,seconds);}
   if(result.Status!=200)return result;
   using(MemoryStream data=new MemoryStream()){byte[] block=new byte[32768];for(;;){Check(cancel);uint got;Success(WinHttpReadData(h,block,(uint)block.Length,out got));if(got==0)break;if(data.Length+got>MaximumBytes)throw new IOException("TVmaze returned too much data.");data.Write(block,0,(int)got);}result.Json=new UTF8Encoding(false,true).GetString(data.ToArray());}return result;
  }finally{if(request!=null)request.Dispose();if(connection!=IntPtr.Zero)WinHttpCloseHandle(connection);if(session!=IntPtr.Zero)WinHttpCloseHandle(session);}}
  static Dictionary<string,object> Obj(object v){return v as Dictionary<string,object>;}
  static object GetValue(Dictionary<string,object> d,string key){object v;return d!=null&&d.TryGetValue(key,out v)?v:null;}
  static string Text(Dictionary<string,object> d,string key){return GetValue(d,key)as string;}
  static int? Number(Dictionary<string,object> d,string key){object v=GetValue(d,key);if(!(v is double))return null;double n=(double)v;return n>=0&&n<=Int32.MaxValue&&Math.Floor(n)==n?(int?)((int)n):null;}
  static string Date(string s){DateTime d;if(s!=null&&DateTime.TryParseExact(s,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out d))return s;return null;}
  static string Link(string s){Uri u;return Uri.TryCreate(s,UriKind.Absolute,out u)&&(u.Scheme=="https"||u.Scheme=="http")&&(u.Host=="www.tvmaze.com"||u.Host=="tvmaze.com")?u.AbsoluteUri:null;}
  static string Summary(string s){if(s==null)return null;s=Regex.Replace(s,"<[^>]*>"," ");s=s.Replace("&amp;","&").Replace("&lt;","<").Replace("&gt;",">").Replace("&quot;","\"").Replace("&#39;","'").Replace("&nbsp;"," ");return Regex.Replace(s,@"\s+"," ").Trim();}
  internal static ShowCandidate[] ParseSearch(string json){List<object> list=VideoInfoJson.Parse(json)as List<object>;if(list==null)throw new FormatException("TVmaze search data was invalid.");List<ShowCandidate> result=new List<ShowCandidate>();foreach(object item in list){Dictionary<string,object> d=Obj(GetValue(Obj(item),"show"));int? id=Number(d,"id");string name=Text(d,"name");if(!id.HasValue||id.Value<=0||String.IsNullOrEmpty(name))continue;ShowCandidate s=new ShowCandidate();s.Id=id.Value;s.Name=name;s.Url=Link(Text(d,"url"));s.Summary=Summary(Text(d,"summary"));s.Genres=VideoGenres.ReadProviderValues(GetValue(d,"genres"));s.PremiereDateIso=Date(Text(d,"premiered"));Dictionary<string,object> network=Obj(GetValue(d,"network"))??Obj(GetValue(d,"webChannel"));s.Network=Text(network,"name");s.Country=Text(Obj(GetValue(network,"country")),"name");Dictionary<string,object> image=Obj(GetValue(d,"image"));s.OriginalPosterUrl=SeriesPosterSource.OriginalUrl(Text(image,"original"));string poster=Text(image,"medium")??Text(image,"original");Uri posterUri;if(Uri.TryCreate(poster,UriKind.Absolute,out posterUri)&&posterUri.Scheme=="https"&&posterUri.Host=="static.tvmaze.com"&&posterUri.IsDefaultPort&&posterUri.UserInfo.Length==0&&posterUri.AbsolutePath.StartsWith("/uploads/images/",StringComparison.Ordinal)&&posterUri.Query.Length==0&&posterUri.Fragment.Length==0)s.PosterUrl=posterUri.AbsoluteUri;result.Add(s);}return result.ToArray();}
  internal static EpisodeCandidate[] ParseEpisodes(string json,int show){List<object> list=VideoInfoJson.Parse(json)as List<object>;if(list==null)throw new FormatException("TVmaze episode data was invalid.");List<EpisodeCandidate> result=new List<EpisodeCandidate>();foreach(object item in list){Dictionary<string,object> d=Obj(item);int? id=Number(d,"id"),season=Number(d,"season");if(!id.HasValue||id.Value<=0||!season.HasValue)continue;EpisodeCandidate e=new EpisodeCandidate();e.Id=id.Value;e.ShowId=show;e.Season=season.Value;e.Number=Number(d,"number");string type=Text(d,"type");e.IsSpecial=type!=null&&type!="regular";e.Title=Text(d,"name");e.AirDateIso=Date(Text(d,"airdate"));e.Url=Link(Text(d,"url"));string description=Summary(Text(d,"summary"));if(!String.IsNullOrEmpty(description)){if(description.Length>1000){int limit=1000;if(Char.IsHighSurrogate(description[limit-1]))limit--;description=description.Substring(0,limit).TrimEnd();}e.Description=description;}result.Add(e);}return result.ToArray();}
  [DllImport("winhttp.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern IntPtr WinHttpOpen(string agent,uint access,string proxy,string bypass,uint flags);
  [DllImport("winhttp.dll",SetLastError=true)]static extern bool WinHttpSetTimeouts(IntPtr session,int resolve,int connect,int send,int receive);
  [DllImport("winhttp.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern IntPtr WinHttpConnect(IntPtr session,string host,ushort port,uint reserved);
  [DllImport("winhttp.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern IntPtr WinHttpOpenRequest(IntPtr connect,string verb,string path,string version,string referer,IntPtr accept,uint flags);
  [DllImport("winhttp.dll",SetLastError=true)]static extern bool WinHttpSetOption(IntPtr h,uint option,ref uint value,uint bytes);
  [DllImport("winhttp.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool WinHttpSendRequest(IntPtr h,string headers,uint length,IntPtr optional,uint optionalBytes,uint total,UIntPtr context);
  [DllImport("winhttp.dll",SetLastError=true)]static extern bool WinHttpReceiveResponse(IntPtr h,IntPtr reserved);
  [DllImport("winhttp.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool WinHttpQueryHeaders(IntPtr h,uint level,string name,ref uint value,ref uint length,ref uint index);
  [DllImport("winhttp.dll",EntryPoint="WinHttpQueryHeaders",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool WinHttpQueryHeadersText(IntPtr h,uint level,string name,StringBuilder value,ref uint length,ref uint index);
  [DllImport("winhttp.dll",SetLastError=true)]static extern bool WinHttpReadData(IntPtr h,byte[] buffer,uint length,out uint read);
  [DllImport("winhttp.dll",SetLastError=true)]static extern bool WinHttpCloseHandle(IntPtr h);
 }
}
