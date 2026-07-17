using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BossMod.LogPlanner;

// DTOs for raalm.com spec-ranking files (top ~100 FFLogs kills per spec per boss).
// Only the ranked spec's player carries a cast timeline; the other 7 players are summary-only.
public sealed class RaalmCast
{
    public const long ItemIdBase = 0x2000000; // fflogs encodes item use as 0x2000000 | itemId

    [JsonPropertyName("spell_id")] public long SpellId { get; set; }
    [JsonPropertyName("ts")] public long TimestampMS { get; set; }

    [JsonIgnore] public bool IsItem => SpellId >= ItemIdBase;
    [JsonIgnore] public uint ItemId => IsItem ? (uint)(SpellId - ItemIdBase) : 0u;
}

public sealed class RaalmPlayer
{
    [JsonPropertyName("source_id")] public int SourceId { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("class_slug")] public string ClassSlug { get; set; } = "";
    [JsonPropertyName("spec_slug")] public string SpecSlug { get; set; } = "";
    [JsonPropertyName("total")] public double Total { get; set; }
    [JsonPropertyName("casts")] public List<RaalmCast>? Casts { get; set; }
    [JsonPropertyName("deaths")] public List<JsonElement> Deaths { get; set; } = [];

    [JsonIgnore] public int DeathCount => Deaths.Count;
}

public sealed class RaalmPhase
{
    [JsonPropertyName("ts")] public long TimestampMS { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
}

public sealed class RaalmFight
{
    [JsonPropertyName("fight_id")] public int FightId { get; set; }
    [JsonPropertyName("duration")] public long DurationMS { get; set; }
    [JsonPropertyName("players")] public List<RaalmPlayer> Players { get; set; } = [];
    [JsonPropertyName("phases")] public List<RaalmPhase> Phases { get; set; } = [];
    [JsonPropertyName("composition")] public List<string> Composition { get; set; } = [];

    [JsonIgnore] public RaalmPlayer? RankedPlayer => Players.Find(p => p.Casts != null);
}

public sealed class RaalmReport
{
    [JsonPropertyName("report_id")] public string ReportId { get; set; } = "";
    [JsonPropertyName("region")] public string Region { get; set; } = "";
    [JsonPropertyName("fights")] public List<RaalmFight> Fights { get; set; } = [];
}

public sealed class RaalmSpecRanking
{
    public static readonly JsonSerializerOptions Options = new()
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    [JsonPropertyName("spec_slug")] public string SpecSlug { get; set; } = "";
    [JsonPropertyName("boss_slug")] public string BossSlug { get; set; } = "";
    [JsonPropertyName("reports")] public List<RaalmReport> Reports { get; set; } = [];

    public static RaalmSpecRanking? Parse(Stream stream)
    {
        try
        {
            return JsonSerializer.Deserialize<RaalmSpecRanking>(stream, Options);
        }
        catch (JsonException ex)
        {
            Service.Log($"[LogPlanner] failed to parse raalm json: {ex.Message}");
            return null;
        }
    }
}
