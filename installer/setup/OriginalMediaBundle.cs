using System;using System.IO;using System.IO.Compression;using System.Linq;using System.Collections.Generic;using System.Security.Cryptography;using EnhancedZune;
namespace EnhancedZune.CombinedSetup {
 // Repackages the verified original x64 media; no Microsoft binary is rewritten.
 static class OriginalMediaBundle {
  static void Require(bool ok,string message){if(!ok)throw new InvalidDataException(message);}
  static void SafeName(string name){Require(!String.IsNullOrEmpty(name)&&!Path.IsPathRooted(name)&&name.IndexOfAny(new[]{'\\',':','*','?','\0'})<0,"Invalid original installation path.");foreach(string part in name.Split('/'))Require(part.Length>0&&part!="."&&part!=".."&&part.TrimEnd(' ','.')==part,"Invalid original installation path.");}
  static Dictionary<string,MediaFile> Records(Manifest manifest){
   Require(manifest!=null&&manifest.original_media!=null&&manifest.original_media.Length==56,"The original installation manifest is incomplete.");
   var files=new Dictionary<string,MediaFile>(StringComparer.OrdinalIgnoreCase);long size=0;
   foreach(MediaFile f in manifest.original_media){Require(f!=null,"Invalid original installation record.");SafeName(f.name);Require(f.size>0&&f.size<200000000&&f.sha256!=null&&f.sha256.Length==64&&f.sha256.All(Uri.IsHexDigit)&&!files.ContainsKey(f.name),"Invalid original installation record.");files.Add(f.name,f);size+=f.size;}
   Require(size<200000000&&files.ContainsKey("zunesetup.exe"),"Invalid original installation layout.");return files;
  }
  static Dictionary<string,ZipArchiveEntry> Entries(ZipArchive zip,Dictionary<string,MediaFile> files){
   Require(zip.Entries.Count==files.Count,"Unexpected original installation files.");var entries=new Dictionary<string,ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
   foreach(ZipArchiveEntry entry in zip.Entries){SafeName(entry.FullName);MediaFile f;Require(files.TryGetValue(entry.FullName,out f)&&entry.FullName==f.name&&!entries.ContainsKey(entry.FullName),"Unexpected or duplicate original installation path.");Require(entry.Length==f.size,"Original installation file length differs: "+entry.FullName);int type=(entry.ExternalAttributes>>16)&0xF000;Require(type!=0xA000&&(entry.ExternalAttributes&(int)FileAttributes.ReparsePoint)==0,"A linked original installation path was rejected.");entries.Add(entry.FullName,entry);}return entries;
  }
  static void ReadChecked(ZipArchiveEntry entry,MediaFile file,Stream output){
   using(Stream input=entry.Open())using(SHA256 hash=SHA256.Create()){byte[] buffer=new byte[65536];long total=0;int count;while((count=input.Read(buffer,0,buffer.Length))>0){total+=count;Require(total<=file.size,"Oversized original installation file.");hash.TransformBlock(buffer,0,count,buffer,0);if(output!=null)output.Write(buffer,0,count);}hash.TransformFinalBlock(new byte[0],0,0);Require(total==file.size&&BitConverter.ToString(hash.Hash).Replace("-","").Equals(file.sha256,StringComparison.OrdinalIgnoreCase),"Original installation file verification failed: "+file.name);}
  }
  internal static void Verify(Stream archive,Manifest manifest){var files=Records(manifest);using(ZipArchive zip=new ZipArchive(archive,ZipArchiveMode.Read,true)){var entries=Entries(zip,files);foreach(var f in files.Values)ReadChecked(entries[f.name],f,null);}}
  internal static string Extract(Stream archive,Manifest manifest,string emptyOutputDirectory){
   var files=Records(manifest);string root=Engine.Full(emptyOutputDirectory);Engine.NoLinks(root);Require(!File.Exists(root)&&(!Directory.Exists(root)||!Directory.EnumerateFileSystemEntries(root).Any()),"Original installation staging must be empty.");
   using(ZipArchive zip=new ZipArchive(archive,ZipArchiveMode.Read,true)){var entries=Entries(zip,files);Directory.CreateDirectory(root);Engine.NoLinks(root);foreach(MediaFile f in files.Values){string target=Engine.Full(Path.Combine(root,f.name.Replace('/',Path.DirectorySeparatorChar)));Require(target.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),"Original installation path escaped staging.");Engine.NoLinks(target);Directory.CreateDirectory(Path.GetDirectoryName(target));Engine.NoLinks(target);using(FileStream output=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None)){ReadChecked(entries[f.name],f,output);output.Flush(true);}}}
   return Path.Combine(root,"zunesetup.exe");
  }
 }
}
