using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Iris;

namespace EnhancedZune.LightMode
{
    // Uses the same Windows common folder dialog and STA hand-off as Exclude folder.
    internal static class FolderPicker
    {
        private const uint PickFolders = 0x20;
        private const uint ForceFileSystem = 0x40;
        private const uint PathMustExist = 0x800;
        private const uint NoChangeDir = 0x8;
        private const uint AllowMultiSelect = 0x200;
        private const uint FileSystemPath = 0x80058000;
        private const int Cancelled = unchecked((int)0x800704C7);
        private static readonly Guid DialogClass = new Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");

        internal delegate void Completion(string[] paths, Exception error);

        internal static void Show(Completion callback)
        {
            IntPtr owner = Application.Window.Handle;
            Thread worker = new Thread(delegate()
            {
                Exception error = null;
                string[] paths = null;
                try { paths = Pick(owner); }
                catch (Exception failure) { error = failure; }
                Application.DeferredInvoke(delegate { callback(paths, error); }, null);
            });
            worker.IsBackground = true;
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }

        internal static string[] Pick(IntPtr owner)
        {
            object created = null;
            IShellItemArray items = null;
            try
            {
                created = Activator.CreateInstance(Type.GetTypeFromCLSID(DialogClass, true));
                IFileOpenDialog dialog = (IFileOpenDialog)created;
                uint options;
                Check(dialog.GetOptions(out options));
                Check(dialog.SetOptions(options | PickFolders | ForceFileSystem | PathMustExist | NoChangeDir | AllowMultiSelect));
                Check(dialog.SetTitle("Select folders to scan"));
                int result = dialog.Show(owner);
                if (result == Cancelled)
                    return null;
                Check(result);
                Check(dialog.GetResults(out items));
                uint count;
                Check(items.GetCount(out count));
                if (count == 0)
                    return null;

                List<string> paths = new List<string>();
                for (uint index = 0; index < count; index++)
                {
                    string path = ReadPath(items, index);
                    if (!paths.Exists(delegate(string found) { return String.Equals(found, path, StringComparison.OrdinalIgnoreCase); }))
                        paths.Add(path);
                }
                return paths.ToArray();
            }
            finally
            {
                Release(items);
                Release(created);
            }
        }

        private static string ReadPath(IShellItemArray items, uint index)
        {
            IShellItem item = null;
            IntPtr text = IntPtr.Zero;
            try
            {
                Check(items.GetItemAt(index, out item));
                Check(item.GetDisplayName(FileSystemPath, out text));
                string path = Marshal.PtrToStringUni(text);
                if (String.IsNullOrEmpty(path))
                    throw new InvalidOperationException("A selected folder does not have a file system path.");
                return path;
            }
            finally
            {
                if (text != IntPtr.Zero)
                    Marshal.FreeCoTaskMem(text);
                Release(item);
            }
        }

        private static void Check(int result)
        {
            if (result < 0)
                Marshal.ThrowExceptionForHR(result);
            if (result != 0)
                throw new InvalidOperationException("The folder picker did not complete.");
        }

        private static void Release(object value)
        {
            if (value != null && Marshal.IsComObject(value))
                Marshal.FinalReleaseComObject(value);
        }

        [ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOpenDialog
        {
            [PreserveSig] int Show(IntPtr owner);
            [PreserveSig] int SetFileTypes(uint count, IntPtr specs);
            [PreserveSig] int SetFileTypeIndex(uint index);
            [PreserveSig] int GetFileTypeIndex(out uint index);
            [PreserveSig] int Advise(IntPtr events, out uint cookie);
            [PreserveSig] int Unadvise(uint cookie);
            [PreserveSig] int SetOptions(uint options);
            [PreserveSig] int GetOptions(out uint options);
            [PreserveSig] int SetDefaultFolder(IShellItem folder);
            [PreserveSig] int SetFolder(IShellItem folder);
            [PreserveSig] int GetFolder(out IShellItem folder);
            [PreserveSig] int GetCurrentSelection(out IShellItem item);
            [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
            [PreserveSig] int GetFileName(out IntPtr name);
            [PreserveSig] int SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            [PreserveSig] int SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            [PreserveSig] int SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            [PreserveSig] int GetResult(out IShellItem item);
            [PreserveSig] int AddPlace(IShellItem item, uint alignment);
            [PreserveSig] int SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
            [PreserveSig] int Close(int result);
            [PreserveSig] int SetClientGuid(ref Guid guid);
            [PreserveSig] int ClearClientData();
            [PreserveSig] int SetFilter(IntPtr filter);
            [PreserveSig] int GetResults(out IShellItemArray array);
            [PreserveSig] int GetSelectedItems(out IShellItemArray array);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            [PreserveSig] int BindToHandler(IntPtr bindContext, ref Guid handler, ref Guid iid, out IntPtr result);
            [PreserveSig] int GetParent(out IShellItem parent);
            [PreserveSig] int GetDisplayName(uint name, out IntPtr result);
            [PreserveSig] int GetAttributes(uint mask, out uint attributes);
            [PreserveSig] int Compare(IShellItem other, uint hint, out int order);
        }

        [ComImport, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItemArray
        {
            [PreserveSig] int BindToHandler(IntPtr bindContext, ref Guid handler, ref Guid iid, out IntPtr result);
            [PreserveSig] int GetPropertyStore(int flags, ref Guid iid, out IntPtr result);
            [PreserveSig] int GetPropertyDescriptionList(IntPtr type, ref Guid iid, out IntPtr result);
            [PreserveSig] int GetAttributes(int flags, uint mask, out uint attributes);
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetItemAt(uint index, out IShellItem item);
            [PreserveSig] int EnumItems(out IntPtr items);
        }
    }
}
