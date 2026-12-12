using OpenVersus.Hooks;

namespace OpenVersus.Tests;

public class InputDelayPolicyTests
{
    /// <summary>
    /// The game's side, as read from 0x14125fc60 and 0x14125fa70, counted in game frames: the rule raises one step when the ping
    /// it is shown asks for more, at most every 30 frames and not past 10, and the capture takes a lower on the call it is asked
    /// for (an increase the rule queued wins). <see cref="Step"/> is one call per frame; <see cref="Call"/> any call pattern.
    /// </summary>
    private sealed class Game(InputDelayOptions? options = null)
    {
        public InputDelayPolicy Policy { get; } = new(options);
        public int Delay { get; private set; } = 2;
        public int Tick { get; private set; }
        public int MaxShownWants { get; private set; }
        public List<int> Raises { get; } = [];
        public List<int> Lowers { get; } = [];
        private int _lastIncrease = -1000;

        public InputDelayDecision Step(int ping)
        {
            var d = Call(Tick, ping);
            Tick++;
            return d;
        }

        public InputDelayDecision Call(int frame, int ping)
        {
            var d = Policy.Observe(frame, ping, Delay);
            int wants = InputDelayPolicy.Wanted(d.ShownPing);
            MaxShownWants = Math.Max(MaxShownWants, wants);
            if (frame >= _lastIncrease + 30 && wants > Delay && Delay < 10)
            {
                Delay++;
                _lastIncrease = frame;
                Raises.Add(frame);
            }
            else if (d.Lower)
            {
                Delay--;
                Lowers.Add(frame);
            }

            return d;
        }

        public void Run(int ticks, int ping)
        {
            for (int i = 0; i < ticks; i++)
            {
                Step(ping);
            }
        }
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(60, 2)]
    [InlineData(71, 2)]
    [InlineData(72, 3)]
    [InlineData(95, 3)]
    [InlineData(96, 4)]
    [InlineData(119, 4)]
    [InlineData(120, 5)]
    [InlineData(143, 5)]
    [InlineData(144, 6)]
    [InlineData(166, 6)]
    [InlineData(167, 7)]
    [InlineData(190, 7)]
    [InlineData(191, 8)]
    [InlineData(214, 8)]
    [InlineData(215, 9)]
    [InlineData(238, 9)]
    [InlineData(239, 10)]
    [InlineData(261, 10)]
    [InlineData(262, 11)]
    public void WantedIsTheGamesFormula(int ping, int wanted)
    {
        Assert.Equal(wanted, InputDelayPolicy.Wanted(ping));
    }

    [Fact]
    public void ASingleSpikeNeverShowsTheRuleAPingThatAsksForMore()
    {
        // A 1.2 s spike at 255 ms early in a match on a 53 ms line.
        var game = new Game();
        game.Run(60, 53);
        game.Run(72, 255);
        game.Run(600, 53);

        Assert.Equal(2, game.MaxShownWants);
        Assert.Equal(2, game.Delay);
        Assert.Empty(game.Raises);
    }

    [Fact]
    public void ASustainedRiseIsShownAfterAboutTwoSecondsAndNotBeforeOne()
    {
        var game = new Game();
        game.Run(200, 53); // fills the 180-tick window
        int shownAt = -1;
        for (int i = 0; i < 400 && shownAt < 0; i++)
        {
            if (InputDelayPolicy.Wanted(game.Step(130).ShownPing) >= 5)
            {
                shownAt = i;
            }
        }

        // 30 ticks held out, then the median turns once 91 of the 180 samples are 130: tick 120 of the rise.
        Assert.InRange(shownAt, 60, 150);
        Assert.Equal(120, shownAt);
        game.Run(200, 130);
        Assert.Equal(5, game.Delay);
    }

    [Fact]
    public void AfterTheDelayRoseLowersComeOneStepAtATimeAtTheConfiguredTimesAndStopAtTheFloor()
    {
        var game = new Game();
        game.Run(200, 53);
        game.Run(400, 130);
        Assert.Equal(5, game.Delay);
        Assert.Empty(game.Lowers);

        // Back at 53: the first tick the smoothed ping (plus the margin) wants less than the delay starts the count.
        int settled = -1;
        for (int i = 0; i < 1000; i++)
        {
            game.Step(53);
            if (settled < 0 && InputDelayPolicy.Wanted(game.Policy.Smoothed + game.Policy.Options.LowerMarginMs) < 5)
            {
                settled = game.Tick - 1;
            }
        }

        var o = game.Policy.Options;
        Assert.Equal(3, game.Lowers.Count);
        Assert.Equal(settled + o.LowerAfterFrames - 1, game.Lowers[0]);
        Assert.Equal(o.LowerStepFrames, game.Lowers[1] - game.Lowers[0]);
        Assert.Equal(o.LowerStepFrames, game.Lowers[2] - game.Lowers[1]);
        Assert.Equal(o.Floor, game.Delay);
        Assert.Equal(3, game.Raises.Count);
    }

    [Fact]
    public void AFloorAboveWhatThePingAsksForStopsTheLowersThere()
    {
        var game = new Game(new InputDelayOptions(Floor: 3));
        game.Run(200, 53);
        game.Run(400, 130);
        Assert.Equal(5, game.Delay);

        game.Run(1000, 53);

        // The ping asks for 2; the floor of 3 is where the delay stays.
        Assert.Equal(2, InputDelayPolicy.Wanted(game.Policy.Smoothed + game.Policy.Options.LowerMarginMs));
        Assert.Equal(2, game.Lowers.Count);
        Assert.Equal(3, game.Delay);
    }

    // 53 ms, a rise to 130 for ten seconds, back to 53, with a short spike in each calm stretch; every change on a multiple of 6.
    private static int Ping(int frame) => frame switch
    {
        >= 120 and < 192 => 255,
        < 300 => 53,
        < 900 => 130,
        >= 1200 and < 1260 => 255,
        _ => 53,
    };

    private const int LastFrame = 2400;

    // The same match fed with callsPerFrame calls on every stride-th frame.
    private static (Dictionary<int, int> Shown, Game Game) Feed(int stride, int callsPerFrame)
    {
        var game = new Game();
        var shown = new Dictionary<int, int>();
        for (int frame = 0; frame <= LastFrame; frame += stride)
        {
            for (int call = 0; call < callsPerFrame; call++)
            {
                shown[frame] = game.Call(frame, Ping(frame)).ShownPing;
            }
        }

        return (shown, game);
    }

    [Theory]
    [InlineData(1, 4)] // a machine rendering four frames per game frame
    [InlineData(2, 1)] // one rendering every other game frame
    [InlineData(3, 1)] // one rendering every third game frame
    public void TheRenderRateDoesNotChangeWhatIsShownOrWhenTheDelayMoves(int stride, int callsPerFrame)
    {
        var (shown, game) = Feed(1, 1);
        var (otherShown, other) = Feed(stride, callsPerFrame);

        // A machine that observes every stride-th frame takes the ping it sees as the ping of the frames it skipped, so a change
        // of ping counts up to stride - 1 frames early or late: the tolerance, in frames, for what is shown and when the delay
        // moves. Away from the ping's few changes, what is shown is the same.
        int tolerance = stride - 1;
        int shifted = 0;
        foreach (var (frame, ping) in otherShown)
        {
            if (shown[frame] == ping)
            {
                continue;
            }

            shifted++;
            Assert.True(Enumerable.Range(-tolerance, 2 * tolerance + 1).Any(d => shown.TryGetValue(frame + d, out int near) && near == ping),
                $"frame {frame}: {ping} ms shown, not within {tolerance} frames of the one-call-a-frame run");
        }

        Assert.InRange(shifted, 0, 10);
        Assert.Equal(game.Lowers.Count, other.Lowers.Count);
        Assert.Equal(game.Raises.Count, other.Raises.Count);
        Assert.Equal(3, game.Lowers.Count);
        for (int i = 0; i < game.Lowers.Count; i++)
        {
            Assert.InRange(other.Lowers[i] - game.Lowers[i], -tolerance, tolerance);
        }

        for (int i = 0; i < game.Raises.Count; i++)
        {
            Assert.InRange(other.Raises[i] - game.Raises[i], -tolerance, tolerance);
        }
    }

    [Fact]
    public void ACallOnTheFrameAlreadyObservedChangesNothing()
    {
        // A one-sample window and no outliers: the smoothed ping is the raw one.
        var policy = new InputDelayPolicy(new InputDelayOptions(WindowFrames: 1, OutlierSteps: 99, LowerAfterFrames: 10));
        Assert.Equal(53, policy.Observe(1, 53, 4).ShownPing);
        Assert.Equal(53, policy.Observe(1, 255, 4).ShownPing); // no sample taken
        for (int frame = 2; frame < 10; frame++)
        {
            for (int call = 0; call < 4; call++)
            {
                Assert.False(policy.Observe(frame, 53, 4).Lower); // the count moves once per frame, not per call
            }
        }

        Assert.True(policy.Observe(10, 53, 4).Lower);
        Assert.True(policy.Observe(10, 53, 4).Lower); // the same answer on the same frame
        Assert.False(policy.Observe(10, 53, 3).Lower); // the lower took on this frame: no second one

        // A raise seen on the frame already observed moves no count either: the ten frames are counted from the next one.
        var raised = new InputDelayPolicy(new InputDelayOptions(WindowFrames: 1, OutlierSteps: 99, LowerAfterFrames: 10));
        Assert.False(raised.Observe(0, 53, 2).Lower);
        Assert.False(raised.Observe(0, 53, 4).Lower);
        for (int frame = 1; frame < 10; frame++)
        {
            Assert.False(raised.Observe(frame, 53, 4).Lower);
        }

        Assert.True(raised.Observe(10, 53, 4).Lower);
    }

    [Fact]
    public void ACallFramesOnCountsEveryFrameItSkipped()
    {
        var policy = new InputDelayPolicy(new InputDelayOptions(WindowFrames: 1, OutlierSteps: 99, LowerAfterFrames: 10));
        Assert.False(policy.Observe(0, 53, 4).Lower);
        Assert.False(policy.Observe(5, 53, 4).Lower);
        Assert.True(policy.Observe(10, 53, 4).Lower); // 1 + 5 + 5 frames

        // The outlier hold too: 30 frames of a spike pass in two calls 15 frames apart, and the next frame shows it.
        var held = new InputDelayPolicy(new InputDelayOptions(WindowFrames: 1));
        Assert.Equal(53, held.Observe(0, 53, 2).ShownPing);
        Assert.Equal(53, held.Observe(15, 255, 2).ShownPing);
        Assert.Equal(53, held.Observe(30, 255, 2).ShownPing);
        Assert.Equal(255, held.Observe(31, 255, 2).ShownPing);
    }

    [Fact]
    public void ADelayThatRoseAgainRestartsTheCount()
    {
        var game = new Game(new InputDelayOptions(LowerAfterFrames: 50));
        game.Run(300, 53);
        // The game raised the delay on its own (from 2 to 4, past what 53 ms wants); the count starts from here.
        var policy = game.Policy;
        int f = game.Tick;
        Assert.False(policy.Observe(f++, 53, 4).Lower);
        for (int i = 0; i < 40; i++)
        {
            Assert.False(policy.Observe(f++, 53, 4).Lower);
        }

        Assert.False(policy.Observe(f++, 53, 5).Lower); // up again: restart
        for (int i = 0; i < 48; i++)
        {
            Assert.False(policy.Observe(f++, 53, 5).Lower);
        }

        Assert.True(policy.Observe(f++, 53, 5).Lower);
    }

    [Fact]
    public void ATickWhereALowerDelayWouldNotDoRestartsTheCountAndWithdrawsAPendingLower()
    {
        // A one-sample window and no outliers: the smoothed ping is the raw one. At delay 4, 53 ms wants 2 and 100 ms wants 4.
        var policy = new InputDelayPolicy(new InputDelayOptions(WindowFrames: 1, OutlierSteps: 99, LowerAfterFrames: 50));
        int f = 0;
        for (int i = 0; i < 40; i++)
        {
            Assert.False(policy.Observe(f++, 53, 4).Lower);
        }

        Assert.False(policy.Observe(f++, 100, 4).Lower); // the condition fails once: the count starts over
        for (int i = 0; i < 49; i++)
        {
            Assert.False(policy.Observe(f++, 53, 4).Lower);
        }

        Assert.True(policy.Observe(f++, 53, 4).Lower);
        Assert.True(policy.Observe(f++, 53, 4).Lower); // still pending while the delay has not dropped
        Assert.False(policy.Observe(f++, 100, 4).Lower); // withdrawn
        Assert.False(policy.Observe(f++, 53, 4).Lower);
    }

    [Fact]
    public void APingOnAStepsEdgeDoesNotAlternateRaiseAndLower()
    {
        // 71 asks for 2 and 72 for 3: the median wanders from one to the other, the margin keeps it from flapping.
        var game = new Game();
        int[] high = [71, 72, 73], low = [71, 71, 72];
        for (int round = 0; round < 6; round++)
        {
            for (int i = 0; i < 300; i++)
            {
                game.Step(high[i % 3]);
            }

            for (int i = 0; i < 300; i++)
            {
                game.Step(low[i % 3]);
            }
        }

        Assert.Single(game.Raises);
        Assert.Empty(game.Lowers);
        Assert.Equal(3, game.Delay);
    }

    [Fact]
    public void TheOutlierHoldEndsOnANormalSampleAndStartsAgainOnTheNextSpike()
    {
        // A one-sample window: what is shown is what went into the window.
        var policy = new InputDelayPolicy(new InputDelayOptions(WindowFrames: 1));
        int f = 0;
        for (int i = 0; i < 10; i++)
        {
            Assert.Equal(53, policy.Observe(f++, 53, 2).ShownPing);
        }

        for (int i = 0; i < 20; i++)
        {
            Assert.Equal(53, policy.Observe(f++, 255, 2).ShownPing);
        }

        Assert.Equal(60, policy.Observe(f++, 60, 2).ShownPing); // not an outlier: ends the run and is the last accepted value

        for (int i = 0; i < 30; i++)
        {
            Assert.Equal(60, policy.Observe(f++, 255, 2).ShownPing); // a new run: held for the full 30 again
        }

        Assert.Equal(255, policy.Observe(f++, 255, 2).ShownPing); // past the hold, raw values go in
        Assert.Equal(255, policy.Observe(f++, 255, 2).ShownPing);
    }

    [Fact]
    public void ResetForgetsTheWindowAndTheCount()
    {
        var policy = new InputDelayPolicy(new InputDelayOptions(LowerAfterFrames: 10));
        int f = 0;
        for (int i = 0; i < 200; i++)
        {
            policy.Observe(f++, 53, 5);
        }

        Assert.True(policy.Observe(f++, 53, 5).Lower);
        policy.Reset();
        Assert.Equal(0, policy.Smoothed);

        // Before any sample the raw ping is the smoothed one: a fresh window, not the old median of 53.
        var first = policy.Observe(f++, 255, 5);
        Assert.Equal(255, first.ShownPing);
        Assert.False(first.Lower);
        for (int i = 0; i < 300; i++)
        {
            policy.Observe(f++, 53, 5);
        }

        policy.Reset();
        Assert.False(policy.Observe(f++, 53, 5).Lower); // the count starts over
    }
}
