using System.Globalization;

namespace EnhancedZune.VideoMetadata;

public static class PortableVideoTags
{
    private static readonly HashSet<string> Common = new(StringComparer.Ordinal)
    {
        "Title", "ArtistName", "Genre", "ComposerName", "SeriesTitle", "SeasonNumber",
        "EpisodeNumber", "ReleaseDate", "Description", "CategoryId"
    };

    public static bool CanWriteField(string path, string field)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        return extension switch
        {
            ".mkv" => Common.Contains(field) || field == "ConductorName",
            ".mp4" or ".m4v" => Common.Contains(field),
            _ => false
        };
    }

    public static void Edit(
        string stagedPath,
        IReadOnlyDictionary<string, string> changes,
        IReadOnlyDictionary<string, string> context,
        string? matroskaToolDirectory = null)
    {
        if (!Path.IsPathFullyQualified(stagedPath))
            throw new ArgumentException("An absolute staging path is required.", nameof(stagedPath));
        Dictionary<string, string> applicable = changes
            .Where(change => CanWriteField(stagedPath, change.Key))
            .ToDictionary(change => change.Key, change => change.Value, StringComparer.Ordinal);
        if (applicable.Count == 0) return;
        if (applicable.TryGetValue("ReleaseDate", out string? date) && date.Length != 0 &&
            !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new ArgumentException("The release date must be a complete calendar date.", nameof(changes));

        foreach ((string key, string value) in applicable)
        {
            if (value.Length > 65_535) throw new ArgumentException("A video tag is too long.", nameof(changes));
            if (key is "SeasonNumber" or "EpisodeNumber" && value.Length != 0 &&
                !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                throw new ArgumentException("Season and episode numbers must be nonnegative numbers.", nameof(changes));
        }

        if (Path.GetExtension(stagedPath).Equals(".mkv", StringComparison.OrdinalIgnoreCase))
            MatroskaVideoTags.Edit(stagedPath, applicable, context, matroskaToolDirectory);
        else
            Mp4VideoTags.Edit(stagedPath, applicable);
    }
}
