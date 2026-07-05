"""Encounter-specific configuration for M9S (AAC Heavyweight M1 Savage - Vamp Fatale).

Ability IDs mirror BossMod/Modules/Dawntrail/Savage/M09SVampFatale/M09SVampFataleEnums.cs.
Each anchor names a moment worth planning movement around; player positions are sampled
at every occurrence of the anchor in every log, then averaged across logs by occurrence
index (1st Vamp Stomp, 2nd Vamp Stomp, ...).

`at` selects which event marks the moment:
  - "cast":      the ability's cast finished = AOE snapshot (type 'cast' event)
  - "begincast": the cast bar started (useful for pre-positioning references)
  - "damage":    first damage application (for abilities with no cast bar)
`group_ms` merges near-simultaneous events (e.g. 8 helpers snapshotting together)
into a single occurrence.
"""

# substring used to auto-discover the encounter id via the worldData zones query
ENCOUNTER_NAME_HINT = "vamp"

ARENA_CENTER = (100.0, 100.0)
ARENA_HALF_WIDTH = 20.0  # ArenaBoundsSquare(20) => 40x40

class Anchor:
    def __init__(self, key: str, ids: list[int], at: str = "cast", group_ms: int = 500):
        assert at in ("cast", "begincast", "damage")
        self.key = key
        self.ids = ids
        self.at = at
        self.group_ms = group_ms

ANCHORS = [
    Anchor("KillerVoice",         [45956], "cast"),                  # raidwide
    Anchor("Hardcore",            [45951, 45952], "cast", 800),      # tankbuster spreads (small+big snapshot together)
    Anchor("VampStomp",           [45940], "cast"),                  # 10y circle dodge
    Anchor("BlastBeat",           [45941, 45942], "damage", 800),    # bombpyre vampette/player bursts (waves)
    Anchor("BrutalRain",          [45955], "damage", 800),           # party stack resolve
    Anchor("SadisticScreech",     [45875], "cast"),                  # raidwide + arena change
    Anchor("DeadWake",            [45927], "cast", 800),             # coffinmaker rect
    Anchor("Coffinfiller",        [45928, 45929, 45930], "cast", 800),
    Anchor("HalfMoon",            [45943, 45944, 45945, 45946, 45947, 45948, 45949, 45950], "cast", 1000),
    Anchor("CrowdKill",           [45933], "damage"),                # raidwide
    Anchor("FinaleFatale",        [45935, 45936], "damage", 500),    # raidwide
    Anchor("PulpingPulse",        [45939], "cast", 800),             # 5y puddles
    Anchor("AetherlettingCone",   [45969], "cast", 800),             # 8 staggered cones
    Anchor("AetherlettingPuddle", [45970], "cast", 800),             # baited puddles
    Anchor("AetherlettingCross",  [45971], "cast", 800),             # crosses
    Anchor("InsatiableThirst",    [45938], "damage"),                # raidwide
    Anchor("Plummet",             [45963], "cast", 800),             # tank towers (arena 2)
    Anchor("Electrocution",       [46857], "cast", 800),             # doornail towers
    Anchor("Gravegrazer",         [45931, 45932], "damage", 800),    # moving rects
    Anchor("BloodyBondage",       [45974], "cast", 800),             # hell-in-a-cell towers (party 1/2)
    Anchor("UltrasonicSpread",    [47235, 45982], "damage", 800),    # protean spreads
    Anchor("UltrasonicAmp",       [45983], "damage", 800),           # amped protean
    Anchor("DeathmatchTowers",    [45985], "cast", 800),             # light party towers
    Anchor("SanguineScratch",     [45989], "cast"),                  # first rotating cone
    Anchor("BreakdownWing",       [45992, 45993, 45994, 45995], "cast", 800),  # bat circle/donut
    Anchor("Enrage",              [45937], "damage"),                # finale fatale enrage
]
