using BossMod;
using Xunit;

namespace BossMod.Tests;

public class PartyRolesPerFightConfigTests
{
    [Fact]
    public void NullTypeReturnsNull()
    {
        var cfg = new PartyRolesPerFightConfig();
        Assert.Null(cfg.For(null));
    }

    [Fact]
    public void UnknownTypeReturnsNull()
    {
        var cfg = new PartyRolesPerFightConfig();
        Assert.Null(cfg.For(typeof(object)));
    }

    [Fact]
    public void KnownKeyReturnsDict()
    {
        var cfg = new PartyRolesPerFightConfig();
        cfg.Overrides[typeof(object).FullName!] = new() { [42] = PartyRolesConfig.Assignment.H2 };

        var ov = cfg.For(typeof(object));

        Assert.NotNull(ov);
        Assert.Equal(PartyRolesConfig.Assignment.H2, ov![42]);
    }
}
