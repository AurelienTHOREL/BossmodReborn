using System.Globalization;

namespace BossMod.Coordination.Learning;

// identity of one mechanic occurrence: repeated casts of the same action within one state get
// distinct occurrence indices, so learning records never smear across instances (spec par.2.2)
public readonly record struct MechanicFingerprint(uint StateID, uint SourceOID, uint ActionID, int Occurrence)
{
    public override string ToString() => $"{StateID:X8}/{SourceOID:X}/{ActionID}/{Occurrence}";

    public static bool TryParse(string s, out MechanicFingerprint fp)
    {
        fp = default;
        var parts = s.Split('/');
        if (parts.Length != 4
            || !uint.TryParse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var state)
            || !uint.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var oid)
            || !uint.TryParse(parts[2], out var action)
            || !int.TryParse(parts[3], out var occ))
            return false;
        fp = new(state, oid, action, occ);
        return true;
    }
}

public static class MechanicFingerprints
{
    // occurrence index = number of earlier casts of the same (state, source OID, action) this pull
    public static int OccurrenceIndex(IReadOnlyList<float> earlierCastStateTimes) => earlierCastStateTimes.Count;
}
