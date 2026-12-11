using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using EnhancedZune.VideoInfo;
using Microsoft.Win32.SafeHandles;

namespace EnhancedZune.VideoMetadata.Worker;

// The file identity checks, exclusive commit and verified recovery sequence
// follow the installed Music cover writer's in-place transaction.
internal static class VideoWrite
{
    internal sealed record Result(string Status, string Message, string BackupPath, string[] SkippedFields);

    private sealed class RecoveryRecord
    {
        public int Version { get; set; } = 1;
        public string SourcePath { get; set; } = "";
        public string BackupPath { get; set; } = "";
        public string OldSha256 { get; set; } = "";
        public string PreparedSha256 { get; set; } = "";
        public uint Volume { get; set; }
        public uint IndexHigh { get; set; }
        public uint IndexLow { get; set; }
        public long OldLength { get; set; }
        public long PreparedLength { get; set; }
        public string State { get; set; } = "backing-up";
        public bool BackupValidated { get; set; }
    }

    private const int BufferSize = 128 * 1024;
    private const int RejectAttributes = 0x1000 | 0x40000 | 0x400000;
    private const int MaxLegacyPath = 259;

    internal static Action<string>? TestCheckpoint { get; set; }
    internal static string? TestStorageRoot { get; set; }

    internal static Result Write(string sourcePath, Dictionary<string, string> changes,
        Dictionary<string, string> context)
    {
        string temporary = "", backup = "", recordPath = "";
        RecoveryRecord? record = null;
        string[] skipped = Array.Empty<string>();
        try
        {
            string source = LocalPath(sourcePath, writable: true);
            string extension = Path.GetExtension(source).ToLowerInvariant();
            bool asf = extension is ".wmv" or ".asf";
            if (!(asf || extension is ".mp4" or ".m4v" or ".mkv"))
                return new("skipped", "This video file format has no supported tag writer.", "", changes.Keys.ToArray());

            bool Supported(KeyValuePair<string, string> entry) => asf
                ? entry.Key != "CategoryId" || entry.Value is "" or "5" or "7" or "8" or "10"
                : PortableVideoTags.CanWriteField(source, entry.Key);
            var applicable = changes.Where(Supported).ToDictionary();
            skipped = changes.Keys.Where(key => !applicable.ContainsKey(key)).ToArray();
            if (applicable.Count == 0)
                return skipped.Length == 0
                    ? new("unchanged", "There were no video metadata changes to save.", "", skipped)
                    : new("skipped", "The edited fields have no supported tags in this video format.", "", skipped);

            string storage = Storage();
            string token = Guid.NewGuid().ToString("N");
            temporary = Path.Combine(storage, "Working", token + extension);
            backup = Path.Combine(storage, "Recovery", token + ".bak");
            recordPath = Path.Combine(storage, "Recovery", token + ".json");

            NativeInfo expected;
            string originalHash;
            using (var original = new FileStream(source, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, BufferSize, FileOptions.SequentialScan))
            {
                expected = Identity(original);
                if (expected.NumberOfLinks != 1)
                    throw new UnsupportedPathException("This video file has multiple file links.");
                EnsureNoPendingRecovery(source, storage, expected);
                using (var copy = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, BufferSize, FileOptions.WriteThrough))
                {
                    originalHash = CopyAndHash(original, copy);
                }
                if (HashFile(temporary) != originalHash)
                    throw new IOException("The working copy could not be verified.");
            }
            TestCheckpoint?.Invoke("copied");

            if (asf) AsfTagWriter.WriteAndVerify(temporary, applicable, context);
            else PortableVideoTags.Edit(temporary, applicable, context);
            TestCheckpoint?.Invoke("saved-copy");
            string preparedHash = HashFile(temporary);
            if (preparedHash == originalHash)
                return new("unchanged", "The requested metadata is already present in the video file.", "", skipped);

            TestCheckpoint?.Invoke("before-commit");
            LocalPath(source, writable: true);
            record = new RecoveryRecord
            {
                SourcePath = source,
                BackupPath = backup,
                OldSha256 = originalHash,
                PreparedSha256 = preparedHash,
                Volume = expected.Volume,
                IndexHigh = expected.IndexHigh,
                IndexLow = expected.IndexLow,
                PreparedLength = new FileInfo(temporary).Length
            };
            CommitInPlace(source, temporary, recordPath, storage, expected, record);
            RemoveCompletedRecord(recordPath, backup);
            return new("updated", "The video metadata was saved in the file.", "", skipped);
        }
        catch (Exception error)
        {
            bool retained = record?.BackupValidated == true && File.Exists(backup);
            string status = error is UnauthorizedAccessException or UnsupportedPathException or NotSupportedException
                ? "skipped" : "error";
            return new(status, Explain(error), retained ? backup : "", skipped);
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    private static void CommitInPlace(string source, string prepared, string recordPath, string storage,
        NativeInfo expected, RecoveryRecord record)
    {
        using var target = new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None,
            BufferSize, FileOptions.WriteThrough);
        NativeInfo current = Identity(target);
        if (current != expected || current.NumberOfLinks != 1 || HashStream(target) != record.OldSha256)
            throw new IOException("The video file changed while its metadata was being prepared. Try again.");
        EnsureNoPendingRecovery(source, storage, expected);
        record.OldLength = target.Length;
        bool touched = false;
        try
        {
            SaveRecord(recordPath, record);
            using var recovery = new FileStream(record.BackupPath, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.Read, BufferSize, FileOptions.WriteThrough);
            target.Position = 0;
            target.CopyTo(recovery);
            recovery.Flush(true);
            if (HashStream(recovery) != record.OldSha256)
                throw new IOException("The recovery copy could not be verified.");
            record.BackupValidated = true;
            record.State = "writing";
            SaveRecord(recordPath, record);
            TestCheckpoint?.Invoke("backup-validated");

            using var input = new FileStream(prepared, FileMode.Open, FileAccess.Read, FileShare.Read,
                BufferSize, FileOptions.SequentialScan);
            if (HashStream(input) != record.PreparedSha256)
                throw new IOException("The verified working copy changed while it was being saved.");
            TestCheckpoint?.Invoke("before-write");
            touched = true;
            try
            {
                CopyInto(input, target, "commit-chunk");
                TestCheckpoint?.Invoke("commit-written");
                if (!SameFileObject(Identity(target), expected) || HashStream(target) != record.PreparedSha256)
                    throw new IOException("The edited video file could not be verified.");
                record.State = "committed";
                SaveRecord(recordPath, record);
            }
            catch (Exception failure)
            {
                try
                {
                    TestCheckpoint?.Invoke("before-rollback");
                    if (HashStream(recovery) != record.OldSha256)
                        throw new IOException("The recovery copy changed.");
                    CopyInto(recovery, target, "rollback-chunk");
                    if (!SameFileObject(Identity(target), expected) || HashStream(target) != record.OldSha256)
                        throw new IOException("The restored video file could not be verified.");
                    record.State = "restored";
                    SaveRecord(recordPath, record);
                }
                catch (Exception rollback)
                {
                    throw new IOException("Saving failed and automatic recovery did not finish. A verified backup is available.",
                        new AggregateException(failure, rollback));
                }
                throw new IOException("Saving failed. The original video file was restored.", failure);
            }
        }
        catch
        {
            if (!touched || record.State == "restored") RemoveCompletedRecord(recordPath, record.BackupPath);
            throw;
        }
    }

    private static string CopyAndHash(FileStream input, FileStream output)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[BufferSize];
        int count;
        while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            hash.AppendData(buffer, 0, count);
            output.Write(buffer, 0, count);
        }
        output.Flush(true);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void CopyInto(Stream input, FileStream output, string checkpoint)
    {
        input.Position = 0;
        output.Position = 0;
        byte[] buffer = new byte[BufferSize];
        int count;
        while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            output.Write(buffer, 0, count);
            TestCheckpoint?.Invoke(checkpoint);
        }
        output.SetLength(input.Length);
        output.Flush(true);
    }

    private static string Storage()
    {
        string root = TestStorageRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EnhancedZune", "VideoTagEdits");
        if (!Path.IsPathFullyQualified(root))
            throw new IOException("The video metadata working directory is unavailable.");
        foreach (string dir in new[] { root, Path.Combine(root, "Working"), Path.Combine(root, "Recovery") })
        {
            Directory.CreateDirectory(dir);
            for (string? parent = dir; parent != null; parent = Path.GetDirectoryName(parent))
                if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("The video metadata working directory is linked.");
        }
        return root;
    }

    private static void EnsureNoPendingRecovery(string source, string storage, NativeInfo identity)
    {
        foreach (string path in Directory.EnumerateFiles(Path.Combine(storage, "Recovery"), "*.json"))
        {
            RecoveryRecord? record;
            try
            {
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete);
                if (input.Length > 16_384)
                    throw new IOException("The recovery record is too large.");
                record = JsonSerializer.Deserialize<RecoveryRecord>(input);
            }
            catch (FileNotFoundException)
            {
                continue; // Another file's successful job may have removed its record.
            }
            if (record is null || record.Version != 1)
                throw new IOException("A video metadata recovery record could not be read.");
            if (record.State is "committed" or "restored") continue;
            if (String.Equals(record.SourcePath, source, StringComparison.OrdinalIgnoreCase) ||
                (record.Volume == identity.Volume && record.IndexHigh == identity.IndexHigh &&
                 record.IndexLow == identity.IndexLow))
                throw new IOException("A previous save for this video has a pending recovery record at " + path + ".");
        }
    }

    private static void SaveRecord(string path, RecoveryRecord record)
    {
        string next = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(record);
            using (var output = new FileStream(next, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.WriteThrough))
            {
                output.Write(bytes);
                output.Flush(true);
            }
            File.Move(next, path, true);
        }
        finally { TryDelete(next); }
    }

    private static void RemoveCompletedRecord(string path, string backup)
    {
        TryDelete(backup);
        if (!File.Exists(backup)) TryDelete(path);
    }

    private static void TryDelete(string path)
    {
        if (path.Length == 0) return;
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string Explain(Exception error) => error is IOException &&
        error.HResult == unchecked((int)0x80070020)
        ? "The video file is in use. Close it and try again."
        : error.Message;

    internal static string LocalPath(string path, bool writable)
    {
        if (String.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path.StartsWith(@"\\") || path.IndexOf(':', 2) >= 0)
            throw new UnsupportedPathException("Video tag writing requires an ordinary local file.");
        string full = Path.GetFullPath(path);
        if (full.Length > MaxLegacyPath)
            throw new UnsupportedPathException("This path is too long for video tag writing.");
        DriveType drive = new DriveInfo(Path.GetPathRoot(full)!).DriveType;
        if (drive is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new UnsupportedPathException("Video tag writing requires a local drive.");
        for (string? check = full; check != null; check = Path.GetDirectoryName(check))
        {
            FileAttributes attributes = File.GetAttributes(check);
            if (check == full && ((int)attributes & RejectAttributes) != 0)
                throw new UnsupportedPathException("This cloud file is not available locally.");
            if ((attributes & FileAttributes.ReparsePoint) != 0 && !IsResidentCloudTag(ReparseTag(check)))
                throw new UnsupportedPathException("This video path contains a linked file or folder.");
            if (check == full && (attributes & FileAttributes.Directory) != 0)
                throw new UnsupportedPathException("A file is required.");
            if (check == full && writable && (attributes & FileAttributes.ReadOnly) != 0)
                throw new UnauthorizedAccessException("The video file is read-only.");
        }
        return full;
    }

    private sealed class UnsupportedPathException(string message) : IOException(message);

    private static bool IsResidentCloudTag(uint tag) => (tag & 0xffff0fff) == 0x9000001a;

    private static uint ReparseTag(string path)
    {
        using var handle = CreateFile(path, 0, 7, 0, 3, 0x02200000, 0);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        byte[] buffer = new byte[16_384];
        if (!DeviceIoControl(handle, 0x900a8, 0, 0, buffer, (uint)buffer.Length, out _, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return BinaryPrimitives.ReadUInt32LittleEndian(buffer);
    }

    private static string HashFile(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return HashStream(file);
    }

    private static string HashStream(Stream stream)
    {
        stream.Position = 0;
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static bool SameFileObject(NativeInfo first, NativeInfo second) =>
        first.Volume == second.Volume && first.IndexHigh == second.IndexHigh && first.IndexLow == second.IndexLow;

    private static NativeInfo Identity(FileStream file)
    {
        if (!GetFileInformationByHandle(file.SafeFileHandle, out NativeInfo identity))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return identity;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInfo : IEquatable<NativeInfo>
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;

        public readonly bool Equals(NativeInfo other) => SameFileObject(this, other) &&
            SizeHigh == other.SizeHigh && SizeLow == other.SizeLow &&
            Write.dwHighDateTime == other.Write.dwHighDateTime && Write.dwLowDateTime == other.Write.dwLowDateTime;
        public override readonly bool Equals(object? value) => value is NativeInfo other && Equals(other);
        public override readonly int GetHashCode() => HashCode.Combine(Volume, IndexHigh, IndexLow);
        public static bool operator ==(NativeInfo left, NativeInfo right) => left.Equals(right);
        public static bool operator !=(NativeInfo left, NativeInfo right) => !left.Equals(right);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out NativeInfo information);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint security,
        uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, nint input, uint inputSize,
        byte[] output, uint outputSize, out uint written, nint overlapped);
}
