using System.Runtime.InteropServices;

namespace EnhancedZune.AlbumInfo.Worker;

// Windows Media Format's documented MP3 metadata editor. This touches ONLY the
// caller's private working copy; CoverWrite owns tag preservation and commit.
internal static class WindowsMp3Compat
{
 const int Binary = 2;
 const int ChangedApartment = unchecked((int)0x80010106);
 const int BufferTooSmall = unchecked((int)0x8007007A);
 const uint MaximumAttributeBytes = 32 * 1024 * 1024;

 internal static void Write(string workingPath, byte[] image)
 {
  if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows MP3 cover writing is unavailable.");
  if (!Path.IsPathFullyQualified(workingPath)) throw new ArgumentException("The private music copy path is invalid.");
  string mime = image.Length >= 3 && image[0] == 0xff && image[1] == 0xd8 && image[2] == 0xff ? "image/jpeg"
   : image.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ? "image/png"
   : throw new InvalidDataException("The MP3 cover must be a JPEG or PNG image.");
  if (Marshal.SizeOf<WmPicture>() != 3 * IntPtr.Size + 5) throw new PlatformNotSupportedException("The Windows picture layout is unavailable.");

  int initialized = CoInitializeEx(IntPtr.Zero, 0);
  if (initialized < 0 && initialized != ChangedApartment) Check(initialized, "Initialize");
  IWMMetadataEditor? editor = null;
  bool opened = false;
  IntPtr mimeMemory = IntPtr.Zero, descriptionMemory = IntPtr.Zero, imageMemory = IntPtr.Zero, pictureMemory = IntPtr.Zero;
  try
  {
   Check(WMCreateEditor(out editor), "Create");
   Check(editor.Open(workingPath), "Open"); opened = true;
   var header = (IWMHeaderInfo3)editor;
   Check(header.GetAttributeCountEx(0, out ushort count), "Count");
   // Delete only visible front covers, backwards so native indices remain
   // valid. CoverWrite later handles other physical ID3 blocks and snapshots.
   for (int index = count - 1; index >= 0; index--)
   {
    ushort names = 0, language = 0; uint bytes = 0;
    int hr = header.GetAttributeByIndexEx(0, (ushort)index, IntPtr.Zero, ref names, out int type, ref language, IntPtr.Zero, ref bytes);
    if (hr != BufferTooSmall) Check(hr, "Attribute size");
    if (bytes > MaximumAttributeBytes) throw new InvalidDataException("The music file has an unsupported metadata size.");
    IntPtr name = IntPtr.Zero, value = IntPtr.Zero;
    try
    {
     name = Marshal.AllocHGlobal(checked((names + 1) * 2));
     Marshal.WriteInt16(name, checked(names * 2), 0);
     if (bytes != 0) value = Marshal.AllocHGlobal(checked((int)bytes));
     Check(header.GetAttributeByIndexEx(0, (ushort)index, name, ref names, out type, ref language, value, ref bytes), "Read attribute");
     if (type == Binary && bytes >= Marshal.SizeOf<WmPicture>() &&
         String.Equals(Marshal.PtrToStringUni(name), "WM/Picture", StringComparison.OrdinalIgnoreCase) &&
         Marshal.ReadByte(value, IntPtr.Size) == 3)
      Check(header.DeleteAttribute(0, (ushort)index), "Replace front cover");
    }
    finally { if (value != IntPtr.Zero) Marshal.FreeHGlobal(value); if (name != IntPtr.Zero) Marshal.FreeHGlobal(name); }
   }

   mimeMemory = Marshal.StringToCoTaskMemUni(mime);
   descriptionMemory = Marshal.StringToCoTaskMemUni("");
   imageMemory = Marshal.AllocHGlobal(image.Length); Marshal.Copy(image, 0, imageMemory, image.Length);
   pictureMemory = Marshal.AllocHGlobal(Marshal.SizeOf<WmPicture>());
   var picture = new WmPicture { Mime = mimeMemory, Type = 3, Description = descriptionMemory, Length = checked((uint)image.Length), Data = imageMemory };
   Marshal.StructureToPtr(picture, pictureMemory, false);
   Check(header.AddAttribute(0, "WM/Picture", out _, Binary, 0, pictureMemory, checked((uint)Marshal.SizeOf<WmPicture>())), "Write front cover");
   Check(editor.Flush(), "Flush");
   int close = editor.Close(); opened = false; Check(close, "Close");
  }
  catch (Exception error) when (error is COMException or InvalidCastException or DllNotFoundException or EntryPointNotFoundException)
  { throw new IOException("Windows could not save this MP3 cover. The original music file was left unchanged.", error); }
  finally
  {
   // Header and editor share one COM identity/RCW. Close first, then release
   // that RCW ONCE. Picture pointers remain alive until Close has finished.
   try { if (opened && editor != null) { try { editor.Close(); } catch { } } }
   finally
   {
    try { if (editor != null && Marshal.IsComObject(editor)) Marshal.FinalReleaseComObject(editor); }
    finally
    {
     if (pictureMemory != IntPtr.Zero) Marshal.FreeHGlobal(pictureMemory);
     if (imageMemory != IntPtr.Zero) Marshal.FreeHGlobal(imageMemory);
     if (descriptionMemory != IntPtr.Zero) Marshal.FreeCoTaskMem(descriptionMemory);
     if (mimeMemory != IntPtr.Zero) Marshal.FreeCoTaskMem(mimeMemory);
     if (initialized >= 0) CoUninitialize();
    }
   }
  }
 }

 static void Check(int hr, string stage)
 {
  if (hr >= 0) return;
  var failure = new IOException($"Windows could not save this MP3 cover (0x{hr:X8}). The original music file was left unchanged.", new COMException("Windows MP3 cover edit failed.", hr));
  failure.Data["WindowsCoverStage"] = stage;
  throw failure;
 }

 // Exact pack/order from Microsoft's published wmsdkidl.h. The interface
 // declarations below are flattened in the SDK's IWMHeaderInfo→2→3 order.
 [StructLayout(LayoutKind.Sequential, Pack = 1)]
 struct WmPicture { public IntPtr Mime; public byte Type; public IntPtr Description; public uint Length; public IntPtr Data; }

 [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
 [DllImport("wmvcore.dll", ExactSpelling = true)]
 static extern int WMCreateEditor([MarshalAs(UnmanagedType.Interface)] out IWMMetadataEditor editor);
 [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
 [DllImport("ole32.dll", ExactSpelling = true)] static extern int CoInitializeEx(IntPtr reserved, uint flags);
 [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
 [DllImport("ole32.dll", ExactSpelling = true)] static extern void CoUninitialize();

 [ComImport, Guid("96406BD9-2B2B-11D3-B36B-00C04F6108FF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
 interface IWMMetadataEditor
 {
  [PreserveSig] int Open([MarshalAs(UnmanagedType.LPWStr)] string filename);
  [PreserveSig] int Close();
  [PreserveSig] int Flush();
 }

 [ComImport, Guid("15CC68E3-27CC-4ECD-B222-3F5D02D80BD5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
 interface IWMHeaderInfo3
 {
  [PreserveSig] int GetAttributeCount(ushort stream, out ushort count);
  [PreserveSig] int GetAttributeByIndex(ushort index, ref ushort stream, IntPtr name, ref ushort nameLength, out int type, IntPtr value, ref ushort length);
  [PreserveSig] int GetAttributeByName(ref ushort stream, [MarshalAs(UnmanagedType.LPWStr)] string name, out int type, IntPtr value, ref ushort length);
  [PreserveSig] int SetAttribute(ushort stream, [MarshalAs(UnmanagedType.LPWStr)] string name, int type, IntPtr value, ushort length);
  [PreserveSig] int GetMarkerCount(out ushort count);
  [PreserveSig] int GetMarker(ushort index, IntPtr name, ref ushort nameLength, out ulong time);
  [PreserveSig] int AddMarker([MarshalAs(UnmanagedType.LPWStr)] string name, ulong time);
  [PreserveSig] int RemoveMarker(ushort index);
  [PreserveSig] int GetScriptCount(out ushort count);
  [PreserveSig] int GetScript(ushort index, IntPtr type, ref ushort typeLength, IntPtr command, ref ushort commandLength, out ulong time);
  [PreserveSig] int AddScript([MarshalAs(UnmanagedType.LPWStr)] string type, [MarshalAs(UnmanagedType.LPWStr)] string command, ulong time);
  [PreserveSig] int RemoveScript(ushort index);
  [PreserveSig] int GetCodecInfoCount(out uint count);
  [PreserveSig] int GetCodecInfo(uint index, ref ushort nameLength, IntPtr name, ref ushort descriptionLength, IntPtr description, out int type, ref ushort infoLength, IntPtr info);
  [PreserveSig] int GetAttributeCountEx(ushort stream, out ushort count);
  [PreserveSig] int GetAttributeIndices(ushort stream, [MarshalAs(UnmanagedType.LPWStr)] string name, ref ushort language, IntPtr indices, ref ushort count);
  [PreserveSig] int GetAttributeByIndexEx(ushort stream, ushort index, IntPtr name, ref ushort nameLength, out int type, ref ushort language, IntPtr value, ref uint length);
  [PreserveSig] int ModifyAttribute(ushort stream, ushort index, int type, ushort language, IntPtr value, uint length);
  [PreserveSig] int AddAttribute(ushort stream, [MarshalAs(UnmanagedType.LPWStr)] string name, out ushort index, int type, ushort language, IntPtr value, uint length);
  [PreserveSig] int DeleteAttribute(ushort stream, ushort index);
  [PreserveSig] int AddCodecInfo([MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string description, int type, ushort length, IntPtr info);
 }
}
