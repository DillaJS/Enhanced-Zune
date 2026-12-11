namespace ZuneMusic;

// Tag-only supplement for an already identified AIFF. A read-only abstraction
// makes the absence of a media-write path explicit, even inside TagLib.
internal static class AiffTagFallback
{
    internal sealed record Tags(string Title, string Album, string Artist, string AlbumArtist,
        string Genre, uint Year, uint Track, uint Disc, byte[]? Picture, string? PictureExtension);

    internal static bool TryRead(string path, out Tags tags)
    {
        tags = new("", "", "", "", "", 0, 0, 0, null, null);
        try
        {
            using var file = TagLib.File.Create(new ReadOnlyFile(path), "taglib/aiff", TagLib.ReadStyle.None);
            if (file.PossiblyCorrupt) return false;
            var tag = file.Tag;
            byte[]? picture = null;
            string? extension = null;
            foreach (var candidate in tag.Pictures.OrderBy(p => p.Type == TagLib.PictureType.FrontCover ? 0 : 1))
            {
                extension = candidate.MimeType?.ToLowerInvariant() switch
                {
                    "image/jpeg" or "image/jpg" => ".jpg", "image/png" => ".png",
                    "image/webp" => ".webp", "image/bmp" => ".bmp", _ => null
                };
                if (extension == null || candidate.Data.Count <= 0 || candidate.Data.Count > 8 * 1024 * 1024) continue;
                picture = candidate.Data.Data;
                break;
            }
            tags = new(Text(tag.Title, 511), Text(tag.Album, 511), Text(tag.FirstPerformer, 511),
                Text(tag.FirstAlbumArtist, 511), Text(tag.FirstGenre, 511),
                tag.Year is >= 1 and <= 9999 ? tag.Year : 0, tag.Track <= int.MaxValue ? tag.Track : 0,
                tag.Disc, picture, picture == null ? null : extension);
            return true;
        }
        catch
        {
            // Optional tag parsing must not reject audio the existing reader accepts.
            return false;
        }
    }

    static string Text(string? value, int limit)
    {
        value = value?.Trim() ?? "";
        if (value.Length <= limit) return value;
        if (char.IsHighSurrogate(value[limit - 1])) limit--;
        return value[..limit];
    }

    sealed class ReadOnlyFile(string path) : TagLib.File.IFileAbstraction
    {
        public string Name => path;
        public Stream ReadStream => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        public Stream WriteStream => throw new NotSupportedException("Metadata fallback is read-only.");
        public void CloseStream(Stream stream) => stream.Dispose();
    }
}
