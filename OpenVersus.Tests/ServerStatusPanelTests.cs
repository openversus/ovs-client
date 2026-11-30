using System.Text.Json;
using OpenVersus.Game;
using Xunit;

namespace OpenVersus.Tests;

// The main menu panel's inputs from the server's /api/matches feed.
public class ServerStatusPanelTests
{
    private static JsonElement Feed(bool ffaOpen, bool twoVsTwoOpen) => JsonDocument.Parse(
        "{\"onlinePlayers\": 9, \"ffaOpen\": " + (ffaOpen ? "true" : "false") + ", \"testingGrounds2v2Open\": " + (twoVsTwoOpen ? "true" : "false")
        + ", \"searching\": {\"FFA\": 3, \"2v2 Testing Grounds\": 2}, \"playing\": {\"FFA\": 4, \"2v2 Testing Grounds\": 8}}").RootElement;

    [Fact]
    // Friendly Fire (2v2 Testing Grounds) beside FFA: FFA keeps the event column, Friendly Fire gets its own.
    public void FriendlyFireBesideFfaHasItsOwnColumn()
    {
        var status = ServerStatusPanel.StatusOf(Feed(ffaOpen: true, twoVsTwoOpen: true));
        Assert.True(status.Flags["eventisffa"]);
        Assert.True(status.Flags["ffopen"]);
        Assert.Equal((3, 4), (status.Numbers["queueevent"], status.Numbers["playingevent"]));
        Assert.Equal((2, 8), (status.Numbers["queueff"], status.Numbers["playingff"]));
    }

    [Fact]
    // FFA closed: 2v2 Testing Grounds takes the event column as before, and no second column repeats it.
    public void WithoutFfaTheEventColumnIsTwoVsTwoAlone()
    {
        var status = ServerStatusPanel.StatusOf(Feed(ffaOpen: false, twoVsTwoOpen: true));
        Assert.False(status.Flags["eventisffa"]);
        Assert.True(status.Flags["eventopen"]);
        Assert.False(status.Flags["ffopen"]);
        Assert.Equal((2, 8), (status.Numbers["queueevent"], status.Numbers["playingevent"]));
    }

    [Fact]
    // FFA alone: no Friendly Fire column.
    public void FfaAloneShowsNoFriendlyFire()
    {
        var status = ServerStatusPanel.StatusOf(Feed(ffaOpen: true, twoVsTwoOpen: false));
        Assert.False(status.Flags["ffopen"]);
        Assert.True(status.Flags["eventisffa"]);
    }
}
