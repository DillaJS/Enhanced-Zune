using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace EnhancedZune.AlbumInfo.Worker;

internal sealed class ITunesConnector(Func<Uri, CancellationToken, Task<byte[]>> read)
{
    private const string Storefront = "SA";
    private const int MaximumResults = 20;
    private const int MaximumTracks = 200;
    private const string Site = "https://itunes.apple.com";

    internal async Task<byte[]> Search(string value, CancellationToken cancel)
    {
        using var request = Parse(value);
        JsonElement input = request.RootElement;
        if (input.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("iTunes search requires an album and artist.");

        string title = QueryText(Text(input, "title"));
        string artist = QueryText(Text(input, "artist"));
        string[] titles = LatinNames(input, "titles");
        string[] artists = LatinNames(input, "artists");
        var titleKeys = new HashSet<string>(new[] { title }.Concat(titles).Select(MetadataService.ScoreText));
        var artistKeys = new HashSet<string>(new[] { artist }.Concat(artists).Select(MetadataService.ScoreText));
        var queries = new List<string> { title + " " + artist, title };
        if (artists.Length != 0)
            queries.Add(title + " " + artists[0]);
        if (titles.Length != 0)
            queries.Add(artists.Length == 0 ? titles[0] : titles[0] + " " + artists[0]);

        var candidates = new Dictionary<long, (int Rank, XElement Album)>();
        Exception? failure = null;
        bool responded = false;
        foreach (string query in queries.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (cancel.IsCancellationRequested)
                break;
            try
            {
                string term = Uri.EscapeDataString(query);
                var url = new Uri($"{Site}/search?country={Storefront}&media=music&entity=album&limit={MaximumResults}&term={term}");
                using var reply = Parse(await read(url, cancel));
                foreach (JsonElement row in Results(reply))
                {
                    string name = Text(row, "collectionName");
                    string performer = Text(row, "artistName");
                    long id = Number(row, "collectionId");
                    if (id <= 0 || !IsAlbum(row) || string.IsNullOrEmpty(performer) ||
                        !titleKeys.Contains(MetadataService.ScoreText(name)))
                        continue;

                    // Candidate titles must agree; a different artist is
                    // still spelled as Apple returned it, never an alias.
                    int rank = artistKeys.Contains(MetadataService.ScoreText(performer)) ? 1 : 0;
                    if (!candidates.TryGetValue(id, out var existing) || rank > existing.Rank)
                        candidates[id] = (rank, Album(row));
                }
                responded = true;
                if (candidates.Values.Any(row => row.Rank != 0))
                    break;
            }
            catch (Exception error) when (error is IOException or HttpRequestException or JsonException or OperationCanceledException)
            {
                failure = error;
            }
        }

        if (!responded && failure != null)
            throw new IOException("iTunes album search is temporarily unavailable.", failure);
        return Wire("albums", candidates.Values.OrderByDescending(row => row.Rank)
            .Take(MaximumResults).Select(row => row.Album));
    }

    internal async Task<byte[]> Details(string value, CancellationToken cancel)
    {
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long id) ||
            id <= 0 || value[0] == '0')
            throw new ArgumentException("An iTunes album ID is required.");

        var url = new Uri($"{Site}/lookup?country={Storefront}&entity=song&limit={MaximumTracks}&id={id}");
        using var reply = Parse(await read(url, cancel));
        var rows = Results(reply).ToArray();
        var headers = rows.Where(row => IsAlbum(row) && Number(row, "collectionId") == id).ToArray();
        if (headers.Length != 1)
            throw new InvalidDataException("iTunes album identity is unavailable.");

        JsonElement header = headers[0];
        int total = PositiveInt(header, "trackCount");
        var tracks = rows.Where(row => IsSong(row) && Number(row, "collectionId") == id).ToArray();
        if (total <= 0 || total > MaximumTracks || tracks.Length != total)
            throw new InvalidDataException("The iTunes release does not have a complete song list.");

        var ids = new HashSet<long>();
        var media = new XElement("media");
        foreach (var disc in tracks.GroupBy(row => PositiveInt(row, "discNumber")).OrderBy(group => group.Key))
        {
            if (disc.Key <= 0 || disc.Key > MaximumTracks)
                throw new InvalidDataException("An iTunes disc number is unavailable.");
            var medium = new XElement("medium", new XAttribute("position", media.Elements().Count() + 1),
                new XAttribute("disc-known", "true"), new XAttribute("disc-number", disc.Key),
                new XAttribute("track-count", disc.Count()));
            int next = 1;
            foreach (JsonElement row in disc.OrderBy(row => PositiveInt(row, "trackNumber")))
            {
                long trackId = Number(row, "trackId");
                if (PositiveInt(row, "trackNumber") != next || trackId <= 0 || !ids.Add(trackId))
                    throw new InvalidDataException("The iTunes track positions or identities are incomplete.");
                medium.Add(Track(row, trackId, next++));
            }
            media.Add(medium);
        }

        XElement album = Album(header);
        album.SetAttributeValue("tracks-complete", "true");
        album.Add(media);
        return Wire("details", new[] { album });
    }

    private static bool IsAlbum(JsonElement row) =>
        Text(row, "wrapperType") == "collection" && Text(row, "collectionType") == "Album";

    private static bool IsSong(JsonElement row) =>
        Text(row, "wrapperType") == "track" && Text(row, "kind") == "song";

    private static XElement Album(JsonElement row)
    {
        long id = Number(row, "collectionId");
        string title = Text(row, "collectionName");
        string artist = Text(row, "artistName");
        if (id <= 0 || title.Length == 0 || artist.Length == 0)
            throw new InvalidDataException("An iTunes album is missing its title or artist.");
        var album = new XElement("album", new XAttribute("source", "itunes"), new XAttribute("id", id),
            new XElement("title", title), new XElement("artist-display", artist));
        if (DateTimeOffset.TryParse(Text(row, "releaseDate"), CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var release))
            album.Add(new XElement("release-date", release.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        if (PositiveInt(row, "trackCount") is int count && count > 0)
            album.Add(new XElement("track-count", count));
        AddGenre(album, row);
        AddArtist(album, row, artist);
        // Store artwork and previews are promotional assets. This metadata
        // lookup links to the release and leaves artwork to existing sources.
        album.Add(new XElement("source-url", $"https://music.apple.com/sa/album/{id}"));
        return album;
    }

    private static XElement Track(JsonElement row, long id, int position)
    {
        string title = Text(row, "trackName");
        if (title.Length == 0)
            throw new InvalidDataException("An iTunes song has no title.");
        string artist = Text(row, "artistName");
        var track = new XElement("track", new XAttribute("id", id), new XAttribute("position", position),
            new XElement("title", title));
        if (artist.Length > 0)
        {
            track.Add(new XElement("artist-display", artist));
            AddArtist(track, row, artist);
        }
        if (Number(row, "trackTimeMillis") is long duration && duration > 0)
            track.Add(new XElement("duration-ms", duration));
        AddGenre(track, row);
        return track;
    }

    private static void AddGenre(XElement output, JsonElement row)
    {
        string genre = Text(row, "primaryGenreName");
        if (genre.Length > 0)
            output.Add(new XElement("genre", genre));
    }

    private static void AddArtist(XElement output, JsonElement row, string name)
    {
        long id = Number(row, "artistId");
        if (id > 0)
            output.Add(new XElement("artists", new XElement("artist", new XAttribute("source", "itunes"),
                new XAttribute("id", id), new XAttribute("name", name), new XAttribute("role", "main"))));
    }

    private static string QueryText(string value)
    {
        string trimmed = value.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 256 || trimmed.Any(char.IsControl) ||
            MetadataService.ScoreText(trimmed).Length == 0)
            throw new ArgumentException("An iTunes search name is invalid.");
        return trimmed;
    }

    private static string[] LatinNames(JsonElement input, string property)
    {
        if (!input.TryGetProperty(property, out var array))
            return Array.Empty<string>();
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 4)
            throw new ArgumentException("The iTunes alias list is invalid.");
        return array.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String ? QueryText(item.GetString()!) :
                throw new ArgumentException("An iTunes alias must be text."))
            .Where(name => name.Any(IsLatin) && name.All(c => !char.IsLetter(c) || IsLatin(c)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool IsLatin(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or
        >= '\u00c0' and <= '\u024f' or >= '\u1e00' and <= '\u1eff';

    private static JsonDocument Parse(string value) =>
        JsonDocument.Parse(value, new JsonDocumentOptions { MaxDepth = 16 });

    private static JsonDocument Parse(byte[] value) =>
        JsonDocument.Parse(value, new JsonDocumentOptions { MaxDepth = 16 });

    private static JsonElement.ArrayEnumerator Results(JsonDocument result)
    {
        if (result.RootElement.ValueKind != JsonValueKind.Object ||
            !result.RootElement.TryGetProperty("results", out var rows) || rows.ValueKind != JsonValueKind.Array ||
            rows.GetArrayLength() > MaximumTracks + 1)
            throw new InvalidDataException("The iTunes response has an invalid result list.");
        return rows.EnumerateArray();
    }

    private static string Text(JsonElement row, string property) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(property, out var field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString()!.Trim() : "";

    private static long Number(JsonElement row, string property) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(property, out var field) &&
        field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out long value) ? value : 0;

    private static int PositiveInt(JsonElement row, string property)
    {
        long value = Number(row, property);
        return value is > 0 and <= int.MaxValue ? (int)value : 0;
    }

    private static byte[] Wire(string kind, IEnumerable<XElement> rows) =>
        Encoding.UTF8.GetBytes(new XElement("album-info", new XAttribute("version", "1"),
            new XAttribute("kind", kind), rows).ToString(SaveOptions.DisableFormatting));
}
