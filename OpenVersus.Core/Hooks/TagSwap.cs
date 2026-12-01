using OpenVersus.Game;
using OpenVersus.Hooking;
using OpenVersus.Memory;
using Microsoft.Extensions.Logging;

namespace OpenVersus.Hooks;

/// <summary>
/// TAG TEAM (Tuggernuts' design, first offline test 2026-10-29; ported onto Squad Fight's client 2026-11-20 for the Dec 1
/// drop): a 1v1 where each player picks 2 fighters in Squad Fight's pregame picker (the server's squad size 2). In a match
/// with the Tag Team world buff (<see cref="WorldBuff"/>; Squad Fight's KO swap runs with Tag Team's rules, below), a press of the up taunt tags:
/// the player's active fighter leaves and their other pick comes in at the same position, velocity and facing, with the
/// damage it had when it was last tagged out (Street Fighter style). Every human tags, on every client, from the match's
/// frozen squads (<see cref="SquadSwap.SquadOf"/>; SquadSwap's first-pick hook puts pick 1 in at spawn). Bots never tag. Steam's
/// build only (the RVAs are Steam's, each checked at <see cref="Apply"/>). Research: scratchpad tag-mode-research.md
/// (sections 2.3, 3.2, 4, 5 and 8.2).
/// <list type="bullet">
/// <item>Trigger: <see cref="AfterFixedTick"/>, from SquadStats' post-hook on UMvsInputComponent::FixedTick (0x02633A70, one
/// entry hook for both), which runs once per input component per simulated frame (resimulations too). It reads the synced
/// input ring (comp+0x120, frame % 600): an UpTaunt (bit 16) press edge, set at frame f and clear at f-1. Never a local
/// key.</item>
/// <item>Safe point: after the original FixedTick has returned, still inside the tick-group runner (0x01223DA0). The
/// runner walks a snapshot of its group (objects added meanwhile go to the group's pending list and get a second pass),
/// the game state's deferred flag (+0x575) is set, so DestroySpawnedActor only flags and queues the old pawn and its
/// disable runs at the end of the frame. The same state SquadSwap's KO swap runs in (inside Respawn).</item>
/// <item>Swap: DestroySpawnedActor(old) first (as the KO swap retires the victim before the new pawn registers), then the
/// KO swap's own steps 3 to 8c (<see cref="SquadSwap.SpawnFighter"/>: SpawnPlayerPawn, the player data with the pick's
/// character, skin and perks and the carried damage, IsLocalPlayer, SetupPlayerInput and the old input ring, RegisterNewPawn,
/// ApplyVariant, SpawnPawns' setup, our mutators' buffs), then lives, SetFightPlaneLocation, velocity, facing and the dodge
/// meter. The fighter tagged out goes off the camera (<see cref="StockRulesHooks.KeepOffCamera"/>) and the one tagged in on
/// it.</item>
/// <item>Benched damage: per squad slot, kept in an immutable record of each pawn a tag spawns (its slot, its spawn frame,
/// the benched damage of every other slot), so it follows whichever pawn the simulation has active.</item>
/// <item>Hook B for tags: <see cref="AfterDisable"/>, from SquadSwap's DisableTrackedObject hook (its own Hook B is off in a
/// Tag Team match): the registered partner's input is bound again if the disable left it unbound, and the disabled pawn's
/// ring is copied in.</item>
/// <item>One life a piece (Tuggernuts' design, 2026-11-20: "when your person dies, they are out and youre stuck with the other
/// person"): a KO of the active fighter goes through SquadSwap's KO swap (<see cref="KoPartner"/> picks the partner: the slot
/// not KO'd yet, whichever is benched), which brings the partner in for good with the damage it had when benched
/// (<see cref="AfterKoSwap"/> records it). The KO'd slot is kept in the new pawn's record (<see cref="TagPawn.Out"/>), so from
/// then on a tag finds no one to tag to. Humans and bots alike; the second KO ends the player as lives do (the server locks
/// Tag Team to 2 lives a player).</item>
/// <item>Break (PERK_Burst, 2026-11-20): a used burst comes back once that player lands <see cref="BreakRechargeHits"/> hits
/// (<see cref="Break"/>): every player's fighter, from the game's own dealt-damage counter, in a per-frame record so a
/// resimulated frame recomputes rather than counts twice.</item>
/// </list>
/// Every step logs a "[Tag]" line, and every tag a "[SquadSwap] SYNC tag" line to diff between two clients.
/// </summary>
public static unsafe class TagSwap
{
    /// <summary>The world buff (custom-lobby mutator tile "Tag Team") that turns tagging on for a match.</summary>
    public const string WorldBuff = "ovs_tag_team";

    /// <summary>
    /// EMvsRawInputButton.UpTaunt: the raw input bit that tags (2026-11-20, Tuggernuts: "up on the dpad for now instead of
    /// down"; it was DownTaunt, bit 18).
    /// </summary>
    public const int TagTauntBit = 16;
    /// <summary>Frames a fighter must have been in before it can tag out again.</summary>
    public const int CooldownFrames = 300; // 5 seconds at 60 sim frames a second
    /// <summary>
    /// Frames from an allowed tag press to the swap (2026-11-21, Tuggernuts: "it takes 3 frames to change, which could make things
    /// more fair, or 4 frames. And then that 4th frame ... scaled big enough for the new character"): the smoke starts on the
    /// press and is at its full puff by the swap, so neither fighter shows at the change. PS_OVS_TagSmoke's TagSmokeSwapFrames.
    /// </summary>
    public const int TagDelayFrames = 4;
    /// <summary>
    /// Frames after a burst that the rescue tag is pressed: the swap still lands 10 frames after the burst, as the enemy launches
    /// (21:03 log: hit at +4, launched at +10), with <see cref="TagDelayFrames"/> of smoke before it.
    /// </summary>
    public const int RescueDelayFrames = 10 - TagDelayFrames;
    /// <summary>Frames after a burst that the burster's and the opponents' states are logged each frame, to tune the delay.</summary>
    private const int BurstLogFrames = 14;
    /// <summary>The game's burst perk buff (PERK_Burst), which Tag Team's world buff gives every fighter.</summary>
    public const string BurstBuffClassPath = "/Game/FixedGameplay/Perks/Buffs/Mvs_Buff_Perk_Burst.Mvs_Buff_Perk_Burst_C";
    /// <summary>
    /// Break (2026-11-20, Tuggernuts): hits a player's fighters must land after a burst before that player's burst comes back.
    /// A hit is a simulated frame on which the fighter's own TotalDamageDealt counter went up.
    /// </summary>
    public const int BreakRechargeHits = 30;
    private const int MaxPlayers = 4;
    private const uint TauntBits = 0xFu << 16; // UpTaunt 16, RightTaunt 17, DownTaunt 18, LeftTaunt 19

    // Steam RVAs (tag-mode-research.md section 1), each with the bytes it starts with there (checked at Apply), and Epic's
    // (2026-11-24, found as SquadSwap's; the three start the same in both builds). The FixedTick hook (Steam 0x02633A70, Epic
    // 0x028E5940, its prologue checked) is SquadStats'.
    private static uint DestroySpawnedActorRva => SquadSwap.ForBuild(0x011F0210u, 0x011E0400u);   // APfgFixedPawn::DestroySpawnedActor, primary vtable +0x358
    private static readonly byte[] s_destroyStart = [0x40, 0x53, 0x48, 0x83, 0xEC, 0x30, 0x80, 0xB9, 0xE0, 0x03, 0x00, 0x00, 0x00];
    private static uint SetFightPlaneLocationRva => SquadSwap.ForBuild(0x011FA320u, 0x011EAE90u); // transform iface (pawn+0x328) vtable +0x68 (this, FPfgFixedVector2D*, bool PreserveDepth)
    private static readonly byte[] s_setFightPlaneStart = [0x40, 0x53, 0x48, 0x83, 0xEC, 0x20, 0x48, 0x83, 0x79, 0x38, 0x00, 0x48, 0x8B, 0xD9];
    private static uint GetFightPlaneLocationRva => SquadSwap.ForBuild(0x011E8F60u, 0x011D8110u); // transform iface vtable +0x70 (this, FPfgFixedVector2D* out) -> out
    private static readonly byte[] s_getFightPlaneStart = [0x40, 0x53, 0x48, 0x83, 0xEC, 0x20, 0x48, 0x83, 0x79, 0x38, 0x00, 0x48, 0x8B, 0xDA];
    private const int PawnDestroySpawnedActorSlot = 0x358;
    private const int TransformSetFightPlaneSlot = 0x68;
    private const int TransformGetFightPlaneSlot = 0x70;

    // UMvsInputComponent (0x1D8).
    private const int InputPlayerIndex = 0x118;
    private const int InputRing = 0x120;          // TArray<uint32>, 600 entries, frame % 600
    private const int InputGameState = 0x1B8;
    private const int InputControlType = 0x1D0;   // 1 local, 2 remote, 3 bot
    private const int RingSize = 600;

    // Game state, rollback state manager, netcode session.
    private const int GameStateStateManager = 0x390;
    private const int GameStateSyncTestBlock = 0x434;   // StartSyncTestNoParams starts a sync test only when this is 0
    private const int GameStateSyncTestFlag = 0x520;
    private const int GameStateDeferredDisable = 0x575;
    private const int StateManagerCurrentFrame = 0x420;
    private const int StateManagerLatestFrame = 0x424;  // resimulating while it is past the current frame
    private const int SessionPlayers = 0x610;
    private const int SessionPlayerStride = 0x28;
    private const int SessionPlayerConfirmed = 0x4;
    private const int SessionPlayerInputs = 0x10;       // TArray<int32> by absolute frame
    private const int SessionPlayerInput = 0x20;

    // AMvsFixedCharacter.
    private const int PawnPuppet = 0x370;
    private const int PawnEvade = 0x450;                // UMvsEvadeComponent
    private const int PawnBuffs = 0x460;                // UMvsBuffComponent
    private const int BuffComponentActiveBuffs = 0xF8;  // TArray<UMvsBuff*> (CppSDK dump)
    private const int EvadeMeterValue = 0x100;          // FPfgFixedPoint (dump); 6.0 is the stock maximum
    private const int EvadePendingMeterAdjustment = 0x290; // ConsumeEvadeMeter subtracts here (0x0295A0D0)
    private const int PawnHitStun = 0x408;
    private const int PawnMovement = 0x498;
    private const int PawnFacing = 0x4B0;
    private const int PawnTransformInterface = 0x328;
    private const int PuppetState = 0x158;              // None 0, Driver 1, Victim 2
    private const int HitStunActive = 0x148;            // ActiveHitStuns (layout unconfirmed: logged, not gated)
    private const int MoveRequestedVelocity = 0xD0;
    private const int MoveVelocity = 0xF0;
    private const int MovePreviousVelocity = 0x100;
    private const int MoveAcceleration = 0x110;
    private const int MoveAdditionalFrameVelocity = 0x150;
    private const int MoveInKnockback = 0x1C9;
    private const int MoveInAir = 0x208;
    private const int FacingCanChange = 0xC0;
    private const int FacingDir = 0xC4;
    private const int FacingRequested = 0xC5;

    private static nint s_destroyAddress;
    private static nint s_setFightPlaneAddress;
    private static nint s_getFightPlaneAddress;
    private static ILogger? s_log;
    private static ObjectFinder? s_finder;
    private static bool s_ready;

    // This match's (game thread only).
    private static bool s_active;
    // More than one human, each with a frozen squad: every client tags every human (their presses are in the synced input
    // ring), and the burst watch and rescue tag are off (C# state a rollback does not undo).
    private static bool s_multi;
    private static int s_matchType;
    private static bool s_busy;
    /// <summary>
    /// A tag pressed and allowed, swapping at <see cref="TagDelayFrames"/> after its press frame, by player. Dropped when that
    /// fighter ticks a frame before the press (a rollback past it: a resimulated press sets it again). Kept after the swap
    /// (<see cref="PendingTag.Swapped"/>) for <see cref="PendingKeepFrames"/>: a rollback to a frame after the press undoes the
    /// tag and its resimulation never sees the press again, so the tagged-out fighter, back in play, ticking at or past the swap
    /// frame swaps again from it (review of the Dec 1 PR: dropped at the swap, that client kept the old fighter and desynced).
    /// </summary>
    private sealed record PendingTag(nint Pawn, int PressFrame, bool Rescue, bool Swapped = false);

    /// <summary>How long after its swap frame a tag is kept for a rollback to redo: well past any rollback, under the cooldown.</summary>
    private const int PendingKeepFrames = 120;

    /// <summary>Set by <see cref="Swap"/> when the new fighter is in (step 11): the pending tag's swap went through.</summary>
    private static bool s_swapDone;
    private static readonly Dictionary<int, PendingTag> s_pendingTag = [];
    private static long s_tagStarted;
    private static nint s_loggedGameState;
    private static nint s_fighterClass;
    private static readonly Dictionary<nint, TagPawn> s_pawns = [];       // pawns a tag spawned
    private static readonly Dictionary<nint, nint> s_successor = [];      // tagged-out pawn -> the pawn that came in
    private static readonly Dictionary<nint, nint> s_predecessor = [];    // the pawn that came in -> the one it replaced
    private static readonly Dictionary<nint, nint> s_inputOf = [];        // human pawn -> its input component
    private static readonly HashSet<(nint Pawn, int Tick)> s_firstTicksLogged = [];
    private static readonly HashSet<string> s_once = [];
    // HUD (TagHud reads these on the game thread): the latest simulated frame, the game state, when the simulation last
    // ticked, the human's active pawn per player index (0, 1), and the squad slot of pawns not spawned by a tag.
    private static int s_hudFrame;
    private static nint s_hudGameState;
    private static long s_hudTicked;
    private static readonly nint[] s_activePawn = new nint[2];
    private static readonly Dictionary<nint, int> s_slotOf = [];
    // Burst (round 3): the burst buff class and its CanBurst offset (match start); the pending rescue per player index (burst
    // frame, pawn; one human only).
    private static nint s_burstClass;
    private static int s_canBurstOffset = -1;
    private static readonly int[] s_burstFrame = [-1, -1];
    private static readonly nint[] s_burstPawn = new nint[2];
    private static int s_burstLogUntil = -1;
    private static int s_burstLogFrom = -1;
    // Break (2026-11-20): per player index, one record per simulated frame (frame % 600, as the input ring), written after
    // that player's fighter's FixedTick: each frame is computed from the record of the frame before, so a resimulated frame
    // replaces its record instead of counting its hits again. Per pawn, its burst buff once found and the frame it was first
    // looked at.
    private static readonly BreakFrame[][] s_break = [.. Enumerable.Range(0, MaxPlayers).Select(_ => new BreakFrame[RingSize])];
    private static readonly int[] s_breakLast = [-1, -1, -1, -1];
    private static readonly Dictionary<nint, nint> s_burstBuff = [];
    private static readonly Dictionary<nint, int> s_burstFirstLook = [];

    /// <summary>
    /// One player's Break state after their fighter's tick on <see cref="Frame"/> (-1: none): the fighter whose burst buff it saw
    /// (0 while the fighter had none yet), that buff's CanBurst, whether the player's burst is used, the hits landed since, and
    /// the fighter's TotalDamageDealt counter (and whose) for the next frame's hit.
    /// </summary>
    private struct BreakFrame
    {
        public int Frame;
        public nint Pawn;
        public bool Can;
        public bool Used;
        public int Hits;
        public nint DealtPawn;
        public double Dealt;
    }

    /// <summary>
    /// One player's Tag Team HUD state: the active pawn and its squad slot, the benched partner (the next slot, the one a tag
    /// brings in) with its stored damage (FPfgFixedPoint; 0 when never benched), the frames the active fighter has been in
    /// (int.MaxValue since match start), and whether a tag is allowed by the cooldown now.
    /// </summary>
    internal readonly record struct HudSide(nint Pawn, int Slot, int PartnerSlot, SquadPicker.Fighter Partner, long PartnerDamage, int FramesIn, bool Ready, bool BurstAvailable);

    /// <summary>
    /// A pawn a tag (or, 2026-11-20, a Tag Team KO swap) spawned, fixed at its spawn: its squad slot, the simulated frame it
    /// came in, the pawn it replaced, its input component, the benched damage (FPfgFixedPoint) of each other squad slot that has
    /// been tagged out, and the squad slots KO'd for good (out of the match: never tagged in again).
    /// </summary>
    private sealed record TagPawn(int Slot, int SpawnFrame, nint Predecessor, nint InputComponent, IReadOnlyDictionary<int, long> Benched, IReadOnlyList<int> Out);

    /// <summary>
    /// Tag Team's KO swap plan (2026-11-20), from <see cref="KoPartner"/>: the KO'd fighter's slot, the partner's slot, the
    /// damage it comes in with (null: never benched, its starting damage), the benched damage left after it, and the slots out.
    /// </summary>
    internal sealed record KoPlan(int VictimSlot, int Slot, long? Damage, IReadOnlyDictionary<int, long> Benched, IReadOnlyList<int> Out);

    /// <summary>Whether this match tags (SquadStats' FixedTick hook and SquadSwap's Hook B call in only then).</summary>
    public static bool Active => s_active;

    /// <summary>The object finder the fighters are counted through.</summary>
    public static void Attach(ObjectFinder finder) => s_finder = finder;

    /// <summary>
    /// Checks the functions the tag calls (Steam's and Epic's builds). Needs SquadSwap (whose steps a tag reuses) and SquadStats'
    /// FixedTick hook (which drives the tags) to be in.
    /// </summary>
    public static bool Apply(HookContext c)
    {
        s_log = c.Log;
        if (!SquadSwap.Ready || !SquadStats.Hooked)
        {
            c.Log.Info($"[Tag] off: SquadSwap applied {SquadSwap.Ready}, SquadStats' FixedTick hook in {SquadStats.Hooked}; the tag reuses both");
            return false;
        }

        var image = c.Image;
        CodeWriter.Expect(image.Address(DestroySpawnedActorRva), s_destroyStart);
        CodeWriter.Expect(image.Address(SetFightPlaneLocationRva), s_setFightPlaneStart);
        CodeWriter.Expect(image.Address(GetFightPlaneLocationRva), s_getFightPlaneStart);
        s_destroyAddress = image.Address(DestroySpawnedActorRva);
        s_setFightPlaneAddress = image.Address(SetFightPlaneLocationRva);
        s_getFightPlaneAddress = image.Address(GetFightPlaneLocationRva);
        s_ready = true;
        c.Log.Info($"[Tag] in matches with world buff {WorldBuff}, an up taunt press tags in the player's other pick");
        return true;
    }

    /// <summary>
    /// A new match (from StockRulesHooks' first RegisterCharacter of a game mode, after <see cref="SquadSwap.StartMatch"/>):
    /// on with the Tag Team world buff (<see cref="WorldBuff"/>), and one human, or several who all have a frozen squad.
    /// </summary>
    public static void StartMatch(ObjectFinder finder, MatchSettings? settings)
    {
        s_active = false;
        s_multi = false;
        s_busy = false;
        s_pendingTag.Clear();
        s_loggedGameState = 0;
        s_pawns.Clear();
        s_successor.Clear();
        s_predecessor.Clear();
        s_inputOf.Clear();
        s_firstTicksLogged.Clear();
        s_hudFrame = 0;
        s_hudGameState = 0;
        s_hudTicked = 0;
        Array.Clear(s_activePawn);
        s_slotOf.Clear();
        foreach (var ring in s_break)
        {
            Array.Fill(ring, new BreakFrame { Frame = -1 });
        }

        Array.Fill(s_breakLast, -1);
        s_burstBuff.Clear();
        s_burstFirstLook.Clear();
        s_burstFrame[0] = s_burstFrame[1] = -1;
        Array.Clear(s_burstPawn);
        s_burstLogUntil = s_burstLogFrom = -1;
        s_once.Clear();
        s_fighterClass = 0;
        s_matchType = settings?.MatchType ?? 0;
        if (!s_ready || settings == null || !settings.HasWorldBuff(WorldBuff))
        {
            return;
        }

        nint config = finder.FindInstanceOfClass(finder.FindClass("MvsGameplayConfig"));
        CodeWriter.TryRead(config + Mvs.GameplayConfigPlayers, out nint players);
        CodeWriter.TryRead(config + Mvs.GameplayConfigPlayers + 8, out int count);
        int humans = 0, bots = 0, withSquads = 0;
        for (int i = 0; i < count && i < 16 && players != 0; i++)
        {
            nint entry = players + i * Mvs.GameplayPlayerDataSize;
            if (CodeWriter.TryRead(entry + SquadSwap.PlayerDataIsBot, out byte bot))
            {
                if (bot != 0)
                {
                    bots++;
                    continue;
                }

                humans++;
                if (CodeWriter.TryRead(entry + Mvs.GameplayPlayerDataPlayerIndex, out int index) && SquadSwap.SquadOf(index) != null)
                {
                    withSquads++;
                }
            }
        }

        // The local human's squad for the HUD (the frozen one when there is one); every player's for the tags.
        int localIndex = SquadSwap.LocalPlayerIndex;
        var squad = SquadSwap.FightersOf(localIndex) ?? SquadPicker.Squad;
        string picks = string.Join(", ", squad.Select(f => f.Slug));
        if (humans != 1 && !(humans > 1 && withSquads == humans))
        {
            Log($"match start: off; {humans} humans and {bots} bots, {withSquads} humans with a frozen squad "
                + $"(several humans tag only when every one has one); {settings}");
            return;
        }

        s_active = true;
        s_multi = humans > 1;
        s_fighterClass = finder.FindClass("MvsFixedCharacter");
        // The HUD's class, functions and portraits, on the loading screen: every human's squad with several (each gets a strip on
        // their own side, 2026-11-30, Tuggernuts: "exactly like mine, but on the other person's side"), else the local player's.
        var hudSquads = new Dictionary<int, IReadOnlyList<SquadPicker.MatchPick>>();
        foreach (int player in s_multi ? new[] { 0, 1 } : [localIndex])
        {
            if (player is 0 or 1 && SquadOf(player) is { Count: >= 2 } hudSquad)
            {
                hudSquads[player] = hudSquad;
            }
        }

        TagHud.MatchStart(hudSquads);
        SwapFx.MatchStart(finder, s_log);   // the tag's pop and sound (2026-11-20, Tuggernuts: "Item spawn pop")
        // Break (2026-11-20): the recharge runs for every player, online too (its state is per simulated frame). The rescue tag
        // stays one human only: its pending burst (s_burstFrame) is C# state a rollback does not undo.
        PrepareBurst(finder);

        Log($"match start: ON; {humans} human{(humans == 1 ? "" : "s")}, {bots} bots; local player {localIndex} squad [{picks}]{(squad.Count < 2 ? " (fewer than 2 picks: no tags)" : "")}; "
            + $"{(s_multi ? "every human tags on every client (frozen squads), burst rescue off; " : "")}"
            + $"up taunt (bit {TagTauntBit}) tags, cooldown {CooldownFrames} frames; one life a piece: a KO brings the partner in for good (no tags after); "
            + $"Break comes back after {BreakRechargeHits} hits; {settings}; {Fighters()}");
    }

    /// <summary>
    /// After one input component's FixedTick (SquadStats' hook, in a Tag Team match): the human's taunt bits, and a tag on an
    /// UpTaunt press edge.
    /// </summary>
    internal static void AfterFixedTick(nint component)
    {
        if (!s_active || s_busy)
        {
            return;
        }

        if (!CodeWriter.TryRead(component + Mvs.ActorComponentOwner, out nint pawn) || pawn == 0)
        {
            return;
        }

        CodeWriter.TryRead(component + InputGameState, out nint gameState);
        CodeWriter.TryRead(gameState + GameStateStateManager, out nint stateManager);
        if (gameState == 0 || stateManager == 0 || !CodeWriter.TryRead(stateManager + StateManagerCurrentFrame, out int frame))
        {
            return;
        }

        CodeWriter.TryRead(stateManager + StateManagerLatestFrame, out int latest);
        CodeWriter.TryRead(pawn + Mvs.PawnPlayerIndex, out int index);
        bool readLocal = CodeWriter.TryRead(pawn + SquadSwap.PawnIsLocalPlayer, out byte local);
        bool readBot = CodeWriter.TryRead(pawn + Mvs.FixedCharacterGameplayPlayerData + SquadSwap.PlayerDataIsBot, out byte bot);
        // Break (2026-11-20): every player's fighter, humans (local and remote) and bots, before the tag's own checks.
        if (s_canBurstOffset >= 0 && index is >= 0 and < MaxPlayers)
        {
            Break(pawn, index, frame, latest, rescue: !s_multi && readLocal && local != 0 && readBot && bot == 0);
        }

        // With several humans (s_multi) every human's fighter goes on: every client tags every player.
        if (!readLocal || (local == 0 && !s_multi) || !readBot || bot != 0)
        {
            if (s_burstLogUntil >= 0)
            {
                LogBurstWindow(component, pawn, "opponent");
            }

            return;
        }

        s_inputOf[pawn] = component;
        if (gameState != s_loggedGameState)
        {
            s_loggedGameState = gameState;
            LogMatchInfo(gameState, stateManager, component, frame, latest);
        }

        s_hudFrame = frame;
        s_hudGameState = gameState;
        s_hudTicked = Environment.TickCount64;
        if (index is 0 or 1 && CodeWriter.TryRead(pawn + SquadSwap.PawnAlreadyDestroyed, out byte retired) && retired == 0)
        {
            s_activePawn[index] = pawn;
        }

        SwapFx.AfterTick(pawn, frame);   // a tagged-in fighter hidden for its first frames (its spawn pose) shown again
        // A pending tag: dropped on a rollback before its press, swapped TagDelayFrames after it (simulation frames only, so every
        // simulation of a frame does alike).
        // After its swap it is kept (Swapped) so a rollback that undoes the tag redoes it: the tagged-out fighter is retired (no
        // tick of it swaps) until a rollback brings it back, and then its tick at or past the swap frame swaps again.
        if (s_pendingTag.TryGetValue(index, out var due))
        {
            if (due.Pawn != pawn)
            {
                if (due.Swapped && frame > due.PressFrame + TagDelayFrames + PendingKeepFrames)
                {
                    s_pendingTag.Remove(index);
                }
            }
            else if (frame < due.PressFrame)
            {
                s_pendingTag.Remove(index);
                Log($"pending tag: f {frame} is before its press (f {due.PressFrame}): dropped (a resimulated press sets it again)");
            }
            else if (frame >= due.PressFrame + TagDelayFrames && !(due.Swapped && Retired(pawn)))
            {
                if (due.Swapped)
                {
                    Log($"pending tag: f {frame}{(latest > frame ? " RESIM" : "")} 0x{pawn:X} is back in play after its tag (pressed f {due.PressFrame}): a rollback undid it; swapping again");
                }

                s_swapDone = false;
                Tag(gameState, component, pawn, index, frame, latest > frame, due.Rescue, swapNow: true);
                // Refused at its swap frame (KO'd, grabbed, no one to tag to): dropped, tried once as before; done: kept for a rollback.
                if (s_swapDone)
                {
                    s_pendingTag[index] = due with { Swapped = true };
                }
                else
                {
                    s_pendingTag.Remove(index);
                }

                return;
            }
        }

        if (s_pawns.TryGetValue(pawn, out var mine) && frame - mine.SpawnFrame <= 2 && s_firstTicksLogged.Count < 4096
            && s_firstTicksLogged.Add((pawn, frame - mine.SpawnFrame)))
        {
            Log($"new fighter tick: f {frame} (spawned at {mine.SpawnFrame}) {Describe(pawn)}");
        }

        if (index is 0 or 1 && s_canBurstOffset >= 0 && !s_multi)
        {
            if (s_burstLogUntil >= 0)
            {
                LogBurstWindow(component, pawn, "burster");
            }

            // The rescue tag: RescueDelayFrames after the burst, by the pawn that burst (once).
            if (s_burstFrame[index] >= 0 && s_burstPawn[index] == pawn && frame >= s_burstFrame[index] + RescueDelayFrames && !s_busy)
            {
                int burstAt = s_burstFrame[index];
                s_burstFrame[index] = -1;
                Log($"burst: rescue tag at f {frame} (burst at f {burstAt}, +{frame - burstAt}) for player {index}");
                TagFromBurst(pawn, frame);
            }
        }

        CodeWriter.TryRead(component + InputRing, out nint ring);
        CodeWriter.TryRead(component + InputRing + 8, out int ringCount);
        if (ring == 0 || ringCount != RingSize)
        {
            Once($"ring {component}", $"input component 0x{component:X} of 0x{pawn:X}: ring 0x{ring:X} has {ringCount} entries, not {RingSize}; no tags from it");
            return;
        }

        if (frame < 1)
        {
            return;
        }

        CodeWriter.TryRead(ring + frame % RingSize * 4, out uint now);
        CodeWriter.TryRead(ring + (frame - 1) % RingSize * 4, out uint before);
        if (((now ^ before) & TauntBits) == 0)
        {
            return;
        }

        bool resim = latest > frame;
        CodeWriter.TryRead(component + InputControlType, out byte mode);
        Log($"input: f {frame} latest {latest}{(resim ? " RESIM" : "")} player {index} pawn 0x{pawn:X} ({SquadSwap.Name(pawn)}) mode {mode}; "
            + $"ring[f] 0x{now:X8} ring[f-1] 0x{before:X8} taunts {(now >> 16) & 0xF:X1} (was {(before >> 16) & 0xF:X1}); {SessionEntry(gameState, index, frame)}");
        uint pressed = now & ~before & (1u << TagTauntBit);
        if (pressed != 0)
        {
            Tag(gameState, component, pawn, index, frame, resim);
        }
    }

    /// <summary>
    /// Tuggernuts' rescue tag from PERK_Burst (round 3): tags <paramref name="pawn"/> out at <paramref name="frame"/> from inside
    /// the simulation, as a press would, but ignoring the cooldown (and knockback, since a burst comes out of hitstun). The
    /// caller must be in the simulation (a fixed tick), like the press path. One human only.
    /// </summary>
    /// <summary>A fighter out of play: tagged out (disabled) or destroyed, as <see cref="Tag"/> refuses it ("already retired").</summary>
    private static bool Retired(nint pawn) =>
        (CodeWriter.TryRead(pawn + SquadSwap.PawnAlreadyDestroyed, out byte destroyed) && destroyed != 0)
        || (CodeWriter.TryRead(pawn + SquadSwap.ObjectPfgDisabled, out byte disabled) && disabled != 0);

    private static void TagFromBurst(nint pawn, int frame)
    {
        if (!s_active || s_multi || s_busy || !s_inputOf.TryGetValue(pawn, out nint component)
            || !CodeWriter.TryRead(component + InputGameState, out nint gameState) || gameState == 0)
        {
            Log($"burst: 0x{pawn:X} at f {frame}: no tag (active {s_active}, busy {s_busy}, input component known {s_inputOf.ContainsKey(pawn)})");
            return;
        }

        CodeWriter.TryRead(pawn + Mvs.PawnPlayerIndex, out int index);
        CodeWriter.TryRead(gameState + GameStateStateManager, out nint stateManager);
        CodeWriter.TryRead(stateManager + StateManagerLatestFrame, out int latest);
        Tag(gameState, component, pawn, index, frame, latest > frame, rescue: true);
    }

    /// <summary>
    /// An UpTaunt press edge on a human's active fighter (or, <paramref name="rescue"/>, a burst): checks, then the swap. A
    /// rescue skips the cooldown and the knockback check.
    /// </summary>
    private static void Tag(nint gameState, nint component, nint pawn, int index, int frame, bool resim, bool rescue = false, bool swapNow = false)
    {
        // A press while this fighter's tag is already coming (its smoke showing): nothing more.
        if (!swapNow && s_pendingTag.TryGetValue(index, out var coming) && coming.Pawn == pawn && coming.PressFrame != frame)
        {
            Log($"press: f {frame}{(resim ? " RESIM" : "")} 0x{pawn:X}: a tag pressed at f {coming.PressFrame} swaps at f {coming.PressFrame + TagDelayFrames}; ignored");
            return;
        }

        // Allowed: simulation state only, so every simulation of this frame decides alike.
        CodeWriter.TryRead(pawn + Mvs.PawnIsDead, out byte dead);
        CodeWriter.TryRead(pawn + SquadSwap.PawnAlreadyDestroyed, out byte destroyed);
        CodeWriter.TryRead(pawn + SquadSwap.ObjectPfgDisabled, out byte disabled);
        CodeWriter.TryRead(pawn + PawnPuppet, out nint puppet);
        byte puppetState = 0xFF;
        if (puppet != 0)
        {
            CodeWriter.TryRead(puppet + PuppetState, out puppetState);
        }

        CodeWriter.TryRead(pawn + PawnHitStun, out nint hitStun);
        CodeWriter.TryRead(hitStun + HitStunActive, out nint hitStunData);
        CodeWriter.TryRead(hitStun + HitStunActive + 8, out int hitStunCount);
        CodeWriter.TryRead(pawn + PawnMovement, out nint movement);
        CodeWriter.TryRead(movement + MoveInKnockback, out byte knockback);
        int since = s_pawns.TryGetValue(pawn, out var mine) ? frame - mine.SpawnFrame : int.MaxValue;
        nint registered = SquadSwap.RegisteredPawn(gameState, index);
        string checks = $"dead {dead} destroyed {destroyed} disabled {disabled} puppet 0x{puppet:X} state {(puppet == 0 ? "unread (no component: allowed)" : puppetState.ToString())} hitstun 0x{hitStun:X} active [0x{hitStunData:X}, {hitStunCount}] (logged only) "
            + $"knockback {knockback} frames in {(since == int.MaxValue ? "since match start" : since.ToString())} registered[{index}] 0x{registered:X}{(registered == pawn ? " (this)" : "")}";
        string why = dead != 0 ? "dead" : destroyed != 0 || disabled != 0 ? "already retired" : puppet != 0 && puppetState != 0 ? "grabbing or grabbed"
            : knockback != 0 && !rescue && !swapNow ? "in knockback" : since < CooldownFrames && !rescue && !swapNow ? $"cooldown ({since} < {CooldownFrames} frames)" : "";
        if (why != "")
        {
            Log($"press: f {frame}{(resim ? " RESIM" : "")} 0x{pawn:X} ({SquadSwap.Name(pawn)}): NOT allowed, {why}; {checks}");
            return;
        }

        var squad = SquadOf(index);
        CodeWriter.TryRead(pawn + Mvs.FixedCharacterGameplayPlayerData + SquadSwap.PlayerDataCharacter, out nint character);
        string characterName = SquadSwap.Name(character);
        int slot = mine?.Slot ?? -1;
        if (slot < 0)
        {
            for (int i = 0; i < squad.Count; i++)
            {
                if (string.Equals(SquadSwap.ObjectName(squad[i].AssetPath), characterName, StringComparison.OrdinalIgnoreCase))
                {
                    slot = i;
                    break;
                }
            }
        }

        if (squad.Count < 2)
        {
            Log($"press: f {frame} 0x{pawn:X} ({characterName}): squad [{string.Join(", ", squad.Select(f => f.Slug))}] has no one to tag in; {checks}");
            return;
        }

        // One life a piece (2026-11-20): a slot KO'd for good is never tagged in; with a squad of 2, a KO ends the tags.
        var outSlots = mine?.Out ?? [];
        int next = NextIn(slot, squad.Count, outSlots);
        if (next < 0)
        {
            Log($"press: f {frame}{(resim ? " RESIM" : "")} 0x{pawn:X} ({characterName}, squad slot {slot}): NOT allowed, no one to tag to "
                + $"(KO'd for good: slot {string.Join(", slot ", outSlots)}); {checks}");
            return;
        }

        var incoming = squad[next];
        if (!swapNow)
        {
            // The press: the smoke now, the swap TagDelayFrames later (checked again then: KO'd, retired or grabbed by then, none).
            s_pendingTag[index] = new PendingTag(pawn, frame, rescue);
            SwapFx.Smoke(pawn, index, frame);
            Log($"press: f {frame}{(resim ? " RESIM" : "")} allowed{(rescue ? " (rescue)" : "")}; 0x{pawn:X} ({characterName}, squad slot {slot}{(mine == null ? ", not spawned by a tag" : "")}) "
                + $"tags out for {incoming.Slug} (slot {next}) at f {frame + TagDelayFrames}, behind the smoke; {checks}");
            return;
        }

        Log($"swap: f {frame}{(resim ? " RESIM" : "")} allowed; 0x{pawn:X} ({characterName}, squad slot {slot}{(mine == null ? ", not spawned by a tag" : "")}) tags out for {incoming.Slug} (slot {next}); {checks}");

        s_busy = true;
        s_tagStarted = Environment.TickCount64;
        // 2026-11-20: a match point announcement during the tag or just after it is the tag's doing (MatchPointHooks skips it).
        MatchPointHooks.EnterSwap("tag", frame);
        try
        {
            Swap(gameState, component, pawn, index, frame, slot, next, incoming, mine);
        }
        finally
        {
            MatchPointHooks.ExitSwap();
            s_busy = false;
        }
    }

    private static void Swap(nint gameState, nint oldComponent, nint old, int index, int frame, int slot, int next, SquadPicker.MatchPick incoming, TagPawn? oldRecord)
    {
        var timer = new SquadSwap.SwapTimer();
        // 1. Everything checked before the old fighter is touched: the incoming fighter's assets (its frozen skin, else the
        // default: the same on every client; preloaded and rooted at match load) and the calls.
        var (character, skin) = SquadSwap.LoadPick(incoming);
        timer.Mark("load");
        if (character == 0 || skin == 0 || SquadSwap.Name(character) == "None" || SquadSwap.Name(skin) == "None")
        {
            Log($"step 1: {incoming.Slug}: CharacterData 0x{character:X} ({SquadSwap.Name(character)}) or skin 0x{skin:X} ({SquadSwap.Name(skin)}) not usable; NO TAG");
            return;
        }

        CodeWriter.TryRead(gameState, out nint vtable);
        CodeWriter.TryRead(vtable + SquadSwap.GameStateSpawnPlayerPawnSlot, out nint spawnSlot);
        CodeWriter.TryRead(vtable + SquadSwap.GameStateRegisterNewPawnSlot, out nint registerSlot);
        CodeWriter.TryRead(old, out nint pawnVtable);
        CodeWriter.TryRead(pawnVtable + PawnDestroySpawnedActorSlot, out nint destroySlot);
        CodeWriter.TryRead(old + PawnTransformInterface, out nint transformVtable);
        CodeWriter.TryRead(transformVtable + TransformSetFightPlaneSlot, out nint setSlot);
        CodeWriter.TryRead(transformVtable + TransformGetFightPlaneSlot, out nint getSlot);
        Log($"step 1: {incoming.Slug} CharacterData 0x{character:X} ({SquadSwap.Name(character)}) skin 0x{skin:X} ({SquadSwap.Name(skin)}); "
            + $"GS vtable+0x798 0x{spawnSlot:X} +0x7A8 0x{registerSlot:X}; pawn vtable+0x358 0x{destroySlot:X}{(destroySlot == s_destroyAddress ? " (DestroySpawnedActor)" : $" (NOT 0x{DestroySpawnedActorRva:X8}; the implementation is called)")}; "
            + $"transform +0x68 0x{setSlot:X}{(setSlot == s_setFightPlaneAddress ? " (SetFightPlaneLocation)" : $" (NOT 0x{SetFightPlaneLocationRva:X8})")} +0x70 0x{getSlot:X}{(getSlot == s_getFightPlaneAddress ? " (GetFightPlaneLocation)" : $" (NOT 0x{GetFightPlaneLocationRva:X8})")}");
        if (spawnSlot == 0 || registerSlot == 0 || setSlot != s_setFightPlaneAddress || getSlot != s_getFightPlaneAddress)
        {
            Log("step 1: a call is not where the research found it; NO TAG");
            return;
        }

        // 2. The old fighter's state: place, velocity, air, facing, damage, lives, team.
        var location = new Fixed2();
        ((delegate* unmanaged<nint, Fixed2*, Fixed2*>)getSlot)(old + PawnTransformInterface, &location);
        CodeWriter.TryRead(old + PawnMovement, out nint oldMove);
        CodeWriter.TryRead(oldMove + MoveVelocity, out Fixed2 velocity);
        CodeWriter.TryRead(oldMove + MovePreviousVelocity, out Fixed2 previousVelocity);
        CodeWriter.TryRead(oldMove + MoveInAir, out byte inAir);
        CodeWriter.TryRead(old + PawnFacing, out nint oldFacing);
        CodeWriter.TryRead(oldFacing + FacingDir, out byte facing);
        CodeWriter.TryRead(oldFacing + FacingRequested, out byte requestedFacing);
        CodeWriter.TryRead(old + SquadSwap.PawnDamageComponent, out nint oldDamageComponent);
        CodeWriter.TryRead(oldDamageComponent + SquadSwap.DamageValueOffset, out long oldDamage);
        CodeWriter.TryRead(old + Mvs.PawnRespawnsRemaining, out int lives);
        CodeWriter.TryRead(old + Mvs.FixedCharacterGameplayPlayerData + Mvs.GameplayPlayerDataTeamIndex, out int team);
        CodeWriter.TryRead(old + Mvs.FixedCharacterGameplayPlayerData + SquadSwap.PlayerDataIsBot, out byte bot);

        // The benched damage, by squad slot: the old record's, plus the old fighter's now; the incoming fighter's comes out.
        var benched = oldRecord != null ? new Dictionary<int, long>(oldRecord.Benched) : [];
        if (slot >= 0)
        {
            benched[slot] = oldDamage;
        }

        bool stored = benched.Remove(next, out long startDamage);
        Log($"step 2: old 0x{old:X} at {location} velocity {velocity} (previous {previousVelocity}) in air {inAir} facing {facing} (requested {requestedFacing}) "
            + $"damage {SquadSwap.Pct(oldDamage)} lives {lives} team {team}; benched {Benched(benched)}; {incoming.Slug} comes in at {(stored ? SquadSwap.Pct(startDamage) : "its starting damage")}");

        timer.Mark("checks");
        // 3. Retired first, as the KO swap retires its victim before the new fighter registers: DestroySpawnedActor sets
        // AlreadyDestroyed and queues the disable for the end of this frame (deferred flag set). No KO, no Respawn.
        nint destroy = destroySlot == s_destroyAddress ? destroySlot : s_destroyAddress;
        ((delegate* unmanaged<nint, byte, void>)destroy)(old, 0);
        CodeWriter.TryRead(old + SquadSwap.PawnAlreadyDestroyed, out byte destroyed);
        CodeWriter.TryRead(gameState + GameStateDeferredDisable, out byte deferred);
        Log($"retire: DestroySpawnedActor(0x{old:X}) via 0x{destroy:X}; AlreadyDestroyed {destroyed} deferred {deferred}; {SquadSwap.State(gameState, old, index)}");
        timer.Mark("retire");

        // 3 to 8c. The KO swap's steps (SquadSwap.SpawnFighter): spawn, the old fighter's player data with the pick's
        // character, skin, perks and carried damage, IsLocalPlayer, input and the old input ring, RegisterNewPawn, skin,
        // SpawnPawns' setup, our mutators' buffs (Beta Speed, Shield HP, Friendly Fire: the world buffs give them only at match
        // start).
        nint pawn = SquadSwap.SpawnFighter(gameState, old, oldComponent, index, team, bot != 0, character, skin, incoming.Perks,
            $"slot {next} {incoming.Slug}", stored ? startDamage : null, timer, Log);
        if (pawn == 0)
        {
            return;
        }

        // 9. Lives as the old fighter's (no DoRespawn).
        CodeWriter.TryRead(pawn + Mvs.PawnRespawnsRemaining, out int newLives);
        if (newLives != lives)
        {
            CodeWriter.TryWrite(pawn + Mvs.PawnRespawnsRemaining, lives);
        }

        CodeWriter.TryRead(pawn + Mvs.PawnRespawnsRemaining, out int livesNow);
        Log($"step 9: lives {newLives} -> {livesNow}");

        // 10. Placed where the old fighter was, with its momentum and facing, before the new pawn's first tick and snapshot.
        var place = location;
        ((delegate* unmanaged<nint, Fixed2*, byte, void>)setSlot)(pawn + PawnTransformInterface, &place, 1);
        var placed = new Fixed2();
        ((delegate* unmanaged<nint, Fixed2*, Fixed2*>)getSlot)(pawn + PawnTransformInterface, &placed);
        CodeWriter.TryRead(pawn + PawnMovement, out nint move);
        CodeWriter.TryRead(move + MoveRequestedVelocity, out Fixed2 requested);
        CodeWriter.TryRead(move + MoveAcceleration, out Fixed2 acceleration);
        CodeWriter.TryRead(move + MoveAdditionalFrameVelocity, out Fixed2 additional);
        if (move != 0)
        {
            CodeWriter.TryWrite(move + MoveVelocity, velocity);
            CodeWriter.TryWrite(move + MovePreviousVelocity, previousVelocity);
            CodeWriter.TryWrite(move + MoveRequestedVelocity, default(Fixed2));
            CodeWriter.TryWrite(move + MoveAcceleration, default(Fixed2));
            CodeWriter.TryWrite(move + MoveAdditionalFrameVelocity, default(Fixed2));
            CodeWriter.TryWrite(move + MoveInAir, inAir);
        }

        CodeWriter.TryRead(pawn + PawnFacing, out nint newFacing);
        CodeWriter.TryRead(newFacing + FacingCanChange, out int canChange);
        if (newFacing != 0)
        {
            CodeWriter.TryWrite(newFacing + FacingDir, facing);
            CodeWriter.TryWrite(newFacing + FacingRequested, facing);
        }

        Log($"step 10: SetFightPlaneLocation({location}, preserve depth) -> {placed}; velocity {velocity} in air {inAir} facing {facing} written "
            + $"(before: requested {requested} accel {acceleration} additional {additional} FacingCanChange {canChange}); {Describe(pawn)}");

        // 10b. The player's dodge meter carries (round 3: a rescue after a burst must not bring a full meter): the old
        // fighter's EvadeMeterValue and pending adjustment onto the new one. Its burst buff comes from the world buff on a
        // later frame; Break gives it CanBurst false while the player's burst is used (not recharged yet).
        CodeWriter.TryRead(old + PawnEvade, out nint oldEvade);
        CodeWriter.TryRead(pawn + PawnEvade, out nint newEvade);
        CodeWriter.TryRead(oldEvade + EvadeMeterValue, out long meter);
        CodeWriter.TryRead(oldEvade + EvadePendingMeterAdjustment, out long pending);
        CodeWriter.TryRead(newEvade + EvadeMeterValue, out long newMeter);
        if (oldEvade != 0 && newEvade != 0)
        {
            CodeWriter.TryWrite(newEvade + EvadeMeterValue, meter);
            CodeWriter.TryWrite(newEvade + EvadePendingMeterAdjustment, pending);
        }

        Log($"step 10b: dodge meter {Fixed(meter)} (pending {Fixed(pending)}) carried; the new fighter had {Fixed(newMeter)}; {BreakState(index)}");

        // 11. The rollback/input pairing (Hook B) and the record, fixed from here on.
        nint newComponent = SquadSwap.FindInputBuffer(gameState, pawn).Buffer;
        if (newComponent != 0)
        {
            s_inputOf[pawn] = newComponent;
        }

        s_successor[old] = pawn;
        s_predecessor[pawn] = old;
        if (index is 0 or 1)
        {
            s_activePawn[index] = pawn;
        }

        s_pawns[pawn] = new TagPawn(next, frame, old, newComponent, benched, oldRecord?.Out ?? []);
        s_swapDone = true;
        s_slotOf.Remove(pawn);
        s_burstBuff.Remove(pawn);   // a new object at a reused address starts clean
        s_burstFirstLook.Remove(pawn);
        Log($"step 11: 0x{pawn:X} is slot {next} from frame {frame}; input 0x{newComponent:X}; benched {Benched(benched)}");

        // 12. The camera (each client's own view: no desync): the fighter tagged out stays, disabled, where it left, and the
        // camera kept framing it, as the KO swap's victim; off it, kept off while it is benched, and back on if a rollback
        // undoes the tag (StockRulesHooks' guard: enabled again with lives). The fighter tagged in is a new pawn, on the camera.
        StockRulesHooks.KeepOffCamera(old);
        StockRulesHooks.PutBackOnCamera(pawn);
        // 13. A bot's HUD name is its fighter's (as the KO swap's step 11). Bots do not tag today; kept for when they do.
        if (bot != 0)
        {
            SquadSwap.HudName(index, character);
        }

        // 14. The new fighter hidden for its first frames (its spawn pose), under the smoke the press started.
        SwapFx.Hide(pawn, frame);

        Log($"tag done: f {frame} player {index} 0x{old:X} ({SquadSwap.Name(old)}) -> 0x{pawn:X} ({SquadSwap.Name(pawn)}); {Environment.TickCount64 - s_tagStarted} ms from the press");
        Log($"timing: {incoming.Slug}: {timer}");
        SquadSwap.Sync(gameState, "tag", index, $"slot {slot} -> {next} ({incoming.Slug})", pawn, $"benched {Benched(benched)}");
    }

    /// <summary>
    /// Hook B for tags, from SquadSwap's DisableTrackedObject hook (its own is off in Tag Team matches): when
    /// <paramref name="obj"/> is one side of a tag (the tagged-out pawn at the end of the tag frame, or the tagged-in one when a
    /// rollback undoes the tag) and its partner is the registered pawn of the index, that partner's buffer is made the
    /// session's input again if it is not, and the disabled pawn's ring is copied into it (the disabled one is the one that
    /// kept receiving input). When a rollback undid the tag, the pawn it brought in goes off the camera (it stays where it was,
    /// disabled, as a tagged-out one does) and the one it had tagged out back on.
    /// </summary>
    public static void AfterDisable(nint gameState, nint obj)
    {
        bool tagged = s_successor.TryGetValue(obj, out nint successor);
        bool spawned = s_predecessor.TryGetValue(obj, out nint predecessor);
        if (!tagged && !spawned)
        {
            return;
        }

        CodeWriter.TryRead(obj + Mvs.PawnPlayerIndex, out int index);
        nint registered = SquadSwap.RegisteredPawn(gameState, index);
        nint input = SquadSwap.SessionInput(gameState, index, out _);
        string role = tagged ? $"tagged out (for 0x{successor:X})" : $"tagged in (for 0x{predecessor:X})";
        Log($"disable: 0x{obj:X} ({SquadSwap.Name(obj)}) {role} index {index}; session input 0x{input:X}, registered 0x{registered:X} ({SquadSwap.Name(registered)})");
        bool partner = registered != 0 && registered != obj && ((tagged && registered == successor) || (spawned && registered == predecessor));
        if (!partner)
        {
            Log("disable: the registered pawn is not this one's tag partner; nothing done");
            return;
        }

        var (buffer, iface) = SquadSwap.FindInputBuffer(gameState, registered);
        if (iface == 0)
        {
            SquadSwap.BindInput(gameState, registered, "disable", Log);
            (buffer, iface) = SquadSwap.FindInputBuffer(gameState, registered);
        }
        else if (iface != input && CodeWriter.TryRead(gameState + SquadSwap.GameStateNetcodeSession, out nint session) && session != 0)
        {
            Log($"disable: session input 0x{input:X} is not the partner's buffer 0x{iface:X}; RegisterInputBuffer");
            SquadSwap.RegisterInputBuffer(session, iface);
        }

        nint from = s_inputOf.TryGetValue(obj, out nint c) ? c : 0;
        nint to = buffer != 0 ? buffer : s_inputOf.TryGetValue(registered, out nint r) ? r : 0;
        if (from != 0 && to != 0 && from != to)
        {
            SquadSwap.CopyRing(from, to, SquadSwap.Frames(gameState).Frame, "disable", Log);
            s_inputOf[registered] = to;
        }
        else
        {
            Log($"disable: ring not copied (from 0x{from:X}, to 0x{to:X})");
        }

        // A rollback undid the tag: the fighter it brought in stays, disabled, where it was (off the camera, as a fighter tagged
        // out), and the one it had tagged out is back in play (on the camera).
        if (spawned && registered == predecessor)
        {
            StockRulesHooks.KeepOffCamera(obj);
            StockRulesHooks.PutBackOnCamera(registered);
        }

        Log($"disable: done; {SquadSwap.State(gameState, registered, index)}");
    }

    /// <summary>Once per match: the rollback and sync-test state (research 8.1 and 8.3).</summary>
    private static void LogMatchInfo(nint gameState, nint stateManager, nint component, int frame, int latest)
    {
        CodeWriter.TryRead(gameState + GameStateSyncTestBlock, out int syncBlock);
        CodeWriter.TryRead(gameState + GameStateSyncTestFlag, out byte syncFlag);
        CodeWriter.TryRead(gameState + GameStateDeferredDisable, out byte deferred);
        CodeWriter.TryRead(gameState + Mvs.GameStateResimFrames, out uint resimFrames);
        CodeWriter.TryRead(gameState + Mvs.GameStateNetcodeSession, out nint session);
        CodeWriter.TryRead(session + Mvs.SessionInputDelay, out int delay);
        CodeWriter.TryRead(session + Mvs.SessionPlayerIndex, out int localIndex);
        CodeWriter.TryRead(session + Mvs.SessionResimCount, out int resims);
        CodeWriter.TryRead(session + Mvs.SessionState, out byte sessionState);
        CodeWriter.TryRead(component + InputControlType, out byte mode);
        CodeWriter.TryRead(component + InputPlayerIndex, out int componentIndex);
        Log($"match info: game state 0x{gameState:X} ({SquadSwap.Name(gameState)}) +0x434 {syncBlock} ({(syncBlock == 0 ? "StartSyncTestNoParams could start a sync test" : "a sync test would not start")}) "
            + $"+0x520 {syncFlag} deferred {deferred} resim frames {resimFrames}; RSM 0x{stateManager:X} frame {frame} latest {latest}; "
            + $"session 0x{session:X} state {sessionState} local index {localIndex} input delay {delay} resims {resims}; match type {s_matchType}; "
            + $"human input component 0x{component:X} index {componentIndex} mode {mode}");
    }

    /// <summary>The session's player entry for <paramref name="index"/>: confirmed frame, input count and inputs[f].</summary>
    private static string SessionEntry(nint gameState, int index, int frame)
    {
        if (!CodeWriter.TryRead(gameState + Mvs.GameStateNetcodeSession, out nint session) || session == 0
            || !CodeWriter.TryRead(session + SessionPlayers, out nint entries) || !CodeWriter.TryRead(session + SessionPlayers + 8, out int count))
        {
            return "no session";
        }

        for (int i = 0; i < count && i < 16; i++)
        {
            nint entry = entries + i * SessionPlayerStride;
            if (CodeWriter.TryRead(entry, out int playerIndex) && playerIndex == index)
            {
                CodeWriter.TryRead(entry + SessionPlayerConfirmed, out int confirmed);
                CodeWriter.TryRead(entry + SessionPlayerInputs, out nint inputs);
                CodeWriter.TryRead(entry + SessionPlayerInputs + 8, out int inputCount);
                CodeWriter.TryRead(entry + SessionPlayerInput, out nint input);
                uint atFrame = 0;
                bool has = inputs != 0 && frame >= 0 && frame < inputCount && CodeWriter.TryRead(inputs + frame * 4, out atFrame);
                return $"session[{index}] confirmed {confirmed} inputs {inputCount} inputs[f] {(has ? $"0x{atFrame:X8}" : "-")} buffer 0x{input:X}";
            }
        }

        return $"session has no entry for {index}";
    }

    private static string Describe(nint pawn)
    {
        CodeWriter.TryRead(pawn + Mvs.PawnIsDead, out byte dead);
        CodeWriter.TryRead(pawn + SquadSwap.ObjectPfgDisabled, out byte disabled);
        CodeWriter.TryRead(pawn + SquadSwap.PawnAlreadyDestroyed, out byte destroyed);
        CodeWriter.TryRead(pawn + Mvs.PawnRespawnsRemaining, out int lives);
        CodeWriter.TryRead(pawn + PawnMovement, out nint move);
        CodeWriter.TryRead(move + MoveVelocity, out Fixed2 velocity);
        CodeWriter.TryRead(move + MoveInAir, out byte inAir);
        CodeWriter.TryRead(pawn + PawnFacing, out nint facing);
        CodeWriter.TryRead(facing + FacingDir, out byte dir);
        CodeWriter.TryRead(pawn + SquadSwap.PawnDamageComponent, out nint damage);
        CodeWriter.TryRead(damage + SquadSwap.DamageValueOffset, out long value);
        var location = new Fixed2();
        if (CodeWriter.TryRead(pawn + PawnTransformInterface, out nint transform) && CodeWriter.TryRead(transform + TransformGetFightPlaneSlot, out nint get) && get == s_getFightPlaneAddress)
        {
            ((delegate* unmanaged<nint, Fixed2*, Fixed2*>)get)(pawn + PawnTransformInterface, &location);
        }

        return $"0x{pawn:X} ({SquadSwap.Name(pawn)}) at {location} velocity {velocity} in air {inAir} facing {dir} damage {SquadSwap.Pct(value)} lives {lives} dead {dead} disabled {disabled} destroyed {destroyed}";
    }

    /// <summary>
    /// Match start (loading screen): the burst buff's class (loaded and rooted) and the offset of its CanBurst, read from the
    /// class's own property list (no object walk). Without them nothing about bursts runs this match (logged).
    /// </summary>
    private static void PrepareBurst(ObjectFinder finder)
    {
        if (s_burstClass == 0 || !finder.IsLive(s_burstClass))
        {
            s_burstClass = SquadSwap.LoadObject(finder, BurstBuffClassPath, asClass: true);
            if (s_burstClass != 0)
            {
                SquadSwap.Root(s_burstClass);
            }

            s_canBurstOffset = s_burstClass != 0 ? PropertyOffset(finder, s_burstClass, "CanBurst") : -1;
        }

        Log($"burst: buff class 0x{s_burstClass:X} ({SquadSwap.Name(s_burstClass)}), CanBurst at {(s_canBurstOffset >= 0 ? $"+0x{s_canBurstOffset:X}" : "NOT FOUND (no Break recharge this match)")}; "
            + $"a used burst comes back after {BreakRechargeHits} hits; "
            + (s_multi ? "rescue tag off (several humans)" : $"rescue tag {RescueDelayFrames} frames after a local human's burst"));
    }

    /// <summary>
    /// Break (Tuggernuts 2026-11-20: a burst can be used, and after it's used it comes back once that player lands 30 hits).
    /// After each fighter's FixedTick, every player (humans and bots, on every client), one <see cref="BreakFrame"/> computed
    /// from the record of the frame before (<see cref="PreviousBreak"/>) and simulation memory only:
    /// <list type="bullet">
    /// <item>A hit: the fighter's own TotalDamageDealt counter (SquadStats reads it this frame) went up since the frame before,
    /// on the same fighter. Counted while the player's burst is used.</item>
    /// <item>The burst: CanBurst true -> false on the same fighter's buff. The player's burst is used, its hit count starts at 0
    /// (and, one local human only, the rescue tag is due).</item>
    /// <item>A fighter's first record for its player (match start, a tag, a KO swap, a rollback that undid one): the player's
    /// state carries: CanBurst false on it while the burst is used.</item>
    /// <item><see cref="BreakRechargeHits"/> hits: CanBurst true again (written in the simulation, as the burst buff's own state).</item>
    /// <item>CanBurst false -> true by the game itself (a respawn reset): available again, as before.</item>
    /// </list>
    /// Rollback: a resimulated frame finds the record of the frame before it (written when that frame was last simulated,
    /// which is the state the rollback restored) and replaces its own, so hits are not counted twice and every client decides
    /// alike, as long as CanBurst and the dealt counter are rollback state (they are the game's own simulation objects).
    /// </summary>
    private static void Break(nint pawn, int index, int frame, int latest, bool rescue)
    {
        if (frame < 0)
        {
            return;
        }

        var ring = s_break[index];
        var prev = PreviousBreak(ring, frame);
        string at = $"f {frame}{(latest > frame ? " RESIM" : "")} player {index} 0x{pawn:X} ({SquadSwap.Name(pawn)})";
        bool hasDealt = SquadStats.TryDealtCounter(pawn, out double dealt);
        bool hit = hasDealt && prev.DealtPawn == pawn && dealt > prev.Dealt;
        var now = new BreakFrame
        {
            Frame = frame,
            Can = prev.Can,
            Used = prev.Used,
            Hits = prev.Hits,
            DealtPawn = hasDealt ? pawn : 0,
            Dealt = hasDealt ? dealt : 0,
        };

        if (!hasDealt)
        {
            Once($"break dealt {pawn}", $"break: {at}: its TotalDamageDealt counter is not found (yet); its hits do not count toward the Break recharge until it is");
        }

        if (now.Used && hit)
        {
            now.Hits++;
            if (now.Hits % 10 == 0 && now.Hits < BreakRechargeHits)
            {
                Log($"break: {at}: hit {now.Hits} of {BreakRechargeHits} since the burst (dealt counter {prev.Dealt:0.##} -> {dealt:0.##})");
            }
        }

        nint buff = BurstBuffOf(pawn, frame);
        if (buff == 0)
        {
            // No burst buff yet (the world buff gives a new fighter its own a few frames in): the player's state carries.
            ring[frame % RingSize] = now;
            s_breakLast[index] = frame;
            return;
        }

        now.Pawn = pawn;
        CodeWriter.TryRead(buff + s_canBurstOffset, out byte canByte);
        bool can = canByte != 0;
        if (prev.Pawn == pawn)
        {
            if (prev.Can && !can)
            {
                now.Used = true;
                now.Hits = 0;
                CodeWriter.TryRead(pawn + PawnEvade, out nint evade);
                CodeWriter.TryRead(evade + EvadeMeterValue, out long meter);
                CodeWriter.TryRead(evade + EvadePendingMeterAdjustment, out long pending);
                Log($"break: BURST at {at}; meter {Fixed(meter)} pending {Fixed(pending)}; it comes back after {BreakRechargeHits} hits"
                    + (rescue && (index is 0 or 1) ? $"; rescue tag due at f {frame + RescueDelayFrames}" : ""));
                if (rescue && (index is 0 or 1))
                {
                    s_burstFrame[index] = frame;
                    s_burstPawn[index] = pawn;
                    s_burstLogFrom = frame;
                    s_burstLogUntil = frame + BurstLogFrames;
                }
            }
            else if (!prev.Can && can)
            {
                Log($"break: {at}: CanBurst back on by the game itself (a respawn reset?){(now.Used ? $" at {now.Hits} of {BreakRechargeHits} hits" : "")}; the burst is available");
                now.Used = false;
                now.Hits = 0;
            }
        }
        else if (now.Used && can && now.Hits < BreakRechargeHits)
        {
            CodeWriter.TryWrite(buff + s_canBurstOffset, (byte)0);
            CodeWriter.TryRead(buff + s_canBurstOffset, out canByte);
            can = canByte != 0;
            Log($"break: {at} came in (burst buff 0x{buff:X}) with the player's burst used, {now.Hits} of {BreakRechargeHits} hits: CanBurst set to {can}");
        }
        else
        {
            Log($"break: {at} came in (burst buff 0x{buff:X}) with CanBurst {can}; the player's burst {(now.Used ? $"used, {now.Hits} of {BreakRechargeHits} hits" : "available")}");
        }

        // 2026-11-21, Tuggernuts: "if you only have one life, you don't get the burst back, because it's supposed to be only on
        // swap": on the player's last fighter (no partner left to tag in) a used burst never recharges.
        bool last = IsLastFighter(pawn, index);
        // 2026-11-24, Tuggernuts (asked whether an unused Break stays on the last fighter): "you already took it away right?
        // which is right": the last fighter has no Break at all, an unused one is taken away too (and a game reset of
        // CanBurst is undone). Written in the simulation, as the recharge is, so every client decides alike.
        if (last && can)
        {
            CodeWriter.TryWrite(buff + s_canBurstOffset, (byte)0);
            CodeWriter.TryRead(buff + s_canBurstOffset, out canByte);
            can = canByte != 0;
            Log($"break: {at}: the last fighter (no partner to tag in): {(now.Used ? "CanBurst back on, set" : "the unused Break taken away; CanBurst set")} to {can}");
            now.Used = true;
        }

        if (now.Used && now.Hits >= BreakRechargeHits && last)
        {
            if (now.Hits == BreakRechargeHits)
            {
                Log($"break: {at}: {now.Hits} hits, but the last fighter (no partner to tag in): the burst does not come back");
            }
        }
        else if (now.Used && now.Hits >= BreakRechargeHits)
        {
            CodeWriter.TryWrite(buff + s_canBurstOffset, (byte)1);
            CodeWriter.TryRead(buff + s_canBurstOffset, out canByte);
            can = canByte != 0;
            Log($"break: RECHARGED at {at}: {now.Hits} hits since the burst; CanBurst set to {can}");
            now.Used = false;
            now.Hits = 0;
        }

        now.Can = can;
        ring[frame % RingSize] = now;
        s_breakLast[index] = frame;
    }

    /// <summary>
    /// The Break record the frame <paramref name="frame"/> builds on: the newest record of an earlier frame (normally the frame
    /// before), never this frame's own, which may be a stale one from before a rollback (a one-frame rollback resimulates the
    /// frame number that last ticked). A fighter a tag or KO swap spawns, if it ticks in the frame it came in, so rebuilds that
    /// frame from the one before: only a hit (or burst) the old fighter made on that exact frame is not kept. None at all: the
    /// burst available, no hits.
    /// </summary>
    private static BreakFrame PreviousBreak(BreakFrame[] ring, int frame)
    {
        for (int back = 1; back < RingSize && frame - back >= 0; back++)
        {
            var entry = ring[(frame - back) % RingSize];
            if (entry.Frame == frame - back)
            {
                return entry;
            }
        }

        return new BreakFrame { Frame = -1, Can = true };
    }

    /// <summary>The newest Break record of player <paramref name="index"/> (Frame -1 when none yet).</summary>
    private static BreakFrame LatestBreak(int index)
    {
        if (index is < 0 or >= MaxPlayers || s_breakLast[index] < 0)
        {
            return new BreakFrame { Frame = -1, Can = true };
        }

        var entry = s_break[index][s_breakLast[index] % RingSize];
        return entry.Frame == s_breakLast[index] ? entry : new BreakFrame { Frame = -1, Can = true };
    }

    private static string BreakState(int index)
    {
        var b = LatestBreak(index);
        return b.Frame < 0 ? "Break: no record yet" : b.Used ? $"Break used, {b.Hits} of {BreakRechargeHits} hits" : "Break available";
    }

    /// <summary>The pawn's burst buff (ActiveBuffs, by class), found once and kept; 0 while it has none (logged at 60 frames).</summary>
    private static nint BurstBuffOf(nint pawn, int frame)
    {
        if (s_burstBuff.TryGetValue(pawn, out nint buff))
        {
            return buff;
        }

        buff = FindBuff(pawn, s_burstClass);
        if (buff != 0)
        {
            s_burstBuff[pawn] = buff;
            return buff;
        }

        if (!s_burstFirstLook.TryGetValue(pawn, out int first))
        {
            s_burstFirstLook[pawn] = frame;
        }
        else if (frame - first == 60)
        {
            Log($"burst: 0x{pawn:X} ({SquadSwap.Name(pawn)}) still has no burst buff 60 frames in (is the Tag Team world buff granting it?)");
        }

        return 0;
    }

    /// <summary>
    /// The squad slot a tag or KO swap brings in after <paramref name="slot"/>: the next one round the squad that is not
    /// <paramref name="slot"/> and not KO'd for good (<paramref name="outSlots"/>); -1 when there is none. A fighter that is not
    /// a pick (slot -1) brings in the first slot not out, as before.
    /// </summary>
    /// <summary>
    /// Whether <paramref name="pawn"/> is its player's last fighter: a tag or KO swap brought it in and no slot is left to tag in
    /// after it (its record's KO'd slots). A fighter from match start is not (its partner is benched).
    /// </summary>
    private static bool IsLastFighter(nint pawn, int index)
    {
        if (!s_pawns.TryGetValue(pawn, out var record))
        {
            return false;
        }

        return NextIn(record.Slot, SquadOf(index).Count, record.Out) < 0;
    }

    private static int NextIn(int slot, int count, IReadOnlyList<int> outSlots)
    {
        int start = slot < 0 ? -1 : slot;
        for (int k = 1; k <= count; k++)
        {
            int candidate = (start + k) % count;
            if (candidate != slot && !outSlots.Contains(candidate))
            {
                return candidate;
            }
        }

        return -1;
    }

    /// <summary>
    /// Tag Team's KO swap (Tuggernuts 2026-11-20, one life a piece), from SquadSwap's plan: <paramref name="victim"/> (the
    /// active fighter, KO'd) is out for the match, and the partner, the slot not KO'd yet (whichever is benched: pick 2 when
    /// pick 1 is active, pick 1 when the player had tagged pick 2 in), comes in for good with the damage it had when benched
    /// (none stored: never benched, its starting damage). From the victim's record (the pawn the simulation has active) and its
    /// CharacterData only, so a resimulated KO plans alike. Null when nobody is left (logged).
    /// </summary>
    internal static KoPlan? KoPartner(nint victim, int index, IReadOnlyList<SquadPicker.MatchPick> squad, string who)
    {
        s_pawns.TryGetValue(victim, out var record);
        int slot = SlotOf(victim);
        var outSlots = new List<int>(record?.Out ?? []);
        if (slot >= 0 && !outSlots.Contains(slot))
        {
            outSlots.Add(slot);
        }

        int next = squad.Count < 2 ? -1 : NextIn(slot, squad.Count, outSlots);
        var benched = record != null ? new Dictionary<int, long>(record.Benched) : [];
        if (next < 0)
        {
            Log($"KO: {who}; player {index} slot {slot}: no partner left (squad [{string.Join(", ", squad.Select(p => p.Slug))}], out: slot {string.Join(", slot ", outSlots)}); "
                + "normal respawn (with Tag Team's 2 lives a player this KO should have been the last)");
            return null;
        }

        long? damage = benched.Remove(next, out long stored) ? stored : null;
        Log($"KO: {who}; player {index} slot {slot} ({(slot >= 0 ? squad[slot].Slug : "not a pick")}) is OUT for the match; partner slot {next} ({squad[next].Slug}) "
            + $"comes in for good at {(damage is { } d ? SquadSwap.Pct(d) : "its starting damage (never benched)")}; benched before {Benched(record?.Benched ?? new Dictionary<int, long>())}; "
            + $"from here no tags for player {index}");
        return new KoPlan(slot, next, damage, benched, outSlots);
    }

    /// <summary>
    /// After SquadSwap's KO swap in a Tag Team match: the new pawn's record (its slot, the slots out, the benched damage left),
    /// fixed from here on, so the tag finds no one to tag to and the HUD drops the strip. Caches keyed by the pawn are dropped
    /// (a new object at a reused address starts clean).
    /// </summary>
    internal static void AfterKoSwap(nint gameState, nint victim, nint pawn, int index, bool bot, KoPlan plan)
    {
        var (frame, latest) = SquadSwap.Frames(gameState);
        nint input = SquadSwap.FindInputBuffer(gameState, pawn).Buffer;
        s_pawns[pawn] = new TagPawn(plan.Slot, frame, victim, input, plan.Benched, plan.Out);
        s_slotOf.Remove(pawn);
        s_burstBuff.Remove(pawn);
        s_burstFirstLook.Remove(pawn);
        if (input != 0)
        {
            s_inputOf[pawn] = input;
        }

        if (!bot && index is 0 or 1)
        {
            s_activePawn[index] = pawn;
        }

        CodeWriter.TryRead(pawn + SquadSwap.PawnDamageComponent, out nint damageComponent);
        CodeWriter.TryRead(damageComponent + SquadSwap.DamageValueOffset, out long damage);
        Log($"KO swap done: f {frame}{(latest > frame ? " RESIM" : "")} player {index}{(bot ? " (bot)" : "")} 0x{victim:X} (slot {plan.VictimSlot}) -> 0x{pawn:X} ({SquadSwap.Name(pawn)}, slot {plan.Slot}) "
            + $"damage {SquadSwap.Pct(damage)}; out: slot {string.Join(", slot ", plan.Out)}; no tags from here; {BreakState(index)}");
    }

    /// <summary>
    /// In the burst window (BurstLogFrames after a burst), one line per fighter per frame: hitstun, knockback, velocity, damage
    /// and whether it is retired, for the burster and the opponents, so the first enemy hit and the end of its hitpause can be
    /// read off the frames.
    /// </summary>
    private static void LogBurstWindow(nint component, nint pawn, string who)
    {
        CodeWriter.TryRead(component + InputGameState, out nint gameState);
        CodeWriter.TryRead(gameState + GameStateStateManager, out nint stateManager);
        if (!CodeWriter.TryRead(stateManager + StateManagerCurrentFrame, out int frame))
        {
            return;
        }

        if (frame > s_burstLogUntil)
        {
            s_burstLogUntil = -1;
            return;
        }

        CodeWriter.TryRead(pawn + PawnHitStun, out nint hitStun);
        CodeWriter.TryRead(hitStun + HitStunActive + 8, out int hitStuns);
        CodeWriter.TryRead(pawn + PawnMovement, out nint move);
        CodeWriter.TryRead(move + MoveInKnockback, out byte knockback);
        CodeWriter.TryRead(move + MoveVelocity, out Fixed2 velocity);
        CodeWriter.TryRead(pawn + SquadSwap.PawnDamageComponent, out nint damage);
        CodeWriter.TryRead(damage + SquadSwap.DamageValueOffset, out long value);
        CodeWriter.TryRead(pawn + SquadSwap.PawnAlreadyDestroyed, out byte retired);
        Log($"burst window: f {frame} (+{frame - s_burstLogFrom}) {who} 0x{pawn:X} ({SquadSwap.Name(pawn)}) hitstuns {hitStuns} knockback {knockback} velocity {velocity} damage {SquadSwap.Pct(value)} retired {retired}");
    }

    /// <summary>The pawn's active buff of exactly <paramref name="buffClass"/> (UMvsBuffComponent ActiveBuffs), or 0.</summary>
    private static nint FindBuff(nint pawn, nint buffClass)
    {
        if (buffClass == 0 || !CodeWriter.TryRead(pawn + PawnBuffs, out nint buffs) || buffs == 0
            || !CodeWriter.TryRead(buffs + BuffComponentActiveBuffs, out nint items) || !CodeWriter.TryRead(buffs + BuffComponentActiveBuffs + 8, out int count)
            || items == 0 || count is <= 0 or > 128)
        {
            return 0;
        }

        for (int i = 0; i < count; i++)
        {
            if (CodeWriter.TryRead(items + i * 8, out nint buff) && buff != 0 && CodeWriter.TryRead(buff + Mvs.ObjectClassPrivate, out nint cls) && cls == buffClass)
            {
                return buff;
            }
        }

        return 0;
    }

    /// <summary>A class's property by name (the class and its parents, through their FField lists): its offset, or -1.</summary>
    private static int PropertyOffset(ObjectFinder finder, nint uclass, string name)
    {
        for (int depth = 0; uclass != 0 && depth < 32; depth++)
        {
            finder.Memory.TryRead(uclass + Reflection.UStructChildProperties, out nint field);
            for (int guard = 0; field != 0 && guard < 1024; guard++)
            {
                if (finder.Memory.TryRead(field + Reflection.FFieldNamePrivate, out FName fieldName)
                    && string.Equals(finder.Names.ToString(fieldName), name, StringComparison.Ordinal)
                    && finder.Memory.TryRead(field + Reflection.FPropertyOffset, out int offset))
                {
                    return offset;
                }

                finder.Memory.TryRead(field + Reflection.FFieldNext, out field);
            }

            finder.Memory.TryRead(uclass + Mvs.StructSuperStruct, out uclass);
        }

        return -1;
    }

    private static string Fixed(long value) => $"{value / 4294967296.0:0.##}";

    /// <summary>
    /// The squad slot of <paramref name="pawn"/>: the tag's record, else its CharacterData's name among the picks (once per
    /// pawn, then cached); -1 when it is not one of the picks. Game thread.
    /// </summary>
    private static int SlotOf(nint pawn)
    {
        if (s_pawns.TryGetValue(pawn, out var record))
        {
            return record.Slot;
        }

        if (s_slotOf.TryGetValue(pawn, out int slot))
        {
            return slot;
        }

        CodeWriter.TryRead(pawn + Mvs.PawnPlayerIndex, out int index);
        var squad = SquadOf(index);
        CodeWriter.TryRead(pawn + Mvs.FixedCharacterGameplayPlayerData + SquadSwap.PlayerDataCharacter, out nint character);
        string characterName = SquadSwap.Name(character);
        slot = -1;
        for (int i = 0; i < squad.Count; i++)
        {
            if (string.Equals(SquadSwap.ObjectName(squad[i].AssetPath), characterName, StringComparison.OrdinalIgnoreCase))
            {
                slot = i;
                break;
            }
        }

        s_slotOf[pawn] = slot;
        return slot;
    }

    /// <summary>The game state the simulation last ticked in (0 before the match ticks), for the HUD's world context.</summary>
    internal static nint HudGameState => s_hudGameState;

    /// <summary>Milliseconds since the simulation last ticked a human's input (pause, match end, menus).</summary>
    internal static long HudIdleMs => s_hudTicked == 0 ? long.MaxValue : Environment.TickCount64 - s_hudTicked;

    /// <summary>
    /// The HUD state of player <paramref name="index"/> (0 or 1), on the game thread: false when that player does not tag in
    /// this match (a bot, or nobody seen yet) or has no usable squad. Reads only memory TagSwap already tracks; no walk.
    /// </summary>
    internal static bool TryHudSide(int index, out HudSide side)
    {
        side = default;
        var squad = SquadOf(index);
        nint pawn = index is 0 or 1 ? s_activePawn[index] : 0;
        // Every human's strip (with several, the other player's too, on their side); a bot's fighter is never s_activePawn.
        if (!s_active || pawn == 0 || squad.Count < 2)
        {
            return false;
        }

        int slot = SlotOf(pawn);
        s_pawns.TryGetValue(pawn, out var record);

        // One life a piece (2026-11-20): once the partner is KO'd there is no one to tag to, and the strip goes, as a bot's
        // (no tags, no strip).
        int partnerSlot = NextIn(slot, squad.Count, record?.Out ?? []);
        if (partnerSlot < 0)
        {
            return false;
        }

        long damage = record != null && record.Benched.TryGetValue(partnerSlot, out long stored) ? stored : 0;
        int framesIn = record != null ? s_hudFrame - record.SpawnFrame : int.MaxValue;
        CodeWriter.TryRead(pawn + Mvs.PawnIsDead, out byte dead);
        side = new HudSide(pawn, slot, partnerSlot, squad[partnerSlot].Fighter, damage, framesIn, framesIn >= CooldownFrames && dead == 0, !LatestBreak(index).Used);
        return true;
    }

    /// <summary>
    /// Player <paramref name="index"/>'s squad this match: the frozen one (SquadSwap, by player index; with one human and no
    /// frozen squads, SquadSwap holds the local picks), else, with one human, the local picks (default skins); empty when
    /// there is none.
    /// </summary>
    private static IReadOnlyList<SquadPicker.MatchPick> SquadOf(int index) =>
        SquadSwap.SquadOf(index) ?? (s_multi ? [] : [.. SquadPicker.Squad.Select(f => new SquadPicker.MatchPick(f.Slug, f.AssetPath, null))]);

    /// <summary>
    /// The fighter actors alive in memory: all, disabled (+0x30), retired (AlreadyDestroyed) and pending kill. An object walk
    /// (~200 ms): match start only, never on the tag path or per frame.
    /// </summary>
    private static string Fighters()
    {
        if (s_finder is not { } finder || s_fighterClass == 0)
        {
            return "fighter actors: unknown";
        }

        int all = 0, disabled = 0, destroyed = 0, dying = 0;
        foreach (nint actor in finder.FindInstancesOfClass(s_fighterClass))
        {
            all++;
            if (CodeWriter.TryRead(actor + SquadSwap.ObjectPfgDisabled, out byte d) && d != 0)
            {
                disabled++;
            }

            if (CodeWriter.TryRead(actor + SquadSwap.PawnAlreadyDestroyed, out byte x) && x != 0)
            {
                destroyed++;
            }

            if (CodeWriter.TryRead(actor + 8, out uint flags) && (flags & 0x60000000) != 0)
            {
                dying++;
            }
        }

        return $"fighter actors {all} (disabled {disabled}, AlreadyDestroyed {destroyed}, pending kill {dying}; spawned by tags {s_pawns.Count})";
    }

    private static string Benched(IReadOnlyDictionary<int, long> benched) =>
        benched.Count == 0 ? "none" : string.Join(", ", benched.OrderBy(b => b.Key).Select(b => $"slot {b.Key} {SquadSwap.Pct(b.Value)}"));

    private static void Once(string key, string line)
    {
        if (s_once.Count < 256 && s_once.Add(key))
        {
            Log(line);
        }
    }

    private static void Log(string line) => s_log?.Info($"[Tag] {line}");

    /// <summary>FPfgFixedVector2D: two FPfgFixedPoint (32.32).</summary>
    private struct Fixed2
    {
        public long X;
        public long Y;

        public override readonly string ToString() => $"({X / 4294967296.0:0.##}, {Y / 4294967296.0:0.##})";
    }
}
