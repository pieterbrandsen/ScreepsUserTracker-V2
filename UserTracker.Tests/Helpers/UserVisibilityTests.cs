using UserTrackerShared.Helpers;
using UserTrackerShared.States;
using Xunit;

namespace UserTracker.Tests.Helpers;

public class UserVisibilityTests : IDisposable
{
    private readonly HashSet<string> _previous = ConfigSettingsState.HiddenUsernames;

    public UserVisibilityTests()
    {
        ConfigSettingsState.HiddenUsernames = new HashSet<string>(["Screeps", "Invader"], StringComparer.OrdinalIgnoreCase);
    }

    public void Dispose() => ConfigSettingsState.HiddenUsernames = _previous;

    [Theory]
    [InlineData("Invader")]
    [InlineData("Screeps")]
    [InlineData("invader")]
    [InlineData("  Invader  ")]
    public void HidesTheNpcAccounts(string username)
    {
        Assert.True(UserVisibility.IsHidden(username));
    }

    [Theory]
    [InlineData("PandaMaster")]
    [InlineData("Hivemind")]
    [InlineData("W7N3")]
    public void LeavesPlayersAlone(string username)
    {
        Assert.False(UserVisibility.IsHidden(username));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void TreatsAnUnownedRoomAsVisible(string? username)
    {
        // An unowned room is a real observation of an empty room, not an NPC to hide.
        Assert.False(UserVisibility.IsHidden(username));
    }
}
