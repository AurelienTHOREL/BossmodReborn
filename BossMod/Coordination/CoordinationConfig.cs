namespace BossMod.Coordination;

[ConfigDisplay(Name = "Coordination planner (experimental)", Order = 10)]
public sealed class CoordinationConfig : ConfigNode
{
    [PropertyDisplay("Enable coordination planner", tooltip: "Drives AI movement from the selected coordination plan for this encounter. Requires party role assignments; author plans via /bmr coord while a boss module is active.")]
    public bool Enabled = false;
}
