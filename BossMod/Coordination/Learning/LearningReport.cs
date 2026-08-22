namespace BossMod.Coordination.Learning;

// what one analysed pull amounted to, in the terms the user sees (chat toast, CLI stdout, changelog).
// Shared by the live-pull path (PullObserver) and the replay-ingest path so both report identically.
public sealed record class LearningReport(int NewEntries, int Refined, int Disabled, int Warnings, int Observing,
    List<string> Messages)
{
    public int Changes => NewEntries + Refined + Disabled;

    public string Summary => $"{NewEntries} new, {Refined} refined, {Disabled} disabled, {Warnings} warnings, {Observing} observing";

    public static LearningReport From(AnalysisResult result, IReadOnlyList<string> rejected)
    {
        var newEntries = 0;
        var refined = 0;
        var disabled = 0;
        var messages = new List<string>(result.Warnings);
        foreach (var adj in result.Adjustments)
        {
            switch (adj.Kind)
            {
                case AdjustmentKind.AddConstraint:
                    // WipeAnalyzer.EmitInitialAdjustments always pairs an AddMovement for the same
                    // role right after its AddConstraint - one learned mechanic-role combo, so only
                    // the constraint counts toward NewEntries
                    ++newEntries;
                    break;
                case AdjustmentKind.AddMovement:
                    messages.Add($"added GoTo guidance for {adj.Fingerprint} role {adj.Role}");
                    break;
                case AdjustmentKind.RefineValue:
                    ++refined;
                    break;
                case AdjustmentKind.DisableEntry:
                    ++disabled;
                    messages.Add($"disabled learned entry for {adj.Fingerprint}");
                    break;
            }
        }
        messages.AddRange(rejected);
        return new(newEntries, refined, disabled, result.Warnings.Count, result.MechanicsObserving, messages);
    }

    public static LearningReport Merge(IEnumerable<LearningReport> reports)
    {
        int n = 0, r = 0, d = 0, w = 0, o = 0;
        var messages = new List<string>();
        foreach (var rep in reports)
        {
            n += rep.NewEntries;
            r += rep.Refined;
            d += rep.Disabled;
            w += rep.Warnings;
            o += rep.Observing;
            messages.AddRange(rep.Messages);
        }
        return new(n, r, d, w, o, messages);
    }
}
