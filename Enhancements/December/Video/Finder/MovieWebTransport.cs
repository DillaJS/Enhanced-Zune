using System;using System.ComponentModel;using System.IO;using System.Runtime.InteropServices;using System.Text;using System.Threading;
namespace EnhancedZune.VideoInfo {
 // Fixed public origins only. No cookie jar, credentials, redirects, script execution or TLS overrides.
 internal static class MovieWebTransport {
  internal sealed class Response { internal int Status;internal string ContentType,Location;internal byte[] Bytes; }
  static void Check(CancellationState c){if(c!=null)c.ThrowIfCancellationRequested();}
  static void Success(bool ok){if(!ok)throw new Win32Exception(Marshal.GetLastWin32Error());}
  sealed class RequestLifetime:IDisposable {
   IntPtr handle;readonly object gate=new object();readonly CancellationState cancel;Timer timer;
   internal RequestLifetime(IntPtr value,CancellationState c){handle=value;cancel=c;timer=new Timer(Poll,null,100,100);}
   void Poll(object unused){if(cancel!=null&&cancel.IsCancellationRequested)Close();}
   void Close(){IntPtr h;lock(gate){h=handle;handle=IntPtr.Zero;}if(h!=IntPtr.Zero)WinHttpCloseHandle(h);}
   public void Dispose(){Timer t=timer;timer=null;if(t!=null)t.Dispose();Close();}
  }
  internal static Response Get(string host,string endpoint,int maximumBytes,string accept,CancellationState cancel){
   if(host!="www.themoviedb.org"&&host!="image.tmdb.org"&&host!="static.tvmaze.com")throw new ArgumentException("Unsupported public origin.");
   if(String.IsNullOrEmpty(endpoint)||endpoint[0]!='/'||endpoint.IndexOfAny(new char[]{'\r','\n','\0'})>=0)throw new ArgumentException("Invalid public path.");
   Check(cancel);IntPtr session=IntPtr.Zero,connection=IntPtr.Zero;RequestLifetime request=null;
   try {
    session=WinHttpOpen("EnhancedZune-FindVideoInfo/0.2 (public metadata)",0,null,null,0);if(session==IntPtr.Zero)throw new Win32Exception();
    Success(WinHttpSetTimeouts(session,5000,5000,5000,7000));connection=WinHttpConnect(session,host,443,0);if(connection==IntPtr.Zero)throw new Win32Exception();
    IntPtr h=WinHttpOpenRequest(connection,"GET",endpoint,null,null,IntPtr.Zero,0x00800000);if(h==IntPtr.Zero)throw new Win32Exception();request=new RequestLifetime(h,cancel);
    uint redirects=0;Success(WinHttpSetOption(h,88,ref redirects,4));uint autoLogon=2;Success(WinHttpSetOption(h,77,ref autoLogon,4));uint disableCookies=1;Success(WinHttpSetOption(h,63,ref disableCookies,4));
    Check(cancel);Success(WinHttpSendRequest(h,"Accept: "+accept+"\r\n",0xFFFFFFFF,IntPtr.Zero,0,0,UIntPtr.Zero));Success(WinHttpReceiveResponse(h,IntPtr.Zero));
    uint status=0,length=4,index=0;Success(WinHttpQueryHeaders(h,19|0x20000000,null,ref status,ref length,ref index));Response result=new Response();result.Status=(int)status;
    StringBuilder content=new StringBuilder(256);uint bytes=512;index=0;if(WinHttpQueryHeadersText(h,1,null,content,ref bytes,ref index))result.ContentType=content.ToString();
    StringBuilder location=new StringBuilder(4096);uint locationBytes=8192;index=0;if(WinHttpQueryHeadersText(h,33,null,location,ref locationBytes,ref index))result.Location=location.ToString();
    if(result.Status!=200)return result;
    using(MemoryStream data=new MemoryStream()){byte[] block=new byte[32768];for(;;){Check(cancel);uint got;Success(WinHttpReadData(h,block,(uint)block.Length,out got));if(got==0)break;if(data.Length+got>maximumBytes)throw new IOException("Public response is too large.");data.Write(block,0,(int)got);}result.Bytes=data.ToArray();}
    Check(cancel);return result;
   }catch(Win32Exception){Check(cancel);throw;}finally{if(request!=null)request.Dispose();if(connection!=IntPtr.Zero)WinHttpCloseHandle(connection);if(session!=IntPtr.Zero)WinHttpCloseHandle(session);}
  }
  [DllImport("winhttp.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern IntPtr WinHttpOpen(string agent,uint access,string proxy,string bypass,uint flags);
  [DllImport("winhttp.dll",SetLastError=true)]static extern bool WinHttpSetTimeouts(IntPtr h,int resolve,int connect,int send,int receive);
  [DllImport("winhttp.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern IntPtr WinHttpConnect(IntPtr h,string host,ushort port,uint reserved);
  [DllImport("winhttp.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern IntPtr WinHttpOpenRequest(IntPtr h,string verb,string path,string version,string referer,IntPtr accept,uint flags);
  [DllImport("winhttp.dll",SetLastError=true)]static extern bool WinHttpSetOption(IntPtr h,uint option,ref uint value,uint length);
  [DllImport("winhttp.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool WinHttpSendRequest(IntPtr h,string headers,uint length,IntPtr optional,uint optionalLength,uint total,UIntPtr context);
  [DllImport("winhttp.dll",SetLastError=true)]static extern bool WinHttpReceiveResponse(IntPtr h,IntPtr reserved);
  [DllImport("winhttp.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool WinHttpQueryHeaders(IntPtr h,uint level,string name,ref uint value,ref uint length,ref uint index);
  [DllImport("winhttp.dll",EntryPoint="WinHttpQueryHeaders",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool WinHttpQueryHeadersText(IntPtr h,uint level,string name,StringBuilder value,ref uint length,ref uint index);
  [DllImport("winhttp.dll",SetLastError=true)]static extern bool WinHttpReadData(IntPtr h,byte[] data,uint length,out uint read);
  [DllImport("winhttp.dll",SetLastError=true)]static extern bool WinHttpCloseHandle(IntPtr h);
 }
}
