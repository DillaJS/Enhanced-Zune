using System.Globalization;using System.Net;using System.Runtime.InteropServices;using System.Security.Cryptography;using System.Text;using System.Text.Json;using System.Text.RegularExpressions;using System.Xml;
namespace EnhancedZune.AlbumInfo.Worker;
internal sealed record ImageRecord(string Kind,string Source,int Status,DateTime ExpiresUtc,DateTime LeaseUntilUtc,string? SHA256,string? Extension,int Width,int Height,int Bytes,string? Error,DateTime LastAccessUtc=default);
internal sealed class ImageCache : IDisposable
{
 const string Kind="EnhancedZuneSourceImage/2";const int MaximumRecords=512;const long MaximumStorage=256L*1024*1024;
 const int MaximumPinScopes=32;const int MaximumPinPayload=128*1024;const int MaximumPinRecord=256*1024;
 sealed record PinRecord(string Kind,string[] Sources,Dictionary<string,string[]> Contents);
 const string PinKind="EnhancedZuneImagePins/1";
 FileStream? pinLease;string? pinPath;PinRecord? ownPins;
 static readonly Regex Hex=new(@"\A[0-9A-F]{64}\z",RegexOptions.CultureInvariant|RegexOptions.NonBacktracking);
 readonly CachedReadClient client;readonly string root,index,pins;
 public ImageCache(CachedReadClient client,string cache){this.client=client;root=Path.GetFullPath(Path.Combine(cache,"images"));index=Path.Combine(root,"index");pins=Path.Combine(root,"pins");SafeDirectory(root);SafeDirectory(index);SafeDirectory(pins);}
 public static Uri ValidateUri(string source){if(!Uri.TryCreate(source,UriKind.Absolute,out var uri)||!RedirectAllowed(uri))throw new ArgumentException("Only supported album cover URLs are accepted.");return uri;}
 internal static bool RedirectAllowed(Uri uri)=>uri.Scheme=="https"&&uri.IsDefaultPort&&uri.UserInfo.Length==0&&uri.Fragment.Length==0&&uri.Query.Length==0&&
  (uri.Host=="images.genius.com"&&Regex.IsMatch(uri.AbsolutePath,@"\A/[A-Za-z0-9._-]+\.(?:jpg|png|webp)\z",RegexOptions.CultureInvariant|RegexOptions.IgnoreCase|RegexOptions.NonBacktracking)||
   uri.Host=="cdn-images.dzcdn.net"&&Regex.IsMatch(uri.AbsolutePath,@"\A/images/cover/[A-Fa-f0-9]+/[0-9]+x[0-9]+-[A-Za-z0-9-]+\.jpg\z",RegexOptions.CultureInvariant|RegexOptions.IgnoreCase|RegexOptions.NonBacktracking)||
   (uri.Host is "yt3.googleusercontent.com" or "lh3.googleusercontent.com")&&Regex.IsMatch(uri.AbsolutePath,@"\A/[A-Za-z0-9_=-]+\z",RegexOptions.CultureInvariant|RegexOptions.NonBacktracking));
 static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
 static void SafeDirectory(string path){Directory.CreateDirectory(path);if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new IOException("Cover cache must be an ordinary owned directory.");}
 static bool Ordinary(string path)=>File.Exists(path)&&(File.GetAttributes(path)&FileAttributes.ReparsePoint)==0;
 string RecordPath(string source)=>Path.Combine(index,Hash(Encoding.UTF8.GetBytes(source))+".json");
 string ImagePath(string hash,string extension){if(!Hex.IsMatch(hash)||extension is not ("jpg" or "png"))throw new InvalidDataException("Invalid cached cover identity.");return Path.Combine(root,hash+"."+extension);}
 ImageRecord? Load(string path){try{if(!Ordinary(path)||new FileInfo(path).Length>16384)return null;var value=JsonSerializer.Deserialize<ImageRecord>(File.ReadAllText(path));if(value?.Kind!=Kind||RecordPath(value.Source)!=path)return null;ValidateUri(value.Source);return value;}catch(Exception e)when(e is IOException or JsonException or ArgumentException){return null;}}
 void Save(string path,ImageRecord record){string temp=Path.Combine(index,".record-"+Guid.NewGuid().ToString("N")+".tmp");try{File.WriteAllText(temp,JsonSerializer.Serialize(record));if(File.Exists(path)&&!Ordinary(path))throw new IOException("Cover cache record is not an ordinary file.");File.Move(temp,path,true);}finally{if(File.Exists(temp))File.Delete(temp);}}
 async Task<FileStream> Lock(CancellationToken cancel){string path=Path.Combine(root,"image-cache.lock");if(File.Exists(path)&&!Ordinary(path))throw new IOException("Cover cache lock is not an ordinary file.");while(true){cancel.ThrowIfCancellationRequested();try{return new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);}catch(IOException){await Task.Delay(25,cancel);}}}
 static bool ContentName(string value)=>Regex.IsMatch(value,@"\A[0-9A-F]{64}\.(jpg|png)\z",RegexOptions.CultureInvariant);
 string? Content(ImageRecord value)=>value.Status==200&&value.SHA256!=null&&value.Extension!=null?Path.GetFileName(ImagePath(value.SHA256,value.Extension)):null;
 List<(string Path,ImageRecord Value)> Rows(){var result=new List<(string,ImageRecord)>();foreach(string path in Directory.EnumerateFiles(index,"*.json")){if(!Hex.IsMatch(Path.GetFileNameWithoutExtension(path)))continue;var value=Load(path);if(value!=null)result.Add((path,value));else if(Ordinary(path))File.Delete(path);}return result;}
 (HashSet<string> Sources,HashSet<string> Contents) ActivePins(){
  var sources=new HashSet<string>(StringComparer.Ordinal);var contents=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
  foreach(string path in Directory.EnumerateFiles(pins,"*.json")){
   string name=Path.GetFileNameWithoutExtension(path);if(!Regex.IsMatch(name,@"\A[0-9A-F]{32}\z",RegexOptions.CultureInvariant)||!Ordinary(path))continue;string lease=Path.Combine(pins,name+".lease");bool active=false;
   if(Ordinary(lease)){try{using var probe=new FileStream(lease,FileMode.Open,FileAccess.ReadWrite,FileShare.None);}catch(IOException){active=true;}}
   if(!active){File.Delete(path);if(Ordinary(lease))File.Delete(lease);continue;}
   if(new FileInfo(path).Length>MaximumPinRecord)throw new IOException("Active cover pin record exceeds its supported size.");
   PinRecord? record=JsonSerializer.Deserialize<PinRecord>(File.ReadAllText(path));if(record?.Kind!=PinKind||record.Sources==null||record.Contents==null||record.Sources.Length>MaximumRecords||record.Contents.Values.Any(v=>v==null))throw new IOException("Active cover pin record is invalid.");
   foreach(string source in record.Sources){ValidateUri(source);sources.Add(source);}
   foreach(string file in record.Contents.Values.SelectMany(v=>v)){if(!ContentName(file))throw new IOException("Active cover pin identity is invalid.");contents.Add(file);}
  }
  return (sources,contents);
 }
 void WritePins(PinRecord value){byte[] body=JsonSerializer.SerializeToUtf8Bytes(value);if(body.Length>MaximumPinRecord||value.Contents.Values.SelectMany(v=>v).Distinct(StringComparer.OrdinalIgnoreCase).Count()>MaximumRecords)throw new IOException("The current cover view has too many retained image versions.");string temp=Path.Combine(pins,".pins-"+Guid.NewGuid().ToString("N")+".tmp");try{File.WriteAllBytes(temp,body);File.Move(temp,pinPath!,true);ownPins=value;}finally{if(File.Exists(temp))File.Delete(temp);}}
 public async Task<byte[]> SetPins(string text,CancellationToken cancel=default){
  if(Encoding.UTF8.GetByteCount(text)>MaximumPinPayload)throw new ArgumentException("Image pin set exceeds the supported size.");string[] sources=text.Length==0?Array.Empty<string>():text.Split('\n');if(sources.Length>MaximumRecords||sources.Any(s=>s.Length==0||s.Length>2048)||sources.Distinct(StringComparer.Ordinal).Count()!=sources.Length)throw new ArgumentException("Image pin set must contain at most 512 distinct supported URLs.");foreach(string source in sources)ValidateUri(source);
  using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancel);deadline.CancelAfter(TimeSpan.FromSeconds(30));using var held=await Lock(deadline.Token);ActivePins();
  if(pinLease==null){if(Directory.EnumerateFiles(pins,"*.json").Count()>=MaximumPinScopes)throw new IOException("Too many active cover views use this cache.");string key=Guid.NewGuid().ToString("N").ToUpperInvariant();pinPath=Path.Combine(pins,key+".json");pinLease=new FileStream(Path.Combine(pins,key+".lease"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.Read);}
  var retained=new Dictionary<string,string[]>(StringComparer.Ordinal);foreach(string source in sources){string key=Hash(Encoding.UTF8.GetBytes(source));var files=new HashSet<string>(StringComparer.OrdinalIgnoreCase);if(ownPins!=null&&ownPins.Sources.Contains(source,StringComparer.Ordinal)&&ownPins.Contents.TryGetValue(key,out var previous))files.UnionWith(previous);var row=Load(RecordPath(source));if(row!=null&&Content(row) is string file)files.Add(file);retained[key]=files.ToArray();}
  WritePins(new(PinKind,sources,retained));return Encoding.UTF8.GetBytes("<pins count=\""+sources.Length.ToString(CultureInfo.InvariantCulture)+"\" />");
 }
 void Remember(string source,string file){if(ownPins==null||!ownPins.Sources.Contains(source,StringComparer.Ordinal))return;var copy=ownPins.Contents.ToDictionary(x=>x.Key,x=>x.Value,StringComparer.Ordinal);string key=Hash(Encoding.UTF8.GetBytes(source));copy.TryGetValue(key,out var before);copy[key]=(before??Array.Empty<string>()).Append(file).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();WritePins(ownPins with{Contents=copy});}
 bool DeleteBody(string file){string path=Path.Combine(root,file);if(!ContentName(file)||!Ordinary(path)||new FileInfo(path).Length>ImageValidation.MaximumBytes)return false;byte[] bytes=File.ReadAllBytes(path);if(Hash(bytes)!=Path.GetFileNameWithoutExtension(file))throw new IOException("Cached cover identity is invalid.");File.Delete(path);return true;}
 void EnsureRoom(string requestedRecord,string? incomingFile,int incomingBytes){
  DateTime now=DateTime.UtcNow;var protectedPins=ActivePins();var rows=Rows();
  foreach(var row in rows.Where(r=>r.Value.ExpiresUtc<now&&!protectedPins.Sources.Contains(r.Value.Source)).ToArray()){File.Delete(row.Path);rows.Remove(row);}
  var protectedContents=protectedPins.Contents;foreach(var row in rows.Where(r=>protectedPins.Sources.Contains(r.Value.Source)))if(Content(row.Value) is string file)protectedContents.Add(file);
  int temporaryRecords=0;long temporaryBytes=0;foreach(string directory in new[]{root,index})foreach(string path in Directory.EnumerateFiles(directory,"*.tmp")){if(!Regex.IsMatch(Path.GetFileName(path),@"\A\.(image|record)-[0-9a-f]{32}\.tmp\z",RegexOptions.CultureInvariant)||!Ordinary(path))continue;if(File.GetLastWriteTimeUtc(path)<now-TimeSpan.FromHours(1))File.Delete(path);else{temporaryRecords++;temporaryBytes+=new FileInfo(path).Length;}}
  foreach(string path in Directory.EnumerateFiles(pins,"*.tmp"))if(Regex.IsMatch(Path.GetFileName(path),@"\A\.pins-[0-9a-f]{32}\.tmp\z",RegexOptions.CultureInvariant)&&Ordinary(path)&&File.GetLastWriteTimeUtc(path)<now-TimeSpan.FromHours(1))File.Delete(path);
  var referenced=new HashSet<string>(rows.Select(r=>Content(r.Value)).Where(f=>f!=null)!,StringComparer.OrdinalIgnoreCase);
  foreach(string path in Directory.EnumerateFiles(root)){string file=Path.GetFileName(path);if(ContentName(file)&&!referenced.Contains(file)&&!protectedContents.Contains(file)&&Ordinary(path))DeleteBody(file);}
  long Bytes()=>temporaryBytes+Directory.EnumerateFiles(root).Where(path=>ContentName(Path.GetFileName(path))&&Ordinary(path)).Sum(path=>new FileInfo(path).Length);
  bool Fits()=>rows.Count+temporaryRecords+(File.Exists(requestedRecord)?0:1)<=MaximumRecords&&Bytes()+(incomingFile!=null&&!File.Exists(incomingFile)?incomingBytes:0)<=MaximumStorage;
  while(!Fits()){
   var candidates=rows.Where(r=>!protectedPins.Sources.Contains(r.Value.Source)).OrderBy(r=>r.Value.LastAccessUtc==default?File.GetLastWriteTimeUtc(r.Path):r.Value.LastAccessUtc).ThenBy(r=>r.Path,StringComparer.Ordinal).ToArray();if(candidates.Length==0)throw new IOException("The current cover views use the available cache capacity.");var victim=candidates[0];File.Delete(victim.Path);rows.Remove(victim);string? file=Content(victim.Value);if(file!=null&&!protectedContents.Contains(file)&&!rows.Any(r=>String.Equals(Content(r.Value),file,StringComparison.OrdinalIgnoreCase)))DeleteBody(file);
  }
 }
 public void Dispose(){pinLease?.Dispose();pinLease=null;}
 async Task<byte[]> Download(Uri initial,CancellationToken cancel)
 {
  Uri current=initial;
  for(int redirect=0;redirect<=5;redirect++)
  {
   await client.Pace(cancel);using var request=new HttpRequestMessage(HttpMethod.Get,current);request.Headers.TryAddWithoutValidation("User-Agent",client.UserAgent);request.Headers.TryAddWithoutValidation("Accept","image/jpeg,image/png");
   DateTime started=DateTime.UtcNow;using var response=await client.Http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,cancel);client.Record(new(current.AbsoluteUri,started,0,(int)response.StatusCode,false,null));
   if((int)response.StatusCode is 301 or 302 or 303 or 307 or 308){if(redirect==5||response.Headers.Location==null)throw new InvalidDataException("Cover redirect limit or destination is invalid.");Uri next=new(current,response.Headers.Location);if(!RedirectAllowed(next))throw new InvalidDataException("Unsupported cover redirect.");current=next;continue;}
   if(response.StatusCode==HttpStatusCode.NotFound)throw new ImageRequestException(404,"No cover image is available.");
   if(response.StatusCode!=HttpStatusCode.OK)throw new ImageRequestException((int)response.StatusCode,"Cover service is temporarily unavailable.");
   if(response.Content.Headers.ContentLength>ImageValidation.MaximumBytes)throw new InvalidDataException("Cover file exceeds the supported size.");
   using var input=await response.Content.ReadAsStreamAsync(cancel);using var output=new MemoryStream();byte[] block=new byte[8192];int read;
   while((read=await input.ReadAsync(block,cancel))>0){if(output.Length+read>ImageValidation.MaximumBytes)throw new InvalidDataException("Cover file exceeds the supported size.");output.Write(block,0,read);}return output.ToArray();
  }
  throw new InvalidDataException("Cover redirect limit exceeded.");
 }
 public async Task<byte[]> Fetch(string source,CancellationToken cancel=default)
 {
  Uri uri=ValidateUri(source);using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancel);deadline.CancelAfter(TimeSpan.FromSeconds(30));cancel=deadline.Token;
  using var held=await Lock(cancel);string recordPath=RecordPath(source);ImageRecord? record=Load(recordPath);DateTime now=DateTime.UtcNow;
  if(record!=null&&record.ExpiresUtc>now)
  {
   if(record.Status!=200)throw new IOException(record.Error??"No cover image is available.");
   if(record.SHA256!=null&&record.Extension!=null)
   {
    string path=ImagePath(record.SHA256,record.Extension);if(Ordinary(path)&&new FileInfo(path).Length<=ImageValidation.MaximumBytes)
    {byte[] existing=File.ReadAllBytes(path);if(Hash(existing)==record.SHA256){ImageDimensions dimensions=ImageValidation.Validate(existing);Save(recordPath,record with{LastAccessUtc=now});File.SetLastWriteTimeUtc(path,now);client.Record(new(source,now,0,200,true,null));Remember(source,Path.GetFileName(path));return Xml(path,source,record.SHA256,dimensions,existing.Length);}}
   }
  }
  EnsureRoom(recordPath,null,0);
  try
  {
   byte[] bytes=ImageRuntime.Normalize(await Download(uri,cancel));ImageDimensions dimensions=ImageValidation.Validate(bytes);string hash=Hash(bytes),path=ImagePath(hash,dimensions.Extension);
   EnsureRoom(recordPath,path,bytes.Length);
   if(File.Exists(path)){if(!Ordinary(path)||new FileInfo(path).Length!=bytes.Length||Hash(File.ReadAllBytes(path))!=hash)throw new IOException("Cached cover identity is invalid.");}
   else{string temp=Path.Combine(root,".image-"+Guid.NewGuid().ToString("N")+".tmp");try{File.WriteAllBytes(temp,bytes);File.Move(temp,path);}finally{if(File.Exists(temp))File.Delete(temp);}}
   Save(recordPath,new(Kind,source,200,now+TimeSpan.FromDays(7),now,hash,dimensions.Extension,dimensions.Width,dimensions.Height,bytes.Length,null,now));
   Remember(source,Path.GetFileName(path));return Xml(path,source,hash,dimensions,bytes.Length);
  }
  catch(Exception error)when(error is IOException or InvalidDataException or HttpRequestException or OperationCanceledException or OverflowException or ExternalException)
  {
   int status=error is ImageRequestException request?request.Status:0;string message=error is OperationCanceledException?"Cover request timed out.":error.Message;
   TimeSpan ttl=status==404?TimeSpan.FromHours(1):TimeSpan.FromMinutes(2);Save(recordPath,new(Kind,source,status,DateTime.UtcNow+ttl,DateTime.UtcNow+ttl,null,null,0,0,0,message,DateTime.UtcNow));throw new IOException(message,error);
  }
 }
 static byte[] Xml(string path,string source,string sha,ImageDimensions dimensions,int bytes){using var stream=new MemoryStream();using(var writer=XmlWriter.Create(stream,new XmlWriterSettings{Encoding=new UTF8Encoding(false),OmitXmlDeclaration=true})){writer.WriteStartElement("image");foreach(var attribute in new[]{("path",path),("source",source),("sha256",sha),("width",dimensions.Width.ToString(CultureInfo.InvariantCulture)),("height",dimensions.Height.ToString(CultureInfo.InvariantCulture)),("bytes",bytes.ToString(CultureInfo.InvariantCulture))})writer.WriteAttributeString(attribute.Item1,attribute.Item2);writer.WriteEndElement();}return stream.ToArray();}
 sealed class ImageRequestException(int status,string message):IOException(message){public int Status{get;}=status;}
}



