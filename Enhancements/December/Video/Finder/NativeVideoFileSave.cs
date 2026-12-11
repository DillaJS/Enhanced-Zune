using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace EnhancedZune.VideoInfo
{
    internal static class NativeVideoFileSave
    {
        internal static readonly string Program = Path.GetDirectoryName(typeof(NativeVideoFileSave).Assembly.Location);
        internal static readonly string Worker = Path.Combine(Program,
            @"EnhancedVideo\Metadata\EnhancedZuneVideoTagWorker.exe");

        const string Library = "ZuneVideoRecognitionNative.dll";
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate int Resolve(int mediaId, out int fileId, [MarshalAs(UnmanagedType.BStr)] out string path);
        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
        delegate int Begin(int mediaId, int fileId, [MarshalAs(UnmanagedType.LPWStr)] string path, out long ticket);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        delegate int End(long ticket, int committed);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern uint GetModuleFileName(IntPtr module, StringBuilder path, uint size);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
        static extern IntPtr GetProcAddress(IntPtr module, string name);

        static Resolve resolve;
        static Begin begin;
        static End end;

        static bool Load()
        {
            if (resolve != null) return true;
            IntPtr module = GetModuleHandle(Library);
            if (module == IntPtr.Zero) return false;
            StringBuilder path = new StringBuilder(32768);
            uint length = GetModuleFileName(module, path, (uint)path.Capacity);
            if (length == 0 || length >= (uint)path.Capacity) return false;
            string expected = Path.Combine(Program, @"EnhancedVideo\Recognition\" + Library);
            if (!String.Equals(expected, path.ToString(), StringComparison.OrdinalIgnoreCase)) return false;
            IntPtr resolveSymbol = GetProcAddress(module, "ZuneRecognition_ResolveVideoFile");
            IntPtr beginSymbol = GetProcAddress(module, "ZuneRecognition_BeginVideoFileSave");
            IntPtr endSymbol = GetProcAddress(module, "ZuneRecognition_EndVideoFileSave");
            if (resolveSymbol == IntPtr.Zero || beginSymbol == IntPtr.Zero || endSymbol == IntPtr.Zero) return false;
            begin = (Begin)Marshal.GetDelegateForFunctionPointer(beginSymbol, typeof(Begin));
            end = (End)Marshal.GetDelegateForFunctionPointer(endSymbol, typeof(End));
            resolve = (Resolve)Marshal.GetDelegateForFunctionPointer(resolveSymbol, typeof(Resolve));
            return true;
        }

        internal static bool TryResolveLocalFile(int mediaId, out int fileId, out string localPath)
        {
            string failure;
            return TryResolveLocalFile(mediaId, out fileId, out localPath, out failure);
        }

        static bool TryResolveLocalFile(int mediaId, out int fileId, out string localPath, out string failure)
        {
            fileId = 0;
            localPath = null;
            failure = null;
            if (mediaId <= 0 || !Load())
            {
                failure = "Zune could not look up the Collection's video file.";
                return false;
            }
            string source;
            int status = resolve(mediaId, out fileId, out source);
            if (status != 0 || fileId <= 0)
            {
                failure = status == 1 ? "Zune could not identify a single file linked to this video." :
                    "Zune could not look up the Collection's video file.";
                return false;
            }
            Uri file;
            if (!Uri.TryCreate(source, UriKind.Absolute, out file) || !file.IsFile || file.IsUnc)
            {
                if (file != null && file.IsFile) localPath = file.LocalPath;
                failure = "Writing video tags requires a file on a local drive.";
                return false;
            }
            localPath = file.LocalPath;
            return true;
        }

        internal static string BeginSave(int mediaId, out string localPath, out long ticket)
        {
            ticket = 0;
            int fileId;
            string failure;
            if (!TryResolveLocalFile(mediaId, out fileId, out localPath, out failure)) return failure;
            if (!File.Exists(Worker)) return "The video file tag writer is unavailable.";
            string extension = Path.GetExtension(localPath).ToLowerInvariant();
            if (extension != ".mp4" && extension != ".m4v" && extension != ".mkv" &&
                extension != ".wmv" && extension != ".asf" && extension != ".avi")
                return "This video file format has no supported tag writer.";
            if (localPath.Length >= 260) return "The file path is too long for video tag writing.";
            if (begin(mediaId, fileId, localPath, out ticket) != 0 || ticket == 0)
                return "Zune could not prepare this file for writing. Its link to the Collection could not be confirmed.";
            return null;
        }

        internal static bool EndSave(long ticket, bool committed)
        {
            return ticket != 0 && end != null && end(ticket, committed ? 1 : 0) == 0;
        }
    }
}
