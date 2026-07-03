namespace BossMod.Coordination;

[ConfigDisplay(Name = "Coordination planner (experimental)", Order = 10)]
public sealed class CoordinationConfig : ConfigNode
{
    [PropertyDisplay("Enable coordination planner", tooltip: "Drives AI movement from the selected coordination plan for this encounter. Requires party role assignments; author plans via /bmr coord while a boss module is active.")]
    public bool Enabled = false;

    [PropertyDisplay("Draw directives on the arena", tooltip: "Shows your active movement/constraint directive on the boss module arena. Works for human-controlled players too - AI mode is not required.")]
    public bool ShowOverlay = true;

    [PropertyDisplay("Also draw other party members' directives")]
    public bool ShowAllPlayers = false;
}
