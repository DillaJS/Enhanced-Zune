using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace EnhancedZune.AlbumInfo.Worker;
internal sealed record ImageDimensions(int Width,int Height,string Extension);
internal static unsafe class ImageValidation
{
 public const int MaximumBytes=20*1024*1024,MaximumDimension=8192,MaximumPixels=16_000_000;
 static readonly byte[] PngSignature={137,80,78,71,13,10,26,10};
 static readonly uint[] CrcTable=Enumerable.Range(0,256).Select(n=>{uint c=(uint)n;for(int i=0;i<8;i++)c=(c&1)!=0?0xEDB88320^(c>>1):c>>1;return c;}).ToArray();
 static void Bounds(int width,int height){if(width<1||height<1||width>MaximumDimension||height>MaximumDimension||(long)width*height>MaximumPixels)throw new InvalidDataException("Cover dimensions exceed the supported limits.");}
 static uint Crc(ReadOnlySpan<byte> data){uint c=uint.MaxValue;foreach(byte b in data)c=CrcTable[(c^b)&255]^(c>>8);return ~c;}
 static ImageDimensions Header(byte[] data)
 {
  if(data.Length<12||data.Length>MaximumBytes)throw new InvalidDataException("Cover file size is unsupported.");
  if(data.AsSpan(0,8).SequenceEqual(PngSignature))
  {
   int at=8,width=0,height=0;bool pixels=false,ended=false;
   while(at<data.Length)
   {
    if(data.Length-at<12)throw new InvalidDataException("PNG cover is truncated.");
    uint length=BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));if(length>MaximumBytes||at+12L+length>data.Length)throw new InvalidDataException("PNG cover is truncated.");
    int n=(int)length;string type=Encoding.ASCII.GetString(data,at+4,4);
    if(Crc(data.AsSpan(at+4,n+4))!=BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at+8+n)))throw new InvalidDataException("PNG cover checksum is invalid.");
    if(at==8&&type!="IHDR")throw new InvalidDataException("PNG cover has no header.");
    if(type=="IHDR"){if(at!=8||n!=13)throw new InvalidDataException("PNG header is invalid.");width=checked((int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at+8)));height=checked((int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at+12)));Bounds(width,height);}
    if(type is "acTL" or "fcTL" or "fdAT")throw new InvalidDataException("Animated cover files are unsupported.");
    if(type=="IDAT")pixels=true;
    at+=n+12;
    if(type=="IEND"){if(n!=0||at!=data.Length)throw new InvalidDataException("PNG cover ending is invalid.");ended=true;break;}
   }
   if(!ended||!pixels)throw new InvalidDataException("PNG cover is incomplete.");return new(width,height,"png");
  }
  if(data[0]!=255||data[1]!=216)throw new InvalidDataException("Only JPEG and PNG covers are supported.");
  int position=2,w=0,h=0;bool scan=false,eoi=false;
  while(position<data.Length)
  {
   if(data[position++]!=255)throw new InvalidDataException("JPEG cover marker is invalid.");while(position<data.Length&&data[position]==255)position++;
   if(position==data.Length)throw new InvalidDataException("JPEG cover is truncated.");int marker=data[position++];
   if(marker==217){eoi=true;if(position!=data.Length)throw new InvalidDataException("JPEG cover has trailing data.");break;}
   if(marker is 0 or 216||marker is >=208 and <=215)throw new InvalidDataException("JPEG cover marker is invalid.");
   if(marker==1)continue;
   if(data.Length-position<2)throw new InvalidDataException("JPEG cover is truncated.");int size=BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position));if(size<2||position+size>data.Length)throw new InvalidDataException("JPEG cover is truncated.");
   if(marker is >=192 and <=207&&marker is not (196 or 200 or 204))
   {if(size<8||w!=0)throw new InvalidDataException("JPEG frame header is invalid.");h=BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position+3));w=BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position+5));Bounds(w,h);}
   position+=size;
   if(marker!=218)continue;
   if(w==0)throw new InvalidDataException("JPEG cover has no frame dimensions.");scan=true;
   // Skip entropy bytes, stuffed FF00 and restart markers until the next marker.
   while(position<data.Length)
   {
    if(data[position]!=255){position++;continue;}int next=position+1;while(next<data.Length&&data[next]==255)next++;
    if(next==data.Length)throw new InvalidDataException("JPEG cover is truncated.");
    if(data[next]==0||data[next] is >=208 and <=215){position=next+1;continue;}break;
   }
  }
  if(!eoi||!scan||w==0)throw new InvalidDataException("JPEG cover is incomplete.");return new(w,h,"jpg");
 }
 static void Check(int hresult){if(hresult<0)throw new InvalidDataException("Windows could not decode the complete cover image.",Marshal.GetExceptionForHR(hresult));}
 static void* Method(nint instance,int index)=>(void*)(*(nint**)instance)[index];
 public static ImageDimensions Validate(byte[] data)
 {
  ImageDimensions expected=Header(data);if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException("Cover validation requires the Windows imaging codec.");
  int initialized=CoInitializeEx(0,0);if(initialized<0&&initialized!=unchecked((int)0x80010106))Check(initialized);
  nint factory=0,stream=0,decoder=0,frame=0,converter=0;
  try
  {
   Guid clsid=new("cacaf262-9370-4615-a13b-9f5539da4c0a"),iid=new("ec5ec8a9-c395-4314-9c77-54d7a935ff70");Check(CoCreateInstance(ref clsid,0,1,ref iid,out factory));
   stream=SHCreateMemStream(data,(uint)data.Length);if(stream==0)throw new OutOfMemoryException("Cover memory stream could not be allocated.");
   Check(((delegate* unmanaged[Stdcall]<nint,nint,Guid*,int,nint*,int>)Method(factory,4))(factory,stream,null,0,&decoder));
   uint count=0;Check(((delegate* unmanaged[Stdcall]<nint,uint*,int>)Method(decoder,12))(decoder,&count));if(count!=1)throw new InvalidDataException("Only single-image covers are supported.");
   Check(((delegate* unmanaged[Stdcall]<nint,uint,nint*,int>)Method(decoder,13))(decoder,0,&frame));uint width=0,height=0;
   Check(((delegate* unmanaged[Stdcall]<nint,uint*,uint*,int>)Method(frame,3))(frame,&width,&height));Bounds(checked((int)width),checked((int)height));if(width!=expected.Width||height!=expected.Height)throw new InvalidDataException("Cover dimensions disagree with the Windows decoder.");
   Check(((delegate* unmanaged[Stdcall]<nint,nint*,int>)Method(factory,10))(factory,&converter));Guid bgra=new("6fddc324-4e03-4bfe-b185-3d77768dc90f");
   Check(((delegate* unmanaged[Stdcall]<nint,nint,Guid*,int,nint,double,int,int>)Method(converter,8))(converter,frame,&bgra,0,0,0,0));
   uint stride=checked(width*4),bytes=checked(stride*height);byte[] pixels=GC.AllocateUninitializedArray<byte>((int)bytes);
   fixed(byte* pointer=pixels)Check(((delegate* unmanaged[Stdcall]<nint,void*,uint,uint,byte*,int>)Method(converter,7))(converter,null,stride,bytes,pointer));
   return expected;
  }
  finally{foreach(nint value in new[]{converter,frame,decoder,stream,factory})if(value!=0)Marshal.Release(value);if(initialized>=0)CoUninitialize();}
 }
 [DllImport("ole32.dll")]static extern int CoInitializeEx(nint reserved,uint mode);
 [DllImport("ole32.dll")]static extern void CoUninitialize();
 [DllImport("ole32.dll")]static extern int CoCreateInstance(ref Guid clsid,nint outer,uint context,ref Guid iid,out nint instance);
 [DllImport("shlwapi.dll")]static extern nint SHCreateMemStream(byte[] bytes,uint size);
}
