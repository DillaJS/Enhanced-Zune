using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Iris;
using Microsoft.Zune.Configuration;
using Microsoft.Zune.Shell;
using Microsoft.Zune.Util;
using MicrosoftZuneInterop;
using MicrosoftZuneLibrary;

namespace EnhancedZune.LightMode
{
    public static class LibraryScan
    {
        private const string RecognitionModule = "ZuneVideoRecognitionNative.dll";
        private const string ScannerModule = "ZuneLightModeScanNative.dll";

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string name);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string path);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFileAttributes(string path);

        [DllImport("ole32.dll")]
        private static extern int CoInitializeEx(IntPtr reserved, uint model);

        [DllImport("ole32.dll")]
        private static extern void CoUninitialize();

        [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
        private delegate int IsExcluded([MarshalAs(UnmanagedType.LPWStr)] string path, int mediaType);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int ManualScanScope(int enter);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int ConfigureScanner(int disableAutomaticScans);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int ScanSourcesReady();

        [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
        private delegate int ReconcileMissing([MarshalAs(UnmanagedType.LPWStr)] string folder,
            [MarshalAs(UnmanagedType.LPWStr)] string path, int mediaType);

        private static readonly object InitializationGate = new object();
        private static readonly object ScanGate = new object();
        private static readonly BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
        private static readonly FieldInfo ShutdownFlag = typeof(ZuneLibrary).GetField("s_fShutdown", PrivateStatic);
        private static readonly FieldInfo ShutdownLock = typeof(ZuneLibrary).GetField("m_shutdownLock", PrivateStatic);
        private static long latestFolderCommit;
        private static ConfigureScanner configure;
        private static IntPtr scannerModule;
        private static bool initialized;

        public static void Initialize()
        {
            lock (InitializationGate)
            {
                if (initialized)
                    return;
                if (configure == null)
                {
                    string directory = Path.GetDirectoryName(typeof(LibraryScan).Assembly.Location);
                    if (String.IsNullOrEmpty(directory))
                        return;
                    if (scannerModule == IntPtr.Zero)
                        scannerModule = LoadLibrary(Path.Combine(directory, ScannerModule));
                    if (scannerModule == IntPtr.Zero)
                        return;
                    IntPtr target = GetProcAddress(scannerModule, "ZuneLightMode_ConfigureScan");
                    if (target == IntPtr.Zero)
                        return;
                    configure = (ConfigureScanner)Marshal.GetDelegateForFunctionPointer(target, typeof(ConfigureScanner));
                }
                if (configure(Options.AutomaticLibraryScansDisabled ? 1 : 0) != 0)
                    return;
                initialized = true;
                Options.Changed += delegate { RefreshAutomaticScanPolicy(); };
            }
        }

        public static bool IsAvailable
        {
            get
            {
                lock (InitializationGate)
                    return initialized;
            }
        }

        public static void EnsureAvailable()
        {
            if (!IsAvailable)
                Initialize();
            if (!IsAvailable)
                throw new InvalidOperationException("Zune’s folder scan controls aren’t ready.");
        }

        internal static void RefreshAutomaticScanPolicy()
        {
            lock (InitializationGate)
            {
                if (!initialized)
                {
                    Initialize();
                    return;
                }
                configure(Options.AutomaticLibraryScansDisabled ? 1 : 0);
            }
        }

        public static string[] GetFolders(int mediaType)
        {
            var configuration = ClientConfiguration.Groveler;
            var folders = new List<string>();
            switch ((EMediaTypes)mediaType)
            {
                case EMediaTypes.eMediaTypeAudio:
                    AddRoots(folders, configuration.MonitoredAudioFolders, configuration.RipDirectory);
                    break;
                case EMediaTypes.eMediaTypeImage:
                    AddRoots(folders, configuration.MonitoredPhotoFolders, configuration.PhotoMediaFolder);
                    break;
                case EMediaTypes.eMediaTypeVideo:
                    AddRoots(folders, configuration.MonitoredVideoFolders, configuration.VideoMediaFolder);
                    break;
                case EMediaTypes.eMediaTypePodcastEpisode:
                    AddRoots(folders, configuration.MonitoredPodcastFolders, configuration.PodcastMediaFolder);
                    break;
                default:
                    throw new ArgumentOutOfRangeException("mediaType");
            }
            return folders.ToArray();
        }

        public static bool IsIncluded(int mediaType, string folder)
        {
            return IsIncluded(GetFolders(mediaType), Normalize(folder));
        }

        public static void AddFolder(int mediaType, string folder)
        {
            EnsureAvailable();
            string path = Normalize(folder);
            string[] roots = GetFolders(mediaType);
            EnsureNotExcluded(mediaType, path);
            if (IsIncluded(roots, path))
                return;

            ZuneLibrary library = RequireLibrary();
            if (!library.CanAddFromFolder(path))
                throw new InvalidOperationException("Zune can’t include the selected folder.");

            Interlocked.Exchange(ref latestFolderCommit, DateTime.UtcNow.Ticks);
            var configuration = ClientConfiguration.Groveler;
            if (configuration.LibrarySync != -1)
            {
                var manager = Win7ShellManager.Instance;
                ThrowOnFailure(manager.AddLocationToLibrary(GetLibraryKind(mediaType), false, path),
                    "Windows couldn’t include the selected folder.");
                ThrowOnFailure(manager.SyncLibraryFolders(), "Zune couldn’t refresh its Windows Library folders.");
            }
            else
            {
                switch ((EMediaTypes)mediaType)
                {
                    case EMediaTypes.eMediaTypeAudio:
                        configuration.MonitoredAudioFolders = WithFolder(configuration.MonitoredAudioFolders, path);
                        break;
                    case EMediaTypes.eMediaTypeImage:
                        configuration.MonitoredPhotoFolders = WithFolder(configuration.MonitoredPhotoFolders, path);
                        break;
                    case EMediaTypes.eMediaTypeVideo:
                        configuration.MonitoredVideoFolders = WithFolder(configuration.MonitoredVideoFolders, path);
                        break;
                    case EMediaTypes.eMediaTypePodcastEpisode:
                        configuration.MonitoredPodcastFolders = WithFolder(configuration.MonitoredPodcastFolders, path);
                        break;
                }
            }
            if (!IsIncluded(mediaType, path))
                throw new InvalidOperationException("Zune hasn’t picked up the new folder yet. Try again after it appears in Collection settings.");
        }

        // Accept on the UI thread. Inspect saved rows on a worker, then use Zune's native scan queue.
        public static void Scan(int mediaType, string[] folders)
        {
            Scan(mediaType, folders, null);
        }

        public static void Scan(int mediaType, string[] folders, Action<Exception> failed)
        {
            EnsureAvailable();
            string[] roots = GetFolders(mediaType);
            var requested = new List<string>();
            foreach (string folder in folders ?? roots)
            {
                string path = Normalize(folder);
                if (!IsIncluded(roots, path))
                    throw new InvalidOperationException("This folder is outside the included locations for this media type.");
                if (folders != null)
                    EnsureNotExcluded(mediaType, path);
                else if (IsFolderExcluded(mediaType, path))
                    continue;
                AddScope(requested, path);
            }
            if (requested.Count == 0)
                throw new InvalidOperationException("There are no included folders to scan.");

            if (!ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    int com = CoInitializeEx(IntPtr.Zero, 0);
                    ThrowOnFailure(com, "Zune couldn’t initialize the Collection scan worker.");
                    try
                    {
                        lock (ScanGate)
                            ScanCore(mediaType, requested.ToArray());
                    }
                    finally { CoUninitialize(); }
                }
                catch (Exception error)
                {
                    if (failed != null && !Application.IsShuttingDown)
                        Application.DeferredInvoke(delegate { failed(error); }, null);
                }
            }))
                throw new InvalidOperationException("Zune couldn’t queue the selected scan.");
        }

        public static bool QueueAfterPhotoEdit(ZuneLibrary library, string path, EMediaTypes mediaType)
        {
            if (!Options.AutomaticLibraryScansDisabled)
                return library.AddGrovelerScanDirectory(path, mediaType);
            EnsureAvailable();
            ManualScanScope scope = RequireExport<ManualScanScope>(scannerModule, "ZuneLightMode_ManualScanScope");
            ThrowOnFailure(scope(1), "Zune couldn’t refresh the edited picture folder.");
            try
            {
                return library.AddGrovelerScanDirectory(path, mediaType);
            }
            finally
            {
                scope(0);
            }
        }

        public static void ValidateFolderChoice(int mediaType, string folder)
        {
            EnsureAvailable();
            string path = Normalize(folder);
            EnsureNotExcluded(mediaType, path);
            if (!IsAvailableDirectory(path))
                throw new InvalidOperationException("The selected folder isn’t available.");
        }

        private static void ScanCore(int mediaType, string[] requested)
        {
            if (Application.IsShuttingDown)
                return;
            var active = new List<string>();
            string[] roots = GetFolders(mediaType);
            foreach (string path in requested)
            {
                if (IsIncluded(roots, path) && !IsFolderExcluded(mediaType, path) && IsAvailableDirectory(path))
                    active.Add(path);
            }
            if (active.Count == 0)
                throw new InvalidOperationException("The selected folders aren’t available.");

            object lifecycle = ShutdownLock == null ? null : ShutdownLock.GetValue(null);
            if (lifecycle == null || ShutdownFlag == null)
                throw new InvalidOperationException("Zune’s Collection scan isn’t ready.");
            if (!WaitForScanSources(lifecycle))
                return;
            ZuneLibrary library = RequireLibrary();
            ReconcileSavedPaths(library, lifecycle, mediaType, active.ToArray());
            if (!WaitForScanSources(lifecycle))
                return;

            ManualScanScope scope = RequireExport<ManualScanScope>(scannerModule, "ZuneLightMode_ManualScanScope");
            ThrowOnFailure(scope(1), "Zune couldn’t prepare the selected scan.");
            try
            {
                foreach (string path in active)
                {
                    if (Application.IsShuttingDown)
                        return;
                    if (!IsIncluded(GetFolders(mediaType), path) || IsFolderExcluded(mediaType, path))
                        throw new InvalidOperationException("The included folders changed before Zune could scan " + path + ".");
                    if (!library.AddGrovelerScanDirectory(path, (EMediaTypes)mediaType))
                        throw new InvalidOperationException("Zune couldn’t start scanning " + path + ".");
                }
            }
            finally
            {
                scope(0);
            }
        }

        private static bool WaitForScanSources(object lifecycle)
        {
            ScanSourcesReady ready = RequireExport<ScanSourcesReady>(scannerModule, "ZuneLightMode_ScanSourcesReady");
            Stopwatch wait = Stopwatch.StartNew();
            while (wait.ElapsedMilliseconds < 7000)
            {
                // Native Groveler reconfigures once after its 500 ms debounce when a folder changes.
                long added = Interlocked.Read(ref latestFolderCommit);
                bool notificationSettled = added == 0 ||
                    DateTime.UtcNow.Ticks - added >= TimeSpan.TicksPerMillisecond * 700;
                lock (lifecycle)
                {
                    if (LibraryIsClosing())
                        return false;
                    if (notificationSettled && ready() != 0)
                        return true;
                }
                Thread.Sleep(50);
            }
            throw new InvalidOperationException("Zune is still updating its included folders. Try the scan again shortly.");
        }

        private static void ReconcileSavedPaths(ZuneLibrary library, object lifecycle, int mediaType, string[] roots)
        {
            var known = new List<string>();
            ArrayList musicIds = null;
            lock (lifecycle)
            {
                if (LibraryIsClosing())
                    return;
                using (var context = CreateCollectionQuery())
                using (var query = library.QueryDatabase(GetQueryKind(mediaType), 0, (EQuerySortType)0, 0, context))
                {
                    if (query == null)
                        throw new InvalidOperationException("Zune couldn’t read the saved files for this media type.");
                    if (mediaType == (int)EMediaTypes.eMediaTypeAudio)
                        musicIds = query.GetUniqueIds();
                    else
                        ReadPaths(query, known, mediaType == (int)EMediaTypes.eMediaTypeVideo);
                }
            }
            if (musicIds != null)
            {
                foreach (object id in musicIds)
                {
                    if (!(id is int))
                        continue;
                    lock (lifecycle)
                    {
                        if (LibraryIsClosing())
                            return;
                        using (var match = CreateCollectionQuery())
                        {
                            match.SetValue("MediaId", (int)id);
                            match.SetValue("InLibrary", true);
                            using (var files = library.QueryDatabase(EQueryType.eQueryTypeFilesByTrackId, 0, (EQuerySortType)0, 0, match))
                                if (files != null)
                                    ReadPaths(files, known, false);
                        }
                    }
                }
            }

            ReconcileMissing reconcile = RequireExport<ReconcileMissing>(scannerModule, "ZuneLightMode_ReconcileMissingFile");
            var seen = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in known)
            {
                if (Application.IsShuttingDown)
                    return;
                string path = SavedPath(raw);
                if (path == null || !IsIncluded(roots, path) || seen.ContainsKey(path))
                    continue;
                seen.Add(path, true);
                uint attributes = GetFileAttributes(path);
                int error = Marshal.GetLastWin32Error();
                if (attributes != UInt32.MaxValue || (error != 2 && error != 3))
                    continue;
                string accessibleRoot = null;
                foreach (string root in roots)
                    if (Within(root, path) && CanReconcilePath(root, path))
                    {
                        accessibleRoot = root;
                        break;
                    }
                if (accessibleRoot == null || !IsIncluded(GetFolders(mediaType), path) || IsFolderExcluded(mediaType, path))
                    continue;

                int result = 0;
                const int Busy = unchecked((int)0x800700AA);
                for (int attempt = 0; attempt < 4; ++attempt)
                {
                    lock (lifecycle)
                    {
                        if (LibraryIsClosing())
                            return;
                        result = reconcile(accessibleRoot, path, mediaType);
                    }
                    if (result != Busy)
                        break;
                    Thread.Sleep(100);
                }
                ThrowOnFailure(result, "Zune couldn’t refresh a missing file.");
            }
        }

        private static QueryPropertyBag CreateCollectionQuery()
        {
            var context = new QueryPropertyBag();
            context.SetValue("UserId", 1);
            context.SetValue("DeviceId", 1);
            context.SetValue("RuleTypeId", 0);
            context.SetValue("QueryView", 0);
            return context;
        }

        private static bool LibraryIsClosing()
        {
            return Application.IsShuttingDown || (bool)ShutdownFlag.GetValue(null);
        }

        private static bool IsAvailableDirectory(string path)
        {
            const uint PendingData = 0x00001000 | 0x00040000 | 0x00400000; // Offline and both recall indicators.
            uint attributes = GetFileAttributes(path);
            return attributes != UInt32.MaxValue && (attributes & 0x10) != 0 && (attributes & PendingData) == 0;
        }

        private static bool CanReconcilePath(string root, string path)
        {
            if (!IsAvailableDirectory(root))
                return false;

            // An absent descendant may be in a removed subfolder. A present
            // reparse directory before reaching the root can instead be a disconnected junction.
            for (string parent = Path.GetDirectoryName(path);
                parent != null && !SamePath(parent, root); parent = Path.GetDirectoryName(parent))
            {
                uint attributes = GetFileAttributes(parent);
                int error = Marshal.GetLastWin32Error();
                if (attributes == UInt32.MaxValue)
                {
                    if (error != 2 && error != 3)
                        return false;
                }
                else if ((attributes & (0x1000 | 0x40000 | 0x400000 | 0x400)) != 0)
                {
                    return false;
                }
            }
            return true;
        }

        private static void ReadPaths(ZuneQueryList query, List<string> paths, bool readVideoFileParts)
        {
            char[] invalidFileNameChars = readVideoFileParts ? Path.GetInvalidFileNameChars() : null;
            int count = query.Count;
            for (uint index = 0; index < count; index++)
            {
                string path = query.GetFieldValue(index, typeof(string), (uint)SchemaMap.kiIndex_SourceURL, null) as string;
                if (String.IsNullOrEmpty(path))
                    path = query.GetFieldValue(index, typeof(string), "FileUrl", null) as string;
                if (readVideoFileParts && String.IsNullOrEmpty(path))
                {
                    // The stock list can expose stored filename and folder before it exposes SourceURL.
                    string file = query.GetFieldValue(index, typeof(string), (uint)SchemaMap.kiIndex_FileName, null) as string;
                    if (!String.IsNullOrEmpty(file) && file != "." && file != ".." &&
                        file.IndexOfAny(invalidFileNameChars) < 0)
                    {
                        string folder = query.GetFieldValue(index, typeof(string), (uint)SchemaMap.kiIndex_FolderName, null) as string;
                        if (!String.IsNullOrEmpty(folder))
                        {
                            folder = SavedPath(folder);
                            if (folder != null)
                                path = Path.Combine(folder, file);
                        }
                    }
                }
                if (!String.IsNullOrEmpty(path))
                    paths.Add(path);
            }
        }

        private static string SavedPath(string value)
        {
            Uri uri;
            if (Uri.TryCreate(value, UriKind.Absolute, out uri))
            {
                if (!uri.IsFile)
                    return null;
                value = uri.LocalPath;
            }
            try { return Normalize(value); }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (PathTooLongException) { return null; }
        }

        private static EQueryType GetQueryKind(int mediaType)
        {
            switch ((EMediaTypes)mediaType)
            {
                case EMediaTypes.eMediaTypeAudio: return EQueryType.eQueryTypeAllTracksDetailed;
                case EMediaTypes.eMediaTypeImage: return EQueryType.eQueryTypeAllPhotos;
                case EMediaTypes.eMediaTypeVideo: return EQueryType.eQueryTypeAllVideos;
                case EMediaTypes.eMediaTypePodcastEpisode: return EQueryType.eQueryTypeAllPodcastEpisodes;
                default: throw new ArgumentOutOfRangeException("mediaType");
            }
        }

        private static void AddRoots(List<string> result, IList<string> monitored, string defaultFolder)
        {
            if (monitored != null)
            {
                foreach (string path in monitored)
                    if (!String.IsNullOrEmpty(path))
                        AddCanonical(result, Normalize(path));
            }
            if (!String.IsNullOrEmpty(defaultFolder))
                AddCanonical(result, Normalize(defaultFolder));
        }

        private static List<string> WithFolder(IList<string> monitored, string path)
        {
            var folders = monitored == null ? new List<string>() : new List<string>(monitored);
            folders.Add(path);
            return folders;
        }

        private static void AddCanonical(List<string> folders, string path)
        {
            if (!folders.Exists(delegate(string existing) { return SamePath(existing, path); }))
                folders.Add(path);
        }

        private static void AddScope(List<string> folders, string path)
        {
            if (folders.Exists(delegate(string existing) { return Within(existing, path); }))
                return;
            folders.RemoveAll(delegate(string existing) { return Within(path, existing); });
            folders.Add(path);
        }

        private static bool IsIncluded(string[] roots, string path)
        {
            foreach (string root in roots)
                if (Within(root, path))
                    return true;
            return false;
        }

        private static bool Within(string root, string path)
        {
            if (SamePath(path, root))
                return true;
            string prefix = root.EndsWith("\\", StringComparison.Ordinal) ? root : root + "\\";
            return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private static bool SamePath(string first, string second)
        {
            return String.Equals(first, second, StringComparison.OrdinalIgnoreCase);
        }

        private static string Normalize(string folder)
        {
            if (String.IsNullOrEmpty(folder))
                throw new ArgumentException("Choose a folder.", "folder");
            string path = folder.Replace('/', '\\');
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                path = @"\\" + path.Substring(8);
            else if (path.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
                path = path.Substring(4);

            bool fullDrivePath = path.Length >= 3 && path[1] == ':' && path[2] == '\\';
            bool networkPath = path.StartsWith(@"\\", StringComparison.Ordinal) &&
                !path.StartsWith(@"\\.\", StringComparison.Ordinal);
            if (!fullDrivePath && !networkPath)
                throw new ArgumentException("Choose an absolute folder path.", "folder");
            path = Path.GetFullPath(path);
            string root = Path.GetPathRoot(path);
            return path.Length > root.Length ? path.TrimEnd('\\') : path;
        }

        private static EWin7LibraryKind GetLibraryKind(int mediaType)
        {
            switch ((EMediaTypes)mediaType)
            {
                case EMediaTypes.eMediaTypeAudio: return EWin7LibraryKind.eMusicLibrary;
                case EMediaTypes.eMediaTypeImage: return EWin7LibraryKind.ePicturesLibrary;
                case EMediaTypes.eMediaTypeVideo: return EWin7LibraryKind.eVideoLibrary;
                case EMediaTypes.eMediaTypePodcastEpisode: return EWin7LibraryKind.ePodcastLibrary;
                default: throw new ArgumentOutOfRangeException("mediaType");
            }
        }

        private static void EnsureNotExcluded(int mediaType, string path)
        {
            if (IsFolderExcluded(mediaType, path))
                throw new InvalidOperationException("This folder is excluded from the selected media type.");
        }

        private static bool IsFolderExcluded(int mediaType, string path)
        {
            IsExcluded isExcluded = RequireExport<IsExcluded>(
                GetModuleHandle(RecognitionModule), "ZuneRecognition_IsFolderExcluded");
            return isExcluded(path, mediaType) != 0;
        }

        private static T RequireExport<T>(IntPtr module, string name) where T : class
        {
            IntPtr address = module == IntPtr.Zero ? IntPtr.Zero : GetProcAddress(module, name);
            if (address == IntPtr.Zero)
                throw new InvalidOperationException("Zune’s folder scan controls aren’t ready.");
            return (T)(object)Marshal.GetDelegateForFunctionPointer(address, typeof(T));
        }

        private static ZuneLibrary RequireLibrary()
        {
            ZuneLibrary library = ZuneApplication.ZuneLibrary;
            if (library == null)
                throw new InvalidOperationException("Zune’s Collection isn’t ready.");
            return library;
        }

        private static void ThrowOnFailure(int result, string message)
        {
            if (result < 0)
                throw new InvalidOperationException(message, Marshal.GetExceptionForHR(result));
        }
    }
}
