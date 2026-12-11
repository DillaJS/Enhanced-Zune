using System.Buffers.Binary;
using System.Text;

namespace EnhancedZune.VideoMetadata;

internal static class Mp4MetadataLayout
{
    private readonly record struct Box(string Type, long Start, long Payload, long End);
    private sealed record AppleSlot(Box UserData, Box Metadata, Box? Items, HashSet<string> ExistingAtoms)
    {
        internal readonly Dictionary<string, byte[]?> Changes = new(StringComparer.Ordinal);
    }
    private static readonly HashSet<string> OffsetTree = new(StringComparer.Ordinal)
    {
        "moov", "trak", "mdia", "minf", "stbl"
    };

    internal static void Edit(string path, IReadOnlyDictionary<string, byte[]?> changes)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(path)!, ".zunetags-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Box movie = ReadFileBoxes(source).Single(box => box.Type == "moov");
                long size = movie.End - movie.Payload;
                if (size > 64L * 1024 * 1024)
                    throw new InvalidDataException("The MP4 movie metadata is too large to safely edit.");
                var moov = new byte[size];
                source.Position = movie.Payload;
                source.ReadExactly(moov);
                byte[] edited = EditMovie(moov, changes);
                long delta = edited.LongLength - (movie.End - movie.Start);
                ShiftChunkOffsets(edited, ReadBoxes(edited, 0, edited.Length).Single(), delta, movie.End);

                using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                byte[] buffer = new byte[128 * 1024];
                Copy(source, output, buffer, 0, movie.Start);
                output.Write(edited);
                Copy(source, output, buffer, movie.End, source.Length);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static byte[] EditMovie(byte[] moviePayload, IReadOnlyDictionary<string, byte[]?> changes)
    {
        var movie = new ReadOnlyMemory<byte>(moviePayload);
        Box[] children = ReadBoxes(moviePayload, 0, moviePayload.Length);
        Box[] userData = children.Where(child => child.Type == "udta").ToArray();
        List<AppleSlot> slots = FindAppleSlots(moviePayload, userData, out bool hasMetadata);
        var written = new List<ReadOnlyMemory<byte>>();
        if (slots.Count == 0)
        {
            if (hasMetadata) throw new InvalidDataException("This MP4 uses an unqualified metadata handler.");
            foreach (Box child in children)
                written.Add(userData.Length > 0 && child == userData[0]
                    ? AddMetadata(Payload(movie, child), changes)
                    : Raw(movie, child));
            if (userData.Length == 0) written.Add(AddMetadata(ReadOnlyMemory<byte>.Empty, changes));
            return Wrap("moov", written);
        }

        AppleSlot primary = slots.FirstOrDefault(slot => slot.Items.HasValue) ?? slots[0];
        foreach ((string atom, byte[]? replacement) in changes)
        {
            AppleSlot[] owners = slots.Where(slot => slot.ExistingAtoms.Contains(atom)).ToArray();
            if (owners.Length > 1)
                throw new InvalidDataException("The MP4 has conflicting Apple lists for an edited field.");
            if (replacement != null || owners.Length == 1)
                (owners.Length == 1 ? owners[0] : primary).Changes.Add(atom, replacement);
        }

        foreach (Box child in children)
        {
            var edits = slots.Where(slot => slot.UserData == child && slot.Changes.Count != 0)
                .ToDictionary(slot => slot.Metadata);
            if (edits.Count == 0)
            {
                written.Add(Raw(movie, child));
                continue;
            }

            var edited = new List<ReadOnlyMemory<byte>>();
            foreach (Box item in Children(moviePayload, child))
                edited.Add(edits.TryGetValue(item, out AppleSlot? slot)
                    ? EditMeta(Payload(movie, item), slot.Changes)
                    : Raw(movie, item));
            written.Add(Wrap("udta", edited));
        }
        return Wrap("moov", written);
    }

    private static List<AppleSlot> FindAppleSlots(byte[] movie, Box[] userData, out bool hasMetadata)
    {
        hasMetadata = false;
        var slots = new List<AppleSlot>();
        foreach (Box user in userData)
        foreach (Box metadata in Children(movie, user).Where(box => box.Type == "meta"))
        {
            hasMetadata = true;
            Box[] children = ReadBoxes(movie, checked((int)metadata.Payload + 4), checked((int)metadata.End));
            Box[] handlers = children.Where(box => box.Type == "hdlr").ToArray();
            if (handlers.Length > 1) throw new InvalidDataException("The MP4 has conflicting metadata handlers.");
            if (handlers.Length != 1 || handlers[0].End - handlers[0].Payload < 12 ||
                !movie.AsSpan(checked((int)handlers[0].Payload + 8), 4).SequenceEqual("mdir"u8))
                continue;

            Box[] lists = children.Where(box => box.Type == "ilst").ToArray();
            if (lists.Length > 1) throw new InvalidDataException("The MP4 has multiple Apple lists in one metadata box.");
            HashSet<string> atoms = lists.Length == 0
                ? new HashSet<string>(StringComparer.Ordinal)
                : Children(movie, lists[0]).Select(item => item.Type).ToHashSet(StringComparer.Ordinal);
            slots.Add(new AppleSlot(user, metadata, lists.Length == 0 ? null : lists[0], atoms));
        }
        return slots;
    }

    private static Box[] Children(byte[] input, Box parent) =>
        ReadBoxes(input, checked((int)parent.Payload), checked((int)parent.End));

    private static byte[] AddMetadata(ReadOnlyMemory<byte> content, IReadOnlyDictionary<string, byte[]?> changes)
    {
        byte[] handler = new byte[25];
        "mdirappl"u8.CopyTo(handler.AsSpan(8));
        var items = ReadBoxes(content.Span, 0, content.Length).Select(box => Raw(content, box)).ToList();
        items.Add(Wrap("meta", [new byte[4], Wrap("hdlr", [handler]), EditList(ReadOnlyMemory<byte>.Empty, changes)]));
        return Wrap("udta", items);
    }

    private static byte[] EditMeta(ReadOnlyMemory<byte> content, IReadOnlyDictionary<string, byte[]?> changes)
    {
        var written = new List<ReadOnlyMemory<byte>> { content[..4] };
        Box[] children = ReadBoxes(content.Span, 4, content.Length);
        foreach (Box child in children)
            written.Add(child.Type == "ilst"
                ? EditList(Payload(content, child), changes)
                : Raw(content, child));
        if (children.All(child => child.Type != "ilst"))
            written.Add(EditList(ReadOnlyMemory<byte>.Empty, changes));
        return Wrap("meta", written);
    }

    private static byte[] EditList(ReadOnlyMemory<byte> content, IReadOnlyDictionary<string, byte[]?> changes)
    {
        var written = new List<ReadOnlyMemory<byte>>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (Box child in ReadBoxes(content.Span, 0, content.Length))
        {
            if (!changes.TryGetValue(child.Type, out byte[]? replacement))
            {
                written.Add(Raw(content, child));
                continue;
            }
            if (used.Add(child.Type) && replacement != null)
                written.Add(replacement);
        }
        foreach ((string type, byte[]? data) in changes)
            if (!used.Contains(type) && data != null) written.Add(data);
        return Wrap("ilst", written);
    }

    internal static byte[] Wrap(string type, IReadOnlyList<ReadOnlyMemory<byte>> children)
    {
        int total = checked(8 + children.Sum(child => child.Length));
        byte[] box = new byte[total];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)total);
        if (Encoding.Latin1.GetBytes(type.AsSpan(), box.AsSpan(4, 4)) != 4)
            throw new ArgumentException("An MP4 atom type must have four bytes.", nameof(type));
        int cursor = 8;
        foreach (ReadOnlyMemory<byte> child in children)
        {
            child.Span.CopyTo(box.AsSpan(cursor));
            cursor += child.Length;
        }
        return box;
    }

    private static void ShiftChunkOffsets(byte[] bytes, Box parent, long delta, long oldMovieEnd)
    {
        if (delta == 0) return;
        foreach (Box box in ReadBoxes(bytes, checked((int)parent.Payload), checked((int)parent.End)))
        {
            if (OffsetTree.Contains(box.Type))
                ShiftChunkOffsets(bytes, box, delta, oldMovieEnd);
            if (box.Type is not ("stco" or "co64")) continue;
            Span<byte> payload = bytes.AsSpan(checked((int)box.Payload), checked((int)(box.End - box.Payload)));
            int width = box.Type == "stco" ? 4 : 8;
            for (int cursor = 8; cursor < payload.Length; cursor += width)
            {
                Span<byte> offset = payload.Slice(cursor, width);
                long old = width == 4 ? BinaryPrimitives.ReadUInt32BigEndian(offset)
                    : checked((long)BinaryPrimitives.ReadUInt64BigEndian(offset));
                if (old < oldMovieEnd) continue;
                long updated = checked(old + delta);
                if (width == 4) BinaryPrimitives.WriteUInt32BigEndian(offset, checked((uint)updated));
                else BinaryPrimitives.WriteUInt64BigEndian(offset, checked((ulong)updated));
            }
        }
    }

    private static void Copy(FileStream source, FileStream output, byte[] buffer, long start, long end)
    {
        source.Position = start;
        while (source.Position < end)
        {
            int count = (int)Math.Min(buffer.Length, end - source.Position);
            source.ReadExactly(buffer.AsSpan(0, count));
            output.Write(buffer.AsSpan(0, count));
        }
    }

    private static IEnumerable<Box> ReadFileBoxes(FileStream file)
    {
        byte[] header = new byte[16];
        for (long position = 0; position < file.Length;)
        {
            file.Position = position;
            file.ReadExactly(header.AsSpan(0, 8));
            if (BinaryPrimitives.ReadUInt32BigEndian(header) == 1)
                file.ReadExactly(header.AsSpan(8, 8));
            Box box = ReadBox(header, position, file.Length);
            yield return box;
            position = box.End;
        }
    }

    private static Box[] ReadBoxes(ReadOnlySpan<byte> bytes, int start, int end)
    {
        var children = new List<Box>();
        for (int position = start; position < end;)
        {
            Box box = ReadBox(bytes.Slice(position, Math.Min(16, end - position)), position, end);
            children.Add(box);
            position = checked((int)box.End);
        }
        return children.ToArray();
    }

    private static Box ReadBox(ReadOnlySpan<byte> header, long start, long end)
    {
        if (header.Length < 8) throw new InvalidDataException("The MP4 atom header is incomplete.");
        long size = BinaryPrimitives.ReadUInt32BigEndian(header);
        int headerSize = 8;
        if (size == 1)
        {
            if (header.Length < 16) throw new InvalidDataException("The MP4 atom header is incomplete.");
            size = checked((long)BinaryPrimitives.ReadUInt64BigEndian(header[8..]));
            headerSize = 16;
        }
        if (size == 0) size = end - start;
        if (size < headerSize || size > end - start)
            throw new InvalidDataException("The MP4 atom size is invalid.");
        return new Box(Encoding.Latin1.GetString(header[4..8]), start, start + headerSize, start + size);
    }

    private static ReadOnlyMemory<byte> Payload(ReadOnlyMemory<byte> bytes, Box box) =>
        bytes.Slice(checked((int)box.Payload), checked((int)(box.End - box.Payload)));

    private static ReadOnlyMemory<byte> Raw(ReadOnlyMemory<byte> bytes, Box box) =>
        bytes.Slice(checked((int)box.Start), checked((int)(box.End - box.Start)));
}
