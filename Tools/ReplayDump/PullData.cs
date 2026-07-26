using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReplayDump;

public sealed record PullMeta(
    string SchemaVersion,
    string Source,
    string ReplayPath,
    int EncounterIndex,
    uint Oid,
    string? ModuleType,
    ushort ZoneId,
    string GameVersion,
    string ExtractorSha,
    float Duration,
    string Outcome, // "kill" | "wipe" | "unknown"
    uint? WipeStateId, // last reached state for wipes, null otherwise
    float CountdownOnPull,
    IReadOnlyList<CompMember> Comp,
    ArenaInfo? Arena,
    IReadOnlyDictionary<string, float[]> Waymarks);

public sealed record CompMember(ulong Id, string Name, string Class, string Role, int Level, int Slot);

// HalfWidth/HalfHeight set for rect/square bounds; custom polygon bounds fall back to the
// circumscribed radius — exact geometry stays C#-side, where phase-3 validation runs the module itself
public sealed record ArenaInfo(float[] Center, string BoundsType, float Radius, float? HalfWidth, float? HalfHeight);

public sealed record StateEntry(uint Id, string Name, string Comment, float Enter, float Exit, int Phase);

public sealed record TrackSample(float T, uint StateId, float[] Pos, float Heading);

public sealed record ActorTrack(ulong Id, uint Oid, bool Player, IReadOnlyList<TrackSample> Samples);

public sealed record StatusRef(uint Id, ulong SourceId, ushort Extra);

public sealed record CastEntry(
    uint Aid, ulong SourceId, bool Player, float Start, float Resolve, uint StateId,
    float[] SourcePosStart, float HeadingStart, float[] SourcePosResolve, float HeadingResolve,
    ulong? TargetId, float[]? TargetLoc);

// Absorbed is the min(taken, shield-before-hit) estimate; CurHp/MaxHp/Shield are the raw
// pre-hit snapshot so Python can refine absorb math with cross-hit context
public sealed record DamageTarget(ulong Id, float[] Pos, float Heading, int Taken, int Absorbed, uint CurHp, uint MaxHp, uint Shield, IReadOnlyList<StatusRef> Statuses);

// DmgType: "phys" | "mag" | "special" (mixed damage-type effects, or unaspected/breath damage)
public sealed record DamageEvent(float T, uint StateId, uint Aid, ulong SourceId, float[] SourcePos, float SourceHeading, string DmgType, IReadOnlyList<DamageTarget> Targets);

public sealed record DeathEntry(ulong Id, float T, uint StateId, float[] Pos, uint? KillingAid);

// Head markers. TargetId is the actor the icon is attached to (log versions >= 22); for older
// logs the source is also the target, so TargetId falls back to SourceId.
public sealed record IconEntry(float T, uint StateId, uint IconId, ulong SourceId, ulong TargetId);

public sealed record PullData(
    PullMeta Meta,
    IReadOnlyList<StateEntry> Timeline,
    IReadOnlyList<ActorTrack> Tracks,
    IReadOnlyList<CastEntry> Casts,
    IReadOnlyList<DamageEvent> DamageEvents,
    IReadOnlyList<DeathEntry> Deaths,
    IReadOnlyList<IconEntry> Icons)
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
    public static PullData? FromJson(string json) => JsonSerializer.Deserialize<PullData>(json, JsonOptions);
}
