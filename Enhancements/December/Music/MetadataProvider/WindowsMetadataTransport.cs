using System.ComponentModel;using System.Net;using System.Runtime.InteropServices;using System.Text;using Microsoft.Win32.SafeHandles;
namespace EnhancedZune.AlbumInfo.Worker;

// Ordinary Windows HTTP, using the same public identity and TLS validation.
// No browser cookies, credential logon, fingerprint emulation or auto redirects.
internal sealed class WindowsMetadataTransport:IDisposable
{
 const int MaximumBody=2*1024*1024;readonly Handle session;
 internal WindowsMetadataTransport(string userAgent){session=Open(WinHttpOpen(userAgent,0,null,null,0));Check(WinHttpSetTimeouts(session.DangerousGetHandle(),10000,10000,10000,20000),default);}
 static Handle Open(nint value){if(value==0)throw new HttpRequestException("Windows metadata handle could not open.",new Win32Exception(Marshal.GetLastWin32Error()));return new Handle(value);}
 static void Check(bool success,CancellationToken cancel){if(success)return;cancel.ThrowIfCancellationRequested();throw new HttpRequestException("Windows metadata request failed.",new Win32Exception(Marshal.GetLastWin32Error()));}
 internal async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancel){using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancel);deadline.CancelAfter(TimeSpan.FromSeconds(20));return await Task.Run(()=>Send(request,deadline.Token),deadline.Token);}
 HttpResponseMessage Send(HttpRequestMessage input,CancellationToken cancel){
  cancel.ThrowIfCancellationRequested();Uri uri=input.RequestUri!;if(uri.Scheme!="https"||uri.Host!="genius.com"||!uri.IsDefaultPort||uri.UserInfo.Length>0)throw new ArgumentException("Unsupported Windows metadata source.");
  using var connection=Open(WinHttpConnect(session.DangerousGetHandle(),uri.Host,(ushort)uri.Port,0));cancel.ThrowIfCancellationRequested();using var request=Open(WinHttpOpenRequest(connection.DangerousGetHandle(),"GET",uri.PathAndQuery,null,0,0,0x00800000));nint raw=request.DangerousGetHandle();using var cancellation=cancel.Register(request.Dispose);
  uint disabled=1|2|4,neverLogon=2;Check(WinHttpSetOption(raw,63,ref disabled,4),cancel);Check(WinHttpSetOption(raw,77,ref neverLogon,4),cancel);
  string headers=String.Join("\r\n",input.Headers.Where(pair=>!pair.Key.Equals("User-Agent",StringComparison.OrdinalIgnoreCase)).Select(pair=>pair.Key+": "+String.Join(", ",pair.Value)))+"\r\n";Check(WinHttpSendRequest(raw,headers,(uint)headers.Length,0,0,0,0),cancel);Check(WinHttpReceiveResponse(raw,0),cancel);
  uint length=4,index=0;Check(WinHttpQueryStatus(raw,19|0x20000000,null,out uint status,ref length,ref index),cancel);
  uint headerBytes=0;index=0;WinHttpQueryHeaders(raw,22,null,null,ref headerBytes,ref index);if(headerBytes==0||headerBytes>64*1024)throw new InvalidDataException("Windows metadata headers exceed the supported size.");var headerText=new StringBuilder(checked((int)headerBytes/2));index=0;Check(WinHttpQueryHeaders(raw,22,null,headerText,ref headerBytes,ref index),cancel);
  byte[] bytes=Array.Empty<byte>();if(status==200){using var body=new MemoryStream();byte[] block=new byte[8192];while(true){cancel.ThrowIfCancellationRequested();Check(WinHttpReadData(raw,block,(uint)block.Length,out uint read),cancel);if(read==0)break;if(body.Length+read>MaximumBody)throw new InvalidDataException("Metadata response exceeds the supported size.");body.Write(block,0,(int)read);}bytes=body.ToArray();}
  var response=new HttpResponseMessage((HttpStatusCode)status){Content=new ByteArrayContent(bytes),RequestMessage=input};foreach(string line in headerText.ToString().Split("\r\n",StringSplitOptions.RemoveEmptyEntries)){int colon=line.IndexOf(':');if(colon<=0)continue;string name=line[..colon],value=line[(colon+1)..].Trim();if(!response.Headers.TryAddWithoutValidation(name,value))response.Content.Headers.TryAddWithoutValidation(name,value);}return response;
 }
 public void Dispose()=>session.Dispose();
 sealed class Handle:SafeHandleZeroOrMinusOneIsInvalid{internal Handle(nint value):base(true){SetHandle(value);}protected override bool ReleaseHandle()=>WinHttpCloseHandle(handle);}
 [DllImport("winhttp.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern nint WinHttpOpen(string agent,uint access,string? proxy,string? bypass,uint flags);
 [DllImport("winhttp.dll",SetLastError=true)]static extern bool WinHttpSetTimeouts(nint session,int resolve,int connect,int send,int receive);
 [DllImport("winhttp.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern nint WinHttpConnect(nint session,string server,ushort port,uint reserved);
 [DllImport("winhttp.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern nint WinHttpOpenRequest(nint connect,string method,string path,string? version,nint referrer,nint accept,uint flags);
 [DllImport("winhttp.dll",SetLastError=true)]static extern bool WinHttpSetOption(nint request,uint option,ref uint value,uint bytes);
 [DllImport("winhttp.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool WinHttpSendRequest(nint request,string headers,uint characters,nint optional,uint optionalBytes,uint totalBytes,nuint context);
 [DllImport("winhttp.dll",SetLastError=true)]static extern bool WinHttpReceiveResponse(nint request,nint reserved);
 [DllImport("winhttp.dll",EntryPoint="WinHttpQueryHeaders",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool WinHttpQueryStatus(nint request,uint info,string? name,out uint value,ref uint bytes,ref uint index);
 [DllImport("winhttp.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool WinHttpQueryHeaders(nint request,uint info,string? name,StringBuilder? buffer,ref uint bytes,ref uint index);
 [DllImport("winhttp.dll",SetLastError=true)]static extern bool WinHttpReadData(nint request,[Out]byte[] buffer,uint count,out uint read);
 [DllImport("winhttp.dll")]static extern bool WinHttpCloseHandle(nint handle);
}
