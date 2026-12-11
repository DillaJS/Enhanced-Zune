using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Xml;
using Microsoft.Iris;
using ZuneUI;

namespace EnhancedZune.VideoInfo
{
    internal static class VideoFileWriteQueue
    {
        sealed class ManualEdit
        {
            internal readonly WeakReference Model;
            internal readonly List<VideoFileEdit> Files;
            internal ManualEdit(MetadataEditMedia model, List<VideoFileEdit> files)
            {
                Model = new WeakReference(model);
                Files = files;
            }
        }

        static readonly object gate = new object();
        static readonly List<ManualEdit> prepared = new List<ManualEdit>();

        internal static void PrepareManual(MetadataEditMedia model)
        {
            try
            {
                ManualFailed(model);
                List<VideoFileEdit> edits = VideoFileEdit.CaptureManual(model);
                lock (gate)
                {
                    if (edits.Count > 0) prepared.Add(new ManualEdit(model, edits));
                }
            }
            catch (Exception error)
            {
                FeatureLog.Error("prepare video file tags", error);
            }
        }

        internal static void ManualCompleted(MetadataEditMedia model)
        {
            List<VideoFileEdit> edits;
            lock (gate) edits = TakeManual(model);
            if (edits != null)
                foreach (VideoFileEdit edit in edits) edit.Complete(true);
            Enqueue(edits);
        }

        internal static void ManualFailed(MetadataEditMedia model)
        {
            List<VideoFileEdit> edits;
            lock (gate) edits = TakeManual(model);
            if (edits != null)
                foreach (VideoFileEdit edit in edits) edit.Complete(false);
        }

        static List<VideoFileEdit> TakeManual(MetadataEditMedia model)
        {
            List<VideoFileEdit> edits = null;
            for (int i = prepared.Count - 1; i >= 0; i--)
            {
                ManualEdit item = prepared[i];
                object key = item.Model.Target;
                if (key == null || Object.ReferenceEquals(key, model))
                {
                    if (key != null) edits = item.Files;
                    else foreach (VideoFileEdit edit in item.Files) edit.Complete(false);
                    prepared.RemoveAt(i);
                }
            }
            return edits;
        }

        internal static void Enqueue(List<VideoFileEdit> files)
        {
            if (files == null || files.Count == 0) return;
            List<VideoFileEdit> ready = new List<VideoFileEdit>(files.Count);
            VideoFileWriteReport report = new VideoFileWriteReport();
            foreach (VideoFileEdit file in files)
            {
                if (file.Approved) ready.Add(file);
                else
                {
                    FeatureLog.Write("video file tags not prepared id=" + file.MediaId);
                    report.Add(file, VideoTagOutcome.NotWritten, file.PreparationFailure, null);
                }
            }
            if (ready.Count == 0)
            {
                Report(report);
                return;
            }
            files = ready;
            string request = null;
            Process process = null;
            try
            {
                string worker = NativeVideoFileSave.Worker;
                if (!File.Exists(worker)) throw new FileNotFoundException("The video file tag writer is unavailable.");

                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (String.IsNullOrEmpty(local)) throw new IOException("The video tag request folder is unavailable.");
                string requests = Path.Combine(local, @"EnhancedZune\VideoTagEdits\Requests");
                Directory.CreateDirectory(requests);
                if ((File.GetAttributes(requests) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("The video tag request folder is linked.");
                request = Path.Combine(requests, Guid.NewGuid().ToString("N") + ".xml");
                using (FileStream output = new FileStream(request, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (XmlWriter xml = XmlWriter.Create(output))
                {
                    xml.WriteStartElement("VideoTagBatch");
                    xml.WriteAttributeString("Version", "1");
                    foreach (VideoFileEdit edit in files)
                    {
                        xml.WriteStartElement("Video");
                        xml.WriteAttributeString("Path", edit.Path);
                        WriteFields(xml, "Changes", edit.Changes);
                        WriteFields(xml, "Context", edit.Context);
                        xml.WriteEndElement();
                    }
                    xml.WriteEndElement();
                }

                string active = Path.Combine(requests, "LatestBatch.txt");
                ProcessStartInfo start = new ProcessStartInfo(worker, "--batch " + Quote(request) + ReadPrevious(active));
                start.UseShellExecute = false;
                start.CreateNoWindow = true;
                start.WindowStyle = ProcessWindowStyle.Hidden;
                start.WorkingDirectory = Path.GetDirectoryName(worker);
                start.RedirectStandardOutput = true;
                start.StandardOutputEncoding = Encoding.UTF8;
                process = Process.Start(start);
                RecordPrevious(active, process);
                FeatureLog.Write("video file tag batch started count=" + files.Count);
                Process launched = process;
                string submitted = request;
                if (!ThreadPool.QueueUserWorkItem(delegate(object unused) { Observe(launched, submitted, files, report); }))
                    throw new IOException("Zune could not monitor the video file tag writer.");
                process = null;
                request = null;
            }
            catch (Exception error)
            {
                FeatureLog.Error("start video file tags", error);
                report.AddBatch(files, process == null ? VideoTagOutcome.NotWritten : VideoTagOutcome.Unconfirmed,
                    error.Message);
                Report(report);
            }
            finally
            {
                if (process != null) process.Dispose();
                DeleteRequest(request);
            }
        }

        static string ReadPrevious(string path)
        {
            if (!File.Exists(path)) return String.Empty;
            FileInfo info = new FileInfo(path);
            if (info.Length > 80 || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The previous video tag batch could not be checked.");
            string[] fields = File.ReadAllText(path).Trim().Split(' ');
            int id;
            long time;
            if (fields.Length != 2 || !Int32.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out id) ||
                !Int64.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out time) || id <= 0 || time <= 0)
                throw new IOException("The previous video tag batch could not be checked.");
            return " --after " + id.ToString(CultureInfo.InvariantCulture) + " " + time.ToString(CultureInfo.InvariantCulture);
        }

        static void RecordPrevious(string path, Process process)
        {
            string identity;
            try
            {
                identity = process.Id.ToString(CultureInfo.InvariantCulture) + " " +
                    process.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture);
            }
            catch (InvalidOperationException)
            {
                if (process.HasExited) return;
                throw;
            }
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (FileStream bytes = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (StreamWriter writer = new StreamWriter(bytes, new UTF8Encoding(false))) writer.WriteLine(identity);
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally
            {
                DeleteRequest(temp);
            }
        }

        static void Observe(Process process, string request, List<VideoFileEdit> files, VideoFileWriteReport report)
        {
            try
            {
                using (process)
                {
                    string result = process.StandardOutput.ReadToEnd();
                    process.WaitForExit();
                    report.Add(Outcome(result, files));
                }
            }
            catch (Exception error)
            {
                FeatureLog.Error("write video file tags", error);
                report.AddBatch(files, VideoTagOutcome.Unconfirmed, error.Message);
            }
            finally
            {
                DeleteRequest(request);
            }
            Report(report);
        }

        static void DeleteRequest(string path)
        {
            try
            {
                if (path != null && File.Exists(path)) File.Delete(path);
            }
            catch (IOException error)
            {
                FeatureLog.Error("remove video tag request", error);
            }
            catch (UnauthorizedAccessException error)
            {
                FeatureLog.Error("remove video tag request", error);
            }
        }

        static void WriteFields(XmlWriter xml, string section, Dictionary<string, string> fields)
        {
            xml.WriteStartElement(section);
            foreach (KeyValuePair<string, string> field in fields)
            {
                xml.WriteStartElement("Field");
                xml.WriteAttributeString("Name", field.Key);
                xml.WriteString(field.Value);
                xml.WriteEndElement();
            }
            xml.WriteEndElement();
        }

        static VideoFileWriteReport Outcome(string result, List<VideoFileEdit> files)
        {
            if (String.IsNullOrEmpty(result) || result.Length > 1048576)
                throw new IOException("The video tag writer returned an invalid result.");
            XmlReaderSettings policy = new XmlReaderSettings();
            policy.ProhibitDtd = true;
            policy.XmlResolver = null;
            XmlDocument document = new XmlDocument();
            document.XmlResolver = null;
            using (StringReader input = new StringReader(result))
            using (XmlReader reader = XmlReader.Create(input, policy)) document.Load(reader);
            XmlElement root = document.DocumentElement;
            if (root == null || root.Name != "VideoTagBatchResult" || root.GetAttribute("Version") != "1")
                throw new IOException("The video tag writer returned an invalid result.");
            XmlNodeList entries = root.SelectNodes("VideoTagResult");
            if (entries.Count != files.Count)
            {
                string detail = root.GetAttribute("Message");
                throw new IOException(String.IsNullOrEmpty(detail)
                    ? "The video tag writer returned an incomplete result." : detail);
            }

            VideoFileWriteReport report = new VideoFileWriteReport();
            for (int i = 0; i < entries.Count; i++)
            {
                XmlElement entry = (XmlElement)entries[i];
                if (!String.Equals(entry.GetAttribute("Path"), files[i].Path, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("A tag result did not match its selected video.");
                string status = entry.GetAttribute("Status");
                bool success = status == "updated" || status == "unchanged";
                XmlNodeList fields = entry.SelectNodes("SkippedField");
                if (success && fields.Count == 0) continue;
                string message = entry.GetAttribute("Message");
                VideoTagOutcome outcome;
                if (success)
                {
                    outcome = VideoTagOutcome.Partial;
                    message = "Some fields cannot be written to this file format.";
                }
                else if ((status != "skipped" && status != "error") || entry.GetAttribute("BackupPath").Length != 0)
                    outcome = VideoTagOutcome.Unconfirmed;
                else
                    outcome = VideoTagOutcome.NotWritten;
                List<string> skipped = new List<string>();
                foreach (XmlElement field in fields)
                {
                    string name = field.GetAttribute("Name");
                    if (name.Length != 0 && files[i].Changes.ContainsKey(name)) skipped.Add(name);
                }
                report.Add(files[i], outcome, message, skipped);
            }
            FeatureLog.Write("video file tag batch completed total=" + files.Count + " incomplete=" + report.Count);
            return report;
        }

        static string Quote(string path)
        {
            if (path.IndexOf('"') >= 0 || path.EndsWith("\\", StringComparison.Ordinal))
                throw new IOException("The video tag writer received an invalid file path.");
            return "\"" + path + "\"";
        }

        static void Report(VideoFileWriteReport report)
        {
            if (report.Count == 0) return;
            try
            {
                FeatureLog.Write(report.FirstReason);
                Application.DeferredInvoke(delegate(object unused)
                {
                    report.Show();
                }, null);
            }
            catch (Exception error)
            {
                FeatureLog.Error("report video file tags", error);
            }
        }
    }
}
