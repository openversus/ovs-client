namespace OpenVersus.Hooks;

/// <summary>
/// The numbers <see cref="InputDelayPolicy"/> works with, all lengths in game frames (60 a second). The defaults ride out a spike of
/// about a second, follow a ping that stays up within about two seconds, and step the delay back down over a few seconds.
/// </summary>
/// <param name="WindowFrames">How many frames of accepted pings the median is taken over (180: three seconds).</param>
/// <param name="OutlierSteps">A raw ping is an outlier when it asks for this many delay steps more than the smoothed ping does.</param>
/// <param name="OutlierHoldFrames">For how many frames of an unbroken run of outliers the last accepted ping goes into the window instead.</param>
/// <param name="LowerMarginMs">Added to the smoothed ping before asking whether a lower delay would do, so a ping on a step's edge does not flap.</param>
/// <param name="LowerAfterFrames">How many frames in a row a lower delay must do before the first lower.</param>
/// <param name="LowerStepFrames">How many more frames each further lower needs.</param>
/// <param name="Floor">The delay is never lowered below this.</param>
public sealed record InputDelayOptions(
    int WindowFrames = 180,
    int OutlierSteps = 2,
    int OutlierHoldFrames = 30,
    int LowerMarginMs = 6,
    int LowerAfterFrames = 120,
    int LowerStepFrames = 60,
    int Floor = 2)
{
    /// <summary>The largest window the policy keeps (a minute of game time).</summary>
    public const int MaxWindowFrames = 3600;
}

/// <summary>One call's answer from <see cref="InputDelayPolicy.Observe"/>.</summary>
/// <param name="ShownPing">The ping to show the game's own rule: the smoothed one.</param>
/// <param name="Lower">Lower the delay by one now.</param>
public readonly record struct InputDelayDecision(int ShownPing, bool Lower);

/// <summary>
/// What the game's input delay should see and do, frame by frame, without touching the game. The game (0x14125fc60) raises its
/// delay from the raw ping the server reports and never lowers it, so one spike keeps a match on a high delay to its end. This
/// shows the game a smoothed ping instead (the median of the last <see cref="InputDelayOptions.WindowFrames"/> accepted
/// samples, with the first ticks of a spike held out), so the game's rule raises only for a ping that stays up, and asks for a
/// lower, one step at a time, once the smoothed ping has wanted less for long enough. Everything is counted in game frames, not
/// calls: the game calls its rule once per rendered frame, so a call on the frame already observed changes nothing, and a call k
/// frames on takes the ping for each of those k frames. A fast and a slow machine see the same lengths. Nothing is allocated per
/// call.
/// </summary>
public sealed class InputDelayPolicy
{
    private readonly InputDelayOptions _options;
    private readonly int[] _window;
    private readonly int[] _sorted;
    private int _count;
    private int _next;

    private int _lastAccepted;
    private bool _hasAccepted;
    private int _outlierRun;

    private int _lastDelay = -1;
    private bool _hasFrame;
    private bool _couldLower;
    private int _lastFrame;
    private InputDelayDecision _last;
    private int _held;
    private int _need;
    private bool _pending;

    /// <summary>A policy with <paramref name="options"/> (the defaults when null).</summary>
    public InputDelayPolicy(InputDelayOptions? options = null)
    {
        _options = options ?? new InputDelayOptions();
        int window = Math.Clamp(_options.WindowFrames, 1, InputDelayOptions.MaxWindowFrames);
        _window = new int[window];
        _sorted = new int[window];
        _need = Math.Max(1, _options.LowerAfterFrames);
    }

    /// <summary>The options it runs on.</summary>
    public InputDelayOptions Options => _options;

    /// <summary>The smoothed ping after the last <see cref="Observe"/>; 0 before any.</summary>
    public int Smoothed { get; private set; }

    /// <summary>
    /// The delay the game's rule (0x14125fc60) wants for <paramref name="ping"/>: 2 up to 60 ms (the rule does nothing there),
    /// and above that <c>(round_half_even(2 * (ping - 60) * 0.042105265f + 0.5f) &gt;&gt; 1) + 2</c>, in single precision as the
    /// game computes it: 2 up to 71 ms, 3 from 72, 4 from 96, 5 from 120 and so on.
    /// </summary>
    public static int Wanted(int ping)
    {
        if (ping <= 60)
        {
            return 2;
        }

        float x = ((float)ping - 60f) * 0.042105265f;
        x += x;
        x += 0.5f;
        return ((int)MathF.Round(x, MidpointRounding.ToEven) >> 1) + 2;
    }

    /// <summary>Forgets everything: a new session, a frame that went back, or the session leaving play.</summary>
    public void Reset()
    {
        _count = 0;
        _next = 0;
        _hasAccepted = false;
        _lastAccepted = 0;
        _outlierRun = 0;
        _lastDelay = -1;
        _held = 0;
        _need = Math.Max(1, _options.LowerAfterFrames);
        _pending = false;
        _hasFrame = false;
        _couldLower = false;
        _lastFrame = 0;
        _last = default;
        Smoothed = 0;
    }

    /// <summary>
    /// One call at game frame <paramref name="frame"/>: the raw ping the server reported and the delay the game runs on now. A
    /// call on the frame already observed takes no sample and moves no count: it returns the previous answer, except that a
    /// delay changed since (a lower that took, a raise) withdraws a pending lower. A call k frames on takes the raw ping as the
    /// sample of each of those k frames and moves every count by k. A frame before the last one starts over (<see cref="Reset"/>).
    /// </summary>
    public InputDelayDecision Observe(int frame, int rawPing, int delay)
    {
        if (_hasFrame && frame < _lastFrame)
        {
            Reset();
        }

        int frames = _hasFrame ? frame - _lastFrame : 1;
        if (frames == 0)
        {
            if (delay != _lastDelay)
            {
                DelayChanged(delay);
                _last = _last with { Lower = false };
            }

            return _last;
        }

        _hasFrame = true;
        _lastFrame = frame;
        if (_lastDelay >= 0 && delay != _lastDelay)
        {
            DelayChanged(delay);
        }

        _lastDelay = delay;

        // Frames past the window and the hold could change nothing more; the cap keeps a long stall cheap.
        int samples = Math.Min(frames, _window.Length + Math.Max(0, _options.OutlierHoldFrames) + 1);
        for (int i = 0; i < samples; i++)
        {
            Accept(rawPing);
        }

        int smoothed = Median();
        Smoothed = smoothed;

        int wantLow = Wanted(smoothed + _options.LowerMarginMs);
        bool canLower = wantLow < delay && delay > _options.Floor;
        if (!canLower)
        {
            _held = 0;
            _need = Math.Max(1, _options.LowerAfterFrames);
            _pending = false;
        }
        else if (!_pending)
        {
            // The frames since the last call count only when the condition held then too; otherwise only this one is known.
            _held = (int)Math.Min((long)_held + (_couldLower ? frames : 1), int.MaxValue);
            if (_held >= _need)
            {
                _pending = true;
            }
        }

        _couldLower = canLower;
        _last = new InputDelayDecision(smoothed, _pending);
        return _last;
    }

    // A delay that went up (the game raised it) or down (a lower took) restarts the count.
    private void DelayChanged(int delay)
    {
        _held = 0;
        _need = Math.Max(1, _lastDelay >= 0 && delay > _lastDelay ? _options.LowerAfterFrames : _options.LowerStepFrames);
        _pending = false;
        _lastDelay = delay;
    }

    // Puts one frame's sample in the window: the raw ping, or the last accepted one while a spike is held out.
    private void Accept(int raw)
    {
        int before = _count == 0 ? raw : Median();
        int sample = raw;
        if (Wanted(raw) >= Wanted(before) + _options.OutlierSteps)
        {
            _outlierRun++;
            if (_hasAccepted && _outlierRun <= _options.OutlierHoldFrames)
            {
                sample = _lastAccepted;
            }
        }
        else
        {
            _outlierRun = 0;
            _lastAccepted = raw;
            _hasAccepted = true;
        }

        _window[_next] = sample;
        _next = (_next + 1) % _window.Length;
        if (_count < _window.Length)
        {
            _count++;
        }
    }

    // The lower median of the window: index (n - 1) / 2 of the sorted samples.
    private int Median()
    {
        var sorted = _sorted.AsSpan(0, _count);
        _window.AsSpan(0, _count).CopyTo(sorted);
        sorted.Sort();
        return sorted[(_count - 1) / 2];
    }
}
