using System;using System.Globalization;using System.IO;using System.Security.Cryptography;using System.Text;using System.Threading;
namespace EnhancedZune.VideoInfo {
 public static class PosterCache {
  const int MaximumBytes=2097152;const long MaximumCacheBytes=33554432;
  static readonly object gate=new object();static DateTime nextRequest=DateTime.MinValue;
  internal static string CacheDirectoryForOwnedTests;internal static int NetworkRequests;
  static void Check(CancellationState c){if(c!=null)c.ThrowIfCancellationRequested();}
  internal static Uri Allowed(string value){Uri uri;if(!Uri.TryCreate(value,UriKind.Absolute,out uri)||uri.Scheme!="https"||!uri.IsDefaultPort||uri.UserInfo.Length!=0||uri.Query.Length!=0||uri.Fragment.Length!=0)return null;
   if(uri.Host=="image.tmdb.org"&&uri.AbsolutePath.StartsWith("/t/p/",StringComparison.Ordinal))return uri;
   if(uri.Host=="static.tvmaze.com"&&uri.AbsolutePath.StartsWith("/uploads/images/",StringComparison.Ordinal))return uri;return null;}
  static string DirectoryPath(){return CacheDirectoryForOwnedTests??Path.Combine(Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"EnhancedZune"),"VideoInfo"),"Posters");}
  static string Key(string value){using(SHA256 hash=SHA256.Create()){byte[] bytes=hash.ComputeHash(Encoding.UTF8.GetBytes(value));StringBuilder result=new StringBuilder(64);foreach(byte b in bytes)result.Append(b.ToString("x2",CultureInfo.InvariantCulture));return result.ToString();}}
  internal static string CachedPath(string httpsUrl)
  {
   Uri url = Allowed(httpsUrl);
   if (url == null) return null;
   string stem = Path.Combine(DirectoryPath(), Key(url.AbsoluteUri));
   if (File.Exists(stem + ".jpg")) return stem + ".jpg";
   return File.Exists(stem + ".png") ? stem + ".png" : null;
  }
  // Artwork is optional: failures fall back to the native empty artwork; cancellation still stops the worker.
  public static string Get(string httpsUrl,CancellationState cancel){Check(cancel);Uri url=Allowed(httpsUrl);if(url==null)return null;
   while(!Monitor.TryEnter(gate,100))Check(cancel);try{Check(cancel);string directory=DirectoryPath(),stem=Path.Combine(directory,Key(url.AbsoluteUri));
    foreach(string ext in new string[]{".jpg",".png"}){string existing=stem+ext;if(File.Exists(existing)){FileInfo info=new FileInfo(existing);if(info.Length>0&&info.Length<=MaximumBytes){byte[] data=File.ReadAllBytes(existing);if(ImageExtension(data)==ext){File.SetLastAccessTimeUtc(existing,DateTime.UtcNow);return new Uri(existing).AbsoluteUri;}}File.Delete(existing);}}
    DateTime until=nextRequest;while(DateTime.UtcNow<until){Check(cancel);Thread.Sleep(Math.Min(50,Math.Max(1,(int)(until-DateTime.UtcNow).TotalMilliseconds)));}nextRequest=DateTime.UtcNow.AddMilliseconds(250);
    Interlocked.Increment(ref NetworkRequests);MovieWebTransport.Response response=MovieWebTransport.Get(url.Host,url.PathAndQuery,MaximumBytes,"image/jpeg, image/png",cancel);Check(cancel);if(response.Status!=200||response.Bytes==null||response.ContentType==null)return null;
    string extension=ImageExtension(response.Bytes);if(extension==null)return null;bool mime=response.ContentType.StartsWith("image/jpeg",StringComparison.OrdinalIgnoreCase)||response.ContentType.StartsWith("image/png",StringComparison.OrdinalIgnoreCase);if(!mime)return null;
    Directory.CreateDirectory(directory);Prune(directory,response.Bytes.Length);string destination=stem+extension,temporary=destination+"."+Guid.NewGuid().ToString("N")+".tmp";
    try{Check(cancel);File.WriteAllBytes(temporary,response.Bytes);Check(cancel);if(File.Exists(destination))File.Delete(temporary);else File.Move(temporary,destination);}finally{if(File.Exists(temporary))File.Delete(temporary);}return new Uri(destination).AbsoluteUri;
   }catch(OperationCanceledException){throw;}catch(Exception){Check(cancel);return null;}finally{Monitor.Exit(gate);}
  }
  static void Prune(string directory,int incoming){DirectoryInfo folder=new DirectoryInfo(directory);FileInfo[] files=folder.GetFiles();Array.Sort<FileInfo>(files,delegate(FileInfo a,FileInfo b){return a.LastAccessTimeUtc.CompareTo(b.LastAccessTimeUtc);});long size=0;int count=0;foreach(FileInfo file in files)if(file.Extension==".jpg"||file.Extension==".png"){size+=file.Length;count++;}foreach(FileInfo file in files){if(size+incoming<=MaximumCacheBytes&&count<256)break;if(file.Extension!=".jpg"&&file.Extension!=".png")continue;long length=file.Length;file.Delete();size-=length;count--;}}
  static int Big32(byte[] b,int at){if(b[at]>=128)return -1;return (b[at]<<24)|(b[at+1]<<16)|(b[at+2]<<8)|b[at+3];}
  static bool Dimensions(int width,int height){return width>0&&height>0&&width<=4096&&height<=8192&&(long)width*height<=16777216;}
  internal static string ImageExtension(byte[] data){if(data==null||data.Length<32||data.Length>MaximumBytes)return null;
   if(data[0]==137&&data[1]==80&&data[2]==78&&data[3]==71&&data[4]==13&&data[5]==10&&data[6]==26&&data[7]==10){int n=data.Length;
    if(Big32(data,8)!=13||data[12]!=73||data[13]!=72||data[14]!=68||data[15]!=82||!Dimensions(Big32(data,16),Big32(data,20)))return null;
    if(Big32(data,n-12)!=0||data[n-8]!=73||data[n-7]!=69||data[n-6]!=78||data[n-5]!=68)return null;return ".png";
   }
   if(data[0]!=255||data[1]!=216||data[data.Length-2]!=255||data[data.Length-1]!=217)return null;int at=2;
   while(at+3<data.Length){if(data[at++]!=255)return null;while(at<data.Length&&data[at]==255)at++;if(at>=data.Length)return null;int marker=data[at++];if(marker==218||marker==217)return null;if(marker==216||marker==1||(marker>=208&&marker<=215))continue;
    if(at+1>=data.Length)return null;int length=(data[at]<<8)|data[at+1];if(length<2||at+length>data.Length)return null;
    if(marker>=192&&marker<=207&&marker!=196&&marker!=200&&marker!=204){if(length<8)return null;int height=(data[at+3]<<8)|data[at+4],width=(data[at+5]<<8)|data[at+6];return Dimensions(width,height)?".jpg":null;}at+=length;
   }return null;
  }
 }
}
