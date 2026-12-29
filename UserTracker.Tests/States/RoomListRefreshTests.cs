using UserTrackerShared.Managers;
using UserTrackerShared.Models;
using UserTrackerShared.Models.ScreepsAPI;
using UserTrackerShared.States;
using Xunit;

namespace UserTracker.Tests.States;

/// <summary>
/// RefreshRoomsAsync is what turns the room list from a one-time snapshot into something that
/// stays current: Start() calls it once, a timer calls it again every RoomListRefreshSeconds. These
/// exercise its merge logic directly, without a server, through the MapStatsFetcher seam.
/// </summary>
public class RoomListRefreshTests
{
    private static MapStatsResponse Response(
        Dictionary<string, MapStatRoom>? rooms = null,
        Dictionary<string, ScreepsUser>? users = null)
    {
        return new MapStatsResponse
        {
            Ok = 1,
            GameTime = 1000,
            Rooms = rooms ?? new(),
            Users = users ?? new(),
        };
    }

    private static MapStatRoom RoomOwnedBy(string userId, int level) => new()
    {
        Status = "normal",
        Own = new MapStatRoomOwn { User = userId, Level = level },
        Sign = null!,
        Decorations = null!,
    };

    [Fact]
    public async Task AddsRoomsFromTheResponseThatWerentAlreadyWatched()
    {
        var shard = new ShardStateManager("test") { Rooms = ["W1N1"] };
        shard.MapStatsFetcher = (_, _) => Task.FromResult<MapStatsResponse?>(
            Response(new() { ["W1N1"] = RoomOwnedBy("u1", 1), ["W2N2"] = RoomOwnedBy("u2", 1) }));

        var ok = await shard.RefreshRoomsAsync();

        Assert.True(ok);
        Assert.Equal(["W1N1", "W2N2"], shard.Rooms);
    }

    [Fact]
    public async Task NeverRemovesARoomTheResponseNoLongerMentions()
    {
        // A room that unclaimed drops out of "claim0" - and must stay watched anyway, or the
        // tracker can never notice it being reclaimed later without a restart. That asymmetry is
        // the whole point: this merge only ever grows the set.
        var shard = new ShardStateManager("test") { Rooms = ["W1N1", "W3N3"] };
        shard.MapStatsFetcher = (_, _) => Task.FromResult<MapStatsResponse?>(
            Response(new() { ["W2N2"] = RoomOwnedBy("u1", 1) }));

        await shard.RefreshRoomsAsync();

        Assert.Contains("W1N1", shard.Rooms);
        Assert.Contains("W3N3", shard.Rooms);
        Assert.Contains("W2N2", shard.Rooms);
    }

    [Fact]
    public async Task CallingItTwiceDoesNotDuplicateAnAlreadyWatchedRoom()
    {
        var shard = new ShardStateManager("test") { Rooms = ["W1N1"] };
        shard.MapStatsFetcher = (_, _) => Task.FromResult<MapStatsResponse?>(
            Response(new() { ["W1N1"] = RoomOwnedBy("u1", 1) }));

        await shard.RefreshRoomsAsync();
        await shard.RefreshRoomsAsync();

        Assert.Equal(["W1N1"], shard.Rooms);
    }

    [Fact]
    public async Task MergesUsersFromTheResponseIntoGameState()
    {
        var userId = Guid.NewGuid().ToString();
        var shard = new ShardStateManager("test") { Rooms = [] };
        shard.MapStatsFetcher = (_, _) => Task.FromResult<MapStatsResponse?>(
            Response(users: new() { [userId] = new ScreepsUser { Username = "newly-seen" } }));

        try
        {
            await shard.RefreshRoomsAsync();

            Assert.True(GameState.Users.TryGetValue(userId, out var user));
            Assert.Equal("newly-seen", user!.Username);
        }
        finally
        {
            GameState.Users.TryRemove(userId, out _);
        }
    }

    [Fact]
    public async Task SkipsAUserWithNoUsernameRatherThanFailTheWholeRefresh()
    {
        var userId = Guid.NewGuid().ToString();
        var shard = new ShardStateManager("test") { Rooms = [] };
        shard.MapStatsFetcher = (_, _) => Task.FromResult<MapStatsResponse?>(
            Response(users: new() { [userId] = new ScreepsUser { Username = "" } }));

        var ok = await shard.RefreshRoomsAsync();

        Assert.True(ok);
        Assert.False(GameState.Users.ContainsKey(userId));
    }

    [Fact]
    public async Task ReturnsFalseWithoutThrowingWhenTheServerCannotBeReached()
    {
        var shard = new ShardStateManager("test") { Rooms = ["W1N1"] };
        shard.MapStatsFetcher = (_, _) => Task.FromResult<MapStatsResponse?>(null);

        var ok = await shard.RefreshRoomsAsync();

        Assert.False(ok);
        Assert.Equal(["W1N1"], shard.Rooms);
    }

}
