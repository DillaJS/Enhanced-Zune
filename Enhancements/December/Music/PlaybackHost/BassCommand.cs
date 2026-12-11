using System.Globalization;

namespace ZuneMusic;

// Complete immutable optional state; a rejected message never partly updates it.
internal sealed record BassCommand(StereoBass.Parameters Parameters)
{
    // BASS|enabled|frequencyHz|shelfSlope|gainDb
    // These are filter/numerical domains, not approved product slider bounds.
    public static bool TryParse(string[] fields, int? sampleRate, out BassCommand? command)
    {
        command = null;
        if (fields.Length != 5 || fields[0] != "BASS" ||
            fields[1] is not ("0" or "1") ||
            !TryFinite(fields[2], out float frequency) || frequency <= 0 ||
            !TryFinite(fields[3], out float slope) || slope <= 0 || slope > 1 ||
            !TryFinite(fields[4], out float gainDb) || Math.Abs(gainDb) > 120 ||
            (sampleRate.HasValue && (sampleRate.Value <= 0 || frequency >= sampleRate.Value / 2f)))
            return false;
        command = new(new StereoBass.Parameters(fields[1] == "1", frequency, slope, gainDb));
        return true;
    }

    static bool TryFinite(string text, out float value) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);
}
