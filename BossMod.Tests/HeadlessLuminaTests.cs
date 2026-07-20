using Xunit;

namespace BossMod.Tests;

public class HeadlessLuminaTests
{
    [Fact]
    public void ClientState_Constructs_WithoutGameData()
    {
        var cs = new ClientState();
        Assert.Empty(cs.Inventory);
    }

    [Fact]
    public void ActionID_Name_ReturnsEmpty_WithoutGameData()
    {
        var aid = new ActionID(ActionType.Spell, 3593u);
        Assert.Equal("", aid.Name());
    }
}
