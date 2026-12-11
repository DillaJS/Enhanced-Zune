namespace Zune.SmartDj.Core;

public static class BlissMetric
{
    public const int FeatureCount = 23;
    public const int FeaturesVersion = 2;
    // Pinned bliss-rs commit 0de922d: src/lib.rs VERSION2_WEIGHTS and
    // src/playlist.rs mahalanobis_distance: sqrt((a-b).dot(diagonal).dot(a-b)).
    // Float32 arithmetic matches the upstream feature/weight domain; reduction
    // order can differ from ndarray/BLAS. Qualification compares all 46^2 pairs.
    public static float Distance(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != FeatureCount || b.Length != FeatureCount)
            throw new ArgumentException("Bliss v2 requires 23 features.");
        float total = 0;
        for (int i = 0; i < FeatureCount; i++)
        {
            float difference = a[i] - b[i];
            float weight = i == 0 ? .25f : i < 10 ? 1f : 3f / 13f;
            total += (difference * weight) * difference;
        }
        return MathF.Sqrt(total);
    }

    internal static void Validate(AnalyzedTrack track)
    {
        ArgumentNullException.ThrowIfNull(track);
        if (track.Features is null || track.Features.Length != FeatureCount || track.Features.Any(v => !float.IsFinite(v)))
            throw new ArgumentException("Invalid Bliss feature vector.");
        if (track.Analysis is null || track.Analysis.FeaturesVersion != FeaturesVersion ||
            string.IsNullOrWhiteSpace(track.Analysis.EngineRevision) || string.IsNullOrWhiteSpace(track.Analysis.ExtractionProfile))
            throw new ArgumentException("Missing or incompatible analysis identity.");
        if (track.Fingerprint is null || string.IsNullOrWhiteSpace(track.Fingerprint.PathKey) ||
            track.Fingerprint.SizeBytes < 0 || track.Fingerprint.LastWriteUtcTicks < 0)
            throw new ArgumentException("Invalid file fingerprint.");
    }
}
