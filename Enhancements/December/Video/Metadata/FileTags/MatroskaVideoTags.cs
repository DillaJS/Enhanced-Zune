using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace EnhancedZune.VideoMetadata;

internal static class MatroskaVideoTags
{
    private sealed class ToolPair : IDisposable
    {
        private readonly FileStream extractor;
        private readonly FileStream editor;
        internal string ExtractorPath => extractor.Name;
        internal string EditorPath => editor.Name;

        internal ToolPair(string? directory)
        {
            string appLocal = Path.Combine(AppContext.BaseDirectory, "MKVToolNix");
            directory ??= File.Exists(Path.Combine(appLocal, "mkvextract.exe")) ||
                          File.Exists(Path.Combine(appLocal, "mkvpropedit.exe"))
                ? appLocal
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "MKVToolNix");
            if (!Path.IsPathFullyQualified(directory))
                throw new ArgumentException("An absolute Matroska tool path is required.", nameof(directory));

            extractor = Open(directory, "mkvextract.exe", "9F614F73D4CCD022DDE3A8A4A5B58B075D7F749A3E18C38BD7E6142450E6B278");
            try
            {
                editor = Open(directory, "mkvpropedit.exe", "0180DBDF435BE1ED02C47B6F4290554782119117436516D6222747B818D24D71");
            }
            catch
            {
                extractor.Dispose();
                throw;
            }
        }

        private static FileStream Open(string directory, string name, string expected)
        {
            var tool = new FileStream(Path.Combine(directory, name), FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                if (Convert.ToHexString(SHA256.HashData(tool)) != expected)
                    throw new InvalidDataException("The installed Matroska tag tool is not the verified build.");
                return tool;
            }
            catch
            {
                tool.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            editor.Dispose();
            extractor.Dispose();
        }
    }

    private sealed record Target(string Level, string Type)
    {
        internal static readonly Target Segment = new("", "");
        internal static readonly Target Collection = new("70", "COLLECTION");
        internal static readonly Target Season = new("60", "SEASON");
        internal static readonly Target Episode = new("50", "EPISODE");
    }

    private static readonly Dictionary<string, string> SegmentFields = new(StringComparer.Ordinal)
    {
        ["Title"] = "TITLE", ["ArtistName"] = "ARTIST", ["Genre"] = "GENRE",
        ["ComposerName"] = "COMPOSER", ["ConductorName"] = "CONDUCTOR",
        ["ReleaseDate"] = "DATE_RELEASED", ["Description"] = "DESCRIPTION"
    };

    internal static void Edit(
        string path, IReadOnlyDictionary<string, string> changes,
        IReadOnlyDictionary<string, string> context, string? toolDirectory)
    {
        using var tools = new ToolPair(toolDirectory);

        string state = Path.Combine(Path.GetDirectoryName(path)!, ".zunetags-" + Guid.NewGuid().ToString("N") + ".xml");
        string received = state + ".readback";
        try
        {
            bool setTitle = changes.TryGetValue("Title", out string? title);
            var before = new MatroskaInventory(path).Read(setTitle);
            XElement tags = Extract(tools.ExtractorPath, path, received, before.HasTags);
            bool categoryChanged = changes.TryGetValue("CategoryId", out string? category);
            category ??= context.GetValueOrDefault("CategoryId");
            bool television = category == "5";

            foreach ((string field, string name) in SegmentFields)
                if (changes.TryGetValue(field, out string? value))
                    Set(tags, Target.Segment, name, value);

            if (changes.TryGetValue("Description", out string? summary))
                Set(tags, Target.Segment, "SUMMARY", summary);
            if (categoryChanged)
                Set(tags, Target.Segment, "CONTENT_TYPE", category switch
                {
                    "5" => "TV Show",
                    "7" => "Music Video",
                    "8" => "Feature Film",
                    _ => ""
                });

            ApplyTelevision(tags, changes, context, television, categoryChanged && television);
            using (var output = new FileStream(state, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                new XDocument(tags).Save(output);

            var arguments = new List<string> { path, "--tags", "all:" + (tags.HasElements ? state : "") };
            if (setTitle)
            {
                arguments.Add("--edit");
                arguments.Add("info");
                arguments.Add(title!.Length == 0 ? "--delete" : "--set");
                arguments.Add(title.Length == 0 ? "title" : "title=" + title);
            }
            Run(tools.EditorPath, arguments);

            var after = new MatroskaInventory(path).Read(setTitle);
            if (!before.Preserved.SequenceEqual(after.Preserved))
                throw new InvalidDataException("The Matroska edit changed media, tracks, chapters, attachments or other file data.");
            if (setTitle && (after.Title ?? "") != title)
                throw new InvalidDataException("The Matroska segment title could not be read back.");
            File.Delete(received);
            XElement saved = Extract(tools.ExtractorPath, path, received, after.HasTags);
            if (!XNode.DeepEquals(CanonicalTags(tags), CanonicalTags(saved)))
                throw new InvalidDataException("The Matroska tag readback differs from the prepared tags.");
        }
        finally
        {
            File.Delete(state);
            File.Delete(received);
        }
    }

    private static void ApplyTelevision(
        XElement tags, IReadOnlyDictionary<string, string> changes,
        IReadOnlyDictionary<string, string> context, bool television, bool classify)
    {
        Write("SeriesTitle", Target.Collection, "TITLE");
        Write("SeasonNumber", Target.Season, "PART_NUMBER");
        Write("EpisodeNumber", Target.Episode, "PART_NUMBER");
        if (television || tags.Elements("Tag").Any(tag => Matches(tag, Target.Episode)))
        {
            Write("Title", Target.Episode, "TITLE");
            Write("Description", Target.Episode, "DESCRIPTION");
            Write("Description", Target.Episode, "SUMMARY");
            Write("ReleaseDate", Target.Episode, "DATE_RELEASED");
            Write("Genre", Target.Episode, "GENRE");
        }

        void Write(string field, Target target, string name)
        {
            if (changes.TryGetValue(field, out string? value) ||
                (classify && context.TryGetValue(field, out value) && value.Length != 0))
                Set(tags, target, name, value);
        }
    }

    private static bool Matches(XElement tag, Target target)
    {
        XElement? targets = tag.Element("Targets");
        if (targets == null) return target == Target.Segment;
        if (targets.Elements().Any(child => child.Name.LocalName is not ("TargetTypeValue" or "TargetType")))
            return false;
        string level = (string?)targets.Element("TargetTypeValue") ?? "";
        string type = (string?)targets.Element("TargetType") ?? "";
        if (target == Target.Segment)
            return level is "" or "50" && type.Length == 0;
        return level == target.Level && type.Equals(target.Type, StringComparison.OrdinalIgnoreCase);
    }

    private static XElement CanonicalTags(XElement source)
    {
        var tags = new XElement(source);
        // MKVToolNix can serialize omitted language and target level defaults explicitly.
        foreach (XElement targets in tags.Descendants("Targets"))
            if ((string?)targets.Element("TargetTypeValue") == "50") targets.Element("TargetTypeValue")!.Remove();
        foreach (XElement simple in tags.Descendants("Simple"))
        {
            XElement? language = simple.Element("TagLanguage");
            XElement? ietf = simple.Element("TagLanguageIETF");
            XElement? selected = simple.Element("DefaultLanguage");
            if (ietf?.Value == "und" && (language == null || language.Value == "und")) ietf.Remove();
            if (language?.Value == "und") language.Remove();
            if (selected?.Value == "1") selected.Remove();
        }
        return tags;
    }

    private static bool DefaultLanguage(XElement simple)
    {
        string language = (string?)simple.Element("TagLanguageIETF") ?? (string?)simple.Element("TagLanguage") ?? "und";
        string isDefault = (string?)simple.Element("DefaultLanguage") ?? "1";
        return language == "und" && isDefault == "1";
    }

    private static void Set(XElement tags, Target target, string name, string value)
    {
        XElement[] buckets = tags.Elements("Tag").Where(tag => Matches(tag, target)).ToArray();
        XElement[] entries = buckets.SelectMany(tag => tag.Elements("Simple"))
            .Where(tag => (string?)tag.Element("Name") == name && DefaultLanguage(tag)).ToArray();
        XElement? first = entries.FirstOrDefault();
        if (entries.Any(tag => tag.Element("Binary") != null || tag.Elements("Simple").Any()))
            throw new InvalidDataException("An existing Matroska tag uses a qualified value that cannot be safely replaced.");

        if (value.Length == 0)
        {
            foreach (XElement entry in entries) entry.Remove();
            foreach (XElement bucket in buckets)
                if (!bucket.Elements("Simple").Any()) bucket.Remove();
            return;
        }

        if (first != null)
        {
            first.SetElementValue("String", value);
            foreach (XElement entry in entries.Skip(1)) entry.Remove();
            foreach (XElement bucket in buckets)
                if (!bucket.Elements("Simple").Any()) bucket.Remove();
            return;
        }

        XElement? bucketForWrite = buckets.FirstOrDefault();
        if (bucketForWrite == null)
        {
            XElement targets = new("Targets");
            if (target != Target.Segment)
                targets.Add(new XElement("TargetTypeValue", target.Level), new XElement("TargetType", target.Type));
            bucketForWrite = new XElement("Tag", targets);
            tags.Add(bucketForWrite);
        }
        bucketForWrite.Add(new XElement("Simple", new XElement("Name", name), new XElement("String", value)));
    }

    private static XElement Extract(string extractor, string media, string output, bool hasTags)
    {
        if (!hasTags) return new XElement("Tags");
        Run(extractor, [media, "tags", output]);
        using XmlReader reader = XmlReader.Create(output, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            IgnoreComments = true,
            IgnoreWhitespace = true,
            XmlResolver = null,
            MaxCharactersInDocument = 8 * 1024 * 1024
        });
        XElement root = XElement.Load(reader);
        if (root.Name != "Tags") throw new InvalidDataException("The Matroska tag document is invalid.");
        return root;
    }

    private static void Run(string tool, IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(tool)!
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using Process process = Process.Start(start) ?? throw new IOException("Cannot start Matroska tag tool.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            throw new IOException("The Matroska tag operation timed out.");
        }
        if (process.ExitCode != 0)
        {
            string message = (stderr.GetAwaiter().GetResult() + stdout.GetAwaiter().GetResult()).Trim();
            throw new IOException("The Matroska tag tool could not verify the edit. " + message[..Math.Min(message.Length, 500)]);
        }
        Task.WaitAll(stdout, stderr);
    }
}

internal sealed class MatroskaInventory(string path)
{
    private sealed record Element(uint Id, long Payload, long End);
    internal sealed record Result(bool HasTags, string? Title, string[] Preserved);
    private readonly byte[] buffer = new byte[128 * 1024];

    internal Result Read(bool editingTitle)
    {
        using FileStream input = File.OpenRead(path);
        Element[] top = ReadElements(input, 0, input.Length, allowSegment: true).ToArray();
        if (top.Length != 2 || top[0].Id != 0x1A45DFA3 || top[1].Id != 0x18538067)
            throw new InvalidDataException("A single Matroska segment is required.");
        Element? type = ReadElements(input, top[0].Payload, top[0].End)
            .SingleOrDefault(item => item.Id == 0x4282);
        if (type == null || ReadText(input, type) != "matroska")
            throw new InvalidDataException("The file does not contain a Matroska document.");
        var preserved = new List<string> { Hash(input, top[0]) };
        bool hasTags = false;
        string? title = null;
        int tracks = 0, clusters = 0, info = 0;
        foreach (Element item in ReadElements(input, top[1].Payload, top[1].End))
        {
            switch (item.Id)
            {
                case 0xEC: case 0xBF: case 0x114D9B74:
                    break; // Layout padding, a regenerated checksum, or relocated segment index.
                case 0x1254C367:
                    if (hasTags) throw new InvalidDataException("Multiple Matroska tag blocks are unqualified for editing.");
                    hasTags = true;
                    CheckTags(input, item, 0);
                    break;
                case 0x1549A966:
                    info++;
                    foreach (Element child in ReadElements(input, item.Payload, item.End))
                    {
                        if (child.Id == 0x7BA9)
                        {
                            if (title != null) throw new InvalidDataException("More than one Matroska segment title was found.");
                            title = ReadText(input, child);
                            if (editingTitle) continue;
                        }
                        if (child.Id is not (0xEC or 0xBF))
                            preserved.Add(Hash(input, child));
                    }
                    break;
                default:
                    if (item.Id == 0x1654AE6B) tracks++;
                    if (item.Id == 0x1F43B675) clusters++;
                    preserved.Add(Hash(input, item));
                    break;
            }
        }
        if (info != 1 || tracks != 1 || clusters == 0)
            throw new InvalidDataException("Matroska track or media boundaries are invalid.");
        return new Result(hasTags, title, preserved.ToArray());
    }

    private static void CheckTags(FileStream input, Element parent, int depth)
    {
        if (depth > 12) throw new InvalidDataException("The Matroska tag nesting is too deep.");
        foreach (Element child in ReadElements(input, parent.Payload, parent.End))
        {
            if (child.Id is 0xEC or 0xBF) continue;
            switch (parent.Id)
            {
                case 0x1254C367 when child.Id == 0x7373:
                case 0x7373 when child.Id is 0x63C0 or 0x67C8:
                case 0x67C8 when child.Id == 0x67C8:
                    CheckTags(input, child, depth + 1);
                    break;
                case 0x63C0 when child.Id is 0x68CA or 0x63CA or 0x63C5 or 0x63C9 or 0x63C4 or 0x63C6:
                case 0x67C8 when child.Id is 0x45A3 or 0x447A or 0x447B or 0x4484 or 0x4487 or 0x4485:
                    break;
                default:
                    throw new InvalidDataException("An unknown Matroska tag element cannot be safely edited.");
            }
        }
    }

    private static string ReadText(FileStream input, Element item)
    {
        long size = item.End - item.Payload;
        if (size > 262_144) throw new InvalidDataException("The Matroska text element is too large.");
        byte[] bytes = new byte[size];
        input.Position = item.Payload;
        input.ReadExactly(bytes);
        return new UTF8Encoding(false, true).GetString(bytes);
    }

    private string Hash(FileStream input, Element item)
    {
        input.Position = item.Payload;
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (input.Position < item.End)
        {
            int count = (int)Math.Min(buffer.Length, item.End - input.Position);
            input.ReadExactly(buffer.AsSpan(0, count));
            hash.AppendData(buffer, 0, count);
        }
        return item.Id.ToString("X") + ":" + Convert.ToHexString(hash.GetHashAndReset());
    }

    private static IEnumerable<Element> ReadElements(FileStream input, long start, long end, bool allowSegment = false)
    {
        int elements = 0;
        while (start < end)
        {
            if (++elements == 1_000_000) throw new InvalidDataException("The Matroska element list is too large.");
            input.Position = start;
            uint id = checked((uint)ReadVint(input, end, id: true).Value);
            (ulong size, bool unknown) = ReadVint(input, end, id: false);
            long payload = input.Position;
            if (unknown && !(allowSegment && id == 0x18538067))
                throw new InvalidDataException("An unknown-size Matroska element cannot be safely edited.");
            if (!unknown && size > (ulong)(end - payload))
                throw new InvalidDataException("The Matroska element size is invalid.");
            start = unknown ? end : payload + (long)size;
            yield return new Element(id, payload, start);
        }
    }

    private static (ulong Value, bool Unknown) ReadVint(FileStream input, long end, bool id)
    {
        int first = input.Position < end ? input.ReadByte() : -1;
        if (first <= 0) throw new InvalidDataException("The Matroska variable-size integer is invalid.");
        int marker = 128;
        int width = 1;
        while ((first & marker) == 0)
        {
            marker >>= 1;
            width++;
        }
        if ((id && width > 4) || width - 1 > end - input.Position)
            throw new InvalidDataException("The Matroska variable-size integer is out of bounds.");
        ulong value = (ulong)(id ? first : first & (marker - 1));
        for (int i = 1; i < width; i++) value = (value << 8) | (uint)input.ReadByte();
        return (value, !id && value == (1UL << (width * 7)) - 1);
    }
}
