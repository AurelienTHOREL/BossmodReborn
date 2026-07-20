using System.Reflection;
using System.Runtime.CompilerServices;
using BossMod;

// StateAt/ExtractorSha are exercised directly from BossMod.Tests; scoped to the test project only.
[assembly: InternalsVisibleTo("BossMod.Tests")]

namespace ReplayDump;

public sealed partial class PullExtractor(Replay replay)
{
    private const string SchemaVersion = "1";

    public PullData Extract(int encounterIndex)
    {
        var enc = replay.Encounters[encounterIndex];
        var timeline = BuildTimeline(enc);
        return new(
            BuildMeta(enc, encounterIndex, timeline),
            timeline,
            BuildTracks(enc, timeline),
            BuildCasts(enc, timeline),
            BuildDamageEvents(enc, timeline),
            BuildDeaths(enc, timeline));
    }

    private static float Rel(DateTime t, Replay.Encounter enc) => (float)(t - enc.Time.Start).TotalSeconds;

    // last state whose enter <= t; 0 if timeline is empty, t precedes it, or t is past the last
    // state's exit — post-timeline tails (desync, module shutdown) must stay unanchored rather
    // than contaminate the final mechanic ("truncate at the last clean state" per spec)
    internal static uint StateAt(IReadOnlyList<StateEntry> timeline, float t)
    {
        if (timeline.Count == 0 || t > timeline[^1].Exit)
        {
            return 0u;
        }

        var result = 0u;
        foreach (var s in timeline)
        {
            if (s.Enter > t)
            {
                break;
            }
            result = s.Id;
        }
        return result;
    }

    internal static string ExtractorSha()
    {
        var ver = typeof(Replay).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        var plus = ver.IndexOf('+');
        return plus >= 0 ? ver[(plus + 1)..] : "unknown";
    }

    private static List<StateEntry> BuildTimeline(Replay.Encounter enc)
    {
        var result = new List<StateEntry>(enc.States.Count);
        var enter = 0f;
        foreach (var s in enc.States)
        {
            var exit = Rel(s.Exit, enc);
            var phase = enc.Phases.FindIndex(p => s.Exit <= p.Exit);
            result.Add(new(s.ID, s.Name, s.Comment, enter, exit, phase < 0 ? Math.Max(0, enc.Phases.Count - 1) : phase));
            enter = exit;
        }
        return result;
    }

    private PullMeta BuildMeta(Replay.Encounter enc, int index, IReadOnlyList<StateEntry> timeline)
    {
        var info = BossModuleRegistry.FindByOID(enc.OID);
        var comp = new List<CompMember>();
        for (var i = 0; i < enc.PartyMembers.Count; ++i)
        {
            var (p, cls, level) = enc.PartyMembers[i];
            comp.Add(new(p.InstanceID, p.NameAt(enc.Time.Start).name ?? "", cls.ToString(), cls.GetRole().ToString(), level, i));
        }

        var outcome = DetermineOutcome(enc);
        var wipeStateId = outcome == "wipe" && timeline.Count > 0 ? timeline[^1].Id : (uint?)null;
        return new(
            SchemaVersion, "bmr", replay.Path, index, enc.OID, info?.ModuleType.FullName, enc.Zone,
            replay.GameVersion, ExtractorSha(), enc.Time.Duration, outcome, wipeStateId, enc.CountdownOnPull,
            comp, BuildArena(enc), BuildWaymarks(enc));
    }

    private static string DetermineOutcome(Replay.Encounter enc)
    {
        var bosses = enc.ParticipantsByOID.GetValueOrDefault(enc.OID);
        if (bosses != null && bosses.Any(b => b.DeadHistory.Any(kv => kv.Value && enc.Time.Contains(kv.Key))))
        {
            return "kill";
        }

        return enc.PartyMembers.Count > 0 && enc.PartyMembers.All(m => m.p.DeadAt(enc.Time.End)) ? "wipe" : "unknown";
    }

    private static ArenaInfo? BuildArena(Replay.Encounter enc)
    {
        BossModule? module = null;
        try
        {
            module = BossModuleRegistry.CreateModuleForTimeline(enc.OID);
            if (module == null)
            {
                return null;
            }

            float? halfW = null, halfH = null;
            if (module.Bounds is ABRect rect)
            {
                halfW = rect.HalfWidth;
                halfH = rect.HalfHeight;
            }
            return new([module.Center.X, module.Center.Z], module.Bounds.GetType().Name, module.Bounds.Radius, halfW, halfH);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"arena info unavailable for oid {enc.OID:X}: {e.Message}");
            return null;
        }
        finally
        {
            (module as IDisposable)?.Dispose();
        }
    }

    private Dictionary<string, float[]> BuildWaymarks(Replay.Encounter enc)
    {
        var result = new Dictionary<string, float[]>();
        if (replay.Ops.Count == 0)
        {
            return result; // synthetic replay without ops (tests)
        }

        var player = new ReplayPlayer(replay);
        player.AdvanceTo(enc.Time.Start, () => { });
        for (var wm = Waymark.A; wm < Waymark.Count; ++wm)
        {
            if (player.WorldState.Waymarks[wm] is { } pos)
            {
                result[wm.ToString()] = [pos.X, pos.Y, pos.Z];
            }
        }
        return result;
    }

    // implemented in Task 5
    private List<ActorTrack> BuildTracks(Replay.Encounter enc, IReadOnlyList<StateEntry> timeline) => [];
    private List<CastEntry> BuildCasts(Replay.Encounter enc, IReadOnlyList<StateEntry> timeline) => [];
    // implemented in Task 6
    private List<DamageEvent> BuildDamageEvents(Replay.Encounter enc, IReadOnlyList<StateEntry> timeline) => [];
    private List<DeathEntry> BuildDeaths(Replay.Encounter enc, IReadOnlyList<StateEntry> timeline) => [];
}
