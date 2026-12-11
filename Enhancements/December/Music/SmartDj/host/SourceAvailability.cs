using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
namespace Zune.SmartDj.Host;

// Analysis is background/source inspection, never the explicit Play exception.
public sealed class SourceUnavailableException : Exception
{
    public string SourcePath {get;}
    public SourceUnavailableException(string path):base("source_unavailable_waiting_for_local"){SourcePath=path;}
}
public interface IAnalysisSourceAvailability { void EnsureAvailable(string path); }
public sealed class WindowsAnalysisSourceAvailability : IAnalysisSourceAvailability
{
    public static readonly WindowsAnalysisSourceAvailability Default=new();
    private readonly Func<bool> enabled;
    public WindowsAnalysisSourceAvailability(Func<bool>? enabled=null)=>this.enabled=enabled??ReadCommittedSetting;
    public static bool ReadCommittedSetting()
    {
        if(!OperatingSystem.IsWindows())return true;
        try {using var key=Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Zune\CollectionDownloadPolicy",false);return key?.GetValue("PreventAutomaticDownloads") is not int value||value!=0;}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or System.Security.SecurityException){return true;}
    }
    public void EnsureAvailable(string path)
    {
        if(enabled()&&AnalysisMustDefer(path))throw new SourceUnavailableException(path);
    }
    public readonly record struct Evidence(uint Attributes,uint Tag,uint State,bool CloudInfoValid,long OnDisk,long Validated,ulong Bytes,bool IdentityValid=false);
    public static bool Permitted(Evidence e)
    {
        if((e.Attributes&(0x10u|0x1000u|0x40000u|0x400000u))!=0)return false;
        bool tagged=(e.Attributes&0x400u)!=0&&(e.Tag&0xffff0fffu)==0x9000001au;
        if(!tagged&&!e.IdentityValid)return (e.Attributes&0x400u)==0&&e.Tag==0;
        return (!tagged||(e.State!=uint.MaxValue&&(e.State&1)!=0&&(e.State&0x30)==0&&(e.State&~0x3fu)==0))&&
            e.CloudInfoValid&&e.OnDisk>=0&&e.Validated>=0&&(ulong)e.OnDisk>=e.Bytes;
    }
    // Only a positively identified cloud placeholder can become cloud-deferred.
    // Ordinary local sources take no extra source handle; their existing open/hash
    // reports missing/access/media errors. Unknown noncloud reparses keep that path.
    public static bool ShouldDeferAnalysis(Evidence evidence,bool knownCloudConfirmed)
        =>knownCloudConfirmed&&(evidence.IdentityValid||((evidence.Attributes&0x400u)!=0&&(evidence.Tag&0xffff0fffu)==0x9000001au))&&!Permitted(evidence);
    public static bool AnalysisMustDefer(string path)
    {
        if(!OperatingSystem.IsWindows())return false;
        bool knownCloud=false;
        try
        {
            uint initial=GetFileAttributesW(path);
            if(initial==uint.MaxValue||(initial&0x10u)!=0||(initial&(0x400u|0x1000u|0x40000u|0x400000u))==0)return false;
            using var file=CreateFileW(path,0x80,7,IntPtr.Zero,3,0x00200000|0x00100000,IntPtr.Zero);
            if(file.IsInvalid||!GetFileInformationByHandleEx(file,9,out var tag,8))return false;
            bool tagged=(tag.Attributes&0x400u)!=0&&(tag.Tag&0xffff0fffu)==0x9000001au;
            if(!tagged&&((initial|tag.Attributes)&(0x1000u|0x40000u|0x400000u))==0)return false;
            knownCloud=tagged;
            if(!GetFileInformationByHandle(file,out var held))return knownCloud;
            uint attributes=initial|tag.Attributes|held.Attributes;
            var evidence=new Evidence(attributes,tag.Tag,0,false,0,0,((ulong)held.SizeHigh<<32)|held.SizeLow);
            if(tagged&&(attributes&(0x10u|0x1000u|0x40000u|0x400000u))!=0)return true;
            if(cloud.Value is not CloudApi cf)return knownCloud;
            if(tagged)
            {
                uint state=cf.State(attributes,tag.Tag);
                if(state==uint.MaxValue||(state&1)==0||(state&0x30)!=0||(state&~0x3fu)!=0)return true;
                evidence=evidence with{State=state};
            }
            // READ_ATTRIBUTES only: successful CF metadata identifies tagless
            // placeholders without opening data or treating every offline file as cloud.
            var buffer=new byte[8192];
            if(cf.Info(file,1,buffer,(uint)buffer.Length,out uint returned)!=0)return knownCloud;
            knownCloud=true;
            if(returned<60||returned>buffer.Length)return true;
            uint identityLength=BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(56));
            if(identityLength>returned-60)return true;
            ulong fileId=BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(40));
            if(fileId!=(((ulong)held.IndexHigh<<32)|held.IndexLow))return true;
            if(GetFileAttributesW(path)!=initial||!GetFileInformationByHandle(file,out var after)||after.Attributes!=held.Attributes||after.SizeHigh!=held.SizeHigh||after.SizeLow!=held.SizeLow||after.Write.High!=held.Write.High||after.Write.Low!=held.Write.Low)return true;
            evidence=evidence with{IdentityValid=true,CloudInfoValid=true,OnDisk=BinaryPrimitives.ReadInt64LittleEndian(buffer),Validated=BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(8))};
            return ShouldDeferAnalysis(evidence,true);
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException){return knownCloud;}
    }
    [StructLayout(LayoutKind.Sequential)] private struct FileTime {public uint Low,High;}
    [StructLayout(LayoutKind.Sequential)] private struct FileInfo {public uint Attributes;public FileTime Creation,Access,Write;public uint Volume,SizeHigh,SizeLow,Links,IndexHigh,IndexLow;}
    [StructLayout(LayoutKind.Sequential)] private struct TagInfo {public uint Attributes,Tag;}
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern uint GetFileAttributesW(string path);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle file,out FileInfo info);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle file,int kind,out TagInfo info,uint bytes);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint StateFn(uint attributes,uint tag);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int InfoFn(SafeFileHandle file,int kind,[Out]byte[] buffer,uint bytes,out uint returned);
    private sealed record CloudApi(IntPtr Module,StateFn State,InfoFn Info);
    private static readonly Lazy<CloudApi?> cloud=new(LoadCloud);
    private static CloudApi? LoadCloud()
    {
        if(!OperatingSystem.IsWindows()||!NativeLibrary.TryLoad("cldapi.dll",typeof(WindowsAnalysisSourceAvailability).Assembly,DllImportSearchPath.System32,out var module))return null;
        if(NativeLibrary.TryGetExport(module,"CfGetPlaceholderStateFromAttributeTag",out var state)&&NativeLibrary.TryGetExport(module,"CfGetPlaceholderInfo",out var info))
            return new(module,Marshal.GetDelegateForFunctionPointer<StateFn>(state),Marshal.GetDelegateForFunctionPointer<InfoFn>(info));
        NativeLibrary.Free(module);return null;
    }
    public static bool MetadataAvailable(string path)
    {
        if(!OperatingSystem.IsWindows())return false;
        try
        {
            uint initial=GetFileAttributesW(path);if(initial==uint.MaxValue||(initial&(0x10u|0x1000u|0x40000u|0x400000u))!=0)return false;
            // READ_ATTRIBUTES only; no FileStream/read/hash/decoder is entered here.
            using var file=CreateFileW(path,0x80,7,IntPtr.Zero,3,0x00200000|0x00100000,IntPtr.Zero);
            if(file.IsInvalid||!GetFileInformationByHandle(file,out var info)||!GetFileInformationByHandleEx(file,9,out var tag,8))return false;
            uint attributes=initial|info.Attributes|tag.Attributes;ulong bytes=((ulong)info.SizeHigh<<32)|info.SizeLow;
            var e=new Evidence(attributes,tag.Tag,0,false,0,0,bytes);
            if((attributes&0x400u)==0)return Permitted(e);
            if((attributes&(0x10u|0x1000u|0x40000u|0x400000u))!=0||(tag.Tag&0xffff0fffu)!=0x9000001au||cloud.Value is not CloudApi cf)return false;
            uint state=cf.State(attributes,tag.Tag);if(state==uint.MaxValue||(state&1)==0||(state&0x30)!=0||(state&~0x3fu)!=0)return false;
            var buffer=new byte[8192];if(cf.Info(file,1,buffer,(uint)buffer.Length,out uint returned)!=0||returned<60||returned>buffer.Length)return false;
            uint identityLength=BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(56));if(identityLength>returned-60)return false;
            ulong fileId=BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(40));if(fileId!=(((ulong)info.IndexHigh<<32)|info.IndexLow))return false;
            e=e with{State=state,CloudInfoValid=true,OnDisk=BinaryPrimitives.ReadInt64LittleEndian(buffer),Validated=BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(8))};
            return Permitted(e);
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException or DllNotFoundException or EntryPointNotFoundException){return false;}
    }
}
