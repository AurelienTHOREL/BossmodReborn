namespace BossMod.Coordination;

[ConfigDisplay(Name = "Coordination planner (experimental)", Order = 10)]
public sealed class CoordinationConfig : ConfigNode
{
    [PropertyDisplay("Enable coordination planner", tooltip: "Drives AI movement from the selected coordination plan for this encounter. Requires party role assignments; author plans via /bmr coord while a boss module is active.")]
    public bool Enabled = false;

    [PropertyDisplay("Enable pull learning (experimental)", tooltip: "Observes wipes and derives plan patches from avoidable deaths automatically. Background analysis only; patches are validated the same way hand-authored edits are before being applied.")]
    public bool EnableLearning = false;

    [PropertyDisplay("Enable boss positioning lane (HoldAt)", tooltip: "Lets the coordination plan steer where the boss is tanked. Only the player currently holding aggro (or the assigned MT before pull) acts on it. Best-effort: bosses move at their own speed, some cast-root or leash - author windows with drag time to spare.")]
    public bool EnableBossLane = false;

    [PropertyDisplay("Enable DiveEnd invuln lane", tooltip: "Lets the coordination plan toggle DiveEnd invuln (same mechanism as the multibox 'mbox de' command): enabled when a utility-lane window starts, released when it ends. Use with care - this is the transport-state invulnerability exploit.")]
    public bool EnableDiveEnd = false;

    [PropertyDisplay("Draw directives on the arena", tooltip: "Shows your active movement/constraint directive on the boss module arena. Works for human-controlled players too - AI mode is not required.")]
    public bool ShowOverlay = true;

    [PropertyDisplay("Also draw other party members' directives")]
    public bool ShowAllPlayers = false;
}
