using System.Runtime.InteropServices;
using OpenVersus.Memory;
using Microsoft.Extensions.Logging;
using Vec = OpenVersus.Game.SceneVec;

namespace OpenVersus.Game;

/// <summary>
/// SQUAD FIGHT (Tuggernuts 2026-10-29): the squad shown in the game's own
/// pregame (versus) scene instead of our overlay's banners. The pregame is the PreMatchV2 level; its game mode's
/// AC_MenuSceneManager component spawns each fighter (BP_CharacterPreview) and banner (BP_Banner_PreviewMask) at tagged
/// TargetPoints, and the game's own widgets swap a fighter with its SetCharacterPreviewSkin (scratchpad
/// pregame-rework-research.md). Here the same Blueprint functions are called through ProcessEvent:
/// <list type="bullet">
/// <item>pick 1 swaps the local player's own fighter (<see cref="MainSlot"/>) to that fighter's default skin;</item>
/// <item>picks 2 and 3 get a blue banner and a fighter each (<see cref="ExtraSlots"/>): pick 2 the 2v2 outer slot, unused in
/// a 1v1; pick 3 two tagged points the pregame never uses, moved into place (the client cannot give a point a new tag);</item>
/// <item>the camera goes to another unused tagged point, moved back so all three blue slots fit (<see cref="CameraTag"/>).</item>
/// </list>
/// Only in a 1v1 pregame (the manager's MatchMode "1v1"). Game thread only, from <see cref="SquadPicker"/>'s Update job.
/// Every call and result is logged as a "[SquadScene]" line. Nothing here runs once the picker has left the pregame.
/// </summary>
public sealed class SquadScene(ObjectFinder finder, GameImage image, ILogger log)
{

    /// <summary>The local player's own fighter in a 1v1 pregame (local player first, left, blue).</summary>
    public const string MainSlot = "1v1_Player1";
    // The two banners a 1v1 pregame spawns: the local player's (left, blue) and the opponent's.
    private const string MainBanner = "1v1_Banner1";
    private const string OpponentBanner = "1v1_Banner2";

    // ---- Tuning knobs (Unreal units; X toward the camera, +Y is screen left / blue, Z up). ----
    // Each extra slot: the fighter's point (PlayerAt), the banner's depth and height (BannerX, BannerZ), and the player index
    // its banner is spawned with. The banner's Y is not a knob: it is where the fighter's line of sight from the camera meets
    // the banner's depth (BannerY), so the fighter stands in the middle of its own banner, as in the game's 1v1 and 2v2
    // layouts. A fighter that reaches past its banner's edge is drawn half shaded, half washed out (2026-10-29: Gizmo, then
    // Beetlejuice, whose banner sat 97 units off his line of sight). Points are moved with rotation zeroed, as the game's own.
    // Pick 2: the 2v2 outer blue slot (PreMatchV2's own points; the fighter's is where the level has it, its banner is moved
    // onto the line of sight: Y 511 instead of the level's 550, which was for Camera_Default). Pick 3: re-purposed tagged points.
    // Banner player index: the banner's stencil is GetBannerIndex(PlayerIndex, TeamIndex, Mode) (native, Steam 0x027997B0):
    // Mode contains "1v1" and PlayerIndex 1 -> 3, else PlayerIndex + 1. A 1v1 uses 1 (local) and 3 (opponent), so the extras
    // take player indices 3 and 4 (stencils 4 and 5); index 2 would give 3, the red banner's.
    // Lighting (PositionIndex, OwnLights): every fighter has a light rig, BP_CharacterLighting, spawned at its point by
    // SpawnLighting (in a 2v2, SpawnFOEOG makes one per player). A rig's Key and Fill are rect lights with barn doors, on the
    // lighting channel of its PositionIndex (0 and 2: channel 0; 1 and 3: channel 1), and a fighter takes only the lights of
    // its own channel (BP_CharacterPreview, the same mapping). The 2v2 alternates channels between neighbours (0, 1 | 2, 3)
    // so no fighter takes a neighbour's rig. The main fighter here is position 0 (channel 0) and its rig's Fill stands at
    // about (-100, 653): exactly where pick 3 stands, so a fighter there on channel 0 was cut in two along the Fill's barn-door
    // edge, washed out on the side facing the light (2026-10-29: Gizmo, Beetlejuice). Pick 3 is therefore position 1
    // (channel 1, the opponent's) with its own rig; that rig lights nothing of the opponent's (it is behind the Key and past
    // the Fill's reach) and the main fighter's rig no longer lights pick 3. Pick 2 stays on channel 0 without a rig of its
    // own: the main fighter's rig lights it evenly, and a rig of its own would put its Key's edge across the main fighter.
    private static readonly ExtraSlot[] ExtraSlots =
    [
        new("2v2_Player1", "2v2_Banner1", new Vec(-450.0, 450.0, -108.0), BannerX: -1000.0, BannerZ: -120.0, BannerPlayerIndex: 3,
            PositionIndex: 0, OwnLights: false),
        new("MainMenuCameraTarget", "PreviewScreenCameraTarget", new Vec(-200.0, 700.0, -108.0), BannerX: -650.0, BannerZ: -120.0,
            BannerPlayerIndex: 4, PositionIndex: 1, OwnLights: true),
    ];

    // Round 4 (Tuggernuts: the other person's picks only "ON our screen like how ours show up"): the opponent's picks on the
    // red side, mirrored (Y negated, so the VS stays centred with three a side): their pick 1 in their own slot (1v1_Player2),
    // picks 2 and 3 here. Pick 2: the 2v2 outer red slot (PreMatchV2's own, at (-450, -450)), its banner moved onto the line
    // of sight. Pick 3: two more re-purposed tagged points the 1v1 pregame never shows (the fanfare's character and banner).
    // Banner player indices 5 and 6 (stencils 6 and 7: no other banner's). Lighting mirrored too: the opponent is position 1
    // (channel 1), so their pick 2 shares its channel and rig, and their pick 3 takes channel 0 (position 2) with its own rig.
    // Round 5 (Tuggernuts: their third banner was blue): FF_Banner already holds a banner when the pregame starts (the
    // fanfare's, spawned with the fighter at FF_Character as the local player's, so blue; a pregame with no extras reports
    // TagToPreviewer 3, TagToBanner 3, LightingMap 3: the 1v1's two and the fanfare's), and SpawnBannerFromPlayerData does
    // nothing at a tag that has one. So red pick 3's banner goes, as red pick 2's, to a tag with no banner yet, spawned with
    // the opponent's team: the first of BannerTags that the level has (FindTagPoint) and that holds no banner; FF_Banner
    // last (the old blue banner) when none does. The camera points tried are never used by a 1v1 pregame.
    private static readonly ExtraSlot[] RedSlots =
    [
        new("2v2_Player4", "2v2_Banner4", new Vec(-450.0, -450.0, -108.0), BannerX: -1000.0, BannerZ: -120.0, BannerPlayerIndex: 5,
            PositionIndex: 1, OwnLights: false),
        new("FF_Character", "Camera_Fanfare", new Vec(-200.0, -700.0, -108.0), BannerX: -650.0, BannerZ: -120.0,
            BannerPlayerIndex: 6, PositionIndex: 2, OwnLights: true, BannerTags: ["Camera_Fanfare", "Camera_ArenaCharacterSelect", "FF_Banner"]),
    ];
    private const string OpponentSlot = "1v1_Player2";

    // Round 7 (Tuggernuts: "can you not just assign the bot 2 extra random fighters?"): the round-4 test fill (a bot shown as
    // three copies of its one fighter) is gone; a bot of the match has a real squad from the server (its own fighter, then
    // two random ones), shown like a human's.

    /// <summary>The camera point (CameraTarget_Faceoff_9, used only by the postmatch's fighter mastery), moved behind the default one.</summary>
    public const string CameraTag = "Camera_FighterMastery";
    // Camera_Default is at (2362, 0, 214), yaw -180 (looking down -X), horizontal FOV 26.7.
    // Height (2026-10-30, round 2, Tuggernuts: "push everything up"): the camera lower, so the scene sits higher on screen and
    // the fighters' feet clear the picker's bar (300 of 1080 at the bottom, top at 72%). At Z 260 the main fighter's feet were
    // at about 78% down; at 140 about 69% (pick 3's, nearest the camera, about 71%) and the banners' tops about 23%. Estimates
    // from the 2026-10-30 screenshot: tune from the next one.
    // Round 3: the bar is 340 of 1080 (top at 68.5%): Z 90 puts the main fighter's feet about 65% down (pick 3's about 67%),
    // the banners' tops about 19%.
    private static readonly Vec CameraAt = new(3600.0, 0.0, 90.0);
    private static readonly Vec CameraRotation = new(0.0, -180.0, 0.0);   // pitch, yaw, roll
    // ------------------------------------------------------------------------------------------

    // FGameplayPlayerData: Username (FString) and HydraUser (UHydraUser*), as the banner keeps them in its PlayerData.
    private const int PlayerDataUsername = 0x10;
    private const int PlayerDataHydraUser = 0x28;
    private const int FStringSize = 0x10;
    private static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(1);

    private sealed record ExtraSlot(string Player, string Banner, Vec PlayerAt, double BannerX, double BannerZ, int BannerPlayerIndex,
        int PositionIndex, bool OwnLights, string[]? BannerTags = null)
    {
        /// <summary>The lighting channel the fighter (and its rig) are on: PositionIndex 0 and 2 channel 0, 1 and 3 channel 1.</summary>
        public int Channel => PositionIndex % 2;

        /// <summary>The banner's point: at BannerX, on the camera's line of sight through the fighter (ground plane), at BannerZ.</summary>
        public Vec BannerAt => new(BannerX, PlayerAt.Y * (CameraAt.X - BannerX) / (CameraAt.X - PlayerAt.X), BannerZ);

        /// <summary>The stencil the banner gets: native GetBannerIndex for a "1v1" mode string.</summary>
        public int Stencil => BannerPlayerIndex == 1 ? 3 : BannerPlayerIndex + 1;
    }


    private readonly SceneEngine _e = new(finder, image, log, "SquadScene");
    // The (manager, tag) pairs given a light rig: kept across hide/show, so one pregame never gets a second SpawnLighting.
    private readonly HashSet<(nint Manager, string Tag)> _lit = [];
    // The banners whose own name plate is on (once each; a banner lives as long as its pregame).
    private readonly HashSet<nint> _named = [];
    private nint _context;
    private bool _placed;
    private IReadOnlyList<SquadPicker.Fighter>? _pending;
    private bool _applied;
    private DateTime _lastTry = DateTime.MinValue;
    private string _opponentShown = "";   // round 4: what the red side shows (redone when the opponent's shared picks change)

    /// <summary>The picker came on screen in the pregame: find the scene, move the extra points and the camera, apply picks.</summary>
    public void OnShow(nint worldContext)
    {
        Log($"show (state widget 0x{worldContext:X})");
        if (EnsureManager(worldContext) && _pending is { } picks)
        {
            Apply(picks);
        }
    }

    /// <summary>The picks changed (the picker's Refresh): the scene follows them.</summary>
    public void OnPicks(IReadOnlyList<SquadPicker.Fighter> picks)
    {
        _pending = picks;
        _applied = false;
        Log($"picks [{string.Join(", ", picks.Select(p => p.Slug))}]");
        if (EnsureManager(_context))
        {
            Apply(picks);
        }
    }

    /// <summary>Each picker tick on screen: picks that could not be applied yet (the scene not spawned) are retried, every second.</summary>
    public void Tick(nint worldContext)
    {
        _context = worldContext;
        // Round 4: the opponent's shared picks come with each /ovs/squad fetch; the red side follows when they change.
        if (_applied && _e.Manager != 0 && OpponentFighters(out _, out _, out _).Key != _opponentShown)
        {
            ApplyOpponent();
        }

        if (_applied || _pending is not { } picks || DateTime.UtcNow - _lastTry < RetryEvery)
        {
            return;
        }

        if (EnsureManager(worldContext))
        {
            Apply(picks);
        }
    }

    /// <summary>The picker left the pregame: the scene is forgotten (its world is going away; nothing in it is touched).</summary>
    public void OnHide()
    {
        if (_e.Manager != 0)
        {
            Log($"hide: forgetting manager 0x{_e.Manager:X}");
        }

        _e.Forget();
        _named.Clear();
        _context = 0;
        _placed = false;
        _applied = false;
        _opponentShown = "";
    }

    /// <summary>
    /// Round 5 (Tuggernuts: the banners cut off after EDIT PERKS): our squad camera again, when the game has put its own back
    /// (the perks screen closed: the face-off screen's activation moves the camera to Camera_Default). Only once the scene is
    /// applied in this pregame (the camera point is moved then); <paramref name="why"/> is logged.
    /// </summary>
    public void ReapplyCamera(string why)
    {
        if (!_applied || !_placed || _e.Manager == 0 || _e.MatchMode() != "1v1")
        {
            Log($"camera: not re-applied ({why}): scene applied {_applied}, points placed {_placed}, manager 0x{_e.Manager:X}");
            return;
        }

        Log($"camera: MoveCameraToTag({CameraTag}) again ({why})");
        _e.CallManager("MoveCameraToTag", ("Tag", _e.Name(CameraTag)));
    }

    // Round 5: the tag a slot's banner spawns at in this pregame (see RedSlots): the slot's own Banner, or, with BannerTags,
    // the first the level has that holds no banner yet, chosen once per manager (once ours is there, it holds one).
    private readonly Dictionary<(nint Manager, ExtraSlot Slot), string> _bannerTags = [];

    private string BannerTag(ExtraSlot slot)
    {
        if (slot.BannerTags is not { Length: > 0 } tags)
        {
            return slot.Banner;
        }

        if (_bannerTags.TryGetValue((_e.Manager, slot), out string? known))
        {
            return known;
        }

        string chosen = tags[^1];
        var tried = new List<string>();
        foreach (string tag in tags)
        {
            nint point = _e.Point(tag);
            nint banner = point != 0 ? _e.Banner(tag) : 0;
            tried.Add($"{tag}: point 0x{point:X}, banner 0x{banner:X}");
            if (point != 0 && banner == 0)
            {
                chosen = tag;
                break;
            }
        }

        _bannerTags[(_e.Manager, slot)] = chosen;
        Log($"{slot.Player}'s banner at tag {chosen} ({string.Join("; ", tried)})");
        return chosen;
    }

    private bool EnsureManager(nint context)
    {
        _context = context;
        if (!_e.EnsureManager(context, out bool isNew))
        {
            return false;
        }

        if (isNew)
        {
            _placed = false;
            _opponentShown = "";
        }

        return true;
    }

    private void Apply(IReadOnlyList<SquadPicker.Fighter> picks)
    {
        _lastTry = DateTime.UtcNow;
        string mode = _e.MatchMode();
        if (mode != "1v1")
        {
            _e.LogOnce("mode:" + mode, $"MatchMode '{mode}' is not 1v1: the scene is left as the game made it");
            _applied = true;
            return;
        }

        if (_e.Preview(MainSlot) == 0)
        {
            _e.LogOnce("notready", $"{MainSlot} has no fighter yet (the face-off scene is not spawned); retrying every second");
            return;
        }

        var (count, local, team) = _e.LocalPlayer(out nint playerData);
        if (playerData == 0)
        {
            Log($"no local player data (SortedPlayerData {count}, LocalPlayerIndex {local})");
            return;
        }

        PlaceMarkers();
        Log($"MoveCameraToTag({CameraTag})");
        _e.CallManager("MoveCameraToTag", ("Tag", _e.Name(CameraTag)));

        // Pick 1 stands in the player's own slot; until there is one the slot is empty (Tuggernuts, 2026-10-29: the fighter
        // picked in character select is not part of the squad, so it does not show).
        // SQUAD VARIANTS TEST (round 3): a pick's chosen skin (the picker's variants panel), else its fighter's default skin.
        byte[]? main = picks.Count > 0 ? SquadVariants.ChosenSoftSkin(picks[0].Slug) ?? _e.SkinOf(picks[0].Slug, picks[0].AssetPath) : null;
        if (main != null)
        {
            SetSkin(MainSlot, main, primary: true);
            _e.CallManager("HideTarget", ("TargetPoint", _e.Name(MainSlot)), ("Hidden", false));
        }
        else
        {
            Log($"no pick 1: HideTarget({MainSlot})");
            _e.CallManager("HideTarget", ("TargetPoint", _e.Name(MainSlot)), ("Hidden", true));
        }

        for (int i = 0; i < ExtraSlots.Length; i++)
        {
            var pick = i + 1 < picks.Count ? picks[i + 1] : null;
            byte[]? skin = pick == null ? null : SquadVariants.ChosenSoftSkin(pick.Slug) ?? _e.SkinOf(pick.Slug, pick.AssetPath);
            if (pick == null || skin != null)
            {
                ShowSlot(ExtraSlots[i], $"slot {i + 2}", pick?.Slug, skin, playerData, team, facingLeft: false);
            }
        }

        ApplyOpponent();

        // Off (2026-10-30 crashes): a shown plate's NametagWidget calls UMvsPartyStatusNameplate::SetNameplateDataFromHydraUser
        // with the pregame banner's null HydraUser (null read at +0x2512356). Needs a name source that is not a HydraUser.
        // Round 3: the plates come back with the name set safely (SetPlateName), without "Set User Data" and without
        // "Nameplate Visibility" (which makes the banner's Apply All Appearances call Set User Data again).
        if (s_setUserData || s_plateNames)
        {
            ShowNameplates(picks);
        }
        Report();
        _applied = true;
    }

    // An extra slot shown with a fighter (its banner from a copy of the player's data, then the fighter, its own light rig if
    // it has one) or, with no skin, hidden if it was shown. Blue slots face right, red ones left (as the 1v1's own sides).
    private void ShowSlot(ExtraSlot slot, string label, string? who, byte[]? skin, nint playerData, int team, bool facingLeft)
    {
        string facing = facingLeft ? "facing left" : "facing right";
        if (skin == null)
        {
            if (_e.Preview(slot.Player) != 0)
            {
                Log($"{label} empty: HideTarget({slot.Player}) and ({BannerTag(slot)})");
                _e.CallManager("HideTarget", ("TargetPoint", _e.Name(slot.Player)), ("Hidden", true));
                _e.CallManager("HideTarget", ("TargetPoint", _e.Name(BannerTag(slot))), ("Hidden", true));
            }

            return;
        }

        // The banner first (it only spawns at a tag already in the manager's map; FindTagPoint adds it), then the fighter.
        Log($"{label} ({who}): FindTagPoint({BannerTag(slot)}) = 0x{_e.Point(BannerTag(slot)):X}");
        var banner = new byte[SceneEngine.PlayerDataSize];
        CodeWriter.TryRead(playerData, banner);
        // The banner's stencil is GetBannerIndex(playerData.PlayerIndex, ...): each extra banner gets its own, never the main
        // banner's (1) or the opponent's (3); see ExtraSlots and RedSlots. SpawnBannerFromPlayerData does nothing for a tag that
        // already has a banner (TagToBanner is checked first), so a pick change never stacks a second one.
        BitConverter.TryWriteBytes(banner.AsSpan(SceneEngine.PlayerDataPlayerIndex), slot.BannerPlayerIndex);
        Log($"{label}: SpawnBannerFromPlayerData({BannerTag(slot)}, player data with player index {slot.BannerPlayerIndex} "
            + $"(stencil {slot.Stencil}), {team}, {facing}, not winning)");
        _e.CallManager("SpawnBannerFromPlayerData", ("TargetPoint", _e.Name(BannerTag(slot))), ("playerData", banner), ("PlayerIndex", team),
            ("FacingLeft", facingLeft), ("WinningTeam", false));

        if (_e.Preview(slot.Player) == 0)
        {
            Log($"{label}: SpawnCharacterPreview({slot.Player}, {who}, {facing}, secondary scale, team {team}, "
                + $"position {slot.PositionIndex} (lighting channel {slot.Channel}))");
            _e.CallManager("SpawnCharacterPreview", ("TargetPoint", _e.Name(slot.Player)), ("SkinData", skin), ("FacingLeft", facingLeft),
                ("PrimaryScaling", false), ("InCharSelect", false), ("TeamIndex", team), ("PositionIndex", slot.PositionIndex),
                ("UsePodium", false), ("EOGLosing", false));
        }
        else
        {
            SetSkin(slot.Player, skin, primary: false);
        }

        // The slot's own light rig, as SpawnFOEOG gives each player (same arguments: facing, position, no podium, not blue).
        // Once per pregame: SpawnLighting on a tag that already has a rig hides that tag's point and everything attached.
        if (slot.OwnLights && _lit.Add((_e.Manager, slot.Player)))
        {
            Log($"{label}: SpawnLighting({slot.Player}, {facing}, position {slot.PositionIndex}, no podium, not blue); "
                + $"LightingMap {_e.LightingCount()} before");
            _e.CallManager("SpawnLighting", ("TargetPoint", _e.Name(slot.Player)), ("FacingLeft", facingLeft), ("PositionIndex", slot.PositionIndex),
                ("Podium", false), ("Blue", false));
            Log($"{label}: LightingMap {_e.LightingCount()} after");
        }

        _e.CallManager("HideTarget", ("TargetPoint", _e.Name(slot.Player)), ("Hidden", false));
        _e.CallManager("HideTarget", ("TargetPoint", _e.Name(BannerTag(slot))), ("Hidden", false));
        HidePodiumsAt(slot.Player, label);
    }

    /// <summary>How near a podium's centre stands to a slot's point to be that slot's (the scene's other spots are 450+ apart).</summary>
    private const double PodiumReach = 250.0;

    /// <summary>
    /// 2026-11-20 (Tuggernuts: "player 3 still has the thing under them"): the far-right fighter stood on a podium. Our extra
    /// slots never ask for one (no podium in SpawnCharacterPreview or SpawnLighting), so it is the scene's own, spawned at the
    /// spot the game uses for that point (FF_Character): every podium actor (BP_Podium_Base_C or a subclass) whose centre is
    /// within <see cref="PodiumReach"/> of the slot's fighter in the floor plane is hidden (SetActorHiddenInGame). Every podium
    /// is logged with its distance, so a miss shows which one it was.
    /// </summary>
    private void HidePodiumsAt(string tag, string label)
    {
        nint fighter = _e.Preview(tag);
        nint point = _e.Point(tag);
        SceneVec at = _e.Location(fighter != 0 ? fighter : point);
        if (fighter == 0 && point == 0)
        {
            return;
        }

        foreach (nint podium in finder.FindInstancesOfClass(finder.FindClass("BP_Podium_Base_C")))
        {
            SceneVec where = _e.Location(podium);
            double distance = Math.Sqrt((where.X - at.X) * (where.X - at.X) + (where.Y - at.Y) * (where.Y - at.Y));
            bool hide = distance <= PodiumReach;
            Log($"{label}: podium 0x{podium:X} ({_e.ObjectName(podium)}) at {where}, {distance:0} from {tag} {at}{(hide ? ": hidden" : "")}");
            if (hide && _e.FunctionOn(podium, "SetActorHiddenInGame") is { } hideFn)
            {
                _e.Call(hideFn, podium, ("bNewHidden", true));
            }
        }
    }

    // Round 4: the red side. The opponent's pick 1 in their own slot (when the server shares their picks), picks 2 and 3 in
    // RedSlots; nothing else of theirs is shown anywhere. Round 7: a bot of the match the same, from its server squad (its
    // pick 1 is its own fighter, left as the game shows it). Redone only when what it shows changes.
    private void ApplyOpponent()
    {
        var (key, main, extras) = OpponentFighters(out nint data, out int team, out string who);
        if (key == _opponentShown)
        {
            return;
        }

        _opponentShown = key;
        Log($"red side: {who}");
        if (data == 0)
        {
            return;
        }

        if (main != null)
        {
            SetSkin(OpponentSlot, main, primary: true);
        }

        for (int i = 0; i < RedSlots.Length; i++)
        {
            var extra = i < extras.Count ? extras[i] : default;
            ShowSlot(RedSlots[i], $"red slot {i + 2}", extra.Label, extra.Skin, data, team, facingLeft: true);
        }

        Report();
    }

    // What the red side shows: the opponent's pick 1 (null: their slot stays as the game made it) and picks 2 and 3 (skins
    // as soft pointers), with a key that changes when any of it does. Only for a 1v1 (one opponent).
    private (string Key, byte[]? Main, List<(string Label, byte[] Skin)> Extras) OpponentFighters(out nint data, out int team, out string who)
    {
        var extras = new List<(string Label, byte[] Skin)>();
        (team, bool bot) = _e.Opponent(out data);
        who = "no opponent";
        if (data == 0)
        {
            return ("none", null, extras);
        }

        string account = GameStrings.TryReadFString(finder.Memory, data, out string id) ? id : "";
        // Round 7: a bot's squad by its account id, else by its player index (the server lists the match's bots with theirs).
        int playerIndex = SceneEngine.Read<int>(data + SceneEngine.PlayerDataPlayerIndex);
        var shared = SquadPicker.Others.FirstOrDefault(o => o.AccountId == account && o.Picks.Count > 0 && o.Bot == bot)
            ?? (bot ? SquadPicker.Others.FirstOrDefault(o => o.Bot && o.PlayerIndex == playerIndex && o.Picks.Count > 0) : null);
        if (shared != null)
        {
            var picks = shared.Picks.Take(1 + RedSlots.Length).ToList();
            // A bot's pick 1 is the fighter the game already shows (with its own skin): left as it is.
            byte[]? main = bot ? null : _e.SkinOf(picks[0].Slug, picks[0].AssetPath);
            foreach (var pick in picks.Skip(1))
            {
                if (_e.SkinOf(pick.Slug, pick.AssetPath) is { } skin)
                {
                    extras.Add((pick.Slug, skin));
                }
            }

            who = $"{(bot ? $"bot {account} (player {playerIndex})'s squad" : $"{account}'s shared picks")} [{string.Join(", ", picks.Select(p => p.Slug))}]";
            return ($"{(bot ? "bot" : "human")}|{account}|{string.Join(",", picks.Select(p => p.Slug))}", main, extras);
        }

        who = bot ? $"a bot (player {playerIndex}): no squad from the server yet, one banner" : $"{account}: no shared picks, as the game made it";
        return ($"one|{account}", null, extras);
    }

    // The players' names at the TOP of their banners (Tuggernuts, 2026-10-30), on the banners' own name plates: a
    // BP_Banner_PreviewMask has one (the "Banner Nameplate" mesh with the player's icon, and the NametagWidget with the name,
    // under its "Nametag Root" at the banner's top), which the pregame spawns hidden ("Nameplate Visibility" false; the 2D
    // nameplates at the banners' feet are used instead, and SquadFaceOff collapses those). Each banner: the plate mesh shown
    // (SetHiddenInGame(false); HideTarget still hides the whole banner, it uses its own visibility flags), "Nameplate
    // Visibility" set, and the banner's own "Set User Data"(Username, HydraUser, its ProfileIconPath), exactly what its
    // "Apply All Appearances" does when spawned with the plate on. The main banner, the opponent's, and each filled extra slot.
    private static readonly bool s_setUserData = false;

    /// <summary>The names on the plates through <see cref="SetPlateName"/> (no HydraUser anywhere); false = plates off entirely.</summary>
    private static readonly bool s_plateNames = false;   // off until the pregame is stable again (two crashes 2026-10-30)

    private void ShowNameplates(IReadOnlyList<SquadPicker.Fighter> picks)
    {
        var tags = new List<string> { MainBanner, OpponentBanner };
        tags.AddRange(ExtraSlots.Where((_, i) => i + 1 < picks.Count).Select(BannerTag));
        foreach (string tag in tags)
        {
            nint banner = _e.Banner(tag);
            if (banner == 0 || !_named.Add(banner))
            {
                continue;
            }

            nint plate = _e.Property<nint>(banner, "Banner Nameplate");
            if (plate != 0 && _e.FunctionOn(plate, "SetHiddenInGame") is { } setHidden)
            {
                _e.Call(setHidden, plate, ("NewHidden", false), ("bPropagateToChildren", false));
            }

            if (s_setUserData && ObjectHeader.TryRead(finder.Memory, banner, out var header) && _e.PropertyOffset(header.ClassPrivate, "Nameplate Visibility") is >= 0 and var flag)
            {
                CodeWriter.TryWrite(banner + flag, (byte)1);
            }

            int dataOffset = ObjectHeader.TryRead(finder.Memory, banner, out var h2) ? _e.PropertyOffset(h2.ClassPrivate, "PlayerData") : -1;
            var username = new byte[FStringSize];
            var icon = new byte[FStringSize];
            nint user = 0;
            if (dataOffset >= 0)
            {
                CodeWriter.TryRead(banner + dataOffset + PlayerDataUsername, username);
                user = SceneEngine.Read<nint>(banner + dataOffset + PlayerDataHydraUser);
                if (user != 0 && ObjectHeader.TryRead(finder.Memory, user, out var userHeader) && _e.PropertyOffset(userHeader.ClassPrivate, "ProfileIconPath") is >= 0 and var iconOffset)
                {
                    CodeWriter.TryRead(user + iconOffset, icon);
                }
            }

            string name = dataOffset >= 0 && GameStrings.TryReadFString(finder.Memory, banner + dataOffset + PlayerDataUsername, out string n) ? n : "?";
            // Off: this crashed the pregame (2026-10-30 11:29, null read in the call); the copied FStrings alias the banner's own
            // buffers and HydraUser may be null. The plate is shown without it until the name is set safely.
            if (s_setUserData && _e.FunctionOn(banner, "Set User Data") is { } setUser)
            {
                _e.Call(setUser, banner, ("Username", username), ("User", user), ("ProfileTexture", icon));
            }

            Log($"name plate on: {tag} (banner 0x{banner:X}): plate 0x{plate:X}, '{name}', HydraUser 0x{user:X}");
            if (s_plateNames)
            {
                SetPlateName(banner, tag == OpponentBanner ? "PlayerTwoNameplate" : "PlayerOneNameplate", name);
            }
        }
    }

    // FMvsNameplateData: PlayerName (FString), ProfileIconData (TSoftObjectPtr: weak part, then the path, then the sub-path
    // FString), the rest plain values (asset id names, platform, ranks, a class).
    private const int NameplateDataSize = 0x68, NameplateIcon = 0x10, NameplateIconPath = 0x20, NameplateIconSubPath = 0x30;
    private readonly Dictionary<string, nint> _plateNames = [];

    // The name on a banner's 3D plate, safely (round 3, after "Set User Data" crashed the pregame): the plate's widget (the
    // NametagWidget component's user widget, a UMvsNameplate) gets UMvsNameplate::SetData with a struct this builds and owns:
    // the plain values and the profile icon's path copied from the game's own 2D nameplate of that player (its Data, set by
    // the face-off screen; nothing of the game's heap is passed: the name is a fresh FString of ours, kept for the session,
    // the icon's weak part and sub-path zero), so SetData copies only memory it may. No HydraUser, no lobby. Nothing found
    // (no widget, no 2D nameplate yet, no SetData): skipped and logged; the plate then shows without a name.
    private void SetPlateName(nint banner, string source, string fallbackName)
    {
        nint component = _e.Property<nint>(banner, "NametagWidget");
        nint widget = component != 0 && _e.FunctionOn(component, "GetUserWidgetObject") is { } getWidget ? _e.Call(getWidget, component).Return() : 0;
        var setData = widget != 0 ? _e.FunctionOn(widget, "SetData") : null;
        var inData = setData?.Signature.Reflected?.Parameters.FirstOrDefault(p => p.Name == "InData");
        if (setData == null || inData == null || inData.Size != NameplateDataSize)
        {
            Log($"plate name: skipped on banner 0x{banner:X} (widget 0x{widget:X}, SetData {setData != null}, InData {inData?.Size})");
            return;
        }

        // The game's 2D nameplate of that player: state widget -> BaseWidget (face-off screen) -> TwoPlayerModeWidget -> it.
        nint screen = _context != 0 ? _e.Property<nint>(_context, "BaseWidget") : 0;
        nint two = screen != 0 ? _e.Property<nint>(screen, "TwoPlayerModeWidget") : 0;
        nint plate2d = two != 0 ? _e.Property<nint>(two, source) : 0;
        int dataOffset = plate2d != 0 && ObjectHeader.TryRead(finder.Memory, plate2d, out var h) ? _e.PropertyOffset(h.ClassPrivate, "Data") : -1;
        var data = new byte[NameplateDataSize];
        string name = fallbackName;
        if (dataOffset >= 0)
        {
            CodeWriter.TryRead(plate2d + dataOffset, data);
            if (GameStrings.TryReadFString(finder.Memory, plate2d + dataOffset, out string shown) && shown.Length > 0)
            {
                name = shown;
            }
        }

        if (name.Length == 0 || name == "?")
        {
            Log($"plate name: no name for banner 0x{banner:X} ({source} 0x{plate2d:X}); skipped");
            return;
        }

        if (!_plateNames.TryGetValue(name, out nint chars))
        {
            chars = Marshal.StringToHGlobalUni(name);
            _plateNames[name] = chars;
        }

        // Ours: the name; the icon's path only.
        BitConverter.TryWriteBytes(data.AsSpan(0, 8), (long)chars);
        BitConverter.TryWriteBytes(data.AsSpan(8, 4), name.Length + 1);
        BitConverter.TryWriteBytes(data.AsSpan(12, 4), name.Length + 1);
        data.AsSpan(NameplateIcon, NameplateIconPath - NameplateIcon).Clear();
        data.AsSpan(NameplateIconSubPath, 0x10).Clear();
        _e.Call(setData, widget, ("InData", data));
        Log($"plate name: '{name}' on banner 0x{banner:X} (widget 0x{widget:X}, from {source} 0x{plate2d:X}{(dataOffset < 0 ? ", no data: name only" : "")})");
    }

    // SetCharacterPreviewSkin with the arguments WBP_FaceOffScreen's own pregame swap uses (ApplyToCharacters).
    private void SetSkin(string tag, byte[] skin, bool primary)
    {
        Log($"SetCharacterPreviewSkin({tag}, {_e.SkinPath(skin)}, primary {primary})");
        _e.CallManager("SetCharacterPreviewSkin", ("Tag", _e.Name(tag)), ("SkinData", skin), ("PrimaryScaleing", primary), ("InCharacterSelect", false),
            ("UseState", false), ("IgnoreCustomTransform", false), ("BlockSpawn", false), ("Force", false), ("BlockGlow", false),
            ("AnimOveride", false), ("UsePodiumMasking", true), ("PodiumMaskOffset", 0.0), ("DirectToLoop", false));
    }

    // Pick 3's two points and the camera point, moved once per pregame (absolute places, so doing it again does no harm).
    private void PlaceMarkers()
    {
        if (_placed)
        {
            return;
        }

        _placed = true;
        foreach (var slot in ExtraSlots.Concat(RedSlots))
        {
            _e.MovePoint(slot.Player, slot.PlayerAt, default);
            _e.MovePoint(BannerTag(slot), slot.BannerAt, default);
        }

        _e.MovePoint(CameraTag, CameraAt, CameraRotation);
    }

    // Every slot's fighter and where it stands, and how many fighters and banners the manager holds.
    private void Report()
    {
        foreach (string tag in ExtraSlots.Concat(RedSlots).Select(s => s.Player).Prepend(OpponentSlot).Prepend(MainSlot))
        {
            nint actor = _e.Preview(tag);
            Log($"  {tag}: preview 0x{actor:X}{(actor != 0 ? " at " + _e.Location(actor) : "")}");
        }

        foreach (var slot in ExtraSlots.Concat(RedSlots))
        {
            nint point = _e.Point(BannerTag(slot));
            Log($"  {BannerTag(slot)}: point 0x{point:X}{(point != 0 ? " at " + _e.Location(point) : "")} (wanted {slot.BannerAt}), stencil {slot.Stencil}");
        }

        // 2026-10-31 (Tuggernuts, PC: the red side's extra banners showed blue): each banner's colour inputs. The manager sets
        // "Team Index" (1v1: 0 when the copied player data's TeamIndex is the local player's, else 1) and "Banner Index" (the
        // stencil) before spawning it; the banner's Apply All Appearances (0.75 s after BeginPlay) adds 1 to Team Index and uses
        // it as the materials' ColorType.
        foreach (string tag in ExtraSlots.Concat(RedSlots).Select(BannerTag).Prepend(OpponentBanner).Prepend(MainBanner))
        {
            nint banner = _e.Banner(tag);
            if (banner != 0)
            {
                Log($"  banner {tag}: 0x{banner:X} Team Index {_e.Property<int>(banner, "Team Index")}, Banner Index {_e.Property<int>(banner, "Banner Index")}, "
                    + $"FacingLeft {_e.Property<byte>(banner, "FacingLeft")}");
            }
        }

        Log($"  {_e.Counts()}");
    }

    private void Log(string line) => _e.Log(line);
}
