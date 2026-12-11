using System.Globalization;using System.Text;
namespace EnhancedZune.AlbumInfo.Worker;
internal static class RuntimeProtocol
{
 internal static async Task<byte[]> Read(CachedReadClient client,Uri uri,CancellationToken cancel=default,bool selectedDetails=false){var result=await client.Read(uri,TimeSpan.FromDays(7),cancel:cancel,selectedDetails:selectedDetails);if(result.Status!=200)throw new IOException(result.Error??("Metadata status "+result.Status));return result.Body;}
 internal static async Task<byte[]> ReadPost(CachedReadClient client,Uri uri,byte[] body,Func<byte[],byte[]> filter,CancellationToken cancel=default,bool selectedDetails=false){var result=await client.ReadPost(uri,body,TimeSpan.FromDays(7),filter,cancel,selectedDetails);if(result.Status!=200)throw new IOException(result.Error??("Catalog metadata status "+result.Status));return result.Body;}
 internal static async Task<byte[]> Execute(CachedReadClient client,MetadataService service,string kind,string value,int offset){if(kind=="COVER"){if(offset!=0)throw new ArgumentException("Cover write offset must be zero.");return CoverWrite.Execute(value);}if(kind=="PINIMAGES"){if(offset!=0)throw new ArgumentException("Image pins offset must be zero.");return await client.Images.SetPins(value);}if(value.Length==0||value.Length>2048||offset<0||offset>100000)throw new ArgumentException("Invalid metadata query.");if(kind=="IMAGE"){if(offset!=0)throw new ArgumentException("Cover image offset must be zero.");return await client.Images.Fetch(value);}return await service.Execute(kind,value,offset);}
 internal static async Task Run(string cacheDirectory){
  using var client=new CachedReadClient(cacheDirectory);
  var service=new MetadataService((uri,cancel)=>Read(client,uri,cancel),
   (uri,body,filter,cancel)=>ReadPost(client,uri,body,filter,cancel),
   detailsReader:(uri,cancel)=>Read(client,uri,cancel,selectedDetails:true),
   detailsPost:(uri,body,filter,cancel)=>ReadPost(client,uri,body,filter,cancel,selectedDetails:true));
  string? line;
  while((line=await Console.In.ReadLineAsync())!=null){if(line=="QUIT")break;string id="0",kind="UNKNOWN";try{if(line.Length>196608)throw new ArgumentException("Metadata command is too large.");string[] fields=line.Split('|');if(fields.Length!=4)throw new ArgumentException("Expected four metadata command fields.");kind=fields[0];id=fields[1];if(kind!="PINIMAGES"&&line.Length>16384)throw new ArgumentException("Metadata command is too large.");if(!Int64.TryParse(id,NumberStyles.None,CultureInfo.InvariantCulture,out long parsed)||parsed<0)throw new ArgumentException("Invalid metadata request ID.");byte[] decoded=Convert.FromBase64String(fields[2]);if(kind=="PINIMAGES"&&decoded.Length>131072)throw new ArgumentException("Image pin set exceeds the supported size.");string value=new UTF8Encoding(false,true).GetString(decoded);if(!Int32.TryParse(fields[3],NumberStyles.None,CultureInfo.InvariantCulture,out int offset))throw new ArgumentException("Invalid metadata offset.");byte[] body=await Execute(client,service,kind,value,offset);Console.WriteLine("OK|"+id+"|"+kind+"|"+Convert.ToBase64String(body));}catch(Exception error){Console.WriteLine("FAIL|"+id+"|"+kind+"|"+Convert.ToBase64String(Encoding.UTF8.GetBytes(error.Message)));}await Console.Out.FlushAsync();}
 }
}
