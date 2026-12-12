using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using OpenVersus.Game;
using OpenVersus.Hooking;
using OpenVersus.Memory;

namespace OpenVersus.Hooks;

/// <summary>
/// The input delay control: two entry hooks on the netcode session's per-tick functions (read on the Steam build 2026-12-11).
/// The rule (0x14125fc60) raises the input delay from the raw ping at <see cref="Mvs.SessionPing"/> and never lowers it; the
/// hook shows it the smoothed ping of <see cref="InputDelayPolicy"/> for the length of the call and puts the raw one back
/// after. The capture (0x14125fa70) writes the local player's input at frame + delay; when the policy asks for a lower, the
/// hook takes one off the delay just before a capture and, for that one call, raises each local record's last echoed frame
/// to the new target, so the call writes nothing over the frame already written and sent. Every frame keeps an input; one
/// input sample is dropped. The game logic lives in <see cref="InputDelayController"/>, which tests run against fake memory.
/// </summary>
public static unsafe class InputDelayHooks
{
    /// <summary>
    /// The rule's first 16 bytes: mov [rsp+8], rbx; push rdi; sub rsp, 0x30; movzx edi, byte [rcx+0x5F1]. Once in each build
    /// (Steam RVA 0x125FC60, Epic Games Store RVA 0x122BFD0); the two builds' functions are the same instruction for
    /// instruction and differ only in the addresses they call and jump to.
    /// </summary>
    internal const string RulePattern = "48 89 5C 24 08 57 48 83 EC 30 0F B6 B9 F1 05 00";
    /// <summary>
    /// The capture's first 16 bytes: push rbx; push rsi; push r13; push r15; sub rsp, 0x28; mov rax, [rcx+0x710]. Once in each
    /// build (Steam RVA 0x125FA70, Epic Games Store RVA 0x122BC80); the same instructions in both, as the rule's are.
    /// </summary>
    internal const string CapturePattern = "40 53 56 41 55 41 57 48 83 EC 28 48 8B 81 10 07";

    // mov [rsp+8], rbx: one whole instruction, nothing relative to where it sits.
    internal static readonly byte[] RulePrologue = [0x48, 0x89, 0x5C, 0x24, 0x08];
    // push rbx; push rsi; push r13; push r15: four whole instructions, seven bytes.
    internal static readonly byte[] CapturePrologue = [0x40, 0x53, 0x56, 0x41, 0x55, 0x41, 0x57];

    /// <summary>How much of each function the field check looks at.</summary>
    internal const int CheckedLength = 0x200;

    // The session fields each function must address (their disp32 bytes), whatever registers a build gives them.
    private static readonly int[] s_ruleFields = [Mvs.SessionInputDelay, Mvs.SessionQueuedDelayIncrease, Mvs.SessionLastIncreaseFrame, Mvs.SessionPing];
    private static readonly int[] s_captureFields = [Mvs.SessionInputRecords, Mvs.SessionInputRecordCount, Mvs.SessionInputDelay, Mvs.SessionQueuedDelayIncrease];

    private static delegate* unmanaged<nint, void> s_rule;
    private static delegate* unmanaged<nint, void> s_capture;
    private static InputDelayController? s_controller;

    /// <summary>
    /// Finds both functions, checks them, and hooks them. False, with one error line, when a pattern is missing, a function
    /// does not address the session fields it should, a prologue is not the expected one, or a hook cannot be written: the
    /// game then runs its own delay as before.
    /// </summary>
    public static bool Apply(HookContext c)
    {
        var rule = c.Patterns.Find("InputDelayRule", RulePattern);
        var capture = c.Patterns.Find("InputDelayCapture", CapturePattern);
        byte[] rulePrologue = RulePrologue;
        byte[] capturePrologue = CapturePrologue;
        string? problem = Verify(c.Image.Bytes, Offset(c.Image, rule), Offset(c.Image, capture), rulePrologue, capturePrologue);
        if (problem != null)
        {
            c.Log.Error($"Input delay control: {problem}; the game keeps its own input delay");
            return false;
        }

        try
        {
            // The capture first: without the rule hook nothing arms a lower, so a rule that fails to hook leaves the game stock.
            s_capture = (delegate* unmanaged<nint, void>)EntryHook.Install(capture.Address, capturePrologue, (nint)(delegate* unmanaged<nint, void>)&OnCapture);
            s_rule = (delegate* unmanaged<nint, void>)EntryHook.Install(rule.Address, rulePrologue, (nint)(delegate* unmanaged<nint, void>)&OnRule);
        }
        catch (PatchException e)
        {
            c.Log.Error($"Input delay control: the functions could not be hooked ({e.Message}); the game keeps its own input delay");
            return false;
        }

        GameFunctions.Register("UPfgNetcodeSession::InputDelayRule", (nint)s_rule, FunctionSource.Pattern,
            $"{rule.Name} at 0x{rule.Address:X}, entry hooked; this is the gateway to the original", "void InputDelayRule(UPfgNetcodeSession* this)", c.Image);
        GameFunctions.Register("UPfgNetcodeSession::InputCapture", (nint)s_capture, FunctionSource.Pattern,
            $"{capture.Name} at 0x{capture.Address:X}, entry hooked; this is the gateway to the original", "void InputCapture(UPfgNetcodeSession* this)", c.Image);
        var options = c.Settings.InputDelayOptions;
        s_controller = new InputDelayController(new LiveGame(), new InputDelayPolicy(options), c.Log);
        c.Log.Success($"Input delay control hooked (rule at 0x{rule.Address:X}, capture at 0x{capture.Address:X}): a short ping spike no longer raises the delay, and it comes back down when the ping settles");
        return true;
    }

    private static int Offset(GameImage image, PatternHit hit) => hit.Found ? (int)(hit.Address - image.Base) : -1;

    /// <summary>
    /// Null when both functions are there to hook, else what is wrong: a pattern not found (offset -1), a function that runs
    /// past the image, a prologue that is not the expected one, or a session field missing from the function's first
    /// <see cref="CheckedLength"/> bytes. Reads only.
    /// </summary>
    internal static string? Verify(ReadOnlySpan<byte> image, int ruleOffset, int captureOffset, ReadOnlySpan<byte> rulePrologue, ReadOnlySpan<byte> capturePrologue)
    {
        if (ruleOffset < 0)
        {
            return "the input delay rule was not found";
        }

        if (captureOffset < 0)
        {
            return "the input capture was not found";
        }

        return VerifyOne("the input delay rule", image, ruleOffset, rulePrologue, s_ruleFields)
            ?? VerifyOne("the input capture", image, captureOffset, capturePrologue, s_captureFields);
    }

    private static string? VerifyOne(string name, ReadOnlySpan<byte> image, int offset, ReadOnlySpan<byte> prologue, int[] fields)
    {
        if (offset > image.Length - CheckedLength)
        {
            return $"{name} runs past the image";
        }

        var code = image.Slice(offset, CheckedLength);
        if (!code.StartsWith(prologue))
        {
            return $"{name} does not start with the expected instructions";
        }

        Span<byte> displacement = stackalloc byte[4];
        foreach (int field in fields)
        {
            BitConverter.TryWriteBytes(displacement, field);
            if (code.IndexOf(displacement) < 0)
            {
                return $"{name} does not address the session field 0x{field:X}";
            }
        }

        return null;
    }

    [UnmanagedCallersOnly]
    private static void OnRule(nint session)
    {
        HookGuard.Run("InputDelayRule", session, static s => s_controller?.BeforeRule(s));
        s_rule(session);
        HookGuard.Run("InputDelayRule", session, static s => s_controller?.AfterRule(s));
    }

    [UnmanagedCallersOnly]
    private static void OnCapture(nint session)
    {
        HookGuard.Run("InputDelayCapture", session, static s => s_controller?.BeforeCapture(s));
        s_capture(session);
        HookGuard.Run("InputDelayCapture", session, static s => s_controller?.AfterCapture(s));
    }

    /// <summary>The game's own memory, through the reads and writes that cannot take the process down, and the interface's own control type.</summary>
    private sealed class LiveGame : IInputDelayGame
    {
        public bool TryRead(nint address, Span<byte> into) => CodeWriter.TryRead(address, into);

        public bool TryWrite(nint address, uint value) => CodeWriter.TryWrite(address, value);

        public byte ControlType(nint inputInterface)
        {
            if (!CodeWriter.TryRead(inputInterface, out nint vtable) || vtable == 0
                || !CodeWriter.TryRead(vtable + Mvs.InputInterfaceControlTypeSlot, out nint function) || function == 0)
            {
                return 0;
            }

            return ((delegate* unmanaged<nint, byte>)function)(inputInterface);
        }
    }
}

/// <summary>What <see cref="InputDelayController"/> reads, writes and asks of the game; fake memory in tests.</summary>
public interface IInputDelayGame : IMemory
{
    /// <summary>Writes four bytes at <paramref name="address"/>; false when it could not.</summary>
    bool TryWrite(nint address, uint value);

    /// <summary>The input interface's control type (its vtable slot 0x78): 1 local, 2 remote, 3 bot; 0 when it cannot be asked.</summary>
    byte ControlType(nint inputInterface);
}

/// <summary>
/// The input delay control's work around the game's two calls, for one netcode session at a time. The rule hook calls
/// <see cref="BeforeRule"/>, the original, then <see cref="AfterRule"/>; the capture hook <see cref="BeforeCapture"/>, the
/// original, then <see cref="AfterCapture"/>. Each pair works on its own fields, so a failure in a Before still leaves the
/// After to put back what was changed. Game thread only.
/// </summary>
public sealed class InputDelayController(IInputDelayGame game, InputDelayPolicy policy, ILogger? log = null)
{
    /// <summary>The session state while a match is played.</summary>
    public const byte StatePlaying = 4;
    /// <summary>The delay the rule gives spectators; left alone.</summary>
    public const int SpectatorDelay = 30;
    /// <summary>After the local inputs have kept a lower from happening for this many captures, the lower no longer waits for them.</summary>
    public const int InputWaitCaptures = 60;
    private const int MaxRecords = 16;

    private nint _session;
    private int _lastFrame = int.MinValue;
    private bool _playing;

    private bool _restorePing;
    private nint _pingSession;
    private int _rawPing;
    private int _shown;

    private readonly nint[] _local = new nint[MaxRecords];
    private readonly uint[] _saved = new uint[MaxRecords];
    private readonly nint[] _savedAt = new nint[MaxRecords];
    private readonly uint[] _written = new uint[MaxRecords];
    private int _savedCount;
    private bool _lowered;
    private int _blocked;
    private nint _captureSession;
    private bool _haveDelayBefore;
    private int _delayBefore;
    private bool _haveCaptureFrame;
    private int _lastCaptureFrame;

    /// <summary>A lower is waiting for the next capture.</summary>
    public bool Armed { get; private set; }

    /// <summary>The policy it asks.</summary>
    public InputDelayPolicy Policy => policy;

    /// <summary>Before the rule: feeds the policy, shows the rule the smoothed ping, and arms a lower when the policy asks for one.</summary>
    public void BeforeRule(nint session)
    {
        _restorePing = false;
        if (!game.TryRead(session + Mvs.SessionState, out byte state)
            || !game.TryRead(session + Mvs.SessionInputDelay, out int delay)
            || !game.TryRead(session + Mvs.SessionPing, out int ping)
            || !game.TryRead(session + Mvs.SessionStateManager, out nint stateManager) || stateManager == 0
            || !game.TryRead(stateManager + Mvs.StateManagerCurrentFrame, out int frame))
        {
            Armed = false;
            return;
        }

        if (session != _session || frame < _lastFrame)
        {
            Restart(session);
        }

        _lastFrame = frame;
        if (state != StatePlaying)
        {
            if (_playing)
            {
                Restart(session);
            }

            return;
        }

        _playing = true;
        if (delay == SpectatorDelay)
        {
            Armed = false;
            return;
        }

        var decision = policy.Observe(frame, ping, delay);
        _rawPing = ping;
        _pingSession = session;
        _shown = decision.ShownPing;
        _restorePing = true;
        game.TryWrite(session + Mvs.SessionPing, unchecked((uint)decision.ShownPing));
        Armed = decision.Lower;
        if (!Armed)
        {
            _blocked = 0;
        }
    }

    /// <summary>After the rule: the raw ping goes back, for the rest of the game and NetStats.</summary>
    public void AfterRule(nint session)
    {
        if (_restorePing && session == _pingSession)
        {
            game.TryWrite(session + Mvs.SessionPing, unchecked((uint)_rawPing));
        }

        _restorePing = false;
    }

    /// <summary>
    /// Before the capture: when a lower is armed and nothing stands in its way (playing, the frame exactly one past the previous
    /// capture's, no increase queued, above the floor, the local player's last two stored inputs equal), raises each local record's last echoed frame to the new target and
    /// then takes one off the delay, so this one capture writes nothing.
    /// </summary>
    public void BeforeCapture(nint session)
    {
        _savedCount = 0;
        _lowered = false;
        _captureSession = session;
        _haveDelayBefore = game.TryRead(session + Mvs.SessionInputDelay, out _delayBefore);
        if (session != _session)
        {
            _haveCaptureFrame = false;
        }

        if (!game.TryRead(session + Mvs.SessionStateManager, out nint stateManager) || stateManager == 0
            || !game.TryRead(stateManager + Mvs.StateManagerCurrentFrame, out int frame))
        {
            _haveCaptureFrame = false;
            return;
        }

        // Only a capture one frame on from the previous one has the previous target as the frame already written; the first
        // capture of a session, or one after a skipped frame, waits.
        bool nextFrame = _haveCaptureFrame && frame == _lastCaptureFrame + 1;
        _haveCaptureFrame = session == _session;
        _lastCaptureFrame = frame;
        if (!Armed || !_haveDelayBefore || session != _session || !nextFrame)
        {
            return;
        }

        int delay = _delayBefore;
        if (!game.TryRead(session + Mvs.SessionState, out byte state) || state != StatePlaying
            || !game.TryRead(session + Mvs.SessionQueuedDelayIncrease, out int queued) || queued != 0
            || delay <= policy.Options.Floor || delay == SpectatorDelay
            || !game.TryRead(session + Mvs.SessionInputRecords, out nint records) || records == 0
            || !game.TryRead(session + Mvs.SessionInputRecordCount, out int count) || count <= 0 || count > MaxRecords)
        {
            return;
        }

        int locals = 0;
        for (int i = 0; i < count; i++)
        {
            nint record = records + i * Mvs.SessionInputRecordStride;
            if (!game.TryRead(record + Mvs.InputRecordInterface, out nint inputInterface) || inputInterface == 0
                || game.ControlType(inputInterface) != Mvs.ControlTypeLocal)
            {
                continue;
            }

            if (_blocked < InputWaitCaptures && !LastTwoEqual(record, frame + delay))
            {
                _blocked++;
                return;
            }

            if (!game.TryRead(record + Mvs.InputRecordLastEchoedFrame, out _saved[locals]))
            {
                return;
            }

            _local[locals++] = record;
        }

        if (locals == 0)
        {
            return;
        }

        _blocked = 0;
        int lowered = delay - 1;
        uint target = unchecked((uint)(frame + lowered));
        // The echoed frames first: should anything fail between, this capture is skipped, never written over a sent frame.
        for (int k = 0; k < locals; k++)
        {
            _savedAt[k] = _local[k] + Mvs.InputRecordLastEchoedFrame;
            _written[k] = Math.Max(_saved[k], target);
            _savedCount = k + 1;
            if (!game.TryWrite(_savedAt[k], _written[k]))
            {
                return;
            }
        }

        if (game.TryWrite(session + Mvs.SessionInputDelay, unchecked((uint)lowered)))
        {
            _lowered = true;
            Armed = false;
        }
    }

    /// <summary>After the capture: puts each echoed frame back and logs a lower, or a raise the game made.</summary>
    public void AfterCapture(nint session)
    {
        for (int k = 0; k < _savedCount; k++)
        {
            if (game.TryRead(_savedAt[k], out uint now) && now == _written[k])
            {
                game.TryWrite(_savedAt[k], _saved[k]);
            }
        }

        _savedCount = 0;
        if (session != _captureSession || !game.TryRead(session + Mvs.SessionInputDelay, out int delay))
        {
            _lowered = false;
            return;
        }

        if (_lowered)
        {
            log?.Info($"[InputDelay] input delay lowered to {delay} (ping {_shown} ms smoothed, {_rawPing} ms raw)");
        }
        else if (_haveDelayBefore && delay > _delayBefore && delay != SpectatorDelay)
        {
            log?.Info($"[InputDelay] input delay raised to {delay} (ping {_shown} ms smoothed, {_rawPing} ms raw)");
        }

        _lowered = false;
    }

    private void Restart(nint session)
    {
        policy.Reset();
        _session = session;
        _playing = false;
        _blocked = 0;
        _haveCaptureFrame = false;
        Armed = false;
    }

    // The local player's inputs at the two frames below the capture's target are the same (both inside the buffer).
    private bool LastTwoEqual(nint record, int target)
    {
        int newer = target - 1, older = target - 2;
        return game.TryRead(record + Mvs.InputRecordInputs, out nint inputs) && inputs != 0
            && game.TryRead(record + Mvs.InputRecordCapacity, out int capacity)
            && older >= 0 && newer < capacity
            && game.TryRead(inputs + (nint)newer * 4, out int a) && game.TryRead(inputs + (nint)older * 4, out int b)
            && a == b;
    }
}
