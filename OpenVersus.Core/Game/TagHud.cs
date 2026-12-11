using System.Runtime.InteropServices;
using OpenVersus.Hooks;
using OpenVersus.Memory;
using Microsoft.Extensions.Logging;

namespace OpenVersus.Game;

/// <summary>
/// TAG TEAM: Tag Team's HUD (Tuggernuts 2026-10-29, Street Fighter style; ported onto Squad Fight's client 2026-11-20). In a Tag
/// Team match (<see cref="TagSwap.Active"/>), the OVS Experimental pak's WBP_OVS_TagHud goes on the viewport over the game's own
/// HUD: for each human (a bot never tags and gets no strip), a strip with the benched
/// partner's portrait, name and damage and the tag cooldown bar, flashing READY when a tag is allowed. Built as
/// <see cref="SquadPicker"/> is (the class loaded from the pak, created, put on screen, fed through its functions by parameter
/// name). Everything that needs an object search (the class, its functions, the engine functions, the portraits and names)
/// is done once at match start, on the loading screen (<see cref="MatchStart"/>); the updates, a few times a second on the
/// game thread, read only TagSwap's state and call the widget. Anything that fails leaves the HUD off and is logged once.
/// Online (2026-11-30, Tuggernuts: "exactly like mine, but on the other person's side") every human gets their strip: the
/// widget's strip is the player index, so each player's sits on their own side.
/// </summary>
public sealed unsafe class TagHud(ObjectFinder finder, GameImage image, ILogger log)
{
    /// <summary>The widget class in the OVS Experimental pak.</summary>
    public const string WidgetClassPath = "/OVSExperimental/UI/WBP_OVS_TagHud.WBP_OVS_TagHud_C";
    private const string WidgetClassName = "WBP_OVS_TagHud_C";
    private const int Strips = 2;
    // UCharacterData::CharacterSelectPortraitMaterial, TSoftObjectPtr<UMaterialInstance> (as SquadPicker reads it).
    private const int CharacterSelectPortrait = 0x958;
    private const int SoftPtrSize = 0x30;
    private const int SoftPtrAssetPath = 0x10;
    private const int SoftPtrAssetPathSize = 0x10;
    private const int ZOrder = 3;            // over the game's HUD, under menus and the pause screen
    private const long StaleMs = 400;        // no simulated frame for this long (pause, match end): the strips hide
    private static readonly TimeSpan Every = TimeSpan.FromMilliseconds(100);

    private static TagHud? s_current;

    private CancellationTokenSource? _stopping;
    private readonly HashSet<string> _logged = [];
    // Game thread only.
    private nint _class;
    private nint _widget;
    private nint _widgetLibrary;
    private GameFunction? _setPartner, _setCooldown, _setVisible, _setBurst, _create, _addToViewport, _isInViewport, _removeFromParent;
    private readonly Dictionary<(int Player, int Slot), (byte[] Portrait, string Name)> _art = [];
    private readonly Dictionary<string, nint> _strings = [];
    private readonly bool[] _visible = new bool[Strips];
    private readonly string[] _partnerShown = new string[Strips];
    private readonly int[] _burstShown = [-1, -1];   // -1 not sent yet, 0 used, 1 available
    private bool _ready;
    private bool _failed;

    /// <summary>Starts the update thread (posts the game-thread updates while a Tag Team match runs).</summary>
    public void Start()
    {
        if (_stopping != null)
        {
            return;
        }

        s_current = this;
        _stopping = new CancellationTokenSource();
        CancellationToken token = _stopping.Token;
        new Thread(() => Loop(token)) { IsBackground = true, Name = "OVS tag hud" }.Start();
        log.Info("[TagHud] Started");
    }

    /// <summary>Tells the thread to stop.</summary>
    public void Stop() => _stopping?.Cancel();

    private int _queued;   // 1 while an Update is queued on the game thread

    private void Loop(CancellationToken token)
    {
        bool wasActive = false;
        while (!token.IsCancellationRequested && !_failed)
        {
            bool active = TagSwap.Active;
            // One update queued at a time, as SquadHud (2026-10-30: posts piled up while the pump was stuck).
            if (Engine.IsUp && (active || wasActive) && Interlocked.Exchange(ref _queued, 1) == 0)
            {
                GameThread.Post("TagHud", () =>
                {
                    Volatile.Write(ref _queued, 0);
                    Hooking.HookGuard.Run("TagHud", this, static h => h.Update());
                });
            }

            wasActive = active;
            token.WaitHandle.WaitOne(Every);
        }
    }

    /// <summary>
    /// From TagSwap.StartMatch (game thread, the loading screen) in a Tag Team match: the widget class (loaded and rooted, so
    /// later matches reuse it), its functions, the engine functions and each pick's portrait and name. The object searches
    /// these need happen here, never in an update. <paramref name="squads"/>: the squads of the players that get a strip, by
    /// player index (TagSwap.SquadOf's order, which TryHudSide's partner slot counts in).
    /// </summary>
    internal static void MatchStart(IReadOnlyDictionary<int, IReadOnlyList<SquadPicker.MatchPick>> squads) =>
        Hooking.HookGuard.Run("TagHudMatchStart", squads, static s => s_current?.Prepare(s));

    private void Prepare(IReadOnlyDictionary<int, IReadOnlyList<SquadPicker.MatchPick>> squads)
    {
        long started = Environment.TickCount64;
        _widget = 0;
        Array.Clear(_visible);
        Array.Clear(_partnerShown);
        _burstShown[0] = _burstShown[1] = -1;
        if (_failed)
        {
            return;
        }

        if (_class == 0 || !finder.IsLive(_class) || SquadSwap.Name(_class) != WidgetClassName)
        {
            _ready = false;
            _class = SquadSwap.LoadObject(finder, WidgetClassPath, asClass: true);
            if (_class == 0)
            {
                Fail($"the widget class {WidgetClassPath} did not load (is the OVS Experimental pak installed?)");
                return;
            }

            SquadSwap.Root(_class);
            _setPartner = Reflected("OVS_SetPartner");
            _setCooldown = Reflected("OVS_SetCooldown");
            _setVisible = Reflected("OVS_SetVisible");
            _setBurst = Reflected("OVS_SetBurst");   // round 3; an older pak without it just shows no pip
            _create = Reflection.Find(finder, image, "WidgetBlueprintLibrary", "Create");
            _addToViewport = Reflection.Find(finder, image, "UserWidget", "AddToViewport");
            _isInViewport = Reflection.Find(finder, image, "Widget", "IsInViewport");
            _removeFromParent = Reflection.Find(finder, image, "Widget", "RemoveFromParent");
            _widgetLibrary = finder.FindDefaultObject(finder.FindClass("WidgetBlueprintLibrary"));
            if (_setPartner?.Signature.Reflected == null || _setCooldown?.Signature.Reflected == null || _setVisible?.Signature.Reflected == null
                || _create?.Signature.Reflected == null || _addToViewport == null || _isInViewport == null || _removeFromParent == null || _widgetLibrary == 0)
            {
                Fail($"missing: OVS_SetPartner {_setPartner != null}, OVS_SetCooldown {_setCooldown != null}, OVS_SetVisible {_setVisible != null}, engine functions "
                    + $"{_create != null}/{_addToViewport != null}/{_isInViewport != null}/{_removeFromParent != null}, library 0x{_widgetLibrary:X}");
                return;
            }

            log.Info($"[TagHud] {_setPartner.Signature.Reflected}; {_setCooldown.Signature.Reflected}; {_setVisible.Signature.Reflected}; "
                + $"{_setBurst?.Signature.Reflected?.ToString() ?? "no OVS_SetBurst (older pak)"}");
            _ready = true;
        }

        // Each pick's character-select portrait (a soft pointer by path only, as SquadPicker builds it) and display name, by
        // player and squad slot.
        _art.Clear();
        var displayName = Reflection.Find(finder, image, "CharacterData", "GetRewardDisplayName");
        foreach (var (player, squad) in squads)
        {
            for (int slot = 0; slot < squad.Count; slot++)
            {
                var (character, _) = SquadSwap.LoadFighter(squad[slot].AssetPath);
                var portrait = new byte[SoftPtrSize];
                if (character != 0)
                {
                    finder.Memory.TryRead(character + CharacterSelectPortrait + SoftPtrAssetPath, portrait.AsSpan(SoftPtrAssetPath, SoftPtrAssetPathSize));
                }

                _art[(player, slot)] = (portrait, (character != 0 ? DisplayName(displayName, character) : null) ?? squad[slot].Slug);
            }
        }

        string picks = string.Join("; ", _art.GroupBy(a => a.Key.Player).OrderBy(g => g.Key)
            .Select(g => $"player {g.Key} [{string.Join(", ", g.OrderBy(a => a.Key.Slot).Select(a => a.Value.Name))}]"));
        log.Info($"[TagHud] match start: ready {_ready}, class 0x{_class:X}, {picks} in {Environment.TickCount64 - started} ms");
    }

    // Game thread, every 100 ms while a Tag Team match runs (and once after it, to take the widget down).
    private void Update()
    {
        if (!TagSwap.Active)
        {
            Teardown("not a Tag Team match");
            return;
        }

        nint gameState = TagSwap.HudGameState;
        if (!_ready || gameState == 0)
        {
            return;
        }

        if (!finder.IsLive(gameState))
        {
            Teardown("the match's game state is gone");
            return;
        }

        if (!EnsureWidget(gameState))
        {
            return;
        }

        bool stale = TagSwap.HudIdleMs > StaleMs;
        for (int strip = 0; strip < Strips; strip++)
        {
            if (stale || !TagSwap.TryHudSide(strip, out var side))
            {
                SetVisible(strip, false);
                continue;
            }

            int percent = (int)Math.Round(side.PartnerDamage / 4294967296.0);
            string shown = $"{side.PartnerSlot}|{percent}";
            if (_partnerShown[strip] != shown && _art.TryGetValue((strip, side.PartnerSlot), out var art))
            {
                _partnerShown[strip] = shown;
                SetPartner(strip, art.Portrait, art.Name, percent);
                log.Info($"[TagHud] strip {strip}: partner {art.Name} (slot {side.PartnerSlot}) at {percent}%");
            }

            if (_burstShown[strip] != (side.BurstAvailable ? 1 : 0))
            {
                _burstShown[strip] = side.BurstAvailable ? 1 : 0;
                SetBurst(strip, side.BurstAvailable);
            }

            double fraction = side.FramesIn == int.MaxValue ? 1.0 : Math.Clamp(side.FramesIn / (double)TagSwap.CooldownFrames, 0.0, 1.0);
            SetCooldown(strip, fraction, side.Ready);
            SetVisible(strip, true);
        }
    }

    // A widget on the viewport: created (WidgetBlueprintLibrary::Create, the game state as world context) when there is none.
    private bool EnsureWidget(nint worldContext)
    {
        if (_widget != 0 && finder.IsLive(_widget) && InViewport())
        {
            return true;
        }

        _widget = 0;
        Array.Clear(_visible);
        Array.Clear(_partnerShown);
        _burstShown[0] = _burstShown[1] = -1;
        var create = _create!.Signature.Reflected!;
        Span<byte> parameters = stackalloc byte[create.ParmsSize];
        parameters.Clear();
        foreach (var p in create.Parameters)
        {
            if (string.Equals(p.Name, "WorldContextObject", StringComparison.OrdinalIgnoreCase))
            {
                BitConverter.TryWriteBytes(parameters[p.Offset..], (long)worldContext);
            }
            else if (string.Equals(p.Name, "WidgetType", StringComparison.OrdinalIgnoreCase))
            {
                BitConverter.TryWriteBytes(parameters[p.Offset..], (long)_class);
            }
        }

        Reflection.Invoke(_create, _widgetLibrary, parameters);
        _widget = create.ReturnValueOffset >= 0 ? (nint)BitConverter.ToInt64(parameters[create.ReturnValueOffset..]) : 0;
        if (_widget == 0)
        {
            LogOnce("create", "[TagHud] WidgetBlueprintLibrary::Create returned no widget (logged once)");
            return false;
        }

        Span<byte> z = stackalloc byte[Math.Max(_addToViewport!.Signature.Reflected!.ParmsSize, 4)];
        z.Clear();
        BitConverter.TryWriteBytes(z, ZOrder);
        Reflection.Invoke(_addToViewport, _widget, z[.._addToViewport.Signature.Reflected.ParmsSize]);
        log.Info($"[TagHud] HUD on screen: widget 0x{_widget:X}");
        return true;
    }

    private void Teardown(string why)
    {
        if (_widget != 0 && finder.IsLive(_widget) && _removeFromParent?.Signature.Reflected is { } sig)
        {
            Span<byte> parameters = stackalloc byte[Math.Max(sig.ParmsSize, 1)];
            parameters.Clear();
            Reflection.Invoke(_removeFromParent, _widget, parameters[..sig.ParmsSize]);
            log.Info($"[TagHud] HUD off: {why}");
        }

        _widget = 0;
        Array.Clear(_visible);
        Array.Clear(_partnerShown);
        _burstShown[0] = _burstShown[1] = -1;
    }

    // OVS_SetPartner(Slot, Portrait, Name, DamagePercent).
    private void SetPartner(int slot, byte[] portrait, string name, int percent)
    {
        var sig = _setPartner!.Signature.Reflected!;
        Span<byte> parameters = stackalloc byte[sig.ParmsSize];
        parameters.Clear();
        foreach (var p in sig.Parameters)
        {
            switch (p.Name.ToLowerInvariant())
            {
                case "slot":
                    BitConverter.TryWriteBytes(parameters[p.Offset..], slot);
                    break;
                case "portrait":
                    portrait.AsSpan(0, Math.Min(portrait.Length, p.Size)).CopyTo(parameters[p.Offset..]);
                    break;
                case "name":
                    var text = FStringOf(name);
                    MemoryMarshal.Write(parameters[p.Offset..], in text);
                    break;
                case "damagepercent":
                    BitConverter.TryWriteBytes(parameters[p.Offset..], percent);
                    break;
            }
        }

        Reflection.Invoke(_setPartner, _widget, parameters);
    }

    // OVS_SetCooldown(Slot, Fraction, Ready): Fraction a double (8 bytes) or a float (4), as the class declares it.
    private void SetCooldown(int slot, double fraction, bool ready)
    {
        var sig = _setCooldown!.Signature.Reflected!;
        Span<byte> parameters = stackalloc byte[sig.ParmsSize];
        parameters.Clear();
        foreach (var p in sig.Parameters)
        {
            switch (p.Name.ToLowerInvariant())
            {
                case "slot":
                    BitConverter.TryWriteBytes(parameters[p.Offset..], slot);
                    break;
                case "fraction":
                    if (p.Size >= 8)
                    {
                        BitConverter.TryWriteBytes(parameters[p.Offset..], fraction);
                    }
                    else
                    {
                        BitConverter.TryWriteBytes(parameters[p.Offset..], (float)fraction);
                    }

                    break;
                case "ready":
                    parameters[p.Offset] = (byte)(ready ? 1 : 0);
                    break;
            }
        }

        Reflection.Invoke(_setCooldown, _widget, parameters);
    }

    // OVS_SetBurst(Slot, Available), when the class has it.
    private void SetBurst(int slot, bool available)
    {
        if (_setBurst?.Signature.Reflected is not { } sig)
        {
            return;
        }

        Span<byte> parameters = stackalloc byte[sig.ParmsSize];
        parameters.Clear();
        foreach (var p in sig.Parameters)
        {
            switch (p.Name.ToLowerInvariant())
            {
                case "slot":
                    BitConverter.TryWriteBytes(parameters[p.Offset..], slot);
                    break;
                case "available":
                    parameters[p.Offset] = (byte)(available ? 1 : 0);
                    break;
            }
        }

        Reflection.Invoke(_setBurst, _widget, parameters);
        log.Info($"[TagHud] strip {slot}: BURST {(available ? "available" : "used")}");
    }

    // OVS_SetVisible(Slot, Visible), only when it changes.
    private void SetVisible(int slot, bool visible)
    {
        if (_visible[slot] == visible)
        {
            return;
        }

        _visible[slot] = visible;
        var sig = _setVisible!.Signature.Reflected!;
        Span<byte> parameters = stackalloc byte[sig.ParmsSize];
        parameters.Clear();
        foreach (var p in sig.Parameters)
        {
            switch (p.Name.ToLowerInvariant())
            {
                case "slot":
                    BitConverter.TryWriteBytes(parameters[p.Offset..], slot);
                    break;
                case "visible":
                    parameters[p.Offset] = (byte)(visible ? 1 : 0);
                    break;
            }
        }

        Reflection.Invoke(_setVisible, _widget, parameters);
        log.Info($"[TagHud] strip {slot} {(visible ? "shown" : "hidden")}");
    }

    // UCharacterData::GetRewardDisplayName(): the fighter's name as the game shows it.
    private string? DisplayName(GameFunction? function, nint character)
    {
        if (function?.Signature.Reflected is not { ReturnValueOffset: >= 0 } sig)
        {
            return null;
        }

        Span<byte> parameters = stackalloc byte[Math.Max(sig.ParmsSize, 16)];
        parameters.Clear();
        Reflection.Invoke(function, character, parameters[..sig.ParmsSize]);
        fixed (byte* p = parameters)
        {
            return GameStrings.TryReadFString(finder.Memory, (nint)(p + sig.ReturnValueOffset), out string name) && name.Length > 0 ? name : null;
        }
    }

    // An FString argument: our own characters, kept for the session per text (the engine copies what it keeps).
    private FString FStringOf(string text)
    {
        if (!_strings.TryGetValue(text, out nint chars))
        {
            chars = Marshal.StringToHGlobalUni(text);
            _strings[text] = chars;
        }

        return new FString { Data = (char*)chars, Count = text.Length + 1, Max = text.Length + 1 };
    }

    // One of the widget class's own functions (a search of the object array: match start only, once per session).
    private GameFunction? Reflected(string functionName)
    {
        nint function = finder.FindFunction(_class, functionName);
        return function == 0 ? null : new GameFunction
        {
            Name = $"{WidgetClassName}::{functionName}",
            Address = function,
            Source = FunctionSource.Reflected,
            Image = image,
            Origin = "loaded class",
            Signature = new FunctionSignature { Reflected = Reflection.Describe(finder.Memory, finder.Names, function, WidgetClassName, functionName, _class) },
        };
    }

    private bool InViewport()
    {
        var sig = _isInViewport?.Signature.Reflected;
        if (sig is not { ReturnValueOffset: >= 0 })
        {
            return false;
        }

        Span<byte> parameters = stackalloc byte[sig.ParmsSize];
        parameters.Clear();
        Reflection.Invoke(_isInViewport!, _widget, parameters);
        return parameters[sig.ReturnValueOffset] != 0;
    }

    private void Fail(string why)
    {
        _failed = true;
        _ready = false;
        log.Warn($"[TagHud] off for this session: {why}");
    }

    private void LogOnce(string key, string line)
    {
        if (_logged.Add(key))
        {
            log.Info(line);
        }
    }
}
