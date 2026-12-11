using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
namespace Zune.SmartDj.Host;

// Whole-track analysis, one worker at a time. This is a process resource bound,
// not an audio-duration cutoff: no shortened PCM or partial vector is published.
public sealed class AnalysisWorkerBudget : IDisposable
{
    private readonly List<(Process Process,SafeFileHandle Job)> jobs=new();
    private bool disposed;
    public long CurrentLimitBytes {get;private set;}
    private AnalysisWorkerBudget() {CurrentLimitBytes=AvailableLimit();}
    public static AnalysisWorkerBudget FromAvailableMemory()
    {
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException("Windows worker job required.");
        return new();
    }
    private static long AvailableLimit()
    {
        MemoryStatus memory=new();memory.Length=(uint)Marshal.SizeOf<MemoryStatus>();
        if(!GlobalMemoryStatusEx(ref memory))throw new Win32Exception(Marshal.GetLastWin32Error());
        return Math.Clamp(checked((long)(memory.AvailablePhysical/4)),128L*1024*1024,2L*1024*1024*1024);
    }
    public void ConfigureWorker(Process process)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        // Canceled workers may have had their Process object disposed before its
        // exit callback. Retire those owned jobs on the next worker start.
        for(int i=jobs.Count-1;i>=0;i--)
        {
            bool ended;try{ended=jobs[i].Process.HasExited;}catch(InvalidOperationException){ended=true;}
            if(ended){jobs[i].Job.Dispose();jobs.RemoveAt(i);}
        }
        long bytes=AvailableLimit();
        SafeFileHandle job=CreateJobObject(IntPtr.Zero,null);
        if(job.IsInvalid){job.Dispose();throw new Win32Exception(Marshal.GetLastWin32Error());}
        try
        {
            Extended info=new();info.Basic.Flags=0x2000|0x100;info.ProcessMemory=(nuint)bytes;
            if(!SetInformationJobObject(job,9,ref info,(uint)Marshal.SizeOf<Extended>()))throw new Win32Exception(Marshal.GetLastWin32Error());
            if(!AssignProcessToJobObject(job,process.Handle))throw new Win32Exception(Marshal.GetLastWin32Error());
            jobs.Add((process,job));CurrentLimitBytes=bytes;
        }
        catch {job.Dispose();throw;}
    }
    public void Dispose()
    {if(disposed)return;disposed=true;foreach(var item in jobs)item.Job.Dispose();jobs.Clear();}
    [StructLayout(LayoutKind.Sequential)] private struct MemoryStatus
    {public uint Length,Load;public ulong TotalPhysical,AvailablePhysical,TotalPageFile,AvailablePageFile,TotalVirtual,AvailableVirtual,AvailableExtendedVirtual;}
    [StructLayout(LayoutKind.Sequential)] private struct Basic
    {public long ProcessTime,JobTime;public uint Flags;public nuint MinWorking,MaxWorking;public uint ActiveLimit;public nuint Affinity;public uint Priority,Scheduling;}
    [StructLayout(LayoutKind.Sequential)] private struct Io
    {public ulong ReadOps,WriteOps,OtherOps,ReadBytes,WriteBytes,OtherBytes;}
    [StructLayout(LayoutKind.Sequential)] private struct Extended
    {public Basic Basic;public Io Io;public nuint ProcessMemory,JobMemory,PeakProcess,PeakJob;}
    [DllImport("kernel32.dll",SetLastError=true)] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] private static extern SafeFileHandle CreateJobObject(IntPtr attributes,string? name);
    [DllImport("kernel32.dll",SetLastError=true)] private static extern bool SetInformationJobObject(SafeFileHandle job,int infoClass,ref Extended info,uint size);
    [DllImport("kernel32.dll",SetLastError=true)] private static extern bool AssignProcessToJobObject(SafeFileHandle job,IntPtr process);
}
