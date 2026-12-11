using System.Security.Cryptography;
using System.Diagnostics.CodeAnalysis;
using FFmpeg.AutoGen;
namespace Zune.SmartDj.Host;

public static class FfmpegAnalysisRuntime
{
    public const string ExtractionProfile="bliss-v2;ffmpeg7-native-EEEFFD6E-F75AEB4C-370061A3-0B3D3411;autogen7-D1FCEFA8;swr-default-mono22050-f32le;continuous-full-source;unnormalized-unclipped;v1";
    public const string WorkerSha256="7D029AB249A4B842BFAB49EE5A26FD5BE63449E345EB05F34512B7B74A18EC1D";
    private static readonly object gate=new();
    private static string? initializedPath;
    public static IReadOnlyDictionary<string,string> NativePins {get;}=new Dictionary<string,string>
    {
        ["avcodec-61.dll"]="EEEFFD6EEFD0E7B01093E3506BD03570A537DE70479FC937DFE1C660000A9262",
        ["avformat-61.dll"]="F75AEB4CDC4981C3E6789E32EDCED5C7D96F39458A4235E4435AC2AE93912D5B",
        ["avutil-59.dll"]="370061A35C391476F26F27E2D2A69CDB9996477C79F39DF4B7CCF0CF94FDEDAE",
        ["swresample-5.dll"]="0B3D341125A6920AF92531468AB352EE9EB041E0E93C657F94BFD1F4768865EF"
    };
    [UnconditionalSuppressMessage("SingleFile","IL3000",Justification="Pinned FFmpeg.AutoGen is explicitly excluded from the bundle and must remain an external replaceable DLL; the published production handshake verifies its actual file hash.")]
    public static void Initialize(string nativeDirectory)
    {
        string full=Path.GetFullPath(nativeDirectory);
        lock(gate)
        {
            if(initializedPath is not null)
            {
                if(!full.Equals(initializedPath,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("FFmpeg analysis runtime already fixed to another directory.");
                return;
            }
            foreach(var pin in NativePins)
                if(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(full,pin.Key))))!=pin.Value)throw new InvalidDataException("FFmpeg native pin mismatch: "+pin.Key);
            string managed=typeof(ffmpeg).Assembly.Location;
            if(string.IsNullOrWhiteSpace(managed))throw new InvalidDataException("FFmpeg.AutoGen must remain an external replaceable assembly.");
            if(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(managed)))!="D1FCEFA8052BD5894F0DDFC72DC6C4BD3ED90C38B4ED1BD666496262BBD6120E")
                throw new InvalidDataException("FFmpeg.AutoGen pin mismatch.");
            ffmpeg.RootPath=full;ffmpeg.av_log_set_level(ffmpeg.AV_LOG_ERROR);
            if((ffmpeg.avcodec_version()>>16)!=61||(ffmpeg.avformat_version()>>16)!=61||(ffmpeg.avutil_version()>>16)!=59||(ffmpeg.swresample_version()>>16)!=5)
                throw new NotSupportedException("Qualified FFmpeg7 analysis ABI required.");
            initializedPath=full;
        }
    }
}
