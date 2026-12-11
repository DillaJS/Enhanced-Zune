using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TagLib.Mpeg4;
using File = System.IO.File;

namespace EnhancedZune.VideoMetadata;

internal static class Mp4VideoTags
{
    private sealed record TagValue(string Atom, string Value, int NumericBytes = 0);

    internal static void Edit(string path, IReadOnlyDictionary<string, string> changes)
    {
        List<TagValue> updates = [];
        foreach ((string field, string value) in changes)
        {
            switch (field)
            {
                case "Title": updates.Add(new("©nam", value)); break;
                case "ArtistName": updates.Add(new("©ART", value)); break;
                case "Genre":
                    updates.Add(new("©gen", value));
                    updates.Add(new("gnre", "", 2));
                    break;
                case "ComposerName": updates.Add(new("©wrt", value)); break;
                case "ReleaseDate": updates.Add(new("©day", value)); break;
                case "Description":
                    updates.Add(new("desc", value));
                    updates.Add(new("ldes", value));
                    break;
                case "SeriesTitle": updates.Add(new("tvsh", value)); break;
                case "SeasonNumber": updates.Add(new("tvsn", value, 4)); break;
                case "EpisodeNumber": updates.Add(new("tves", value, 4)); break;
                case "CategoryId": updates.Add(new("stik", value switch
                {
                    "5" => "10",
                    "7" => "6",
                    "8" => "9",
                    _ => ""
                }, 1)); break;
            }
        }

        if (updates.Count == 0) return;
        var before = new Mp4Inventory(path);
        string[] originalStructure = before.Read();
        HashSet<string> editedAtoms = updates.Select(update => update.Atom).ToHashSet(StringComparer.Ordinal);
        Dictionary<string, byte[]?> replacements = updates.ToDictionary(update => update.Atom, NewAtom, StringComparer.Ordinal);
        Mp4MetadataLayout.Edit(path, replacements);

        var after = new Mp4Inventory(path);
        if (!originalStructure.SequenceEqual(after.Read()))
            throw new InvalidDataException("The MP4 edit did not preserve its media layout and unrelated boxes.");
        if (!before.AppleTags.Where(atom => !editedAtoms.Contains(atom.Type))
                          .SequenceEqual(after.AppleTags.Where(atom => !editedAtoms.Contains(atom.Type))))
            throw new InvalidDataException("The MP4 edit changed unrelated tags or embedded artwork.");
        foreach ((string name, byte[]? value) in replacements)
        {
            string[] written = after.AppleTags.Where(atom => atom.Type == name).Select(atom => atom.Hash).ToArray();
            if (value == null ? written.Length != 0 :
                written.Length != 1 || written[0] != Convert.ToHexString(SHA256.HashData(value)))
                throw new InvalidDataException("The requested MP4 tag could not be read back from its Apple list.");
        }

        using (TagLib.File file = Open(path))
        {
            // TagLib exposes one Apple list, while our raw verification above checks every list.
            if (file.GetTag(TagLib.TagTypes.Apple, false) is AppleTag tag)
                foreach (TagValue update in updates)
                    if (after.AppleListCount == 1 || tag.DataBoxes(Atom(update.Atom)).Any())
                        Verify(tag, update);
        }
    }

    private static TagLib.File Open(string path)
    {
        TagLib.File file = TagLib.File.Create(path, "taglib/mp4", TagLib.ReadStyle.None);
        if (!file.PossiblyCorrupt) return file;
        file.Dispose();
        throw new InvalidDataException("The MP4 has tags or media that cannot be safely edited.");
    }

    private static TagLib.ByteVector Atom(string name) => TagLib.ByteVector.FromString(name, TagLib.StringType.Latin1);

    private static byte[]? NewAtom(TagValue update)
    {
        if (update.Value.Length == 0) return null;
        byte[] payload = update.NumericBytes == 0 ? Encoding.UTF8.GetBytes(update.Value) : Number(update);
        byte[] data = new byte[8 + payload.Length];
        data[3] = update.NumericBytes == 0 ? (byte)1 : (byte)21;
        payload.CopyTo(data, 8);
        return Mp4MetadataLayout.Wrap(update.Atom, [Mp4MetadataLayout.Wrap("data", [data])]);
    }

    private static void Verify(AppleTag tag, TagValue update)
    {
        TagLib.ByteVector atom = Atom(update.Atom);
        AppleDataBox[] items = tag.DataBoxes(atom).ToArray();
        if (update.Value.Length == 0 ? items.Length == 0 :
            items.Length == 1 && (update.NumericBytes == 0
                ? items[0].Flags == 1 && items[0].Text == update.Value
                : items[0].Flags == 21 && items[0].Data.Data.SequenceEqual(Number(update))))
            return;
        throw new InvalidDataException("The requested MP4 tag could not be read back.");
    }

    private static byte[] Number(TagValue update)
    {
        byte[] number = new byte[4];
        uint value = uint.Parse(update.Value, NumberStyles.None, CultureInfo.InvariantCulture);
        if (update.NumericBytes == 1 && value > byte.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(update));
        BinaryPrimitives.WriteUInt32BigEndian(number, value);
        return number[^update.NumericBytes..];
    }
}

internal sealed class Mp4Inventory(string path)
{
    private sealed record Box(string Type, long Start, long Payload, long End);
    private static readonly HashSet<string> TreeTypes = new(StringComparer.Ordinal)
    {
        "moov", "trak", "mdia", "minf", "stbl", "udta"
    };
    private static readonly HashSet<string> ExternalOffsetTypes = new(StringComparer.Ordinal)
    {
        "sidx", "ssix", "moof", "mfra", "iloc", "saio", "mvex"
    };

    private readonly List<Box> media = [];
    private readonly List<string> inventory = [];
    private readonly byte[] buffer = new byte[128 * 1024];
    internal List<(string Type, string Hash)> AppleTags { get; } = [];
    internal int AppleListCount { get; private set; }

    internal string[] Read()
    {
        using FileStream input = File.OpenRead(path);
        Box[] top = ReadBoxes(input, 0, input.Length).ToArray();
        if (!top.Any(box => box.Type == "ftyp") || top.Count(box => box.Type == "moov") != 1)
            throw new InvalidDataException("A recognized MP4 movie and its file type are required.");
        media.AddRange(top.Where(box => box.Type == "mdat"));
        if (media.Count == 0) throw new InvalidDataException("No MP4 media data was found.");
        foreach (Box box in top) Record(input, box, "", 0);
        return inventory.ToArray();
    }

    private void Record(FileStream input, Box box, string parent, int depth)
    {
        if (depth > 12) throw new InvalidDataException("The MP4 box nesting is too deep.");
        if (ExternalOffsetTypes.Contains(box.Type))
            throw new InvalidDataException("This MP4 uses a layout with unqualified external or fragment offsets.");
        if (box.Type is "free" or "skip" or "wide") return;
        string name = parent + "/" + box.Type;

        if (box.Type == "meta" && parent == "/moov/udta" && IsAppleMetadata(input, box))
        {
            foreach (Box item in ReadBoxes(input, box.Payload + 4, box.End))
            {
                if (item.Type == "ilst")
                {
                    AppleListCount++;
                    foreach (Box atom in ReadBoxes(input, item.Payload, item.End))
                        AppleTags.Add((atom.Type, HashRange(input, atom.Start, atom.End)));
                }
                else if (item.Type != "hdlr") Record(input, item, name, depth + 1);
            }
            return;
        }

        if (TreeTypes.Contains(box.Type))
        {
            if (box.Type != "udta")
                inventory.Add(name + "/");
            foreach (Box item in ReadBoxes(input, box.Payload, box.End))
                Record(input, item, name, depth + 1);
            if (box.Type != "udta")
                inventory.Add(name + "/end");
            return;
        }

        string hash = box.Type is "stco" or "co64"
            ? HashChunkReferences(input, box)
            : HashRange(input, box.Payload, box.End);
        inventory.Add(name + ":" + hash);
    }

    private static bool IsAppleMetadata(FileStream input, Box metadata)
    {
        Box? handler = ReadBoxes(input, metadata.Payload + 4, metadata.End).SingleOrDefault(box => box.Type == "hdlr");
        if (handler == null || handler.End - handler.Payload < 12) return false;
        input.Position = handler.Payload + 8;
        Span<byte> type = stackalloc byte[4];
        input.ReadExactly(type);
        return type.SequenceEqual("mdir"u8);
    }

    private string HashChunkReferences(FileStream input, Box box)
    {
        input.Position = box.Payload;
        Span<byte> data = stackalloc byte[12];
        input.ReadExactly(data[..8]);
        uint count = BinaryPrimitives.ReadUInt32BigEndian(data[4..8]);
        int width = box.Type == "stco" ? 4 : 8;
        if (box.End - input.Position != (long)count * width)
            throw new InvalidDataException("The MP4 chunk table is invalid.");

        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(data[..8]);
        for (uint index = 0; index < count; index++)
        {
            input.ReadExactly(data[..width]);
            long position = width == 4 ? BinaryPrimitives.ReadUInt32BigEndian(data)
                : checked((long)BinaryPrimitives.ReadUInt64BigEndian(data));
            int payload = media.FindIndex(box => position >= box.Payload && position < box.End);
            if (payload < 0) throw new InvalidDataException("An MP4 track points outside its own media payload.");
            BinaryPrimitives.WriteInt32BigEndian(data, payload);
            BinaryPrimitives.WriteInt64BigEndian(data[4..], position - media[payload].Payload);
            hash.AppendData(data);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private string HashRange(FileStream input, long start, long end)
    {
        input.Position = start;
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (input.Position < end)
        {
            int count = (int)Math.Min(buffer.Length, end - input.Position);
            input.ReadExactly(buffer.AsSpan(0, count));
            hash.AppendData(buffer, 0, count);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static IEnumerable<Box> ReadBoxes(FileStream input, long start, long end)
    {
        byte[] header = new byte[16];
        int boxes = 0;
        while (start < end)
        {
            if (end - start < 8 || ++boxes == 50_000)
                throw new InvalidDataException("The MP4 box list is invalid or too large.");
            input.Position = start;
            input.ReadExactly(header.AsSpan(0, 8));
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            int headerSize = 8;
            if (size == 1)
            {
                input.ReadExactly(header.AsSpan(8, 8));
                size = checked((long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8)));
                headerSize = 16;
            }
            else if (size == 0) size = end - start;
            if (size < headerSize || size > end - start)
                throw new InvalidDataException("The MP4 box bounds are invalid.");
            yield return new Box(Encoding.Latin1.GetString(header, 4, 4), start, start + headerSize, start + size);
            start += size;
        }
    }
}
