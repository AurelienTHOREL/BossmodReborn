namespace BossMod;

public enum MultiboxRole
{
    Disabled,
    Main,
    Alt
}

public enum MultiboxTransport
{
    MMF,
    TCP
}

[ConfigDisplay(Name = "Multibox sync configuration", Order = 8)]
sealed class MultiboxConfig : ConfigNode
{
    [PropertyDisplay("Sync role")]
    [PropertyCombo(["Disabled", "Main", "Alt"])]
    public MultiboxRole Role = MultiboxRole.Disabled;

    [PropertyDisplay("Transport")]
    [PropertyCombo(["MMF (same machine)", "TCP (network)"])]
    public MultiboxTransport Transport = MultiboxTransport.MMF;

    [PropertyDisplay("Sync group name")]
    public string SyncGroupName = "Default";

    [PropertyDisplay("TCP address", tooltip: "IP address for TCP. Main: bind address (0.0.0.0 for all). Alt: main's IP.")]
    public string TcpAddress = "127.0.0.1";

    [PropertyDisplay("TCP port")]
    public int TcpPort = 42069;

    [PropertyDisplay("Sync position overrides to alts")]
    public bool SyncPositionOverrides = true;

    [PropertyDisplay("Sync DiveEnd invuln commands to alts")]
    public bool SyncDiveEndInvuln = true;

    [PropertyDisplay("Sync coordination plans to alts", tooltip: "Pushes the selected coordination plan to alts whenever it is saved or selected on Main, so every client executes the same plan. Pick the plan from the Coordination dropdown in /bmr mbox ui. Manual push: /bmr mbox syncplan.")]
    public bool SyncCoordinationPlans = true;

    [PropertyDisplay("Sync encounter-specific settings to alts", tooltip: "Pushes the active encounter's settings (the fight's own assignments, under Encounter-specific settings) to alts when the module loads and whenever you edit them on Main, so every client resolves the fight the same way. Overwrites and saves those settings on the alts. Manual push: /bmr mbox syncconfig.")]
    public bool SyncEncounterConfigs = true;

    [PropertyDisplay("Macro number for 'Run Macro' button (0-99, individual)")]
    public int SyncMacroNumber = 50;

    [PropertyDisplay("Auto RSR Off on wipe (combat end while dead)", tooltip: "Switches Rotation Solver Reborn to Off via its IPC on self and all alts.")]
    public bool RsrOffOnWipe = true;

    [PropertyDisplay("Ctrl+LMB TP self + alts to clicked world position (Main only)")]
    public bool EnableTpClick = false;

    [PropertyDisplay("Ctrl+RMB toggle DiveEnd invuln on self + alts")]
    public bool EnableDiveEndClick = false;

    [PropertyDisplay("Auto-TP melee DPS alt to positional (requires BMR class preset on alt)")]
    public bool EnablePositionalTp = false;

    [PropertyDisplay("Return delay after positional TP (seconds, 0.05-1.0)")]
    public float PositionalTpReturnDelay = 0.15f;

    [PropertyDisplay("Cooldown between positional TPs (seconds, 0.1-5.0)")]
    public float PositionalTpCooldown = 1f;

    [PropertyDisplay("Prefer pushed cooldown plan over AI preset", tooltip:
        "While a boss module with a selected cooldown plan is active, the AI stops forcing its "
        + "rotation preset so the plan (which carries its own rotation modules) executes instead.")]
    public bool PreferPlanOverPreset = true;
}
