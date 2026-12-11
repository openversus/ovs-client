using OpenVersus.Hooks;
using OpenVersus.Memory;
using Microsoft.Extensions.Logging;

namespace OpenVersus.Game;

/// <summary>
/// SQUAD FIGHT HUD (Tuggernuts 2026-10-30): the Squad Fight match HUD. In a
/// Squad Fight match (<see cref="SquadStats.Mode"/> "squad_fight"), the Squad test pak's WBP_OVS_SquadHud goes on the viewport
/// over the game's own HUD: each player's squad at the top on their side (player index 0 left, 1 right), as the game's own
/// 2v2 top-HUD card portraits, nearest the centre first. Round 4 (Tuggernuts: "instead of graying them out, just make them
/// disappear and then MOVE the remaining over"): an icon that goes leaves the rest to slide one place toward the centre
/// (<see cref="SlideMs"/>). The widget's gray mark (OVS_SetDown) is no longer used. Round 5 (Tuggernuts: "when they die you
/// should not show them here anymore ... kinda like a 'on deck'"): the game's player card shows the fighter in play, so the row
/// shows only the fighters on deck (after the one in play, not KO'd): picks 2 and 3 at the start, pick 3 alone once pick 2 is
/// in, nothing after; a single fighter (a bot) shows nothing. The highlight (OVS_SetActive) is no longer used.
/// <para>Whose squad: the local player's picks (<see cref="SquadPicker.Squad"/>); another human's, as the server shares them
/// (<see cref="SquadPicker.Others"/>, by the account id in their pawn's player data); a bot (or a human whose picks are not
/// known), the one fighter it plays. Which fighter is in play: the pawn's CharacterData among the squad's; KO'd: every pick
/// before the one in play, and the one in play while its pawn is dead (marks only go on). Note: only the local player's
/// fighters are swapped at a KO (SquadSwap); a remote player stays on their pick 1 until their own swaps are run here too.</para>
/// Built as <see cref="ServerStatusPanel"/> is: the class, its functions and the local and shared picks' CharacterData at match start,
/// on the loading screen (<see cref="MatchStart"/>, from SquadStats.StartMatch); the updates, every 100 ms on the game
/// thread, read pawns' memory and SquadStats and call the widget only when something changed. No object walks after the
/// match start. Anything that fails leaves the HUD off and is logged once.
/// </summary>
public sealed class SquadHud(ObjectFinder finder, GameImage image, ILogger log)
{
    /// <summary>Round 4: how long the icons left after a KO take to slide over to their new places.</summary>
    private const double SlideMs = 250.0;
    /// <summary>The widget's distance between a side's icons (WBP_OVS_SquadHud's SquadHudStep, its own units).</summary>
    private const double Step = 120.0;
    private static readonly TimeSpan SlideEvery = TimeSpan.FromMilliseconds(16);

    /// <summary>The widget class in the Squad test pak.</summary>
    public const string WidgetClassPath = "/OVSExperimental/UI/WBP_OVS_SquadHud.WBP_OVS_SquadHud_C";
    private const string WidgetClassName = "WBP_OVS_SquadHud_C";
    private const int Sides = 2, Slots = 3;
    private const int CharacterSelectPortrait = 0x958;   // UCharacterData::CharacterSelectPortraitMaterial
    private const int PlayerDataCharacter = 0x30;        // FGameplayPlayerData::CharacterData
    private const int SoftPtrSize = 0x30, SoftPtrAssetPath = 0x10, SoftPtrAssetPathSize = 0x10;
    private const int ZOrder = 3;
    private const long StaleMs = 400;
    private const byte Collapsed = 1, HitTestInvisible = 3;
    private static readonly TimeSpan Every = TimeSpan.FromMilliseconds(100);

    private static SquadHud? s_current;

    private sealed class Side
    {
        public string Key = "";                 // whose squad is shown (to redo the icons when it changes)
        public List<nint> Characters = [];      // each shown fighter's CharacterData
        public bool[] Down = new bool[Slots];
        public int Active = -1;
        public int Reached = -1;                // round 5: the furthest squad index that has come into play (-1: none yet)
        public string Shown = "";
        public List<int> Order = [];            // round 4: the squad index each icon place shows (place 0 nearest the centre)
        public double[] SlideFrom = new double[Slots];   // round 4: each place's start offset of the running slide
        public long SlideStart;                 // round 4: when the running slide started (0: none)
    }

    private CancellationTokenSource? _stopping;
    private readonly HashSet<string> _logged = [];
    private readonly SceneEngine _e = new(finder, image, log, "SquadHud");
    // Game thread only.
    private nint _class, _widget, _widgetLibrary;
    private GameFunction? _setFighter, _create, _addToViewport, _isInViewport, _removeFromParent, _setVisibility;
    private readonly Dictionary<string, nint> _characters = [];   // CharacterData by asset path, loaded at match start
    private readonly Side[] _sides = [new(), new()];
    private bool _hidden;
    private bool _ready, _failed;
    private volatile bool _sliding;   // round 4: a slide is running (the loop posts every 16 ms meanwhile)
    private readonly int[,] _cardOffsets = new int[Sides, Slots];   // round 4: Side<s>Slot<k>'s variable offset in the widget
    private GameFunction? _setTranslation;
    // Round 4 (Tuggernuts: "rick looks small"): each fighter pawn's scale, logged when first seen and again ~2 s later.
    private readonly Dictionary<nint, (long Seen, bool Settled)> _scaleLogged = [];
    private nint _capsuleClass, _meshClass;
    private GameFunction? _getComponent;

    /// <summary>Starts the update thread (posts the game-thread updates while a Squad Fight match runs).</summary>
    public void Start()
    {
        if (_stopping != null)
        {
            return;
        }

        s_current = this;
        _stopping = new CancellationTokenSource();
        CancellationToken token = _stopping.Token;
        new Thread(() => Loop(token)) { IsBackground = true, Name = "OVS squad hud" }.Start();
        OpenVersus.Hooks.SquadStats.AttachLog(log);   // round 4: the per-fighter damage lines
        log.Info($"[SquadHud] Started (SQUAD HUD TEST build), a KO'd icon goes and the rest slide over ({SlideMs} ms)");
    }

    /// <summary>Tells the thread to stop.</summary>
    public void Stop() => _stopping?.Cancel();

    private static bool Active => SquadStats.Tracking && SquadStats.Mode == "squad_fight";

    private int _queued;   // 1 while an Update is queued on the game thread

    private void Loop(CancellationToken token)
    {
        bool wasActive = false;
        while (!token.IsCancellationRequested && !_failed)
        {
            bool active = Active;
            // One update queued at a time (2026-10-30: the 16 ms slide posts piled up 25,000 deep while the pump was stuck).
            if (Engine.IsUp && (active || wasActive) && Interlocked.Exchange(ref _queued, 1) == 0)
            {
                GameThread.Post("SquadHud", () =>
                {
                    Volatile.Write(ref _queued, 0);
                    Hooking.HookGuard.Run("SquadHud", this, static h => h.Update());
                });
            }

            wasActive = active;
            token.WaitHandle.WaitOne(_sliding ? SlideEvery : Every);
        }
    }

    /// <summary>From SquadStats.StartMatch (game thread, the loading screen) in a Squad Fight match.</summary>
    internal static void MatchStart(IReadOnlyList<SquadPicker.Fighter> squad) =>
        Hooking.HookGuard.Run("SquadHudMatchStart", squad, static s => s_current?.Prepare(s));

    private void Prepare(IReadOnlyList<SquadPicker.Fighter> squad)
    {
        _widget = 0;
        _hidden = false;
        for (int i = 0; i < Sides; i++)
        {
            _sides[i] = new Side();
        }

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
                Fail($"the widget class {WidgetClassPath} did not load (is the Squad test pak 60 installed?)");
                return;
            }

            SquadSwap.Root(_class);
            _setFighter = _e.ClassFunction(_class, "OVS_SetFighter");
            // Round 5: the active-fighter highlight (OVS_SetActive) is no longer used: the row shows only the fighters on deck.
            _create = Reflection.Find(finder, image, "WidgetBlueprintLibrary", "Create");
            _addToViewport = Reflection.Find(finder, image, "UserWidget", "AddToViewport");
            _isInViewport = Reflection.Find(finder, image, "Widget", "IsInViewport");
            _removeFromParent = Reflection.Find(finder, image, "Widget", "RemoveFromParent");
            _setVisibility = Reflection.Find(finder, image, "Widget", "SetVisibility");
            _widgetLibrary = finder.FindDefaultObject(finder.FindClass("WidgetBlueprintLibrary"));
            _setTranslation = Reflection.Find(finder, image, "Widget", "SetRenderTranslation");   // round 4: the slide
            for (int s = 0; s < Sides; s++)
            {
                for (int k = 0; k < Slots; k++)
                {
                    _cardOffsets[s, k] = _e.PropertyOffset(_class, $"Side{s}Slot{k}");
                }
            }

            if (_setFighter == null || _create?.Signature.Reflected == null || _addToViewport == null || _isInViewport == null
                || _removeFromParent == null || _setVisibility == null || _widgetLibrary == 0)
            {
                Fail($"missing: OVS_SetFighter {_setFighter != null}, engine functions "
                    + $"{_create != null}/{_addToViewport != null}/{_isInViewport != null}/{_removeFromParent != null}/{_setVisibility != null}, library 0x{_widgetLibrary:X}");
                return;
            }

            _ready = true;
        }

        // Round 4: the scale log's classes and lookup, found now (the loading screen), not mid-match.
        _capsuleClass = finder.FindClass("CapsuleComponent");
        _meshClass = finder.FindClass("SkeletalMeshComponent");
        _getComponent ??= Reflection.Find(finder, image, "Actor", "GetComponentByClass");
        _scaleLogged.Clear();

        // Every squad this match may show: the local one and the shared ones, their CharacterData loaded now (loading screen).
        _characters.Clear();
        var frozen = Enumerable.Range(0, Sides).SelectMany(i => SquadSwap.FightersOf(i) ?? []);   // ONLINE SQUAD TEST
        foreach (var fighter in squad.Concat(SquadPicker.Others.SelectMany(o => o.Picks)).Concat(frozen).DistinctBy(f => f.AssetPath))
        {
            var (character, _) = SquadSwap.LoadFighter(fighter.AssetPath);
            _characters[fighter.AssetPath] = character;
        }

        log.Info($"[SquadHud] match start: ready {_ready}; local [{string.Join(", ", squad.Select(f => f.Slug))}]; shared "
            + $"[{string.Join("; ", SquadPicker.Others.Select(o => $"{o.AccountId}: {string.Join(", ", o.Picks.Select(f => f.Slug))}"))}]");
    }

    // Game thread, every 100 ms while a Squad Fight match runs (and once after, to take the widget down).
    private void Update()
    {
        if (!Active)
        {
            Teardown("not a Squad Fight match");
            return;
        }

        nint human = SquadStats.HumanPawn;
        if (!_ready || human == 0 || !finder.IsLive(human) || !EnsureWidget(human))
        {
            // A slide under way still finishes while the HUD waits for a pawn (2026-10-30).
            if (_widget != 0 && finder.IsLive(_widget))
            {
                Slide();
            }

            return;
        }

        bool stale = SquadStats.HumanIdleMs > StaleMs;
        if (stale != _hidden)
        {
            _hidden = stale;
            _e.Call(_setVisibility!, _widget, ("InVisibility", stale ? Collapsed : HitTestInvisible));
        }

        for (int index = 0; index < Sides; index++)
        {
            nint pawn = index == SquadStats.HumanIndex ? human : SquadStats.PawnOf(index);
            if (pawn != 0 && finder.IsLive(pawn))
            {
                UpdateSide(index, pawn, index == SquadStats.HumanIndex);
                LogScale(index, pawn);
            }
        }

        Slide();
    }

    // One player's side: whose squad (redo the icons when it changes), which is in play, which are down.
    private void UpdateSide(int index, nint pawn, bool local)
    {
        var side = _sides[index];
        CodeWriter.TryRead(pawn + Mvs.FixedCharacterGameplayPlayerData + PlayerDataCharacter, out nint playing);
        IReadOnlyList<SquadPicker.Fighter>? squad = local ? SquadPicker.Squad : null;
        string who = local ? "local" : "";
        // ONLINE SQUAD TEST: the match's frozen squad of this player index (what every client swaps), when there is one.
        if (SquadSwap.FightersOf(index) is { Count: > 0 } frozen)
        {
            squad = frozen;
            who = local ? "local (frozen)" : $"player {index} (frozen)";
        }
        else if (!local && GameStrings.TryReadFString(finder.Memory, pawn + Mvs.FixedCharacterGameplayPlayerData + Mvs.GameplayPlayerDataAccountId, out string account)
            && SquadPicker.Others.FirstOrDefault(o => o.AccountId == account && o.Picks.Count > 0) is { } shared)
        {
            squad = shared.Picks;
            who = account;
        }

        string key;
        List<nint> characters;
        if (squad is { Count: > 0 })
        {
            characters = [.. squad.Take(Slots).Select(f => _characters.TryGetValue(f.AssetPath, out nint c) ? c : 0)];
            key = $"{who}|{string.Join(",", squad.Select(f => f.Slug))}";
        }
        else
        {
            // A bot, or a human whose picks are not known: the one fighter it plays.
            characters = [playing];
            key = $"one|{playing:X}";
        }

        int active = characters.IndexOf(playing);
        if (key != side.Key)
        {
            side.Key = key;
            side.Characters = characters;
            side.Down = new bool[Slots];
            side.Active = -1;
            side.Reached = Math.Max(-1, active);
            side.Shown = "";
            side.Order = OnDeck(side);
            side.SlideStart = 0;
            ShowIcons(index, side);
            log.Info($"[SquadHud] side {index}: {(squad is { Count: > 0 } ? $"{who}'s squad" : $"one fighter 0x{playing:X} ({SquadSwap.Name(playing)}): no one on deck")}");
        }

        if (active >= 0)
        {
            // Round 5: the furthest pick that has come into play (never goes back, so a pawn read mid-swap cannot bring a
            // fighter back to the row).
            side.Reached = Math.Max(side.Reached, active);
            for (int i = 0; i < active; i++)
            {
                side.Down[i] = true;
            }

            if (side.Characters.Count > 1 && CodeWriter.TryRead(pawn + Mvs.PawnIsDead, out byte dead) && dead != 0)
            {
                side.Down[active] = true;
            }
        }

        string shown = $"{active}|{side.Reached}|{string.Join(",", side.Down)}";
        if (shown == side.Shown)
        {
            return;
        }

        side.Shown = shown;
        // Round 5 (Tuggernuts: "when they die you should not show them here anymore ... main character, then the other two ..
        // kinda like a 'on deck'"): the row shows only the fighters still waiting: after the one in play, not KO'd. The one in
        // play leaves the row as it comes in; the rest close up toward the centre.
        var order = OnDeck(side);
        if (!order.SequenceEqual(side.Order))
        {
            // Each icon that moves starts where it was (place j) and slides to its new place k: (j - k) steps outward.
            double outward = index == 0 ? -1.0 : 1.0;
            for (int k = 0; k < Slots; k++)
            {
                int from = k < order.Count ? side.Order.IndexOf(order[k]) : k;
                side.SlideFrom[k] = (Math.Max(from, k) - k) * Step * outward;
            }

            log.Info($"[SquadHud] side {index}: on deck [{string.Join(", ", side.Order)}] -> [{string.Join(", ", order)}] (squad indices, centre first), sliding {SlideMs} ms");
            side.Order = order;
            ShowIcons(index, side);
            side.SlideStart = side.SlideFrom.Any(x => x != 0.0) ? Environment.TickCount64 : 0;
            _sliding |= side.SlideStart != 0;
            Slide();
        }

        side.Active = active;
        log.Info($"[SquadHud] side {index}: in play {active}, reached {side.Reached}, down [{string.Join(", ", side.Down)}], on deck [{string.Join(", ", side.Order)}]");
    }

    // Round 5: the fighters on deck, centre first: the squad's picks after the furthest one that has come into play, not KO'd.
    // With none in play yet, every one not KO'd. A single fighter (a bot, or a human whose picks are not known): none.
    private static List<int> OnDeck(Side side) =>
        side.Characters.Count <= 1 ? []
            : [.. Enumerable.Range(0, Math.Min(Slots, side.Characters.Count)).Where(i => side.Characters[i] != 0 && i > side.Reached && !side.Down[i])];

    // Round 4: each icon place shows the squad fighter Order puts there; places past the end are collapsed. SetFighter also
    // clears any old mark (tint white, no X).
    private void ShowIcons(int index, Side side)
    {
        for (int slot = 0; slot < Slots; slot++)
        {
            var portrait = new byte[SoftPtrSize];
            nint character = slot < side.Order.Count ? side.Characters[side.Order[slot]] : 0;
            if (character != 0)
            {
                finder.Memory.TryRead(character + CharacterSelectPortrait + SoftPtrAssetPath, portrait.AsSpan(SoftPtrAssetPath, SoftPtrAssetPathSize));
            }

            _e.Call(_setFighter!, _widget, ("Side", index), ("Slot", slot), ("Portrait", portrait), ("Visible", character != 0));
        }
    }

    // Round 4: the running slides one step on: each moving icon's render translation eased from its start offset to 0 over
    // SlideMs (ease-out), then left at 0.
    private void Slide()
    {
        bool any = false;
        for (int index = 0; index < Sides; index++)
        {
            var side = _sides[index];
            if (side.SlideStart == 0)
            {
                continue;
            }

            double t = Math.Clamp((Environment.TickCount64 - side.SlideStart) / SlideMs, 0.0, 1.0);
            double left = (1.0 - t) * (1.0 - t);   // ease-out
            for (int slot = 0; slot < Slots; slot++)
            {
                if (side.SlideFrom[slot] != 0.0)
                {
                    Translate(index, slot, side.SlideFrom[slot] * left);
                }
            }

            if (t >= 1.0)
            {
                side.SlideStart = 0;
                Array.Clear(side.SlideFrom);
            }
            else
            {
                any = true;
            }
        }

        _sliding = any;
    }

    private void Translate(int index, int slot, double x)
    {
        int offset = _cardOffsets[index, slot];
        nint card = offset >= 0 && _widget != 0 ? SceneEngine.Read<nint>(_widget + offset) : 0;
        if (card == 0 || _setTranslation == null)
        {
            return;
        }

        var translation = new byte[16];
        BitConverter.TryWriteBytes(translation.AsSpan(0, 8), x);
        _e.Call(_setTranslation, card, ("Translation", translation));
    }

    // Round 4 (Tuggernuts: "rick looks small"): a fighter's sizes as the game has them, when its pawn is first seen (just
    // after its register: the game's spawn, or a squad swap) and again 2 s later: the actor's scale, the root's and the
    // skeletal mesh's relative scale and the mesh's world scale, the capsule's half-height (if it has a capsule), the fixed
    // pawn's BaseScale and the skin's CharacterScale. Logs only; nothing is changed.
    private void LogScale(int index, nint pawn)
    {
        long now = Environment.TickCount64;
        bool first = !_scaleLogged.TryGetValue(pawn, out var seen);
        if (!first && (seen.Settled || now - seen.Seen < 2000))
        {
            return;
        }

        _scaleLogged[pawn] = first ? (now, false) : (seen.Seen, true);
        var parts = new List<string>();
        if (_e.FunctionOn(pawn, "GetActorScale3D") is { } actorScale)
        {
            parts.Add($"actor {_e.Call(actorScale, pawn).Read<SceneVec>("ReturnValue")}");
        }

        nint root = _e.Property<nint>(pawn, "RootComponent");
        if (root != 0)
        {
            parts.Add($"root {ScaleText(_e.Property<SceneVec>(root, "RelativeScale3D"))}");
        }

        nint mesh = _e.Property<nint>(pawn, "CachedSkelMesh");
        if (mesh == 0 && _getComponent != null && _meshClass != 0)
        {
            mesh = _e.Call(_getComponent, pawn, ("ComponentClass", _meshClass)).Return();
        }

        if (mesh != 0)
        {
            string world = _e.FunctionOn(mesh, "K2_GetComponentScale") is { } worldScale ? $", world {ScaleText(_e.Call(worldScale, mesh).Read<SceneVec>("ReturnValue"))}" : "";
            parts.Add($"mesh {SquadSwap.Name(mesh)} relative {ScaleText(_e.Property<SceneVec>(mesh, "RelativeScale3D"))}{world}");
        }

        nint capsule = _getComponent != null && _capsuleClass != 0 ? _e.Call(_getComponent, pawn, ("ComponentClass", _capsuleClass)).Return() : 0;
        if (capsule != 0 && _e.FunctionOn(capsule, "GetScaledCapsuleHalfHeight") is { } halfHeight && halfHeight.Signature.Reflected is { ReturnValueOffset: >= 0 } sig)
        {
            var call = _e.Call(halfHeight, capsule).Bytes;
            parts.Add($"capsule half-height {(sig.Parameters.FirstOrDefault(p => p.IsReturn)?.Size == 8 ? BitConverter.ToDouble(call, sig.ReturnValueOffset) : BitConverter.ToSingle(call, sig.ReturnValueOffset)):0.##}");
        }
        else
        {
            parts.Add("no capsule");
        }

        // AMvsFixedCharacter::BaseScale (FPfgFixedVector, three 32.32 fixed values) and the skin's USkinData::CharacterScale.
        if (CodeWriter.TryRead(pawn + BaseScale, out long bx) && CodeWriter.TryRead(pawn + BaseScale + 8, out long by) && CodeWriter.TryRead(pawn + BaseScale + 16, out long bz))
        {
            parts.Add($"BaseScale ({bx / 4294967296.0:0.###}, {by / 4294967296.0:0.###}, {bz / 4294967296.0:0.###})");
        }

        CodeWriter.TryRead(pawn + Mvs.FixedCharacterGameplayPlayerData + PlayerDataCharacter + 8, out nint skin);
        if (skin != 0)
        {
            parts.Add($"skin {SquadSwap.Name(skin)} CharacterScale {ScaleText(SceneEngine.Read<SceneVec>(skin + SkinCharacterScale))}");
        }

        log.Info($"[SquadHud] scale {(first ? "first seen" : "2 s later")}: player {index} pawn 0x{pawn:X} ({SquadSwap.Name(pawn)}): {string.Join("; ", parts)}");
    }

    private const int BaseScale = 0x640;            // AMvsFixedCharacter::BaseScale
    private const int SkinCharacterScale = 0x430;   // USkinData::CharacterScale (FVector)

    private static string ScaleText(SceneVec v) => $"({v.X:0.###}, {v.Y:0.###}, {v.Z:0.###})";

    // A widget on the viewport: created (WidgetBlueprintLibrary::Create, the human's pawn as world context) when there is none.
    private bool EnsureWidget(nint worldContext)
    {
        if (_widget != 0 && finder.IsLive(_widget) && _e.Call(_isInViewport!, _widget).Bytes[_isInViewport!.Signature.Reflected!.ReturnValueOffset] != 0)
        {
            return true;
        }

        _hidden = false;
        foreach (var side in _sides)
        {
            side.Key = "";
        }

        _widget = _e.Call(_create!, _widgetLibrary, ("WorldContextObject", worldContext), ("WidgetType", _class)).Return();
        if (_widget == 0)
        {
            LogOnce("create", "[SquadHud] WidgetBlueprintLibrary::Create returned no widget (logged once)");
            return false;
        }

        _e.Call(_addToViewport!, _widget, ("ZOrder", ZOrder));
        log.Info($"[SquadHud] HUD on screen: widget 0x{_widget:X}");
        return true;
    }

    private void Teardown(string why)
    {
        if (_widget != 0 && finder.IsLive(_widget))
        {
            _e.Call(_removeFromParent!, _widget);
            log.Info($"[SquadHud] HUD off: {why}");
        }

        _widget = 0;
        _hidden = false;
    }

    private void Fail(string why)
    {
        _failed = true;
        _ready = false;
        log.Warn($"[SquadHud] off for this session: {why}");
    }

    private void LogOnce(string key, string line)
    {
        if (_logged.Add(key))
        {
            log.Info(line);
        }
    }
}
