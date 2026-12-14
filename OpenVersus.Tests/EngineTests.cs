using OpenVersus.Game;

namespace OpenVersus.Tests;

/// <summary>The one gate every engine call goes through: a refusal with a reason, never a crash, before the game is up.
/// Shares the "engine readiness" collection with NetStatsTests because both set Engine.ReadyOverride, a static.</summary>
[Collection("engine readiness")]
public class EngineTests
{
    [Fact]
    public void EngineCallsRefuseUntilTheGameIsUp()
    {
        Engine.ReadyOverride = static () => false;
        try
        {
            Assert.False(Engine.IsUp);
            var e = Assert.Throws<InvalidOperationException>(() => Engine.Require("Probe"));
            Assert.StartsWith("Probe: the engine is not up yet", e.Message);
            // The real entry points refuse before touching any function pointer.
            Assert.Throws<InvalidOperationException>(() => UE.FindName("PfgNetcodeSession"));
            Assert.Throws<InvalidOperationException>(() => UE.NameToString(default));
            Assert.Throws<InvalidOperationException>(() => GameUi.NotificationManager());
            Assert.Throws<InvalidOperationException>(() => GameUi.ShowNotification("x", "y"));
            Assert.False(EngineNames.Instance.Ready);
            using var stopping = new CancellationTokenSource(50);
            Assert.False(Engine.WaitUntilUp(stopping.Token, pollMs: 10));
        }
        finally
        {
            Engine.ReadyOverride = null;
        }

        // Without the override and without a game instance, still not up.
        Assert.False(Engine.IsUp);
    }

    /// <summary>The game shows a toast during a match only when its category is System; the category must reach the data.</summary>
    [Fact]
    public void ShowNotification_passes_the_category()
    {
        var category = typeof(GameUi).GetMethod(nameof(GameUi.ShowNotification))!.GetParameters().Single(p => p.Name == "category");
        Assert.Equal(EMvsNotificationCategory.None, (EMvsNotificationCategory)category.DefaultValue!);

        var none = GameUi.BuildNotification(default, 5.0f, true, EMvsNotificationCategory.None);
        Assert.Equal((byte)0, (byte)none.Category);

        var system = GameUi.BuildNotification(default, 8.0f, false, EMvsNotificationCategory.System);
        Assert.Equal((byte)3, (byte)system.Category);
        Assert.Equal(8.0f, system.TimeoutSeconds);
        Assert.False(system.AutoDismissWhenClicked);
    }
}
