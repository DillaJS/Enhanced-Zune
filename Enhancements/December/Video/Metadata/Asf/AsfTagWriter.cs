using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace EnhancedZune.VideoInfo
{
    internal static class AsfTagWriter
    {
        private const string Primary = "WM/MediaClassPrimaryID";
        private const string Secondary = "WM/MediaClassSecondaryID";
        private const string Subtitle = "WM/SubTitle";
        private const string AlbumTitle = "WM/AlbumTitle";
        private const int TvCategory = 5;
        private const int MusicVideoCategory = 7;
        private const int MovieCategory = 8;
        private const int OtherCategory = 10;
        private const int WmtString = 1;
        private const int WmtGuid = 6;

        private static readonly Guid Video = new Guid("DB9830BD-3AB3-4FAB-8A37-1A995F7FF74B");
        private static readonly Guid Tv = new Guid("BA7F258A-62F7-47A9-B21F-4651C42A000E");
        private static readonly Guid MusicVideo = new Guid("E3E689E2-BA8C-4330-96DF-A0EEEFFA6876");
        private static readonly Guid Movie = new Guid("A9B87FC9-BD47-4BF0-AC4F-655B89F7D868");
        private static readonly Guid Header = new Guid("75B22630-668E-11CF-A6D9-00AA0062CE6C");
        private static readonly Guid Data = new Guid("75B22636-668E-11CF-A6D9-00AA0062CE6C");

        // The caller owns the staging file and promotes it only after verification.
        internal static void WriteAndVerify(string path, IDictionary<string, string> changedFields,
            IDictionary<string, string> context)
        {
            if (changedFields.Count == 0) return;
            byte[] originalPayload = HashAfterHeader(path);
            Dictionary<string, Attribute> updates;
            using (Editor editor = new Editor(path, true))
            {
                editor.CheckProtection();
                updates = Plan(editor, changedFields, context);
                bool changed = false;
                foreach (KeyValuePair<string, Attribute> update in updates)
                    changed |= editor.Write(update.Key, update.Value);
                if (changed) editor.Flush();
                editor.Close();
            }
            using (Editor editor = new Editor(path, false))
            {
                foreach (KeyValuePair<string, Attribute> update in updates)
                    editor.Verify(update.Key, update.Value);
                editor.Close();
            }
            if (!Equal(originalPayload, HashAfterHeader(path)))
                throw new IOException("The Windows Media editor changed data outside the ASF header.");
        }

        private static Dictionary<string, Attribute> Plan(Editor editor,
            IDictionary<string, string> fields, IDictionary<string, string> context)
        {
            Dictionary<string, Attribute> updates =
                new Dictionary<string, Attribute>(StringComparer.OrdinalIgnoreCase);
            bool wasTv = editor.HasGuid(Secondary, Tv);
            bool isTv = wasTv;
            string category;
            if (fields.TryGetValue("CategoryId", out category))
            {
                Guid kind = CategoryGuid(category);
                isTv = kind == Tv;
                if (kind != Guid.Empty) updates[Primary] = new Attribute(WmtGuid, Video.ToByteArray());
                updates[Secondary] = kind == Guid.Empty ? null : new Attribute(WmtGuid, kind.ToByteArray());
            }

            foreach (KeyValuePair<string, string> field in fields)
            {
                switch (field.Key)
                {
                    case "Title": Put(updates, isTv ? Subtitle : "Title", field.Value); break;
                    case "SeriesTitle":
                        Put(updates, AlbumTitle, field.Value);
                        if (isTv) Put(updates, "Title", field.Value);
                        break;
                    case "ArtistName": Put(updates, "Author", field.Value); break;
                    case "Genre": Put(updates, "WM/Genre", field.Value); break;
                    case "ComposerName": Put(updates, "WM/Composer", field.Value); break;
                    case "ConductorName": Put(updates, "WM/Conductor", field.Value); break;
                    case "SeasonNumber": Put(updates, "WM/SeasonNumber", EpisodeNumber(field.Value)); break;
                    case "EpisodeNumber": Put(updates, "WM/EpisodeNumber", EpisodeNumber(field.Value)); break;
                    case "ReleaseDate":
                        if (!String.IsNullOrEmpty(field.Value))
                            DateTime.ParseExact(field.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                        Put(updates, "WM/MediaOriginalBroadcastDateTime", field.Value);
                        break;
                    case "Description":
                        Put(updates, "Description", field.Value);
                        Put(updates, "WM/SubTitleDescription", field.Value);
                        break;
                    case "CategoryId": break;
                    default: throw new ArgumentException("Unknown ASF video metadata field " + field.Key);
                }
            }

            // The stock importer reads a TV episode from SubTitle and the show from Title.
            // Moving into or out of TV must therefore move unchanged effective titles too.
            if (wasTv != isTv)
            {
                string title;
                if (!fields.ContainsKey("Title"))
                {
                    if (!context.TryGetValue("Title", out title))
                        title = editor.ReadText(wasTv ? Subtitle : "Title");
                    Put(updates, isTv ? Subtitle : "Title", title);
                }
                if (isTv && !fields.ContainsKey("SeriesTitle"))
                {
                    string series;
                    if (!context.TryGetValue("SeriesTitle", out series))
                        series = editor.ReadText(AlbumTitle);
                    Put(updates, "Title", series);
                    Put(updates, AlbumTitle, series);
                }
            }
            return updates;
        }

        private static Guid CategoryGuid(string category)
        {
            switch (category)
            {
                case "": return Guid.Empty;
                case "10": return Guid.Empty;
                case "5": return Tv;
                case "7": return MusicVideo;
                case "8": return Movie;
                default: throw new NotSupportedException("This video category cannot be stored in ASF.");
            }
        }

        private static string EpisodeNumber(string value)
        {
            if (String.IsNullOrEmpty(value) || value == "0") return null;
            uint number = UInt32.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
            return number == 0 ? null : number.ToString(CultureInfo.InvariantCulture);
        }

        private static void Put(Dictionary<string, Attribute> updates, string name, string value)
        {
            if (value != null && value.IndexOf('\0') >= 0)
                throw new ArgumentException("ASF tags cannot contain a zero character.");
            updates[name] = String.IsNullOrEmpty(value) ? null :
                new Attribute(WmtString, Encoding.Unicode.GetBytes(value + "\0"));
        }

        private static byte[] HashAfterHeader(string path)
        {
            using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (BinaryReader reader = new BinaryReader(file))
            using (SHA256 hash = SHA256.Create())
            {
                if (file.Length < 80 || new Guid(reader.ReadBytes(16)) != Header)
                    throw new InvalidDataException("This file has no ASF header.");
                long headerSize = reader.ReadInt64();
                if (headerSize < 30 || headerSize > file.Length - 50)
                    throw new InvalidDataException("This file has an invalid ASF header size.");
                file.Position = headerSize;
                if (new Guid(reader.ReadBytes(16)) != Data)
                    throw new InvalidDataException("This file has no ASF Data object after its header.");
                file.Position = headerSize;
                return hash.ComputeHash(file);
            }
        }

        private static bool Equal(byte[] first, byte[] second)
        {
            if (first.Length != second.Length) return false;
            for (int i = 0; i < first.Length; ++i)
                if (first[i] != second[i]) return false;
            return true;
        }

        private sealed class Attribute
        {
            internal readonly int Kind;
            internal readonly byte[] Value;
            internal readonly ushort Index;
            internal readonly ushort Language;

            internal Attribute(int kind, byte[] value) : this(kind, value, 0, 0) { }

            internal Attribute(int kind, byte[] value, ushort index, ushort language)
            {
                Kind = kind;
                Value = value;
                Index = index;
                Language = language;
            }
        }

        private sealed class Editor : IDisposable
        {
            private const int RpcChangedMode = unchecked((int)0x80010106);
            private const int SdkBufferTooSmall = unchecked((int)0xC00D0BD4);
            private const int Win32BufferTooSmall = unchecked((int)0x8007007A);
            private const uint GenericRead = 0x80000000;
            private const uint GenericWrite = 0x40000000;
            private const uint FileShareRead = 1;
            private const uint LoadLibrarySearchSystem32 = 0x800;

            private IntPtr library, created, editor, header;
            private bool opened, uninitialize;

            internal Editor(string path, bool write)
            {
                try
                {
                    int apartment = CoInitializeEx(IntPtr.Zero, 0);
                    if (apartment != RpcChangedMode)
                    {
                        Check(apartment, "initialize COM");
                        uninitialize = true;
                    }
                    library = LoadLibraryEx("wmvcore.dll", IntPtr.Zero, LoadLibrarySearchSystem32);
                    if (library == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                    IntPtr entry = GetProcAddress(library, "WMCreateEditor");
                    if (entry == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                    CreateEditor create = (CreateEditor)Marshal.GetDelegateForFunctionPointer(entry, typeof(CreateEditor));
                    Check(create(out created), "create the Windows Media editor");
                    Guid editorId = new Guid("203cffe3-2e18-4fdf-b59d-6e71530534cf");
                    Guid headerId = new Guid("15cc68e3-27cc-4ecd-b222-3f5d02d80bd5");
                    Check(Marshal.QueryInterface(created, ref editorId, out editor), "open the editor interface");
                    Check(Marshal.QueryInterface(created, ref headerId, out header), "open the attribute interface");
                    OpenEditor open = (OpenEditor)Method(editor, 6, typeof(OpenEditor));
                    Check(open(editor, path, GenericRead | (write ? GenericWrite : 0), FileShareRead),
                        "open the staged ASF file");
                    opened = true;
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            internal void CheckProtection()
            {
                foreach (Attribute item in Read("Is_Protected"))
                    if (item.Kind != 3 || item.Value.Length != 4 || BitConverter.ToInt32(item.Value, 0) != 0)
                        throw new NotSupportedException("Protected ASF files cannot be edited.");
            }

            internal bool HasGuid(string name, Guid value)
            {
                foreach (Attribute item in Read(name))
                    if (item.Kind == WmtGuid && Equal(item.Value, value.ToByteArray())) return true;
                return false;
            }

            internal string ReadText(string name)
            {
                List<Attribute> values = Read(name);
                if (values.Count == 0) return null;
                if (values.Count != 1 || values[0].Kind != WmtString)
                    throw new NotSupportedException("ASF has ambiguous values for " + name + ".");
                return Encoding.Unicode.GetString(values[0].Value).TrimEnd('\0');
            }

            private List<Attribute> Read(string name)
            {
                GetIndices find = (GetIndices)Method(header, 18, typeof(GetIndices));
                ushort count = 0;
                CheckSize(find(header, 0, name, IntPtr.Zero, IntPtr.Zero, ref count), "find " + name);
                List<Attribute> result = new List<Attribute>(count);
                if (count == 0) return result;
                IntPtr indices = Marshal.AllocHGlobal(count * 2);
                try
                {
                    ushort capacity = count;
                    Check(find(header, 0, name, IntPtr.Zero, indices, ref count), "find " + name);
                    if (count > capacity) throw new IOException("Inconsistent ASF tag count.");
                    for (int i = 0; i < count; ++i)
                        result.Add(ReadAttribute(name, unchecked((ushort)Marshal.ReadInt16(indices, i * 2))));
                }
                finally { Marshal.FreeHGlobal(indices); }
                return result;
            }

            private Attribute ReadAttribute(string name, ushort index)
            {
                GetAttribute read = (GetAttribute)Method(header, 19, typeof(GetAttribute));
                ushort nameLength = 0, language;
                uint length = 0;
                int kind;
                CheckSize(read(header, 0, index, IntPtr.Zero, ref nameLength, out kind, out language,
                    IntPtr.Zero, ref length), "measure " + name);
                int capacity = checked((int)length);
                IntPtr nameBytes = Marshal.AllocHGlobal(Math.Max(2, nameLength * 2));
                IntPtr value = IntPtr.Zero;
                try
                {
                    value = Marshal.AllocHGlobal(Math.Max(1, capacity));
                    Check(read(header, 0, index, nameBytes, ref nameLength, out kind, out language,
                        value, ref length), "read " + name);
                    if (length > capacity || !String.Equals(name, Marshal.PtrToStringUni(nameBytes),
                        StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Inconsistent ASF attribute " + name + ".");
                    byte[] bytes = new byte[length];
                    Marshal.Copy(value, bytes, 0, bytes.Length);
                    return new Attribute(kind, bytes, index, language);
                }
                finally
                {
                    if (value != IntPtr.Zero) Marshal.FreeHGlobal(value);
                    Marshal.FreeHGlobal(nameBytes);
                }
            }

            internal bool Write(string name, Attribute desired)
            {
                List<Attribute> existing = Read(name);
                if (desired == null)
                {
                    DeleteAttribute delete = (DeleteAttribute)Method(header, 22, typeof(DeleteAttribute));
                    existing.Sort(delegate(Attribute a, Attribute b) { return b.Index.CompareTo(a.Index); });
                    foreach (Attribute item in existing)
                        Check(delete(header, 0, item.Index), "clear " + name);
                    return existing.Count > 0;
                }
                bool changed = false;
                foreach (Attribute item in existing)
                {
                    if (item.Kind == desired.Kind && Equal(item.Value, desired.Value)) continue;
                    ModifyAttribute modify = (ModifyAttribute)Method(header, 20, typeof(ModifyAttribute));
                    Check(modify(header, 0, item.Index, desired.Kind, item.Language, desired.Value,
                        (uint)desired.Value.Length), "edit " + name);
                    changed = true;
                }
                if (existing.Count > 0) return changed;
                ushort index;
                AddAttribute add = (AddAttribute)Method(header, 21, typeof(AddAttribute));
                Check(add(header, 0, name, out index, desired.Kind, 0, desired.Value,
                    (uint)desired.Value.Length), "add " + name);
                return true;
            }

            internal void Verify(string name, Attribute desired)
            {
                List<Attribute> existing = Read(name);
                if (desired == null && existing.Count == 0) return;
                if (desired != null && existing.Count > 0 &&
                    existing.TrueForAll(delegate(Attribute item) {
                        return item.Kind == desired.Kind && Equal(item.Value, desired.Value);
                    })) return;
                throw new IOException("The staged ASF tag failed verification: " + name + ".");
            }

            internal void Flush()
            {
                EditorAction flush = (EditorAction)Method(editor, 5, typeof(EditorAction));
                Check(flush(editor), "save ASF tags");
            }

            internal void Close()
            {
                if (!opened) return;
                EditorAction close = (EditorAction)Method(editor, 4, typeof(EditorAction));
                int status = close(editor);
                opened = false;
                Check(status, "close the ASF file");
            }

            public void Dispose()
            {
                if (opened)
                {
                    EditorAction close = (EditorAction)Method(editor, 4, typeof(EditorAction));
                    close(editor);
                    opened = false;
                }
                Release(ref header);
                Release(ref editor);
                Release(ref created);
                if (library != IntPtr.Zero)
                {
                    FreeLibrary(library);
                    library = IntPtr.Zero;
                }
                if (uninitialize)
                {
                    CoUninitialize();
                    uninitialize = false;
                }
            }

            private static void Release(ref IntPtr instance)
            {
                if (instance == IntPtr.Zero) return;
                Marshal.Release(instance);
                instance = IntPtr.Zero;
            }

            private static Delegate Method(IntPtr instance, int slot, Type signature)
            {
                IntPtr table = Marshal.ReadIntPtr(instance);
                return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, slot * IntPtr.Size), signature);
            }

            private static void CheckSize(int status, string action)
            {
                if (status != SdkBufferTooSmall && status != Win32BufferTooSmall) Check(status, action);
            }

            private static void Check(int status, string action)
            {
                if (status < 0) throw new COMException("Windows could not " + action + ".", status);
            }

            [DllImport("ole32.dll")]
            private static extern int CoInitializeEx(IntPtr reserved, uint apartment);
            [DllImport("ole32.dll")]
            private static extern void CoUninitialize();
            [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            private static extern IntPtr GetProcAddress(IntPtr module, string procedure);
            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool FreeLibrary(IntPtr module);

            [UnmanagedFunctionPointer(CallingConvention.Winapi)]
            private delegate int CreateEditor(out IntPtr editor);
            [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
            private delegate int OpenEditor(IntPtr editor, string path, uint access, uint share);
            [UnmanagedFunctionPointer(CallingConvention.Winapi)]
            private delegate int EditorAction(IntPtr editor);
            [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
            private delegate int GetIndices(IntPtr header, ushort stream, string name, IntPtr language,
                IntPtr indices, ref ushort count);
            [UnmanagedFunctionPointer(CallingConvention.Winapi)]
            private delegate int GetAttribute(IntPtr header, ushort stream, ushort index, IntPtr name,
                ref ushort nameLength, out int kind, out ushort language, IntPtr value, ref uint length);
            [UnmanagedFunctionPointer(CallingConvention.Winapi)]
            private delegate int ModifyAttribute(IntPtr header, ushort stream, ushort index, int kind,
                ushort language, byte[] value, uint length);
            [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
            private delegate int AddAttribute(IntPtr header, ushort stream, string name, out ushort index,
                int kind, ushort language, byte[] value, uint length);
            [UnmanagedFunctionPointer(CallingConvention.Winapi)]
            private delegate int DeleteAttribute(IntPtr header, ushort stream, ushort index);
        }
    }
}
