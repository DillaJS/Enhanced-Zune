using System.Text.Json;

namespace Zune.SmartDj.Core;

public static class AnalysisCache
{
    public const int SchemaVersion = 1;
    public static JsonSerializerOptions JsonOptions => new() { WriteIndented = true };

    public static CacheDocument Load(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var document = JsonSerializer.Deserialize<CacheDocument>(input) ?? throw new InvalidDataException("Empty cache.");
        Validate(document);
        return document;
    }

    public static void SaveAtomic(string path, CacheDocument document)
    {
        Validate(document);
        string full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        string temporary = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, document, JsonOptions);
                output.Flush(flushToDisk: true);
            }
            // Same-directory rename/replace: interrupted writing cannot truncate the old cache.
            // Concurrent writers are an adapter responsibility; a complete last writer wins.
            if (File.Exists(full)) File.Replace(temporary, full, null);
            else File.Move(temporary, full);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public static CacheSelection SelectValid(CacheDocument document, IEnumerable<InventoryTrack> currentInventory)
    {
        Validate(document);
        var inventory = currentInventory.ToDictionary(t => t.TrackId);
        var valid = new List<AnalyzedTrack>();
        var checks = new List<CacheEntryCheck>();
        foreach (var track in document.Tracks)
        {
            CacheEntryStatus status = !inventory.TryGetValue(track.TrackId, out var current) ? CacheEntryStatus.MissingInventory
                : track.Analysis != current.RequiredAnalysis ? CacheEntryStatus.AnalysisChanged
                : track.Fingerprint != current.Fingerprint ? CacheEntryStatus.FingerprintChanged : CacheEntryStatus.Valid;
            checks.Add(new(track.TrackId, status));
            if (status == CacheEntryStatus.Valid) valid.Add(track with { Features = (float[])track.Features.Clone() });
        }
        return new(valid.ToArray(), checks.ToArray());
    }

    private static void Validate(CacheDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.SchemaVersion != SchemaVersion || document.Tracks is null)
            throw new InvalidDataException("Unsupported cache schema.");
        var ids = new HashSet<long>();
        foreach (var track in document.Tracks)
        {
            BlissMetric.Validate(track);
            if (!ids.Add(track.TrackId)) throw new InvalidDataException("Duplicate cached track ID.");
        }
    }
}
