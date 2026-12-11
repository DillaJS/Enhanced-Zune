using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;
using TagLib;

namespace EnhancedZune.AlbumInfo.Worker;

internal static class CoverWrite
{
 internal sealed class Request { public string? imagePath {get;set;} public string[]? files {get;set;} public string? requestId {get;set;} }
 internal sealed record Result(string Path,string Status,string BackupPath,string Message);
 internal sealed record PictureFact(string Carrier,string Type,string Mime,string Description,string Hash);
 internal sealed record Facts(string Common,string RawTags,string Media,List<PictureFact> Pictures);
 internal static Action<string>? TestCheckpoint {get;set;}
 internal static string? TestStorageRoot {get;set;}
 internal sealed class RecoveryRecord {public int Version{get;set;}=1;public string SourcePath{get;set;}="";public string BackupPath{get;set;}="";public string OldSha256{get;set;}="";public string PreparedSha256{get;set;}="";public uint Volume{get;set;}public uint IndexHigh{get;set;}public uint IndexLow{get;set;}public long OldLength{get;set;}public long PreparedLength{get;set;}public string State{get;set;}="backing-up";public bool BackupValidated{get;set;}}
 const int RejectAttributes=0x1000|0x40000|0x400000;
 const long MaximumFileSize=2L*1024*1024*1024;

 internal static byte[] Execute(string json)
 {
  if(json.Length==0||json.Length>8192)throw new ArgumentException("Cover write request is too large.");
  var request=JsonSerializer.Deserialize<Request>(json)??throw new ArgumentException("Invalid cover write request.");
  if(request.files is not {Length:1}||string.IsNullOrWhiteSpace(request.imagePath))throw new ArgumentException("One local music file and a cover image are required.");
  Result result;
  try {
   string image=LocalPath(request.imagePath,false);
   if(new FileInfo(image).Length>ImageValidation.MaximumBytes)throw new InvalidDataException("The cover image is too large.");
   byte[] data=System.IO.File.ReadAllBytes(image);ImageValidation.Validate(data);
   result=Write(request.files[0],data);
  }catch(Exception error){result=new(request.files[0]??"","error","",Explain(error));}
  var xml=new XElement("coverWrite",new XAttribute("version","1"),new XElement("file",new XAttribute("path",result.Path),new XAttribute("status",result.Status),new XAttribute("backupPath",result.BackupPath),new XAttribute("message",result.Message)));
  return Encoding.UTF8.GetBytes(xml.ToString(SaveOptions.DisableFormatting));
 }

 internal static Result Write(string sourcePath,byte[] image)
 {
  string source=sourcePath,temporary="",backup="",record="";bool committed=false;
  try {
   source=LocalPath(source,true);string extension=Path.GetExtension(source).ToLowerInvariant();
   if(extension is not (".mp3" or ".flac" or ".m4a" or ".wma" or ".asf" or ".ogg" or ".oga" or ".opus" or ".wav" or ".aif" or ".aiff" or ".wv" or ".aac"))return new(source,"skipped","","Writing covers to this file format is not supported yet.");
   var info=new FileInfo(source);if(info.Length>MaximumFileSize)return new(source,"skipped","","This music file is larger than the supported cover-writing limit.");
   string token=Guid.NewGuid().ToString("N"),storage=Storage();EnsureNoPendingRecovery(source,Path.Combine(storage,"Recovery"));
   temporary=Path.Combine(storage,"Working",token+".tmp");
   backup=Path.Combine(storage,"Recovery",token+".bak");record=Path.Combine(storage,"Recovery",token+".json");
   if(temporary.Length>259||backup.Length>259)return new(source,"skipped","","This file path leaves no room for the cover-writing backup.");
   using var original=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete,128*1024,FileOptions.SequentialScan);
   NativeInfo identity=Identity(original);if(identity.NumberOfLinks!=1)return new(source,"skipped","","Music files with multiple file links are left unchanged.");
   Facts before=ReadFacts(source,extension);string sourceHash=HashStream(original);
   original.Position=0;
   using(var copy=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,128*1024,FileOptions.WriteThrough)){original.CopyTo(copy);copy.Flush(true);}
   if(HashFile(temporary)!=sourceHash)throw new IOException("The working copy could not be verified.");
   TestCheckpoint?.Invoke("copied");
   bool originalId3v1=false;
   bool mp3Compatibility=extension==".mp3"&&PrepareMp3Compatibility(temporary,image,out originalId3v1);
   using(var edit=TagLib.File.Create(temporary,Mime(extension),ReadStyle.Average)) {
    var cover=new Picture(new ByteVector(image)){Type=PictureType.FrontCover,MimeType=image.Length>2&&image[0]==255&&image[1]==216?"image/jpeg":"image/png",Description="Front cover"};
    AssignCover(edit.Tag,cover,extension);
    if(mp3Compatibility&&!originalId3v1)((TagLib.NonContainer.Tag)edit.Tag).EndTag.RemoveTags(TagTypes.Id3v1);
    edit.Save();
   }
   TestCheckpoint?.Invoke("saved-copy");
   Facts after=ReadFactsCore(temporary,extension,mp3Compatibility);
   if(before.Media!=after.Media||before.Common!=after.Common||before.RawTags!=after.RawTags)throw new InvalidDataException("The cover change did not preserve this file's audio and other tags. The original was left unchanged.");
   string desired=Hash(image);
   if(extension==".m4a") {
    if(after.Pictures.Count!=Math.Max(1,before.Pictures.Count)||after.Pictures[0].Hash!=desired||!before.Pictures.Skip(1).Select(p=>p.Hash).SequenceEqual(after.Pictures.Skip(1).Select(p=>p.Hash)))throw new InvalidDataException("The other embedded pictures could not be preserved.");
   } else {
    if(!before.Pictures.Where(p=>p.Type!="FrontCover").SequenceEqual(after.Pictures.Where(p=>p.Type!="FrontCover"))||after.Pictures.Count(p=>p.Type=="FrontCover")!=1||after.Pictures.Single(p=>p.Type=="FrontCover").Hash!=desired)throw new InvalidDataException("The other embedded pictures could not be preserved.");
   }
   TestCheckpoint?.Invoke("validated");
   TestCheckpoint?.Invoke("before-commit");
   string preparedHash=HashFile(temporary);original.Dispose();LocalPath(source,true);
   CommitInPlace(source,temporary,backup,record,identity,sourceHash,preparedHash);committed=true;
   // The validated candidate is copied through the existing file object.
   // Caught failures restore that same object; process/power loss is not atomic.
   TestCheckpoint?.Invoke("committed");
   System.IO.File.Delete(backup);backup="";System.IO.File.Delete(record);record="";
   return new(source,"updated","","The cover was saved in the music file.");
  } catch(Exception error) {
   return new(source,error is UnauthorizedAccessException or UnsupportedPathException?"skipped":"error",committed||backup.Length!=0&&System.IO.File.Exists(backup)?backup:"",Explain(error));
  } finally {
   if(temporary.Length!=0&&System.IO.File.Exists(temporary))try{System.IO.File.Delete(temporary);}catch{}
  }
 }

 static string Storage(){string root=TestStorageRoot??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"EnhancedZune","CoverEdits");if(!Path.IsPathFullyQualified(root))throw new IOException("The cover working directory is unavailable.");foreach(string dir in new[]{root,Path.Combine(root,"Working"),Path.Combine(root,"Recovery")}){Directory.CreateDirectory(dir);if((System.IO.File.GetAttributes(dir)&FileAttributes.ReparsePoint)!=0)throw new IOException("The cover working directory is linked.");}return root;}
 static void EnsureNoPendingRecovery(string source,string directory){foreach(string path in Directory.EnumerateFiles(directory,"*.json")){if(new FileInfo(path).Length>16384)throw new IOException("Cover recovery information could not be read. The music file was left unchanged.");RecoveryRecord item=JsonSerializer.Deserialize<RecoveryRecord>(System.IO.File.ReadAllBytes(path))??throw new IOException("Cover recovery information could not be read.");if(item.State!="committed"&&item.State!="restored"&&String.Equals(item.SourcePath,source,StringComparison.OrdinalIgnoreCase))throw new IOException("A previous cover save for this song has recovery information at "+path+". It was left unchanged.");}}
 static void SaveRecord(string path,RecoveryRecord record){string working=path+"."+Guid.NewGuid().ToString("N")+".tmp";try{byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(record,new JsonSerializerOptions{WriteIndented=true});using(var output=new FileStream(working,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough)){output.Write(bytes);output.Flush(true);}System.IO.File.Move(working,path,true);}finally{if(System.IO.File.Exists(working))try{System.IO.File.Delete(working);}catch{}}}

 // CombinedTag.Pictures forwards assignments to every child. Walk public
 // physical leaves instead, including every leading/trailing ID3 tag block.
 // FLAC owns picture blocks itself although its metadata inherits CombinedTag.
 static IEnumerable<TagLib.Tag> Leaves(TagLib.Tag tag,bool pictures){
  if(pictures&&tag is TagLib.Flac.Metadata){yield return tag;yield break;}
  if(tag is TagLib.Ogg.GroupedComment grouped){foreach(var comment in grouped.Comments)foreach(var leaf in Leaves(comment,pictures))yield return leaf;yield break;}
  if(tag is TagLib.CombinedTag combined){foreach(var child in combined.Tags)if(child!=null)foreach(var leaf in Leaves(child,pictures))yield return leaf;yield break;}
  yield return tag;
 }
 static IEnumerable<TagLib.Tag> PictureCarriers(TagLib.Tag tag)=>Leaves(tag,true).Where(t=>(t.TagTypes&(TagTypes.Id3v2|TagTypes.Xiph|TagTypes.FlacMetadata|TagTypes.Apple|TagTypes.Asf|TagTypes.Ape))!=0);
 static void AssignCover(TagLib.Tag root,IPicture cover,string extension){
  var carriers=PictureCarriers(root).ToList();
  if(extension==".m4a"){var apple=carriers.OfType<TagLib.Mpeg4.AppleTag>().FirstOrDefault()??throw new UnsupportedPathException("The primary artwork tag is unavailable.");apple.Pictures=new IPicture[]{cover}.Concat(apple.Pictures.Skip(1)).ToArray();return;}
  var primary=(extension==".mp3"?carriers.OfType<TagLib.Id3v2.Tag>().FirstOrDefault():carriers.FirstOrDefault(t=>t.Pictures.Any(p=>p.Type==PictureType.FrontCover))??carriers.FirstOrDefault())??throw new UnsupportedPathException("An embedded artwork tag is unavailable.");
  foreach(var tag in carriers){
   if(tag is TagLib.Id3v2.Tag id3){foreach(var frame in id3.GetFrames<TagLib.Id3v2.AttachmentFrame>().Where(p=>p.FrameId.ToString()=="APIC"&&p.Type==PictureType.FrontCover).ToArray())id3.RemoveFrame(frame);if(ReferenceEquals(tag,primary)){var frame=new TagLib.Id3v2.AttachmentFrame(cover);if(extension==".mp3")frame.TextEncoding=StringType.UTF16;id3.AddFrame(frame);}}
   else{var retained=tag.Pictures.Where(p=>p.Type!=PictureType.FrontCover);tag.Pictures=ReferenceEquals(tag,primary)?retained.Append(cover).ToArray():retained.ToArray();}
  }
 }

 // Only a v2.4-first MP3 needs the Windows compatibility carrier. Windows
 // formats the private candidate; restore every original physical tag, then
 // keep its new v2.3 carrier with the complete original common values.
 static bool PrepareMp3Compatibility(string path,byte[] image,out bool originalId3v1){
  originalId3v1=false;
  TagLib.Tag[] start,end;var values=new List<(System.Reflection.PropertyInfo Property,object? Value)>();
  using(var before=TagLib.File.Create(path,"taglib/mp3",ReadStyle.Average)){
   var root=before.Tag as TagLib.NonContainer.Tag??throw new InvalidDataException("The MP3 tag layout is unavailable.");
   if(root.StartTag.Tags.FirstOrDefault() is not TagLib.Id3v2.Tag first||first.Version!=4)return false;
   originalId3v1=(before.TagTypesOnDisk&TagTypes.Id3v1)!=0;
   start=root.StartTag.Tags;end=root.EndTag.Tags.Where(t=>(before.TagTypesOnDisk&t.TagTypes)==t.TagTypes).ToArray();
   foreach(var p in CommonProperties().Where(p=>p.CanWrite)){
    object? value=p.GetValue(before.Tag);if(IsCommonValue(value))values.Add((p,value is Array a?a.Clone():value));
   }
   // Materialize physical frame and picture data while their file is open.
   foreach(var tag in Leaves(before.Tag,false)){
    if(tag is TagLib.Id3v2.Tag id3){foreach(var frame in id3)frame.Render(id3.Version);}
    foreach(var picture in tag.Pictures)_=picture.Data.Data;
   }
  }
  WindowsMp3Compat.Write(path,image);
  using(var candidate=TagLib.File.Create(path,"taglib/mp3",ReadStyle.Average)){
   var root=candidate.Tag as TagLib.NonContainer.Tag??throw new InvalidDataException("Windows could not prepare the MP3 artwork tag.");
   if(root.StartTag.Tags.FirstOrDefault() is not TagLib.Id3v2.Tag first||first.Version!=3)throw new InvalidDataException("Windows could not prepare the MP3 artwork tag.");
   // Pictures are never copied through the common-property path. Original
   // back covers and opaque frames stay in their original physical carriers.
   foreach(var value in values)value.Property.SetValue(first,value.Value);
   root.StartTag.SetTags(new TagLib.Tag[]{first}.Concat(start).ToArray());
   root.EndTag.SetTags(end);
   candidate.Save();
  }
  return true;
 }
 static IEnumerable<System.Reflection.PropertyInfo> CommonProperties()=>typeof(TagLib.Tag).GetProperties().Where(p=>p.CanRead&&p.GetIndexParameters().Length==0&&p.Name!="Pictures"&&p.Name!="TagTypes");
 static bool IsCommonValue(object? value)=>value==null||value is string||value.GetType().IsPrimitive||value is string[]||value is uint[];

 static bool SameFileObject(NativeInfo first,NativeInfo second)=>first.Volume==second.Volume&&first.IndexHigh==second.IndexHigh&&first.IndexLow==second.IndexLow;
 static void CopyInto(Stream input,FileStream output,string checkpoint){input.Position=0;output.Position=0;byte[] buffer=new byte[128*1024];int count;while((count=input.Read(buffer,0,buffer.Length))!=0){output.Write(buffer,0,count);TestCheckpoint?.Invoke(checkpoint);}output.SetLength(input.Length);output.Flush(true);}
 static void CommitInPlace(string source,string prepared,string backup,string recordPath,NativeInfo expected,string oldHash,string preparedHash){
  using var target=new FileStream(source,FileMode.Open,FileAccess.ReadWrite,FileShare.None,128*1024,FileOptions.WriteThrough);
  if(Identity(target)!=expected||HashStream(target)!=oldHash)throw new IOException("The music file changed while the cover was being prepared. Please try again.");
  EnsureNoPendingRecovery(source,Path.GetDirectoryName(recordPath)!);
  var record=new RecoveryRecord{SourcePath=source,BackupPath=backup,OldSha256=oldHash,PreparedSha256=preparedHash,Volume=expected.Volume,IndexHigh=expected.IndexHigh,IndexLow=expected.IndexLow,OldLength=target.Length,PreparedLength=new FileInfo(prepared).Length};SaveRecord(recordPath,record);
  using var recovery=new FileStream(backup,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.Read,128*1024,FileOptions.WriteThrough);
  target.Position=0;target.CopyTo(recovery);recovery.Flush(true);
  if(HashStream(recovery)!=oldHash)throw new IOException("The recovery copy could not be verified. The original was left unchanged.");
  record.BackupValidated=true;record.State="writing";SaveRecord(recordPath,record);TestCheckpoint?.Invoke("record-armed");
  TestCheckpoint?.Invoke("backup-validated");bool touched=false;
  try{
   using var input=new FileStream(prepared,FileMode.Open,FileAccess.Read,FileShare.Read,128*1024,FileOptions.SequentialScan);
   if(HashStream(input)!=preparedHash)throw new IOException("The validated cover copy changed. The original was left unchanged.");
   TestCheckpoint?.Invoke("before-write");touched=true;CopyInto(input,target,"commit-chunk");TestCheckpoint?.Invoke("commit-written");
   if(!SameFileObject(Identity(target),expected)||HashStream(target)!=preparedHash)throw new IOException("The saved cover file could not be verified.");
   record.State="committed";SaveRecord(recordPath,record);
  }catch(Exception failure){
   if(!touched)throw;
   try{TestCheckpoint?.Invoke("before-rollback");if(HashStream(recovery)!=oldHash)throw new IOException("The recovery copy changed.");CopyInto(recovery,target,"rollback-chunk");if(!SameFileObject(Identity(target),expected)||HashStream(target)!=oldHash)throw new IOException("The restored music file could not be verified.");}
   catch(Exception rollback){throw new IOException("The cover could not be saved and automatic recovery did not finish. The original recovery copy is at "+backup,new AggregateException(failure,rollback));}
   record.State="restored";SaveRecord(recordPath,record);
   throw new IOException("The cover could not be saved. The original music file was restored.",failure);
  }
 }

 static string Explain(Exception e)=>e is IOException&&e.HResult==unchecked((int)0x80070020)?"The music file is in use. Close it and try again.":e.Message;
 internal sealed class UnsupportedPathException(string message):IOException(message);
 static string LocalPath(string path,bool writable)
 {
  if(string.IsNullOrWhiteSpace(path)||!Path.IsPathFullyQualified(path)||path.StartsWith(@"\\")||path.IndexOf(':',2)>=0)throw new UnsupportedPathException("Only ordinary local files are supported for cover writing.");
  string full=Path.GetFullPath(path);if(full.Length>259)throw new UnsupportedPathException("This file path is too long for cover writing.");
  for(string? check=full;check!=null;check=Path.GetDirectoryName(check)){
   var attributes=System.IO.File.GetAttributes(check);
   if(check==full&&((int)attributes&RejectAttributes)!=0)throw new UnsupportedPathException("Cloud files that are not available locally are left unchanged.");
   if((attributes&FileAttributes.ReparsePoint)!=0&&!IsResidentCloudTag(ReparseTag(check)))throw new UnsupportedPathException("Linked files and folders are left unchanged.");
   if(check==full&&(attributes&FileAttributes.Directory)!=0)throw new UnsupportedPathException("A music file is required.");
   if(check==full&&writable&&(attributes&FileAttributes.ReadOnly)!=0)throw new UnauthorizedAccessException("The music file is read-only.");
  }
  return full;
 }

 internal static bool IsResidentCloudTag(uint tag)=>(tag&0xffff0fff)==0x9000001a;
 static uint ReparseTag(string path){using var handle=CreateFile(path,0,7,0,3,0x02200000,0);if(handle.IsInvalid)throw new Win32Exception(Marshal.GetLastWin32Error());byte[] buffer=new byte[16384];if(!DeviceIoControl(handle,0x900a8,0,0,buffer,(uint)buffer.Length,out _,0))throw new Win32Exception(Marshal.GetLastWin32Error());return BinaryPrimitives.ReadUInt32LittleEndian(buffer);}

 static Facts ReadFacts(string path,string extension)
  =>ReadFactsCore(path,extension,false);
 static Facts ReadFactsCore(string path,string extension,bool compatibilityLeadingTag)
 {
  using var file=TagLib.File.Create(path,Mime(extension),ReadStyle.Average);
  if(file.PossiblyCorrupt)throw new InvalidDataException("The music file has tags or audio that cannot be safely rewritten.");
  var common=new SortedDictionary<string,object?>();
  foreach(var p in CommonProperties()){
   object? value=p.GetValue(file.Tag);if(value==null||value is string||value.GetType().IsPrimitive||value is string[]||value is uint[])common[p.Name]=value;
  }
  var raw=new List<string>();
  int physical=0;foreach(var tag in Leaves(file.Tag,false).Skip(compatibilityLeadingTag?1:0)){
   raw.Add("physical-tag:"+(physical++)+":"+tag.GetType().FullName+":"+tag.TagTypes);
   if(tag is TagLib.Id3v1.Tag id1)raw.Add("ID3v1:"+Hash(id1.Render().Data));
   else if(tag is TagLib.Id3v2.Tag id2){raw.Add("ID3v2-version:"+id2.Version);foreach(var frame in id2)if(frame.FrameId.ToString()!="APIC"||frame is not TagLib.Id3v2.AttachmentFrame picture||picture.Type!=PictureType.FrontCover)raw.Add("ID3v2:"+frame.FrameId.ToString()+":"+Hash(frame.Render(id2.Version).Data));}
   else if(tag is TagLib.Ogg.XiphComment xiph){foreach(string key in xiph.OrderBy(k=>k,StringComparer.Ordinal))if(key is not ("METADATA_BLOCK_PICTURE" or "COVERART" or "COVERARTMIME"))raw.Add("Xiph:"+key+":"+JsonSerializer.Serialize(xiph.GetField(key)));}
   else if(tag is TagLib.Ogg.GroupedComment grouped){int number=0;foreach(var comment in grouped.Comments){foreach(string key in comment.OrderBy(k=>k,StringComparer.Ordinal))if(key is not ("METADATA_BLOCK_PICTURE" or "COVERART" or "COVERARTMIME"))raw.Add("Ogg:"+number+":"+key+":"+JsonSerializer.Serialize(comment.GetField(key)));number++;}}
   else if(tag is TagLib.Mpeg4.AppleTag apple){foreach(var box in apple)if(box.BoxType.ToString()!="covr")raw.Add("Apple:"+box.BoxType.ToString()+":"+Hash(box.Render().Data));}
   else if(tag is TagLib.Asf.Tag asf){raw.Add("ASF-content:"+Hash(asf.ContentDescriptionObject.Render().Data));foreach(var descriptor in asf.Where(d=>d.Name!="WM/Picture").Select(d=>"ASF-descriptor:"+d.Name+":"+Hash(d.Render().Data)).OrderBy(s=>s,StringComparer.Ordinal))raw.Add(descriptor);foreach(var record in asf.MetadataLibraryObject.Where(d=>d.Name!="WM/Picture"||d.LanguageListIndex!=0||d.StreamNumber!=0).Select(d=>"ASF-record:"+d.Name+":"+d.LanguageListIndex+":"+d.StreamNumber+":"+Hash(d.Render().Data)).OrderBy(s=>s,StringComparer.Ordinal))raw.Add(record);}
   else if(tag is TagLib.Ape.Tag ape){foreach(string key in ape.OrderBy(k=>k,StringComparer.Ordinal))if(!String.Equals(key,"Cover Art (Front)",StringComparison.OrdinalIgnoreCase))raw.Add("APE:"+key+":"+Hash(ape.GetItem(key).Render().Data));}
   else if(tag is TagLib.Riff.InfoTag riff)raw.Add("RIFF-info:"+Hash(riff.RenderEnclosed().Data));
   else if(tag is TagLib.Riff.MovieIdTag movie)raw.Add("RIFF-movie:"+Hash(movie.RenderEnclosed().Data));
   else if(tag is TagLib.Riff.DivXTag divx)raw.Add("RIFF-divx:"+Hash(divx.Render().Data));
   else throw new UnsupportedPathException("This file uses an additional tag type that is not qualified for cover writing.");
  }
  string media=extension==".m4a"?HashMdat(path):extension==".flac"?HashRange(path,FlacFramesStart(path),file.InvariantEndPosition):extension==".mp3"?HashRange(path,file.InvariantStartPosition,file.InvariantEndPosition):HashAudioPackets(path,extension);
  var pictures=PictureCarriers(file.Tag).SelectMany((tag,index)=>tag.Pictures.Select(p=>new PictureFact((index-(compatibilityLeadingTag?1:0))+":"+tag.GetType().FullName,p.Type.ToString(),p.MimeType,p.Description,Hash(p.Data.Data)))).ToList();
  return new(JsonSerializer.Serialize(common,new JsonSerializerOptions{NumberHandling=System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals}),JsonSerializer.Serialize(raw),media,pictures);
 }
 static string Mime(string extension)=>extension is ".wma" or ".asf"?"taglib/asf":extension is ".ogg" or ".oga" or ".opus"?"taglib/ogg":extension is ".aif" or ".aiff"?"taglib/aiff":"taglib/"+extension[1..];
 [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]static string HashAudioPackets(string path,string extension){ImageRuntime.PrepareAudioPackets();return AudioPacketFacts.Hash(path,extension switch{".wma" or ".asf"=>"asf",".wav"=>"wav",".aif" or ".aiff"=>"aiff",".wv"=>"wv",".aac"=>"aac",_=>"ogg"});}
 static string HashMdat(string path){using var f=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);using var h=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);byte[] header=new byte[16],buffer=new byte[128*1024];bool found=false;while(f.Position<f.Length){long begin=f.Position;if(f.Read(header,0,8)!=8)throw new InvalidDataException("Invalid MP4 atom.");ulong length=BinaryPrimitives.ReadUInt32BigEndian(header);int headerLength=8;if(length==1){f.ReadExactly(header.AsSpan(8,8));length=BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8));headerLength=16;}else if(length==0)length=(ulong)(f.Length-begin);if(length<(ulong)headerLength||length>(ulong)(f.Length-begin))throw new InvalidDataException("Invalid MP4 atom bounds.");if(Encoding.ASCII.GetString(header,4,4)=="mdat"){found=true;long remaining=(long)length-headerLength;while(remaining>0){int n=f.Read(buffer,0,(int)Math.Min(buffer.Length,remaining));if(n==0)throw new EndOfStreamException();h.AppendData(buffer,0,n);remaining-=n;}}f.Position=begin+(long)length;}if(!found)throw new InvalidDataException("No MP4 media data was found.");return Convert.ToHexString(h.GetHashAndReset());}
 static long FlacFramesStart(string path){using var f=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);byte[] header=new byte[10];f.ReadExactly(header);f.Position=0;if(Encoding.ASCII.GetString(header,0,3)=="ID3"){if(header.AsSpan(6,4).ToArray().Any(b=>(b&128)!=0))throw new InvalidDataException("Invalid leading tag length.");long size=10L+((long)header[6]<<21)+((long)header[7]<<14)+((long)header[8]<<7)+header[9];if(header[3]==4&&(header[5]&16)!=0)size+=10;f.Position=size;}f.ReadExactly(header.AsSpan(0,4));if(Encoding.ASCII.GetString(header,0,4)!="fLaC")throw new InvalidDataException("FLAC stream header was not found.");for(int count=0;count<10000;count++){f.ReadExactly(header.AsSpan(0,4));int size=(header[1]<<16)+(header[2]<<8)+header[3];if(f.Position+size>f.Length)throw new InvalidDataException("Invalid FLAC metadata bounds.");f.Position+=size;if((header[0]&128)!=0)return f.Position;}throw new InvalidDataException("Too many FLAC metadata blocks.");}
 static string HashRange(string path,long start,long end){using var f=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);if(start<0||end<=start||end>f.Length)throw new UnsupportedPathException("The audio payload cannot be verified for this file.");using var h=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);f.Position=start;byte[] b=new byte[128*1024];long left=end-start;while(left>0){int n=f.Read(b,0,(int)Math.Min(left,b.Length));if(n==0)throw new EndOfStreamException();h.AppendData(b,0,n);left-=n;}return Convert.ToHexString(h.GetHashAndReset());}
 static string HashFile(string path){using var f=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);return HashStream(f);}
 static string HashStream(Stream stream){stream.Position=0;return Convert.ToHexString(SHA256.HashData(stream));}
 static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
 [StructLayout(LayoutKind.Sequential)]internal struct NativeInfo:IEquatable<NativeInfo>{public uint Attributes;public System.Runtime.InteropServices.ComTypes.FILETIME Creation,Access,Write;public uint Volume,SizeHigh,SizeLow,NumberOfLinks,IndexHigh,IndexLow;public readonly bool Equals(NativeInfo v)=>Volume==v.Volume&&IndexHigh==v.IndexHigh&&IndexLow==v.IndexLow&&SizeHigh==v.SizeHigh&&SizeLow==v.SizeLow&&Write.dwHighDateTime==v.Write.dwHighDateTime&&Write.dwLowDateTime==v.Write.dwLowDateTime;public override readonly bool Equals(object? o)=>o is NativeInfo n&&Equals(n);public override readonly int GetHashCode()=>HashCode.Combine(Volume,IndexHigh,IndexLow);public static bool operator==(NativeInfo a,NativeInfo b)=>a.Equals(b);public static bool operator!=(NativeInfo a,NativeInfo b)=>!a.Equals(b);}
 static NativeInfo Identity(FileStream file){if(!GetFileInformationByHandle(file.SafeFileHandle,out var value))throw new Win32Exception(Marshal.GetLastWin32Error());return value;}
 [DllImport("kernel32.dll",SetLastError=true)]static extern bool GetFileInformationByHandle(SafeFileHandle file,out NativeInfo information);
 [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,EntryPoint="CreateFileW")]static extern SafeFileHandle CreateFile(string path,uint access,uint share,nint security,uint creation,uint flags,nint template);
 [DllImport("kernel32.dll",SetLastError=true)]static extern bool DeviceIoControl(SafeFileHandle handle,uint code,nint input,uint inputSize,byte[] output,uint outputSize,out uint written,nint overlapped);
}
