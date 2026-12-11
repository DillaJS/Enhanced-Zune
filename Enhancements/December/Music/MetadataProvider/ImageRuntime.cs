using System.Reflection;using System.Runtime.CompilerServices;using System.Runtime.InteropServices;using System.Runtime.Loader;using System.Security.Cryptography;
namespace EnhancedZune.AlbumInfo.Worker;
internal static class ImageRuntime
{
 const string AutoGenHash="D1FCEFA8052BD5894F0DDFC72DC6C4BD3ED90C38B4ED1BD666496262BBD6120E";
 static readonly object gate=new();static readonly List<nint> nativeHandles=new();static bool registered,ready,audioReady;
 static string Parent=>Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,".."));
 static void Verify(string path,string hash){if(!File.Exists(path)||(File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0||Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))!=hash)throw new IOException("The qualified cover conversion runtime is unavailable or changed.");}
 internal static void Register(){lock(gate){if(registered)return;AssemblyLoadContext.Default.Resolving+=Resolve;registered=true;}}
 static Assembly? Resolve(AssemblyLoadContext context,AssemblyName name){if(name.Name!="FFmpeg.AutoGen")return null;string path=Path.Combine(Parent,"FFmpeg.AutoGen.dll");Verify(path,AutoGenHash);return context.LoadFromAssemblyPath(path);}
 static void Prepare(){lock(gate){if(ready)return;Register();string native=Path.Combine(Parent,"native");foreach(var item in new[]{("avutil-59.dll","370061A35C391476F26F27E2D2A69CDB9996477C79F39DF4B7CCF0CF94FDEDAE"),("swresample-5.dll","0B3D341125A6920AF92531468AB352EE9EB041E0E93C657F94BFD1F4768865EF"),("avcodec-61.dll","EEEFFD6EEFD0E7B01093E3506BD03570A537DE70479FC937DFE1C660000A9262"),("swscale-8.dll","4E016AE476769A06E12E998C995294C3B8D71188994870A15BA1D68A533FF1F2")})Verify(Path.Combine(native,item.Item1),item.Item2);Verify(Path.Combine(Parent,"FFmpeg.AutoGen.dll"),AutoGenHash);var loaded=new List<nint>();try{foreach(string file in new[]{"avutil-59.dll","swresample-5.dll","avcodec-61.dll","swscale-8.dll"})loaded.Add(NativeLibrary.Load(Path.Combine(native,file)));ConfigureNative(native);nativeHandles.AddRange(loaded);ready=true;}catch{foreach(nint handle in loaded.AsEnumerable().Reverse())NativeLibrary.Free(handle);throw;}}}
 [MethodImpl(MethodImplOptions.NoInlining)]static void ConfigureNative(string path){global::WebpToPng.Configure(path);}
 internal static void PrepareAudioPackets(){lock(gate){if(audioReady)return;Prepare();string path=Path.Combine(Parent,"native","avformat-61.dll");Verify(path,"F75AEB4CDC4981C3E6789E32EDCED5C7D96F39458A4235E4435AC2AE93912D5B");nint handle=NativeLibrary.Load(path);try{CheckAudioVersion();nativeHandles.Add(handle);audioReady=true;}catch{NativeLibrary.Free(handle);throw;}}}
 [MethodImpl(MethodImplOptions.NoInlining)]static void CheckAudioVersion(){AudioPacketFacts.CheckVersion();}
 [MethodImpl(MethodImplOptions.NoInlining)]static byte[] ConvertWebp(byte[] bytes)=>global::WebpToPng.Convert(bytes,out _);
 internal static byte[] Normalize(byte[] bytes){if(bytes.Length>=12&&bytes.AsSpan(0,4).SequenceEqual("RIFF"u8)&&bytes.AsSpan(8,4).SequenceEqual("WEBP"u8)){Prepare();return ConvertWebp(bytes);}return bytes;}
}



