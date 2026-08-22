using System;
using System.Collections.Generic;
using BossMod.Dawntrail.Savage.M10STheXtremes;
using Xunit;

namespace BossMod.Tests;

// The Alley-Oop Inferno "hug the wall" hint places eight players along the arena perimeter at
// fixed offsets either side of whichever point is clearest of Flame Floater voidzones. Those
// offsets go negative for the first half of the party, so the perimeter walk has to wrap in both
// directions - if it clamps or wraps wrong, players get placed on the opposite wall, inside the
// fire, or on top of each other.
public class M10SWallHugTests
{
    private static readonly WPos Center = new(100f, 100f);
    private const float Inset = 18f;
    private const float Side = 2f * Inset;   // 36
    private const float Perimeter = 4f * Side; // 144

    private static WPos P(float offset) => AlleyOopInferno.PerimeterPoint(Center, Inset, offset);

    private static void AssertPos(WPos actual, float x, float z)
    {
        Assert.Equal(x, actual.X, 3);
        Assert.Equal(z, actual.Z, 3);
    }

    [Fact]
    public void CornersLandOnTheInsetSquare()
    {
        AssertPos(P(0f), 82f, 82f);            // north-west
        AssertPos(P(Side), 118f, 82f);         // north-east
        AssertPos(P(2f * Side), 118f, 118f);   // south-east
        AssertPos(P(3f * Side), 82f, 118f);    // south-west
    }

    [Fact]
    public void MidpointsLandOnWallCentres()
    {
        AssertPos(P(Side * 0.5f), 100f, 82f);         // north wall
        AssertPos(P(Side * 1.5f), 118f, 100f);        // east wall
        AssertPos(P(Side * 2.5f), 100f, 118f);        // south wall
        AssertPos(P(Side * 3.5f), 82f, 100f);         // west wall
    }

    [Fact]
    public void OffsetsWrapInBothDirections()
    {
        AssertPos(P(Perimeter), 82f, 82f);
        AssertPos(P(Perimeter + 10f), P(10f).X, P(10f).Z);
        // the first four party slots get negative offsets and must land on the previous wall
        AssertPos(P(-Side), 82f, 118f);
        AssertPos(P(-10f), 82f, 92f);
        AssertPos(P(-Perimeter - 10f), P(-10f).X, P(-10f).Z);
    }

    // The main tank drags the boss to its wall slot, so whoever stands far from that slot spends the
    // spread standing far from the boss. Melee have to be adjacent to it; healers and ranged do not.
    [Fact]
    public void MeleeFlankTheTankSoTheyKeepUptime()
    {
        const float Spacing = 9f;
        static float DistanceFromTank(PartyRolesConfig.Assignment a)
            => MathF.Abs(AlleyOopInferno.WallSlot(a) - AlleyOopInferno.WallSlot(PartyRolesConfig.Assignment.MT)) * Spacing;

        Assert.Equal(Spacing, DistanceFromTank(PartyRolesConfig.Assignment.M1));
        Assert.Equal(Spacing, DistanceFromTank(PartyRolesConfig.Assignment.M2));

        foreach (var backline in new[] { PartyRolesConfig.Assignment.H1, PartyRolesConfig.Assignment.H2,
                                         PartyRolesConfig.Assignment.R1, PartyRolesConfig.Assignment.R2 })
        {
            Assert.True(DistanceFromTank(backline) > Spacing,
                $"{backline} took a melee slot next to the boss");
        }
    }

    // eight distinct slots, or two players share a spot and their puddles overlap
    [Fact]
    public void EveryRoleClaimsADistinctSlot()
    {
        PartyRolesConfig.Assignment[] roles =
        [
            PartyRolesConfig.Assignment.MT, PartyRolesConfig.Assignment.OT,
            PartyRolesConfig.Assignment.H1, PartyRolesConfig.Assignment.H2,
            PartyRolesConfig.Assignment.M1, PartyRolesConfig.Assignment.M2,
            PartyRolesConfig.Assignment.R1, PartyRolesConfig.Assignment.R2
        ];

        var slots = new HashSet<int>();
        foreach (var role in roles)
        {
            var slot = AlleyOopInferno.WallSlot(role);
            Assert.InRange(slot, 0, 7);
            Assert.True(slots.Add(slot), $"{role} collided on slot {slot}");
        }

        Assert.Equal(-1, AlleyOopInferno.WallSlot(PartyRolesConfig.Assignment.Unassigned));
    }

    [Fact]
    public void EveryPointStaysInsideTheArena()
    {
        for (var offset = -400f; offset <= 400f; offset += 1.7f)
        {
            var p = P(offset);
            Assert.InRange(p.X, 82f, 118f);
            Assert.InRange(p.Z, 82f, 118f);
        }
    }

    // the eight party slots are laid out at (index - 3.5) * 9f around the clearest point
    [Fact]
    public void PartySlotsAreDistinctAndAdequatelySpaced()
    {
        const float spacing = 9f;
        for (var clearest = 0f; clearest < Perimeter; clearest += 6f)
        {
            var spots = new WPos[8];
            for (var i = 0; i < 8; ++i)
            {
                spots[i] = P(clearest + (i - 3.5f) * spacing);
            }

            for (var i = 0; i < 8; ++i)
            {
                for (var j = i + 1; j < 8; ++j)
                {
                    // spread radius is 5f, so any two puddles must be more than that apart
                    var d = (spots[i] - spots[j]).Length();
                    Assert.True(d > 5f, $"slots {i} and {j} only {d:F2}f apart at clearest={clearest}");
                }
            }
        }
    }
}
