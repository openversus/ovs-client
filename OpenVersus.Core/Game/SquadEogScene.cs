using OpenVersus.Hooks;
using OpenVersus.Memory;
using Microsoft.Extensions.Logging;
using Vec = OpenVersus.Game.SceneVec;

namespace OpenVersus.Game;

/// <summary>
/// SQUAD FIGHT (Tuggernuts 2026-10-29): the post-match
/// (end-of-game) scene shows the local player's whole squad, not only the fighter the game put there, each with the damage it
/// dealt on its banner's nameplate ("DMG 123").
/// <para>The post-match screen (<see cref="PostMatchScreen"/>, read as SquadPicker reads the pregame's) is the PostMatchV2 level.
/// BP_PostMatchGameMode's BeginPlay has its AC_MenuSceneManager spawn the players as the pregame does (SpawnFaceOffPodiums,
/// MatchMode "1v1_EOG"): the local player is 1v1_Player1 on the left, attached to the point L_Mover_1V1 that SpawnFOEOG moves
/// back 800 units for the losing side. On every screen change the manager hides everything and shows the screen's list
/// (DT_MenuTargetSettings: the 1v1, 2v2 and ffa players, banners and lights), then moves the camera to Camera_Default.</para>
/// <para>So the extra fighters use the ffa slots (in that list, unused in a 1v1), placed relative to where the main fighter
/// actually stands (winner or loser) in the same arrangement as the pregame's (SquadScene: lit by the main fighter's rig on
/// channel 0, or on channel 1 with a rig of its own; banners centred on the camera's line of sight; banner stencils 4 and 5),
/// and the camera point Camera_Default itself is moved back (the camera is attached to it and every screen change goes back
/// to it). No object walks (<see cref="SceneEngine"/>).</para>
/// Game thread only, from SquadPicker's Update job, on every screen (1 s apart there). Logs "[SquadEog]" lines.
/// </summary>
public sealed class SquadEogScene(ObjectFinder finder, GameImage image, ILogger log)
{
    /// <summary>The post-match results screen (the 3D scene with the players and the match's results).</summary>
    public const string PostMatchScreen = "ScreenId.PostMatch.BaseScreen";
    private const string PostMatchPrefix = "ScreenId.PostMatch.";
    private const string LobbyScreen = "ScreenId.Frontend.CustomGame";

    /// <summary>One fighter of the local player's squad and what it did while it was in: the stats snapshot's shape.</summary>
    /// <param name="Slug">The character slug, as the game sends it (casing kept).</param>
    /// <param name="AssetPath">Its CharacterData's path; when null, taken from the picker's squad by slug.</param>
    /// <param name="DamageDealt">Damage dealt while this fighter was in; null when unknown (no label then).</param>
    /// <param name="Kos">Ring-outs while this fighter was in; null when unknown.</param>
    public sealed record EogFighter(string Slug, string? AssetPath, double? DamageDealt, int? Kos);

    /// <summary>
    /// The local player's fighters in squad order with their stats (SquadPicker wires it to SquadStats.Fighters: slug,
    /// damageDealt, kos). Wire it as <c>SquadEogScene.StatsSource = () =&gt; ...</c>. Without
    /// it (or empty), a Squad Fight match still shows its squad from the picks, without damage labels.
    /// </summary>
    public static Func<IReadOnlyList<EogFighter>>? StatsSource { get; set; }

    private const string MainSlot = "1v1_Player1";
    private const string MainBanner = "1v1_Banner1";

    // ---- Tuning knobs (Unreal units; X toward the camera, +Y is screen left / the local player's side, Z up). ----
    // Each extra fighter stands at the main fighter's place + Offset (the pregame's arrangement: Rick at (-700, 200), pick 2 at
    // +(250, 250), pick 3 at +(500, 500)), its banner BannerBack units behind it on the camera's line of sight, 12 lower.
    // Banner player indices 3 and 4: stencils 4 and 5 (1v1 uses 1 and 3). Lighting as the pregame: the first extra on channel 0
    // lit by the main fighter's rig, the second on channel 1 with its own rig (SpawnLighting).
    private static readonly EogSlot[] Slots =
    [
        new("ffa_Player1", "ffa_Banner1", new Vec(250.0, 250.0, 0.0), BannerBack: 550.0, BannerPlayerIndex: 3, PositionIndex: 0, OwnLights: false),
        new("ffa_Player2", "ffa_Banner2", new Vec(500.0, 500.0, 0.0), BannerBack: 450.0, BannerPlayerIndex: 4, PositionIndex: 1, OwnLights: true),
    ];

    // Round 4 (Tuggernuts: "will the enemies all 6 characters fit here?"): the opponent's squad mirrored on the red side, beside
    // where their main fighter (1v1_Player2) stands: the same offsets with Y negated, the other two ffa slots, banner player
    // indices 5 and 6 (stencils 6 and 7), lighting mirrored (their main is position 1: extra 1 shares its channel and rig,
    // extra 2 takes channel 0, position 2, with its own rig). Fit, from round 3's screenshot (the camera's 26.7 degree
    // horizontal view at X 3600, which the game keeps at any aspect ratio): the loser stands at X -1600 and the winner at
    // -800, so the winning side's extras come nearest: its third banner spans about 84% to 95% of the screen width (the
    // losing side's about 13% to 22% from its edge); all six fit at 16:9 and 16:10 with the camera where it is.
    private static readonly EogSlot[] RedSlots =
    [
        new("ffa_Player3", "ffa_Banner3", new Vec(250.0, -250.0, 0.0), BannerBack: 550.0, BannerPlayerIndex: 5, PositionIndex: 1, OwnLights: false),
        new("ffa_Player4", "ffa_Banner4", new Vec(500.0, -500.0, 0.0), BannerBack: 450.0, BannerPlayerIndex: 6, PositionIndex: 2, OwnLights: true),
    ];
    private const string OpponentSlot = "1v1_Player2";

    /// <summary>
    /// Round 4 (Tuggernuts: "give more space between the top of the banner"): each DMG label (the banner's name plate widget
    /// component) moved down this many units from where the banner puts it: about one label's height at this camera (a
    /// label is ~30 px tall in round 3's screenshot, ~29 units at the banners' depth).
    /// </summary>
    private const double DmgLabelDrop = 32.0;

    /// <summary>The post-match camera point (CameraTarget_Faceoff_11, at (2450, 0, 188), yaw -180), moved back to fit the squad.</summary>
    private const string CameraTag = "Camera_Default";
    private static readonly Vec CameraAt = new(3600.0, 0.0, 230.0);
    private static readonly Vec CameraRotation = new(0.0, -180.0, 0.0);   // pitch, yaw, roll
    // ------------------------------------------------------------------------------------------

    private sealed record EogSlot(string Player, string Banner, Vec Offset, double BannerBack, int BannerPlayerIndex, int PositionIndex, bool OwnLights);

    private static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(1);
    private readonly SceneEngine _e = new(finder, image, log, "SquadEog");
    private readonly HashSet<(nint Manager, string Tag)> _lit = [];
    private bool _active;
    private bool _cameraPlaced;
    private bool _done;
    private bool _labelsDone;
    private Vec _placedFor;
    private Vec _opponentPlacedFor;
    private DateTime _lastTry = DateTime.MinValue;
    private readonly HashSet<nint> _dropped = [];   // round 4: name plate components already moved down
    private string _totalDamageLogged = "";         // round 4: what hiding the game's Total Damage found (logged when it changes)
    // Round 6: the red side's player index, the CharacterData name of its main banner's fighter, and its extras in banner order.
    private int _redPlayer = -1;
    private string _redMain = "";
    private readonly List<(string Slug, string AssetPath)> _redExtras = [];
    private const string OpponentBanner = "1v1_Banner2";

    /// <summary>
    /// Every picker tick, on any screen: on the post-match screen, the squad is set up (retried each second until the game's
    /// own scene is there), and kept beside the main fighter if it moves; anywhere else the scene is forgotten. In the
    /// custom-game lobby, the static library functions are registered beforehand, one per tick (<see cref="SceneEngine.Prewarm"/>).
    /// </summary>
    public void Update(nint stateWidget, string screen)
    {
        if (!screen.StartsWith(PostMatchPrefix, StringComparison.Ordinal))
        {
            if (_active)
            {
                Log($"left the post-match ({screen}): forgetting manager 0x{_e.Manager:X}");
                _active = false;
                _e.Forget();
                _cameraPlaced = _done = _labelsDone = false;
                _dropped.Clear();
                _totalDamageLogged = "";
                _redPlayer = -1;
                _redMain = "";
                _redExtras.Clear();
            }

            if (screen == LobbyScreen)
            {
                SceneEngine.Prewarm(finder, image, log);
            }

            return;
        }

        if (!_active)
        {
            _active = true;
            Log($"post-match ({screen}), state widget 0x{stateWidget:X}");
        }

        // Only the results screen shows the scene; the progress modals in between hide it (and come back to it).
        if (!screen.StartsWith(PostMatchScreen, StringComparison.Ordinal) || DateTime.UtcNow - _lastTry < RetryEvery)
        {
            return;
        }

        _lastTry = DateTime.UtcNow;
        try
        {
            Apply(stateWidget);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _e.LogOnce("apply:" + e.GetType().Name, $"apply failed: {e.Message}");
        }
    }

    private void Apply(nint stateWidget)
    {
        var fighters = Fighters();
        if (fighters.Count < 2)
        {
            _e.LogOnce("nosquad", $"not a squad match here ({fighters.Count} fighters known; SquadSwap on {SquadSwap.On}, stats {(StatsSource != null ? "wired" : "not wired")})");
            return;
        }

        if (!_e.EnsureManager(stateWidget, out bool isNew))
        {
            return;
        }

        if (isNew)
        {
            _cameraPlaced = _done = _labelsDone = false;
        }

        string mode = _e.MatchMode();
        if (!mode.StartsWith("1v1", StringComparison.Ordinal))
        {
            _e.LogOnce("mode:" + mode, $"MatchMode '{mode}' is not a 1v1: the scene is left as the game made it");
            return;
        }

        nint main = _e.Preview(MainSlot);
        if (main == 0)
        {
            _e.LogOnce("notready", $"{MainSlot} has no fighter yet; retrying every second");
            return;
        }

        var (count, local, team) = _e.LocalPlayer(out nint playerData);
        if (playerData == 0)
        {
            Log($"no local player data (SortedPlayerData {count}, LocalPlayerIndex {local})");
            return;
        }

        Vec at = _e.Location(main);
        nint opponentMain = _e.Preview(OpponentSlot);
        Vec opponentAt = opponentMain != 0 ? _e.Location(opponentMain) : default;
        bool moved = Math.Abs(at.X - _placedFor.X) > 1.0 || Math.Abs(at.Y - _placedFor.Y) > 1.0
            || Math.Abs(opponentAt.X - _opponentPlacedFor.X) > 1.0 || Math.Abs(opponentAt.Y - _opponentPlacedFor.Y) > 1.0;
        // Round 6: both players' stats blocks hidden (the DMG labels replace them); checked each retry.
        HideTotalDamage(stateWidget);

        if (_done && !moved)
        {
            if (!_labelsDone)
            {
                Labels(fighters, playerData);
            }

            return;
        }

        // Which squad fighter the game shows as the main one: by its CharacterData.
        nint mainCharacter = SceneEngine.Read<nint>(playerData + SceneEngine.PlayerDataCharacter);
        var characters = fighters.Select(f => f.AssetPath is { } p ? _e.Character(p) : 0).ToArray();
        int mainIndex = Array.IndexOf(characters, mainCharacter);
        var extras = fighters.Where((f, i) => i != mainIndex && f.AssetPath != null).Take(Slots.Length).ToList();
        bool won = _e.LocalPlayerWin();
        Log($"{_e.MatchMode()}, local {(won ? "won" : "lost")}, main fighter at {at} is {(mainIndex >= 0 ? fighters[mainIndex].Slug : "not in the squad")}; "
            + $"extras [{string.Join(", ", extras.Select(f => f.Slug))}]");

        if (!_cameraPlaced)
        {
            _cameraPlaced = true;
            _e.MovePoint(CameraTag, CameraAt, CameraRotation);
        }

        _e.CallManager("MoveCameraToTag", ("Tag", _e.Name(CameraTag)));
        for (int i = 0; i < Slots.Length; i++)
        {
            var fighter = i < extras.Count ? extras[i] : null;
            byte[]? skin = fighter == null ? null : _e.SkinOf(fighter.Slug, fighter.AssetPath!);
            if (fighter == null || skin != null)
            {
                ShowSlot(Slots[i], at, $"extra {i + 1}", fighter?.Slug, skin, playerData, team, facingLeft: false, won);
            }
        }

        // Round 4: the opponent's squad on the red side (the match's frozen squad; round 7: a bot's too).
        if (opponentMain != 0)
        {
            ApplyOpponent(opponentAt, !won);
        }

        _opponentPlacedFor = opponentAt;
        _placedFor = at;
        _done = true;
        _labelsDone = false;
        Labels(fighters, playerData);
        foreach (string tag in Slots.Concat(RedSlots).Select(s => s.Player).Prepend(OpponentSlot).Prepend(MainSlot))
        {
            nint actor = _e.Preview(tag);
            Log($"  {tag}: preview 0x{actor:X}{(actor != 0 ? " at " + _e.Location(actor) : "")}");
        }

        Log($"  {_e.Counts()}");
    }

    // An extra slot beside a main fighter standing at mainAt: its point and banner moved into the arrangement, the banner spawned
    // from a copy of the player's data, the fighter, its own rig if it has one; with no skin, hidden if it was shown. Blue
    // slots face right, red ones left.
    private void ShowSlot(EogSlot slot, Vec mainAt, string label, string? who, byte[]? skin, nint playerData, int team, bool facingLeft, bool winning)
    {
        if (skin == null)
        {
            if (_e.Preview(slot.Player) != 0)
            {
                _e.CallManager("HideTarget", ("TargetPoint", _e.Name(slot.Player)), ("Hidden", true));
                _e.CallManager("HideTarget", ("TargetPoint", _e.Name(slot.Banner)), ("Hidden", true));
            }

            return;
        }

        Vec player = mainAt + slot.Offset;
        double bannerX = player.X - slot.BannerBack;
        var banner = new Vec(bannerX, player.Y * (CameraAt.X - bannerX) / (CameraAt.X - player.X), player.Z - 12.0);
        _e.MovePoint(slot.Player, player, default);
        _e.MovePoint(slot.Banner, banner, default);

        var data = new byte[SceneEngine.PlayerDataSize];
        CodeWriter.TryRead(playerData, data);
        BitConverter.TryWriteBytes(data.AsSpan(SceneEngine.PlayerDataPlayerIndex), slot.BannerPlayerIndex);
        Log($"{label} ({who}): SpawnBannerFromPlayerData({slot.Banner}, player index {slot.BannerPlayerIndex}, team {team}, "
            + $"{(winning ? "winning" : "losing")}, {(facingLeft ? "facing left" : "facing right")}), SpawnCharacterPreview({slot.Player}, position {slot.PositionIndex})");
        _e.CallManager("SpawnBannerFromPlayerData", ("TargetPoint", _e.Name(slot.Banner)), ("playerData", data), ("PlayerIndex", team),
            ("FacingLeft", facingLeft), ("WinningTeam", winning));

        if (_e.Preview(slot.Player) == 0)
        {
            _e.CallManager("SpawnCharacterPreview", ("TargetPoint", _e.Name(slot.Player)), ("SkinData", skin), ("FacingLeft", facingLeft),
                ("PrimaryScaling", false), ("InCharSelect", false), ("TeamIndex", team), ("PositionIndex", slot.PositionIndex),
                ("UsePodium", false), ("EOGLosing", false));
        }
        else
        {
            _e.CallManager("SetCharacterPreviewSkin", ("Tag", _e.Name(slot.Player)), ("SkinData", skin), ("PrimaryScaleing", false),
                ("InCharacterSelect", false), ("UseState", false), ("IgnoreCustomTransform", false), ("BlockSpawn", false), ("Force", false),
                ("BlockGlow", false), ("AnimOveride", false), ("UsePodiumMasking", true), ("PodiumMaskOffset", 0.0), ("DirectToLoop", false));
        }

        if (slot.OwnLights && _lit.Add((_e.Manager, slot.Player)))
        {
            _e.CallManager("SpawnLighting", ("TargetPoint", _e.Name(slot.Player)), ("FacingLeft", facingLeft), ("PositionIndex", slot.PositionIndex),
                ("Podium", false), ("Blue", false));
        }

        _e.CallManager("HideTarget", ("TargetPoint", _e.Name(slot.Player)), ("Hidden", false));
        _e.CallManager("HideTarget", ("TargetPoint", _e.Name(slot.Banner)), ("Hidden", false));
    }

    // Round 4: the opponent's extras beside their main fighter (at opponentAt): their shared picks other than the one the game
    // shows (round 7: a bot's frozen squad as a human's; the test fill is gone); else none (hidden).
    private void ApplyOpponent(Vec opponentAt, bool winning)
    {
        var (team, bot) = _e.Opponent(out nint data);
        if (data == 0)
        {
            return;
        }

        var extras = new List<(string Label, byte[] Skin)>();
        string account = GameStrings.TryReadFString(finder.Memory, data, out string id) ? id : "";
        string who;
        // 2026-10-30: the match's frozen squad of that player (by account id, then by player index) first: what was played;
        // their shared picks (which may have changed since) only when there is none.
        int playerIndex = SceneEngine.Read<int>(data + SceneEngine.PlayerDataPlayerIndex);
        // Round 6: who each red banner shows, for its DMG label (the main one: the fighter the game put there).
        _redPlayer = playerIndex;
        _redMain = SquadSwap.Name(SceneEngine.Read<nint>(data + SceneEngine.PlayerDataCharacter));
        _redExtras.Clear();
        var frozen = SquadSwap.FightersOfAccount(account) ?? SquadSwap.FightersOf(playerIndex);
        var shared = frozen != null ? null : SquadPicker.Others.FirstOrDefault(o => o.AccountId == account && o.Picks.Count > 0 && o.Bot == bot)
            ?? (bot ? SquadPicker.Others.FirstOrDefault(o => o.Bot && o.PlayerIndex == playerIndex && o.Picks.Count > 0) : null);
        if ((frozen ?? shared?.Picks) is { Count: > 0 } squad)
        {
            nint shown = SceneEngine.Read<nint>(data + SceneEngine.PlayerDataCharacter);
            foreach (var pick in squad.Where(p => _e.Character(p.AssetPath) != shown).Take(RedSlots.Length))
            {
                if (_e.SkinOf(pick.Slug, pick.AssetPath) is { } skin)
                {
                    extras.Add((pick.Slug, skin));
                    _redExtras.Add((pick.Slug, pick.AssetPath));
                }
            }

            who = $"{account}'s {(frozen != null ? $"frozen match squad (player {playerIndex})" : "shared picks")} [{string.Join(", ", squad.Select(p => p.Slug))}]";
        }
        else
        {
            who = bot ? "a bot: one banner" : $"{account}: no shared picks";
        }

        Log($"red side at {opponentAt}: {who}");
        for (int i = 0; i < RedSlots.Length; i++)
        {
            var extra = i < extras.Count ? extras[i] : default;
            ShowSlot(RedSlots[i], opponentAt, $"red extra {i + 1}", extra.Label, extra.Skin, data, team, facingLeft: true, winning);
        }
    }

    // The results screen's stats blocks (round 4 hid the local Total Damage only; round 6 both players' whole blocks, below).
    // Checked on each retry (cheap), logged when what it found changes.
    private void HideTotalDamage(nint stateWidget)
    {
        nint screen = _e.Property<nint>(stateWidget, "BaseWidget");
        nint results = screen != 0 ? _e.Property<nint>(screen, "ResultsScreen") : 0;
        if (results == 0 && screen != 0 && _e.Property<nint>(screen, "TwoPlayerPlayerOneStats") != 0)
        {
            results = screen;
        }

        if (results == 0)
        {
            Report($"no results screen (BaseWidget 0x{screen:X})");
            return;
        }

        // Round 6 (Tuggernuts: "can we just completely hide this and just do the damage on our own? but keep the names"): both
        // players' whole stats block (Total Damage and Ringouts, the TwoPlayer<Player>Stats widget) hidden, not collapsed, so
        // the name bars (TwoPlayer<Player>Nameplate, separate widgets) stay exactly where they are. The banners' DMG labels
        // replace it on both sides.
        var hid = new List<string>();
        foreach (string player in new[] { "PlayerOne", "PlayerTwo" })
        {
            nint block = _e.Property<nint>(results, $"TwoPlayer{player}Stats");
            if (block == 0)
            {
                hid.Add($"{player}: no stats widget");
                continue;
            }

            if (_e.FunctionOn(block, "GetVisibility") is { Signature.Reflected: { ReturnValueOffset: >= 0 } vsig } getVis
                && _e.Call(getVis, block).Bytes[vsig.ReturnValueOffset] != 2 && _e.FunctionOn(block, "SetVisibility") is { } setVis)
            {
                _e.Call(setVis, block, ("InVisibility", (byte)2));   // Hidden
            }

            hid.Add($"{player}: hid {_e.ObjectName(block)} (0x{block:X}), parents [{string.Join(" < ", Ancestors(block).Select(w => _e.ObjectName(w)))}]");
        }

        Report($"stats blocks: {string.Join("; ", hid)}");
    }

    private void Report(string what)
    {
        if (what != _totalDamageLogged)
        {
            _totalDamageLogged = what;
            Log($"Total Damage: {what}");
        }
    }

    // The widget and its parents (UWidget::GetParent) up to its own tree's root.
    private List<nint> Ancestors(nint widget)
    {
        var chain = new List<nint>();
        for (nint w = widget; w != 0 && chain.Count < 32;)
        {
            chain.Add(w);
            w = _e.FunctionOn(w, "GetParent") is { } parent ? _e.Call(parent, w).Return() : 0;
        }

        return chain;
    }

    private const int PlayerDataUsername = 0x10;   // FGameplayPlayerData::Username

    // "DMG 123" on each shown fighter's banner nameplate (its WBP_3dNameplate's name line), once the banners are there.
    private void Labels(IReadOnlyList<EogFighter> fighters, nint playerData)
    {
        nint mainCharacter = SceneEngine.Read<nint>(playerData + SceneEngine.PlayerDataCharacter);
        var characters = fighters.Select(f => f.AssetPath is { } p ? _e.Character(p) : 0).ToArray();
        int mainIndex = Array.IndexOf(characters, mainCharacter);
        var extras = fighters.Where((f, i) => i != mainIndex && f.AssetPath != null).Take(Slots.Length).ToList();
        var wanted = new List<(string Banner, EogFighter Fighter)>();
        if (mainIndex >= 0)
        {
            wanted.Add((MainBanner, fighters[mainIndex]));
        }

        wanted.AddRange(extras.Select((f, i) => (Slots[i].Banner, f)));
        bool all = true;
        foreach (var (tag, fighter) in wanted)
        {
            if (fighter.DamageDealt is not { } damage)
            {
                continue;
            }

            all &= Label(tag, DmgText(damage), fighter.Slug);
        }

        // Round 6 (Tuggernuts: the damage on every banner, both sides): the opponent's main banner and their two extras, from
        // the game's dealt counter of that player (SquadStats.DealtOf; every client reads the same). A bot's test-fill extras
        // (copies of its one fighter) get none.
        if (_redPlayer >= 0 && SquadStats.DealtOf(_redPlayer) is { } dealt)
        {
            all &= Label(OpponentBanner, DmgText(dealt.GetValueOrDefault(_redMain, 0.0)), _redMain);
            for (int i = 0; i < _redExtras.Count && i < RedSlots.Length; i++)
            {
                var (slug, path) = _redExtras[i];
                all &= Label(RedSlots[i].Banner, DmgText(dealt.GetValueOrDefault(SquadSwap.ObjectName(path), 0.0)), slug);
            }
        }
        else
        {
            _e.LogOnce($"nored:{_redPlayer}", $"no dealt counter for the red side (player {_redPlayer}): its banners get no DMG label");
        }

        _labelsDone = all;
    }

    // Round 6: whole points, cut down as the game's own Total Damage shows them (it showed 37 where the old count had 37.93).
    private static string DmgText(double damage) => $"DMG {Math.Floor(Math.Max(0.0, damage)):0}";

    private bool Label(string bannerTag, string text, string slug)
    {
        nint banner = _e.Banner(bannerTag);
        if (banner == 0)
        {
            _e.LogOnce("nobanner:" + bannerTag, $"no banner at {bannerTag} yet for {slug}'s label; retrying");
            return false;
        }

        nint nametag = _e.Property<nint>(banner, "NametagWidget");
        var getWidget = _e.FunctionOn(nametag, "GetUserWidgetObject");
        nint widget = getWidget == null ? 0 : _e.Call(getWidget, nametag).Return();
        nint textBlock = _e.Property<nint>(widget, "PlayerNameTextBlock");
        var setText = _e.FunctionOn(textBlock, "SetText");
        if (setText == null)
        {
            _e.LogOnce("nolabel:" + bannerTag, $"{bannerTag}: nameplate 0x{nametag:X}, widget 0x{widget:X}, text 0x{textBlock:X}: no label");
            return false;
        }

        // The plate under the name (the banner hides it outside the lobby), then the name line, then the widget component.
        if (_e.FunctionOn(banner, "Set Banner Visibility") is { } visibility)
        {
            _e.Call(visibility, banner, ("Show Banner", true), ("Show Nameplate", true));
        }

        _e.Call(setText, textBlock, ("InText", UE.MakeText(text)));
        if (_e.FunctionOn(nametag, "SetHiddenInGame") is { } hidden)
        {
            _e.Call(hidden, nametag, ("NewHidden", false), ("bPropagateToChildren", true));
        }

        if (_e.FunctionOn(nametag, "SetVisibility") is { } visible)
        {
            _e.Call(visible, nametag, ("bNewVisibility", true), ("bPropagateToChildren", true));
        }

        // Round 4: the label a label's height lower than the banner puts it (once per name plate component).
        string drop = "";
        if (_dropped.Add(nametag) && ObjectHeader.TryRead(finder.Memory, nametag, out var header)
            && _e.PropertyOffset(header.ClassPrivate, "RelativeLocation") is >= 0 and var locationAt && _e.FunctionOn(nametag, "K2_SetRelativeLocation") is { } place)
        {
            var before = SceneEngine.Read<Vec>(nametag + locationAt);
            _e.Call(place, nametag, ("NewLocation", before + new Vec(0.0, 0.0, -DmgLabelDrop)), ("bSweep", false), ("bTeleport", true));
            drop = $", moved down {DmgLabelDrop} from {before} to {SceneEngine.Read<Vec>(nametag + locationAt)}";
        }

        Log($"label {bannerTag} ({slug}): \"{text}\" (banner 0x{banner:X}, nameplate widget 0x{widget:X}{drop})");
        return true;
    }

    // The local player's fighters: the stats snapshot when it is wired and has them (its slugs and asset paths are the squad
    // the match used: the frozen one online), else (in a Squad Fight match) the squad the match used, else the picks.
    private static IReadOnlyList<EogFighter> Fighters()
    {
        var squad = SquadStats.LocalSquad is { Count: > 0 } used ? used : SquadPicker.Squad;
        if (StatsSource?.Invoke() is { Count: > 0 } stats)
        {
            return stats.Select(f => f.AssetPath != null ? f : f with { AssetPath = squad.FirstOrDefault(s => s.Slug == f.Slug)?.AssetPath }).ToList();
        }

        return SquadSwap.On ? squad.Select(f => new EogFighter(f.Slug, f.AssetPath, null, null)).ToList() : [];
    }

    private void Log(string line) => _e.Log(line);
}
