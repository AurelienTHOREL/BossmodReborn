using Dalamud.Bindings.ImGui;

namespace BossMod.Dawntrail.Savage.M10STheXtremes;

public enum Strategy
{
    [PropertyDisplay("Hector (NA)")]
    Hector,

    [PropertyDisplay("game8 (JP)")]
    game8,
}

[ConfigDisplay(Order = 0x150, Parent = typeof(DawntrailConfig))]
public class M10STheXtremesConfig : ConfigNode
{
    [PropertyDisplay("Select which strat to use for hints")]
    public Strategy HintOption = Strategy.Hector;

    // NA does NW - S - NW - N, drops puddle along voidzone in L-shape
    // JP does NE - NW - NE - NW, drops puddle along voidzone + wall in L-shape
    [PropertyDisplay("Show spots for Flame Floater")]
    public bool ShowFlameFloaterHints = false;

    [PropertyDisplay("Enable AI Flame Floater bait spots", tooltip: "Uses the in-line debuff order, so party roles are not required")]
    public bool EnableFlameFloaterHints = false;

    [PropertyDisplay("Show spots for Double/Reverse Alley-Oop")]
    public bool ShowWaterAlleyOopHints = false;

    [PropertyDisplay("Enable AI Double/Reverse Alley-Oop spots", tooltip: "Will not work unless party roles are configured")]
    public bool EnableWaterAlleyOopHints = false;

    //[GroupPreset("TTHH/MMRR", [0, 1, 2, 3, 4, 5, 6, 7])]
    // index is the role assignment, value is index of GroupDetails
    // Hector (NA) and game8 (JP) use same boss-relative positions for 1st Deep Blue only one
    // different positions for watersnaking (3-1 instead of 2-2)
    // same spots during split arena
    // same spots after IA2
    [PropertyDisplay("Order for Double/Reverse Alley-Oop (boss relative)")]
    [GroupDetails(["N", "NE", "E", "SE", "S", "SW", "W", "NW"])]
    [GroupPreset("Default", [0, 4, 6, 2, 5, 3, 7, 1])]
    public GroupAssignmentUnique WaterAlleyOopAssignment = new() { Assignments = [0, 4, 6, 2, 5, 3, 7, 1] };

    [PropertyDisplay("Show spots for Flame Alley-Oop")]
    public bool ShowFireAlleyOopHints = false;

    [PropertyDisplay("Enable AI Flame Alley-Oop spots", tooltip: "Will not work unless party roles are configured")]
    public bool EnableFireAlleyOopHints = false;

    [PropertyDisplay("Show Deep Varial cleave early")]
    public bool ShowDeepVarialEarly = false;

    [PropertyDisplay("Enable AI Alley-Oop Inferno wall hug (after Flame Floater)", tooltip: "Drops the first set of puddles along the wall clear of the Flame Floater voidzones; the main tank and the melee take the middle of the line so they keep uptime, healers and ranged take the ends. Will not work unless party roles are configured")]
    public bool EnableInfernoWallHugHints = false;

    [PropertyDisplay("Enable AI Cutback Blaze positioning", tooltip: "The cleave aims at the furthest living player as it resolves, so it cannot be dodged - whoever holds aggro drags the boss onto clean ground and the rest of the party stacks there to eat it together. Party roles are not required")]
    public bool EnableCutbackBlazeHints = false;

    [PropertyDisplay("Enable AI Xtreme Spectacular positioning", tooltip: "Moves to the north wall edge to minimise proximity damage; party roles are not required")]
    public bool EnableXtremeSpectacularHints = false;

    [PropertyDisplay("Enable AI Insane Air group priority", tooltip: "Light party 1 takes Deep Blue mechanics, light party 2 takes Red Hot. Will not work unless party roles are configured")]
    public bool EnableInsaneAirHints = false;

    public override void DrawCustom(UITree tree, WorldState ws)
    {
        var needAssignments = ShowWaterAlleyOopHints || ShowFireAlleyOopHints || EnableWaterAlleyOopHints || EnableFireAlleyOopHints;
        if (needAssignments)
        {
            // baseline view: config editor
            var partyConfig = Service.Config.Get<PartyRolesConfig>();
            var playerAssignment = partyConfig[ws.Party.Members[PartyState.PlayerSlot].ContentId];

            if (playerAssignment == PartyRolesConfig.Assignment.Unassigned)
            {
                ImGui.TextColoredWrapped(Colors.TextColor2, "Set player role under Party Roles Assignment for selected option(s) to work!");
            }
        }

        if (!WaterAlleyOopAssignment.Validate())
        {
            ImGui.TextColoredWrapped(Colors.TextColor2, "Invalid role assignments for Double/Reverse Alley-Oop!");
        }
    }
}
