using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace EnhancedZune.AlbumInfo.Worker;
internal sealed record ReadResult(byte[] Body,int Status,bool FromCache,bool Stale,string? Error=null);
internal sealed record CacheRecord(string Url,int Status,DateTime SavedUtc,DateTime ExpiresUtc,string? ETag,string? LastModified,string BodySHA256,string? RequestKey=null,
 [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] int TrackCreditSchema=0);
internal sealed record RequestReceipt(string Url,DateTime UTC,int Attempt,int? Status,bool FromCache,string? Error);
internal sealed class CachedReadClient : IDisposable
{
 const int AlbumDetailProjection=1;
 readonly HttpClient http;readonly string cache;readonly string userAgent;
 readonly bool nativeGenius;WindowsMetadataTransport? windows;
 ImageCache? images;
 internal HttpClient Http=>http;internal string UserAgent=>userAgent;internal Task Pace(CancellationToken cancel)=>Rate(cancel);
 internal ImageCache Images=>images??=new ImageCache(this,cache);
 public readonly List<RequestReceipt> Receipts=new();
 public CachedReadClient(string cacheDirectory,HttpMessageHandler? handler=null)
 {
  cache=Path.GetFullPath(cacheDirectory);Directory.CreateDirectory(cache);
  nativeGenius=handler==null;
  userAgent="EnhancedZuneAlbumInfo/1.0 (https://github.com/DillaJS/Enhanced-Zune)";
  http=new HttpClient(handler??new HttpClientHandler{AllowAutoRedirect=false,AutomaticDecompression=DecompressionMethods.GZip|DecompressionMethods.Deflate,UseDefaultCredentials=false,UseCookies=false}){Timeout=TimeSpan.FromSeconds(20)};
 }
 static string Hash(byte[] value)=>Convert.ToHexString(SHA256.HashData(value));
 internal static bool Service(Uri uri)=>uri.Scheme=="https"&&uri.IsDefaultPort&&uri.UserInfo.Length==0&&uri.Fragment.Length==0&&
  (uri.Host=="genius.com"||uri.Host=="api.deezer.com"||uri.Host=="itunes.apple.com"&&
   uri.AbsolutePath is "/search" or "/lookup");
 internal static bool PostService(Uri uri)=>uri.Scheme=="https"&&uri.IsDefaultPort&&uri.UserInfo.Length==0&&uri.Fragment.Length==0&&uri.Host=="music.youtube.com"&&uri.AbsolutePath is "/youtubei/v1/search" or "/youtubei/v1/browse";
 static bool Redirect(Uri uri)=>Service(uri);
 internal void Record(RequestReceipt receipt){lock(Receipts)Receipts.Add(receipt);}
 static string RequestIdentity(Uri uri,byte[]? request){if(request==null)return uri.AbsoluteUri;var node=JsonNode.Parse(request,documentOptions:new JsonDocumentOptions{MaxDepth=32}) as JsonObject??throw new ArgumentException("Invalid catalog metadata request.");if(node["context"]?["client"] is JsonObject client)client.Remove("clientVersion");return "POST\n"+uri.AbsoluteUri+"\n"+node.ToJsonString();}
 async Task Rate(CancellationToken cancel,bool apple=false)
 {
  // Shared cache lock coordinates separate short-lived worker processes too.
  // Apple's documented limit is approximately 20 requests per minute.
  int interval=apple?3100:1100;
  string path=Path.Combine(cache,apple?"request-rate-itunes.lock":"request-rate.lock");FileStream? file=null;
  while(file==null){cancel.ThrowIfCancellationRequested();try{file=new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);}catch(IOException){await Task.Delay(25,cancel);}}
  using(file){byte[] bytes=new byte[8];if(file.Read(bytes)==8){long ticks=BitConverter.ToInt64(bytes);if(ticks>0&&ticks<=DateTime.MaxValue.Ticks){double remaining=interval-(DateTime.UtcNow-new DateTime(ticks,DateTimeKind.Utc)).TotalMilliseconds;if(remaining>0)await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(remaining,interval)),cancel);}}file.Position=0;file.Write(BitConverter.GetBytes(DateTime.UtcNow.Ticks));file.SetLength(8);file.Flush(true);}
 }
 async Task<byte[]> Body(HttpContent content,CancellationToken cancel,int maximum){using var stream=await content.ReadAsStreamAsync(cancel);using var output=new MemoryStream();byte[] buffer=new byte[8192];int n;while((n=await stream.ReadAsync(buffer,cancel))>0){if(output.Length+n>maximum)throw new InvalidDataException("Metadata response exceeds the supported size.");output.Write(buffer,0,n);}return output.ToArray();}
 public Task<ReadResult> Read(Uri uri,TimeSpan ttl,bool offline=false,CancellationToken cancel=default,bool selectedDetails=false)=>ReadCore(uri,null,ttl,SourceMetadataFilter.Apply,offline,cancel,selectedDetails);
 internal Task<ReadResult> ReadPost(Uri uri,byte[] request,TimeSpan ttl,Func<byte[],byte[]> metadataFilter,CancellationToken cancel=default,bool selectedDetails=false){if(request.Length==0||request.Length>65536)throw new ArgumentException("Catalog metadata request exceeds the supported size.");return ReadCore(uri,request,ttl,(_,body)=>metadataFilter(body),false,cancel,selectedDetails);}

 static bool IsGeniusTrackPage(Uri uri)=>uri.Host=="genius.com"&&
   uri.AbsolutePath.StartsWith("/api/albums/",StringComparison.Ordinal)&&
   uri.AbsolutePath.EndsWith("/tracks",StringComparison.Ordinal);

 static bool CarriesAlbumDetails(Uri uri,byte[]? request,bool selectedDetails)
 {
  if(request==null)
   return IsGeniusTrackPage(uri)||uri.Host=="api.deezer.com"&&uri.AbsolutePath.StartsWith("/album/",StringComparison.Ordinal);
  if(uri.Host!="music.youtube.com"||uri.AbsolutePath!="/youtubei/v1/browse")return false;
  if(selectedDetails)return true; // Includes the existing pagination for album tracks.
  using var body=JsonDocument.Parse(request);
  return body.RootElement.TryGetProperty("browseId",out var id)&&id.ValueKind==JsonValueKind.String&&
   id.GetString()!.StartsWith("MPRE",StringComparison.Ordinal);
 }

 async Task<ReadResult> ReadCore(Uri uri,byte[]? requestBody,TimeSpan ttl,Func<Uri,byte[],byte[]> metadataFilter,bool offline,CancellationToken cancel,bool selectedDetails)
 {
  if(requestBody==null?!Service(uri):!PostService(uri))throw new ArgumentException("Only supported public HTTPS metadata endpoints are accepted.",nameof(uri));
  string key=Hash(Encoding.UTF8.GetBytes(RequestIdentity(uri,requestBody))),bodyFile=Path.Combine(cache,key+".body"),recordFile=Path.Combine(cache,key+".json");CacheRecord? stored=null;byte[]? old=null;
  try{stored=JsonSerializer.Deserialize<CacheRecord>(File.ReadAllText(recordFile));old=File.ReadAllBytes(bodyFile);if(stored?.Url!=uri.AbsoluteUri||stored.RequestKey!=key||stored.BodySHA256!=Hash(old)){stored=null;old=null;}}catch(IOException){}catch(JsonException){}
  // A 304 would renew an old body after the filter discarded credit or genre facts.
  // Only a selected details lookup forces a new body. Normal art/cache reads do not.
  int creditSchema=CarriesAlbumDetails(uri,requestBody,selectedDetails)?AlbumDetailProjection:0;
  DateTime now=DateTime.UtcNow;
  bool refreshCredits=!offline&&(selectedDetails||IsGeniusTrackPage(uri))&&old!=null&&stored is {Status:200}&&stored.TrackCreditSchema<creditSchema;
  if(stored!=null&&old!=null&&(offline||(!refreshCredits&&stored.ExpiresUtc>now)))
  {
   Record(new(uri.AbsoluteUri,now,0,stored.Status,true,null));
   return new(old,stored.Status,true,stored.ExpiresUtc<=now);
  }
  if(offline)return new(Array.Empty<byte>(),0,false,false,"No cached metadata is available.");

  ReadResult KeepOldCredits(string reason)
  {
   var previous=stored!;
   Record(new(uri.AbsoluteUri,DateTime.UtcNow,0,previous.Status,true,reason));
   return new(old!,previous.Status,true,true,reason);
  }

  string? error=null;
  for(int attempt=0;attempt<3;attempt++)
  {
   try
   {
    Uri current=uri;HttpResponseMessage? response=null;
    for(int redirect=0;redirect<=5;redirect++)
    {
     await Rate(cancel,current.Host=="itunes.apple.com");using var request=new HttpRequestMessage(requestBody==null?HttpMethod.Get:HttpMethod.Post,current);request.Headers.TryAddWithoutValidation("User-Agent",userAgent);request.Headers.TryAddWithoutValidation("Accept","application/json");if(requestBody!=null){request.Headers.TryAddWithoutValidation("Origin","https://music.youtube.com");request.Content=new ByteArrayContent(requestBody);request.Content.Headers.ContentType=new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");}
     if(!refreshCredits&&current==uri&&stored!=null){if(stored.ETag!=null)request.Headers.TryAddWithoutValidation("If-None-Match",stored.ETag);if(stored.LastModified!=null)request.Headers.TryAddWithoutValidation("If-Modified-Since",stored.LastModified);}
     DateTime started=DateTime.UtcNow;response=nativeGenius&&current.Host=="genius.com"?await (windows??=new WindowsMetadataTransport(userAgent)).SendAsync(request,cancel):await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,cancel);Record(new(current.AbsoluteUri,started,attempt,(int)response.StatusCode,false,null));
     if((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))break;
     Uri target=response.Headers.Location==null?throw new InvalidDataException("Metadata redirect has no destination."):new Uri(current,response.Headers.Location);response.Dispose();response=null;if(target.Host!=uri.Host||(requestBody==null?!Redirect(target):!PostService(target)))throw new InvalidDataException("Unsupported metadata redirect.");current=target;
    }
    using(response??throw new InvalidDataException("Metadata redirect limit exceeded."))
    {
     if(refreshCredits&&response.StatusCode!=HttpStatusCode.OK)
      return KeepOldCredits("The source did not return updated track credits.");
     if(response.StatusCode==HttpStatusCode.NotModified&&old!=null&&stored!=null){CacheRecord renewed=stored with{SavedUtc=DateTime.UtcNow,ExpiresUtc=DateTime.UtcNow+ttl};File.WriteAllText(recordFile,JsonSerializer.Serialize(renewed));return new(old,stored.Status,true,false);}
     if((int)response.StatusCode is 429 or 503){TimeSpan wait=response.Headers.RetryAfter?.Delta??(response.Headers.RetryAfter?.Date-DateTimeOffset.UtcNow)??TimeSpan.FromSeconds(attempt+1);if(wait<TimeSpan.Zero)wait=TimeSpan.Zero;if(wait>TimeSpan.FromSeconds(10))return old!=null?new(old,stored!.Status,true,true,"Service requested a later retry."):new(Array.Empty<byte>(),(int)response.StatusCode,false,false,"Service requested a later retry.");await Task.Delay(wait,cancel);error="Metadata service is busy.";continue;}
     if(response.StatusCode!=HttpStatusCode.OK&&response.StatusCode!=HttpStatusCode.NotFound)return new(Array.Empty<byte>(),(int)response.StatusCode,false,false,"Metadata request was not accepted.");
     byte[] body=response.StatusCode==HttpStatusCode.NotFound?Array.Empty<byte>():metadataFilter(uri,await Body(response.Content,cancel,requestBody==null?2*1024*1024:8*1024*1024));if(body.Length>2*1024*1024)throw new InvalidDataException("Filtered metadata exceeds the supported size.");TimeSpan lifetime=response.StatusCode==HttpStatusCode.NotFound?TimeSpan.FromHours(1):ttl;
     var record=new CacheRecord(uri.AbsoluteUri,(int)response.StatusCode,DateTime.UtcNow,DateTime.UtcNow+lifetime,response.Headers.ETag?.ToString(),response.Content.Headers.LastModified?.ToString("R"),Hash(body),key,response.StatusCode==HttpStatusCode.OK?creditSchema:0);string temp=bodyFile+"."+Guid.NewGuid().ToString("N")+".tmp";File.WriteAllBytes(temp,body);File.Move(temp,bodyFile,true);File.WriteAllText(recordFile,JsonSerializer.Serialize(record));return new(body,(int)response.StatusCode,false,false);
    }
   }
   catch(OperationCanceledException)when(!cancel.IsCancellationRequested){error="Metadata request timed out.";if(refreshCredits)return KeepOldCredits(error);}
   catch(HttpRequestException e){error=e.Message;if(refreshCredits)return KeepOldCredits(error);}
   catch(InvalidDataException e){error=e.Message;if(refreshCredits)return KeepOldCredits(error);break;}
   catch(JsonException e)when(refreshCredits){return KeepOldCredits(e.Message);}
  }
  Record(new(uri.AbsoluteUri,DateTime.UtcNow,3,null,old!=null,error));return old!=null?new(old,stored!.Status,true,true,error):new(Array.Empty<byte>(),0,false,false,error??"Metadata service unavailable.");
 }
 public void Dispose(){images?.Dispose();windows?.Dispose();http.Dispose();}
}
