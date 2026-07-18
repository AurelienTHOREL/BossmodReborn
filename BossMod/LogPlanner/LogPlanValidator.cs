using BossMod.Autorotation;

namespace BossMod.LogPlanner;

public sealed record class PlanIssue(string Severity, string Message);

// Static feasibility checks over a generated plan. Damage-event validation is impossible from
// raalm data; this catches the mechanical impossibilities (recharge, level) before push.
public static class LogPlanValidator
{
    public static List<PlanIssue> Validate(Plan plan, StateMachine sm)
    {
        // absolute times must come from the plan's own timeline: Phases[].StartTime is only
        // computed by ApplyTimings (an untimed tree reads every phase at t=0, collapsing phases
        // onto each other); an empty PhaseDurations falls back to the module's expected durations
        var tree = new StateMachineTree(sm);
        tree.ApplyTimings(plan.PhaseDurations);
        List<PlanIssue> issues = [];
        foreach (var module in plan.Modules)
        {
            for (var ti = 0; ti < module.Tracks.Count; ++ti)
            {
                if (module.Definition.Configs[ti] is not StrategyConfigTrack track)
                    continue;
                List<(float At, Plan.Entry E)> timed = [];
                foreach (var entry in module.Tracks[ti])
                {
                    if (entry.Disabled)
                        continue;
                    var node = tree.Nodes.GetValueOrDefault(entry.StateID);
                    if (node == null)
                    {
                        issues.Add(new("warning",
                            $"{track.InternalName}: entry anchored to unknown state "
                            + $"0x{entry.StateID:X8}"));
                        continue;
                    }
                    var opt = track.Options[((StrategyValueTrack)entry.Value).Option];
                    if (opt.MinLevel > plan.Level)
                        issues.Add(new("error",
                            $"{track.InternalName}: {opt.InternalName} needs level {opt.MinLevel}, "
                            + $"plan is {plan.Level}"));
                    var stateEnter = tree.Phases[node.PhaseID].StartTime
                        + (node.Predecessor?.Time ?? 0);
                    timed.Add((stateEnter + entry.TimeSinceActivation, entry));
                }
                timed.Sort((a, b) => a.At.CompareTo(b.At));
                for (var i = 1; i < timed.Count; ++i)
                {
                    var opt = track.Options[((StrategyValueTrack)timed[i].E.Value).Option];
                    if (opt.Cooldown > 0 && timed[i].At - timed[i - 1].At < opt.Cooldown)
                        issues.Add(new("error",
                            $"{track.InternalName}: entries at {timed[i - 1].At:f0}s and "
                            + $"{timed[i].At:f0}s violate {opt.Cooldown:f0}s cooldown"));
                }
            }
        }
        return issues;
    }

    // cross-plan: party mits from different jobs landing within OverlapWindow of each other -
    // top logs stagger these, tight overlap usually means fill-in fights disagree on coverage
    public const float OverlapWindowSeconds = 5f;

    // party-wide mitigation tracks by utility-module internal name; Effect > 0 alone can't
    // distinguish these from personal defensives (Vengeance is self-targeted with Effect 15),
    // and StrategyOption carries no party-wide flag, so this list is the discriminator
    public static readonly HashSet<string> PartyMitigationTracks =
    [
        "Reprisal", "Feint", "Addle", "Dismantle", // enemy-targeted party-wide debuffs
        "ShakeItOff", "DivineVeil", "PassageOfArms", "DarkMissionary", "HeartOfLight", // tanks
        "Troubadour", "Tactician", "Shield Samba", "Magick Barrier", // ranged/caster raidwides
        "Temperance", "Sacred Soil", "Fey Illumination", "Expedient", // healers
        "Kerachole", "Holos", "Panhaima", "CollectiveUnconscious", "SunSign",
    ];

    public static List<PlanIssue> ValidateParty(
        IReadOnlyList<(Class Class, Plan Plan)> plans, StateMachine sm)
    {
        // cross-plan comparison needs ONE timeline, but each plan carries durations from its own
        // log; the module's expected phase durations are the only timeline all plans share
        var tree = new StateMachineTree(sm);
        tree.ApplyTimings(null);
        List<(Class Cls, string Track, float At)> mits = [];
        foreach (var (cls, plan) in plans)
        {
            foreach (var module in plan.Modules)
            {
                var isUtility = module.Definition.DisplayName
                        .StartsWith("Utility:", StringComparison.Ordinal)
                    || module.Definition.Category
                        .Contains("Utility", StringComparison.OrdinalIgnoreCase);
                if (!isUtility)
                    continue;
                for (var ti = 0; ti < module.Tracks.Count; ++ti)
                {
                    if (module.Definition.Configs[ti] is not StrategyConfigTrack track
                        || !PartyMitigationTracks.Contains(track.InternalName))
                        continue;
                    foreach (var entry in module.Tracks[ti])
                    {
                        var node = entry.Disabled
                            ? null
                            : tree.Nodes.GetValueOrDefault(entry.StateID);
                        if (node == null)
                            continue;
                        var opt = track.Options[((StrategyValueTrack)entry.Value).Option];
                        if (opt.Effect <= 0)
                            continue;
                        var at = tree.Phases[node.PhaseID].StartTime + (node.Predecessor?.Time ?? 0)
                            + entry.TimeSinceActivation;
                        mits.Add((cls, track.InternalName, at));
                    }
                }
            }
        }
        mits.Sort((a, b) => a.At.CompareTo(b.At));
        List<PlanIssue> issues = [];
        for (var i = 1; i < mits.Count; ++i)
        {
            var prevMit = mits[i - 1];
            var curMit = mits[i];
            if (curMit.Cls != prevMit.Cls && curMit.At - prevMit.At < OverlapWindowSeconds)
                issues.Add(new("warning",
                    $"party mit overlap at {curMit.At:f0}s: {prevMit.Cls} {prevMit.Track} + "
                    + $"{curMit.Cls} {curMit.Track}"));
        }
        return issues;
    }
}
