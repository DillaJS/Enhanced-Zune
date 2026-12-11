using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;

namespace EnhancedZune.VideoMetadata.Worker;

internal static class Program
{
    private sealed record Job(string Path, Dictionary<string, string> Changes, Dictionary<string, string> Context);

    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal)
    {
        "Title", "ArtistName", "Genre", "ComposerName", "ConductorName",
        "SeriesTitle", "SeasonNumber", "EpisodeNumber", "ReleaseDate", "Description", "CategoryId"
    };

    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        bool batch = args.Length > 0 && args[0] == "--batch";
        XElement output;
        int resultCode;
        try
        {
            bool chained = batch && args.Length == 5 && args[2] == "--after";
            if (args.Length != 2 && !chained)
                throw new ArgumentException("A local video path and a metadata request are required.");
            string requestPath = VideoWrite.LocalPath(args[1], writable: false);
            if (batch)
            {
                List<Job> jobs = ReadBatch(requestPath);
                if (chained) WaitForPreviousBatch(args[3], args[4]);
                (output, resultCode) = ExecuteBatch(jobs);
            }
            else
            {
                Job job = ReadSingle(args[0], requestPath);
                VideoWrite.Result result = VideoWrite.Write(job.Path, job.Changes, job.Context);
                output = ResultElement(result);
                resultCode = ExitCode(result.Status);
            }
        }
        catch (Exception error)
        {
            output = batch
                ? new XElement("VideoTagBatchResult", new XAttribute("Version", "1"),
                    new XAttribute("Status", "error"), new XAttribute("Message", XmlSafe(error.Message)))
                : ResultElement(new("error", error.Message, "", Array.Empty<string>()));
            resultCode = 1;
        }
        // The worker has already finished every job if Zune closed its output pipe.
        try { Console.WriteLine(output.ToString(SaveOptions.DisableFormatting)); }
        catch (IOException) { }
        return resultCode;
    }

    private static void WaitForPreviousBatch(string processId, string startTime)
    {
        if (!int.TryParse(processId, NumberStyles.None, CultureInfo.InvariantCulture, out int id) ||
            id <= 0 || id == Environment.ProcessId ||
            !long.TryParse(startTime, NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) ||
            ticks <= 0 || ticks > DateTime.MaxValue.Ticks)
            throw new ArgumentException("The previous video metadata batch identity is invalid.");
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Video metadata batch ordering requires Windows.");

        const uint queryAndSynchronize = 0x00101000;
        using SafeProcessHandle previous = OpenProcess(queryAndSynchronize, false, id);
        if (previous.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            if (error == 87) return; // The predecessor PID is no longer present.
            throw new Win32Exception(error);
        }

        if (!GetProcessTimes(previous, out long created, out _, out _, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (DateTime.FromFileTimeUtc(created).Ticks != ticks || HasExited(previous))
            return; // A reused PID or an already retired predecessor cannot write again.

        using Process current = Process.GetCurrentProcess();
        if (ticks > current.StartTime.ToUniversalTime().Ticks)
            throw new ArgumentException("The video metadata predecessor started after this batch.");

        string? currentExecutable = Environment.ProcessPath;
        var executable = new StringBuilder(32_768);
        int length = executable.Capacity;
        if (!QueryFullProcessImageName(previous, 0, executable, ref length))
        {
            int error = Marshal.GetLastWin32Error();
            if (HasExited(previous)) return;
            throw new Win32Exception(error);
        }
        if (!string.Equals(Path.GetFileName(currentExecutable), "EnhancedZuneVideoTagWorker.exe", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(executable.ToString(), currentExecutable, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The previous process is not the same video metadata worker.");

        if (!OpenProcessToken(previous, 8, out SafeAccessTokenHandle token))
        {
            int error = Marshal.GetLastWin32Error();
            token.Dispose();
            if (HasExited(previous)) return;
            throw new Win32Exception(error);
        }
        using (token)
        using (WindowsIdentity owner = new(token.DangerousGetHandle()))
        using (WindowsIdentity self = WindowsIdentity.GetCurrent())
            if (owner.User is not SecurityIdentifier previousUser ||
                self.User is not SecurityIdentifier currentUser || !previousUser.Equals(currentUser))
                throw new ArgumentException("The previous video metadata batch belongs to a different user.");

        // Waiting before acquiring the batch mutex allows the earlier batch to acquire it and finish.
        if (WaitForSingleObject(previous, uint.MaxValue) != 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static bool HasExited(SafeProcessHandle process)
    {
        uint result = WaitForSingleObject(process, 0);
        if (result == uint.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
        return result == 0;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder image, ref int size);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    private static XElement ResultElement(VideoWrite.Result result, string? source = null) =>
        new("VideoTagResult",
            new XAttribute("Version", "1"),
            source == null ? null : new XAttribute("Path", source),
            new XAttribute("Status", result.Status),
            new XAttribute("Message", XmlSafe(result.Message)),
            new XAttribute("BackupPath", result.BackupPath),
            result.SkippedFields.Select(name => new XElement("SkippedField", new XAttribute("Name", name))));

    private static (XElement, int) ExecuteBatch(List<Job> jobs)
    {
        using var batchMutex = new Mutex(false, @"Local\EnhancedZune.VideoTagWorker.Batch.v1");
        try { batchMutex.WaitOne(); }
        catch (AbandonedMutexException) { }
        try
        {
            var result = new XElement("VideoTagBatchResult", new XAttribute("Version", "1"));
            string status = "skipped";
            foreach (Job job in jobs)
            {
                VideoWrite.Result written = VideoWrite.Write(job.Path, job.Changes, job.Context);
                result.Add(ResultElement(written, job.Path));
                if (Severity(written.Status) > Severity(status)) status = written.Status;
            }
            result.Add(new XAttribute("Status", status));
            return (result, ExitCode(status));
        }
        finally { batchMutex.ReleaseMutex(); }
    }

    private static int Severity(string status) => status switch
    {
        "error" => 3, "updated" => 2, "unchanged" => 1, _ => 0
    };

    private static int ExitCode(string status) => status switch
    {
        "updated" or "unchanged" => 0, "skipped" => 2, _ => 1
    };

    private static Job ReadSingle(string source, string requestPath)
    {
        XElement root = ReadDocument(requestPath, "VideoTags", 1_048_576);
        return ReadJob(source, root);
    }

    private static List<Job> ReadBatch(string requestPath)
    {
        XElement root = ReadDocument(requestPath, "VideoTagBatch", 16_777_216);
        var jobs = new List<Job>();
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (XElement entry in root.Elements())
        {
            string? source = (string?)entry.Attribute("Path");
            if (entry.Name != "Video" || String.IsNullOrWhiteSpace(source) || entry.Attributes().Count() != 1)
                throw new ArgumentException("A video metadata batch entry is invalid.");
            if (!sources.Add(Path.GetFullPath(source)))
                throw new ArgumentException("A video metadata batch contains the same file more than once.");
            jobs.Add(ReadJob(source, entry));
        }
        if (jobs.Count == 0) throw new ArgumentException("The video metadata batch is empty.");
        return jobs;
    }

    private static XElement ReadDocument(string path, string name, int maximumRequestLength)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > maximumRequestLength)
            throw new ArgumentException("The video metadata request is too large.");
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            MaxCharactersInDocument = maximumRequestLength
        });
        XElement root = XElement.Load(reader, LoadOptions.PreserveWhitespace);
        if (root.Name != name || (string?)root.Attribute("Version") != "1" || root.Attributes().Count() != 1)
            throw new ArgumentException("The video metadata request is invalid.");
        ValidateContainerContent(root);
        return root;
    }

    private static Job ReadJob(string source, XElement entry)
    {
        ValidateContainerContent(entry);
        if (entry.Elements().Count() != 2 || entry.Elements("Changes").Count() != 1 ||
            entry.Elements("Context").Count() != 1)
            throw new ArgumentException("The video metadata request fields are invalid.");
        return new(source, ReadFields(entry.Element("Changes")!), ReadFields(entry.Element("Context")!));
    }

    private static void ValidateContainerContent(XElement element)
    {
        if (element.Nodes().Any(node => node is not XElement &&
            !(node is XText text && String.IsNullOrWhiteSpace(text.Value))))
            throw new ArgumentException("A video metadata request group contains unexpected data.");
    }

    private static Dictionary<string, string> ReadFields(XElement group)
    {
        if (group.HasAttributes) throw new ArgumentException("A video metadata field group is invalid.");
        ValidateContainerContent(group);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (XElement element in group.Elements())
        {
            string? name = (string?)element.Attribute("Name");
            if (element.Name != "Field" || name is null || !Fields.Contains(name) ||
                element.Attributes().Count() != 1 || element.HasElements ||
                element.Value.Length > 65_535 || !result.TryAdd(name, element.Value))
                throw new ArgumentException("A video metadata field is invalid.");
            string value = element.Value;
            if (value.Length == 0) continue;
            if (name is "SeasonNumber" or "EpisodeNumber" or "CategoryId" &&
                !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                throw new ArgumentException("Video season, episode, and category numbers must be nonnegative.");
            if (name == "ReleaseDate" && !DateOnly.TryParseExact(value, "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                throw new ArgumentException("The video release date must be a complete calendar date.");
        }
        return result;
    }

    private static string XmlSafe(string value) => string.Concat(value.Where(XmlConvert.IsXmlChar));
}
