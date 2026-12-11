using System;using System.IO;using System.IO.Compression;using System.Text;using System.Linq;using System.Security.Cryptography;using System.Text.RegularExpressions;using System.Web.Script.Serialization;using EnhancedZune.NextSetup;
namespace EnhancedZune.CombinedSetup {
 static class BundleVerification {
  static string Hash(Stream stream){using(SHA256 h=SHA256.Create())return BitConverter.ToString(h.ComputeHash(stream)).Replace("-","");}
  static void Check(bool ok,string text){if(!ok)throw new InvalidDataException(text);}
  internal static void Run(){int files=0;long bytes=0;bool video=false;RadioDefaults.Load();
   ReleaseManifest manifest;using(PayloadBundle bundle=new PayloadBundle(Program.Resource("payload.zip")))manifest=bundle.Manifest;
   using(ZipArchive zip=new ZipArchive(Program.Resource("payload.zip"),ZipArchiveMode.Read)){
    Check(zip.Entries.Count==manifest.Files.Length+2,"Unexpected payload entry.");
    foreach(ReleaseFile f in manifest.Files){ZipArchiveEntry entry=zip.GetEntry(f.Payload);using(Stream s=entry.Open())Check(Hash(s)==f.SHA256,"Payload differs: "+f.Relative);files++;bytes+=f.Size;if(f.Relative.IndexOf("mpv",StringComparison.OrdinalIgnoreCase)>=0)video=true;}
    foreach(ZipArchiveEntry entry in zip.Entries){string ext=Path.GetExtension(entry.FullName).ToLowerInvariant();if(new[]{".json",".xml",".config",".txt"}.Contains(ext)){using(StreamReader reader=new StreamReader(entry.Open(),Encoding.UTF8,true)){string text=reader.ReadToEnd();Check(!Regex.IsMatch(text,@"\b[a-z]:[\\/]+users[\\/]+[^\\/:\s""<>|]+",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant),"Developer path in package text.");}}}
   }
   EnhancedZune.Manifest media;using(StreamReader r=new StreamReader(Program.Resource("original-media.json")))media=new JavaScriptSerializer().Deserialize<EnhancedZune.Manifest>(r.ReadToEnd());
   using(Stream s=Program.Resource("original-zune-x64.zip"))OriginalMediaBundle.Verify(s,media);
   using(Stream s=Program.Resource("desktop-runtime.exe"))Check(Hash(s)=="C375DFD80A967405CFEFF634912C1FCCC56261CE3D9209EA473F60A21184D1CC","Microsoft desktop runtime differs.");
   string script;using(StreamReader r=new StreamReader(Program.Resource("WindowsComponents.ps1")))script=r.ReadToEnd();Check(script.Contains("Media.WindowsMediaPlayer")&&script.Contains("-NoRestart"),"Expected existing Windows component route missing.");Check(video&&files==manifest.Files.Length&&files>=92,"Full accepted payload is missing.");
   Console.WriteLine(new JavaScriptSerializer().Serialize(new{Status="PASS_BUNDLED_CONTENT",Files=files,Bytes=bytes,VideoEngineIncluded=video,OriginalZuneVerified=true,OriginalMediaFiles=media.original_media.Length,DesktopRuntimeVerified=true,InstallerActionsRun=false,LiveFilesChanged=false}));
  }
 }
}
