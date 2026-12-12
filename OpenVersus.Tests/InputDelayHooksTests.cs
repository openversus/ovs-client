using OpenVersus.Game;
using OpenVersus.Hooks;
using OpenVersus.Memory;

namespace OpenVersus.Tests;

public class InputDelayHooksTests
{
    private const int RuleRva = 0x125FC60;
    private const int CaptureRva = 0x125FA70;
    private const int EpicRuleRva = 0x122BFD0;
    private const int EpicCaptureRva = 0x122BC80;

    [SkippableFact]
    public void ThePatternsFindBothFunctionsOnceInSteamsBuildAndTheyPassTheCheck()
    {
        byte[] mapped = FinalBuild.Mapped();
        Assert.Equal(RuleRva, FinalBuild.Single(mapped, InputDelayHooks.RulePattern));
        Assert.Equal(CaptureRva, FinalBuild.Single(mapped, InputDelayHooks.CapturePattern));
        Assert.Null(InputDelayHooks.Verify(mapped, RuleRva, CaptureRva, InputDelayHooks.RulePrologue, InputDelayHooks.CapturePrologue));
    }

    [SkippableFact]
    public void TheSamePatternsFindBothFunctionsOnceInTheEpicBuildAndTheyPassTheCheck()
    {
        byte[] mapped = EpicBuild.Mapped();
        Assert.Equal(EpicRuleRva, FinalBuild.Single(mapped, InputDelayHooks.RulePattern));
        Assert.Equal(EpicCaptureRva, FinalBuild.Single(mapped, InputDelayHooks.CapturePattern));
        Assert.Null(InputDelayHooks.Verify(mapped, EpicRuleRva, EpicCaptureRva, InputDelayHooks.RulePrologue, InputDelayHooks.CapturePrologue));
    }

    // An image with both functions' prologues and the session fields they address, at 0x1000 and 0x2000.
    private static byte[] SyntheticImage(bool dropPing = false)
    {
        var image = new byte[0x4000];
        InputDelayHooks.RulePrologue.CopyTo(image, 0x1000);
        int at = 0x1100;
        foreach (int field in new[] { Mvs.SessionInputDelay, Mvs.SessionQueuedDelayIncrease, Mvs.SessionLastIncreaseFrame, Mvs.SessionPing })
        {
            if (!(dropPing && field == Mvs.SessionPing))
            {
                BitConverter.GetBytes(field).CopyTo(image, at);
            }

            at += 8;
        }

        InputDelayHooks.CapturePrologue.CopyTo(image, 0x2000);
        at = 0x2100;
        foreach (int field in new[] { Mvs.SessionInputRecords, Mvs.SessionInputRecordCount, Mvs.SessionInputDelay, Mvs.SessionQueuedDelayIncrease })
        {
            BitConverter.GetBytes(field).CopyTo(image, at);
            at += 8;
        }

        return image;
    }

    private static string? Verify(byte[] image, int rule = 0x1000, int capture = 0x2000) =>
        InputDelayHooks.Verify(image, rule, capture, InputDelayHooks.RulePrologue, InputDelayHooks.CapturePrologue);

    [Fact]
    public void BothFunctionsWithTheirFieldsPassTheCheck()
    {
        Assert.Null(Verify(SyntheticImage()));
    }

    [Fact]
    public void AMissingPatternIsRefused()
    {
        Assert.Contains("not found", Verify(SyntheticImage(), rule: -1));
        Assert.Contains("not found", Verify(SyntheticImage(), capture: -1));
    }

    [Fact]
    public void AFunctionThatDoesNotAddressItsFieldsIsRefusedAndNothingIsWritten()
    {
        byte[] image = SyntheticImage(dropPing: true);
        byte[] before = (byte[])image.Clone();
        Assert.Contains("0x658", Verify(image));
        Assert.Equal(before, image);
    }

    [Fact]
    public void AnUnexpectedPrologueOrAFunctionPastTheImageIsRefused()
    {
        byte[] image = SyntheticImage();
        image[0x2000] = 0x90;
        Assert.Contains("expected instructions", Verify(image));
        Assert.Contains("past the image", Verify(SyntheticImage(), capture: 0x3F00));
    }

    [Fact]
    public void TheStatusLineNamesIt()
    {
        Assert.Contains("inputDelay=True", new HookStatus { InputDelay = true }.ToString());
    }

    /// <summary>A netcode session in fake memory: two players, the first local, the second remote.</summary>
    private sealed class Session : IInputDelayGame
    {
        public static readonly nint Address = unchecked((nint)0x3_0000_0000);
        private static readonly nint StateManager = unchecked((nint)0x3_1000_0000);
        private static readonly nint Records = unchecked((nint)0x3_2000_0000);
        private static readonly nint Inputs = unchecked((nint)0x3_3000_0000);
        public const int Capacity = 4096;
        private readonly Dictionary<nint, byte> _types = [];

        public FakeMemory Memory { get; } = new();

        public Session()
        {
            Memory.Alloc(Address, 0x800);
            Memory.Alloc(StateManager, 0x500);
            Memory.Alloc(Records, Mvs.SessionInputRecordStride * 2);
            Memory.Alloc(Inputs, Capacity * 4 * 2);
            Memory.Write(Address + Mvs.SessionStateManager, (long)StateManager);
            Memory.Write(Address + Mvs.SessionInputRecords, (long)Records);
            Memory.Write(Address + Mvs.SessionInputRecordCount, 2);
            for (int i = 0; i < 2; i++)
            {
                nint record = Record(i);
                nint inputInterface = unchecked((nint)0x3_4000_0000) + i * 0x10;
                Memory.Write(record + Mvs.InputRecordPlayerIndex, i);
                Memory.Write(record + Mvs.InputRecordInputs, (long)(Inputs + i * Capacity * 4));
                Memory.Write(record + Mvs.InputRecordCapacity, Capacity);
                Memory.Write(record + Mvs.InputRecordInterface, (long)inputInterface);
                _types[inputInterface] = (byte)(i == 0 ? 1 : 2);
            }

            State = 4;
            Delay = 5;
            Ping = 53;
            Frame = 1000;
            Echoed(0, 1002);
            Echoed(1, 1001);
        }

        public static nint Record(int i) => Records + i * Mvs.SessionInputRecordStride;

        public byte State { set => Memory.Write(Address + Mvs.SessionState, value); }
        public int Delay { get => Read(Address + Mvs.SessionInputDelay); set => Memory.Write(Address + Mvs.SessionInputDelay, value); }
        public int Queued { set => Memory.Write(Address + Mvs.SessionQueuedDelayIncrease, value); }
        public int Ping { get => Read(Address + Mvs.SessionPing); set => Memory.Write(Address + Mvs.SessionPing, value); }
        public int Frame { get => Read(StateManager + Mvs.StateManagerCurrentFrame); set => Memory.Write(StateManager + Mvs.StateManagerCurrentFrame, value); }

        public uint Echoed(int player) => (uint)Read(Record(player) + Mvs.InputRecordLastEchoedFrame);
        public void Echoed(int player, uint frame) => Memory.Write(Record(player) + Mvs.InputRecordLastEchoedFrame, frame);
        public void Input(int player, int frame, int value) => Memory.Write(Inputs + player * Capacity * 4 + frame * 4, value);

        private int Read(nint address) => Memory.TryRead(address, out int value) ? value : throw new InvalidOperationException();

        public bool TryRead(nint address, Span<byte> into) => Memory.TryRead(address, into);

        public bool TryWrite(nint address, uint value)
        {
            if (!Memory.TryRead(address, out uint _))
            {
                return false;
            }

            Memory.Write(address, value);
            return true;
        }

        public byte ControlType(nint inputInterface) => _types.TryGetValue(inputInterface, out byte type) ? type : (byte)0;
    }

    // A controller whose policy asks for a lower on its first frame at a 53 ms ping and a delay of 5, with one capture seen at
    // frame 999 (the first capture of a session never lowers), left at frame 1000.
    private static InputDelayController Armed(Session s, ListLogger log)
    {
        var controller = new InputDelayController(s, new InputDelayPolicy(new InputDelayOptions(LowerAfterFrames: 1)), log);
        s.Frame = 999;
        controller.BeforeRule(Session.Address);
        controller.AfterRule(Session.Address);
        Assert.True(controller.Armed);
        controller.BeforeCapture(Session.Address);
        Assert.Equal(5, s.Delay);
        controller.AfterCapture(Session.Address);
        Assert.True(controller.Armed);
        s.Frame = 1000;
        return controller;
    }

    [Fact]
    public void ALowerTakesOneOffTheDelayAndRaisesTheLocalEchoedFrameForTheOneCaptureOnly()
    {
        var s = new Session();
        s.Input(0, 1003, 7);
        s.Input(0, 1004, 7); // the last two stored frames (frame + delay - 2 and - 1) are the same input
        var log = new ListLogger();
        var controller = Armed(s, log);

        controller.BeforeCapture(Session.Address);
        // What the original capture sees: the new delay, and the local target (1000 + 4) not past the echoed frame.
        Assert.Equal(4, s.Delay);
        Assert.Equal(1004u, s.Echoed(0));
        Assert.Equal(1001u, s.Echoed(1)); // the remote player's record is not touched
        controller.AfterCapture(Session.Address);

        Assert.Equal(4, s.Delay);
        Assert.Equal(1002u, s.Echoed(0));
        Assert.Equal(1001u, s.Echoed(1));
        Assert.False(controller.Armed);
        Assert.Contains(log.Lines, l => l.Contains("input delay lowered to 4 (ping 53 ms smoothed, 53 ms raw)"));

        // Disarmed: the next capture is left alone.
        controller.BeforeCapture(Session.Address);
        Assert.Equal(4, s.Delay);
        Assert.Equal(1002u, s.Echoed(0));
        controller.AfterCapture(Session.Address);
    }

    [Fact]
    public void AnEchoedFrameAlreadyPastTheTargetIsKept()
    {
        var s = new Session();
        s.Echoed(0, 1010);
        var controller = Armed(s, new ListLogger());
        controller.BeforeCapture(Session.Address);
        Assert.Equal(1010u, s.Echoed(0)); // max(saved, target), compared unsigned
        Assert.Equal(4, s.Delay);
        controller.AfterCapture(Session.Address);
        Assert.Equal(1010u, s.Echoed(0));
    }

    [Fact]
    public void NothingIsLoweredWhileAnIncreaseIsQueued()
    {
        var s = new Session();
        var controller = Armed(s, new ListLogger());
        s.Queued = 1;
        controller.BeforeCapture(Session.Address);
        Assert.Equal(5, s.Delay);
        Assert.Equal(1002u, s.Echoed(0));
        controller.AfterCapture(Session.Address);
        Assert.Equal(5, s.Delay);
        Assert.True(controller.Armed);
    }

    [Fact]
    public void NothingIsLoweredWhileTheLastTwoInputsDifferUntilTheWaitRunsOut()
    {
        var s = new Session();
        for (int frame = 0; frame < Session.Capacity; frame++)
        {
            s.Input(0, frame, frame); // every frame's input differs from the one before
        }

        var controller = Armed(s, new ListLogger());
        for (int i = 0; i < InputDelayController.InputWaitCaptures; i++)
        {
            s.Frame = 1000 + i;
            controller.BeforeCapture(Session.Address);
            Assert.Equal(5, s.Delay);
            Assert.Equal(1002u, s.Echoed(0));
            controller.AfterCapture(Session.Address);
        }

        s.Frame = 1000 + InputDelayController.InputWaitCaptures;
        controller.BeforeCapture(Session.Address);
        Assert.Equal(4, s.Delay);
        controller.AfterCapture(Session.Address);
    }

    [Fact]
    public void ALowerWaitsForACaptureExactlyOneFrameOnFromThePreviousOne()
    {
        var s = new Session();
        var controller = Armed(s, new ListLogger());
        s.Frame = 1001; // two past the last capture, at 999
        controller.BeforeCapture(Session.Address);
        Assert.Equal(5, s.Delay);
        Assert.Equal(1002u, s.Echoed(0));
        controller.AfterCapture(Session.Address);
        Assert.True(controller.Armed);

        s.Frame = 1002;
        controller.BeforeCapture(Session.Address);
        Assert.Equal(4, s.Delay);
        Assert.Equal(1006u, s.Echoed(0)); // 1002 + the new delay
        controller.AfterCapture(Session.Address);
        Assert.Equal(1002u, s.Echoed(0));
    }

    [Fact]
    public void TheRuleSeesTheSmoothedPingAndTheRawOneComesBack()
    {
        var s = new Session { Delay = 2 };
        var controller = new InputDelayController(s, new InputDelayPolicy(), null);
        for (int i = 0; i < 10; i++)
        {
            s.Frame = 1000 + i;
            controller.BeforeRule(Session.Address);
            controller.AfterRule(Session.Address);
        }

        s.Ping = 255;
        s.Frame = 1010;
        controller.BeforeRule(Session.Address);
        Assert.Equal(53, s.Ping); // what the game's rule reads
        controller.AfterRule(Session.Address);
        Assert.Equal(255, s.Ping);
    }

    [Fact]
    public void OutsideAMatchOrForASpectatorTheRuleIsLeftAlone()
    {
        var s = new Session { Ping = 255, State = 3 };
        var controller = new InputDelayController(s, new InputDelayPolicy(new InputDelayOptions(LowerAfterFrames: 1)), null);
        controller.BeforeRule(Session.Address);
        Assert.Equal(255, s.Ping);
        controller.AfterRule(Session.Address);

        s.State = 4;
        s.Delay = InputDelayController.SpectatorDelay;
        controller.BeforeRule(Session.Address);
        Assert.Equal(255, s.Ping);
        Assert.False(controller.Armed);
        controller.AfterRule(Session.Address);
        Assert.Equal(255, s.Ping);
    }

    [Fact]
    public void ANewSessionOrAFrameThatWentBackStartsThePolicyOver()
    {
        var s = new Session { Delay = 2 };
        var controller = new InputDelayController(s, new InputDelayPolicy(), null);
        for (int i = 0; i < 200; i++)
        {
            s.Frame = 1000 + i;
            controller.BeforeRule(Session.Address);
            controller.AfterRule(Session.Address);
        }

        s.Ping = 255;
        s.Frame = 10; // back to the start: a new match
        controller.BeforeRule(Session.Address);
        Assert.Equal(255, s.Ping); // a fresh window shows the first sample as it is
        controller.AfterRule(Session.Address);
    }

    [Fact]
    public void ARaiseTheGameMadeIsLogged()
    {
        var s = new Session { Delay = 2 };
        var log = new ListLogger();
        var controller = new InputDelayController(s, new InputDelayPolicy(), log);
        controller.BeforeCapture(Session.Address);
        s.Delay = 3; // the original capture took a queued increase
        controller.AfterCapture(Session.Address);
        Assert.Contains(log.Lines, l => l.Contains("input delay raised to 3"));
    }
}
