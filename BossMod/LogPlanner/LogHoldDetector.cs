namespace BossMod.LogPlanner;

// Flags offensive cooldown uses that top logs deliberately delayed (burst re-alignment around
// phase transitions). On-cooldown usage produces no plan entries - autorotation already does that.
public static class LogHoldDetector
{
    public const float ThresholdSeconds = 10f;
    public const float OpenerSlackSeconds = 20f;

    public static List<int> DetectHolds(IReadOnlyList<long> useTimestampsMS, float cooldownSeconds)
    {
        List<int> result = [];
        if (cooldownSeconds <= 0 || useTimestampsMS.Count == 0)
            return result;
        if (useTimestampsMS[0] > (ThresholdSeconds + OpenerSlackSeconds) * 1000)
            result.Add(0);
        var thresholdMS = (cooldownSeconds + ThresholdSeconds) * 1000;
        for (var i = 1; i < useTimestampsMS.Count; ++i)
        {
            if (useTimestampsMS[i] - useTimestampsMS[i - 1] > thresholdMS)
                result.Add(i);
        }
        return result;
    }
}
