using System.Runtime.InteropServices;
using OpenVersus.Game;
using OpenVersus.Hooking;
using OpenVersus.Memory;
using Microsoft.Extensions.Logging;

namespace OpenVersus.Hooks;

/// <summary>
/// SQUAD FIGHT (2026-10-29): in a match whose world buffs
/// include <see cref="WorldBuff"/>, each KO of the local player swaps in the next fighter of their squad (the pregame
/// picks, <see cref="SquadPicker.Squad"/>). Steam's and Epic's builds (the RVAs are
/// each build's, each checked at <see cref="Apply"/>). Two halves, as the research recommends (scratchpad
/// squad-swap-research.md, sections 0, 2, 3 and 5):
/// <list type="bullet">
/// <item>Hook A, <see cref="Respawn"/>, from StockRulesHooks' AMvsGameModeBase::Respawn hook: the victim is retired the
/// engine's own way (0 lives, then the original Respawn: DestroySpawnedActor, disabled at the end of the frame), and
/// the next fighter is spawned and set up for the same player index with the calls SpawnPawns makes at match start
/// (SpawnPlayerPawn, FGameplayPlayerData::operator=, SetupPlayerInput, RegisterNewPawn, ApplyVariant), then placed by the
/// original Respawn with the victim's lives. Decided from the victim's CharacterData and player index and the match's
/// frozen squads, so a rollback's resimulation decides alike.</item>
/// <item>ONLINE SQUAD TEST (2026-10-30): every human, local or remote, is swapped on every client. The squads are frozen by
/// the server for the match and fetched before SpawnPawns (<see cref="FirstPick"/>), keyed by the match's player index;
/// each human starts on pick 1. Rollback: Respawn runs in the simulation (its timer is rollback state), so a resimulated KO
/// runs the swap again; the rollback restore itself undoes a swap that is rolled back (it re-enables the victim, disabled
/// in that frame, and soft-destroys the pawn created in it: the state manager's per-frame created/disabled maps,
/// 0x012420D0), and Hook B binds the surviving pawn's input again after either disable. A swap therefore leaves no state
/// of its own outside the simulation. Each KO logs a "[SquadSwap] SYNC" line to diff between the two clients.</item>
/// <item>Hook B, <see cref="AfterDisable"/>, from this class's DisableTrackedObject entry hook: the old pawn's disable clears
/// the netcode input of its player index, which by then is the new pawn's; the new pawn's input is registered again,
/// as ReEnableTrackedObject does.</item>
/// </list>
/// Every step logs a "[SquadSwap]" line, so one game test shows where it fails.
/// </summary>
public static unsafe class SquadSwap
{
    /// <summary>The world buff that turns the swap on for a match.</summary>
    public const string WorldBuff = "ovs_squad_fight";

    // Steam RVAs (research section 0), each with the bytes it starts with there (checked at Apply), and the Epic Games Store
    // build's (2026-11-24, Tuggernuts: "surely it's the same game, so I think we need to port it to Epic"): each found from
    // the Steam one through the code around it (an exact match with call targets and RIP displacements as wildcards, or the
    // call SpawnPawns makes at the same place in both builds), its instructions compared. Where Epic's compiler laid a
    // function out differently its own start bytes are below; the struct offsets every function uses are the same.
    internal static uint SpawnPlayerPawnRva => ForBuild(0x02989070, 0x0293C3F0);      // AMvsGameState::SpawnPlayerPawn, GameState vtable +0x798
    internal static uint RegisterNewPawnRva => ForBuild(0x02988D50, 0x029392B0);      // AMvsGameState::RegisterNewPawn, GameState vtable +0x7A8
    private static uint PlayerDataAssignRva => ForBuild(0x02366260, 0x02354400);     // FGameplayPlayerData::operator=(this, const other&)
    private static uint SetupPlayerInputRva => ForBuild(0x012671E0, 0x0121E930);     // APfgFixedGameStateBase::SetupPlayerInput
    private static uint ApplyVariantRva => ForBuild(0x02962500, 0x028DAAE0);         // UMvsVariantComponent::ApplyVariant(this, USkinData*)
    private static uint VariantComponentClassRva => ForBuild(0x0246EDA0, 0x0245CEC0); // UMvsVariantComponent::StaticClass (SpawnPawns 0x02989B36)
    private const uint RegisterInputBufferRva = 0x0125D520;  // UPfgNetcodeSession::RegisterInputBuffer(this, iface*), Steam only
    // Epic inlines RegisterInputBuffer into its callers (SetupPlayerInput 0x0121EA8C-0x0121EAB8): the interface's player index
    // (its vtable +0x40), the session's player entry for it, found or added (Steam 0x0125DEC0, Epic 0x01212170), and the
    // interface stored at the entry's +0x20. RegisterInputBuffer does those three on Epic.
    private const uint EpicSessionPlayerForRva = 0x01212170;
    private static readonly byte[] s_epicSessionPlayerForStart = [0x40, 0x53, 0x57, 0x48, 0x83, 0xEC, 0x68, 0x48, 0x8D, 0xB9, 0x10, 0x06, 0x00, 0x00];
    private const int InputInterfacePlayerIndexSlot = 0x40;
    private static delegate* unmanaged<nint, int, nint> s_sessionPlayerFor;
    private static uint GetRegisteredPawnByPlayerIndexRva => ForBuild(0x01265990, 0x01212E50); // APfgFixedGameStateBase::GetRegisteredPawnByPlayerIndex(GS, int)
    // APfgFixedGameStateBase::DisableTrackedObject(GS, obj), entry hooked for Hook B. mov [rsp+18h], rbx; push rbp; push rsi; push rdi
    private static uint DisableTrackedObjectRva => ForBuild(0x01264F30, 0x0120EEB0);
    // Epic: mov [rsp+10h], rdx; push rbp; push r15 (the same function, laid out differently: SetupBotController's thunk
    // 0x0121F260 jumps to it as Steam's 0x01267510 jumps to 0x01264F30).
    private static byte[] s_disablePrologue => ForBuild([0x48, 0x89, 0x5C, 0x24, 0x18, 0x55, 0x56, 0x57], [0x48, 0x89, 0x54, 0x24, 0x10, 0x55, 0x41, 0x57]);
    // The pawn's transform interface (pawn+0x328) vtable +0x70: GetFightPlaneLocation(this, FPfgFixedVector2D* out) -> out,
    // read for the SYNC lines' position.
    private static uint GetFightPlaneLocationRva => ForBuild(0x011E8F60, 0x011D8110);
    private static readonly byte[] s_getFightPlaneStart = [0x40, 0x53, 0x48, 0x83, 0xEC, 0x20, 0x48, 0x83, 0x79, 0x38, 0x00, 0x48, 0x8B, 0xDA];
    private const int PawnTransformInterface = 0x328;
    private const int TransformGetFightPlaneSlot = 0x70;
    private static readonly byte[] s_spawnPlayerPawnStart = [0x4C, 0x8B, 0xDC, 0x49, 0x89, 0x5B, 0x08, 0x49, 0x89, 0x6B, 0x18, 0x49, 0x89, 0x73, 0x20, 0x57];
    private static readonly byte[] s_registerNewPawnStart = [0x48, 0x89, 0x5C, 0x24, 0x08, 0x57, 0x48, 0x83, 0xEC, 0x20, 0x48, 0x8B, 0xFA, 0x48, 0x8B, 0xD9];
    private static readonly byte[] s_playerDataAssignStart = [0x48, 0x89, 0x5C, 0x24, 0x10, 0x48, 0x89, 0x6C, 0x24, 0x18, 0x56, 0x57, 0x41, 0x57, 0x48, 0x83];
    private static byte[] s_setupPlayerInputStart => ForBuild([0x48, 0x85, 0xD2, 0x0F, 0x84, 0x21, 0x02, 0x00, 0x00, 0x4C, 0x89, 0x4C, 0x24, 0x20, 0x56, 0x57],
        [0x48, 0x85, 0xD2, 0x0F, 0x84, 0x2F, 0x02, 0x00, 0x00, 0x4C, 0x89, 0x4C, 0x24, 0x20, 0x56, 0x57]);
    private static byte[] s_applyVariantStart => ForBuild([0x48, 0x89, 0x4C, 0x24, 0x08, 0x55, 0x53, 0x57, 0x41, 0x54, 0x41, 0x55, 0x48, 0x8D, 0x6C, 0x24],
        [0x48, 0x89, 0x4C, 0x24, 0x08, 0x55, 0x53, 0x57, 0x41, 0x54, 0x41, 0x57, 0x48, 0x8D, 0x6C, 0x24]);
    private static readonly byte[] s_variantComponentClassStart = [0x4C, 0x8B, 0xDC, 0x48, 0x83, 0xEC, 0x78, 0x48, 0x8B, 0x05];
    private static readonly byte[] s_registerInputBufferStart = [0x48, 0x85, 0xD2, 0x74, 0x31, 0x48, 0x89, 0x5C, 0x24, 0x08, 0x57, 0x48, 0x83, 0xEC, 0x20];
    // Round 7 (bots swap too): APfgFixedGameStateBase::SetupBotController(GS, pawn, int difficultyMin, int difficultyMax,
    // const TSoftObjectPtr<UBehaviorTree>* override, bool registerInput, TFunction* configure), what SpawnPawns calls for a bot
    // (0x02989A59) while GS+0x571 (bAreBotsEnabled) is set: input buffer mode 3, NetcodeSession.RegisterInputBuffer, the AI
    // controller spawned and its brain. The last argument is SpawnPawns' lambda that hands the AI the player data's
    // BotBehaviorParams; an empty one ({null, 0}) is skipped by the callee (0x01267015) and freed by nobody.
    private static uint SetupBotControllerRva => ForBuild(0x01266C80, 0x0121E300);
    private static byte[] s_setupBotControllerStart => ForBuild([0x40, 0x55, 0x56, 0x57, 0x41, 0x55, 0x41, 0x57, 0x48, 0x8D, 0x6C, 0x24, 0x90],
        [0x40, 0x55, 0x56, 0x57, 0x41, 0x55, 0x48, 0x8D, 0xAC, 0x24, 0x78, 0xFF, 0xFF, 0xFF]);
    private const int GameStateBotsEnabled = 0x571;           // APfgFixedGameStateBase::bAreBotsEnabled (SpawnPawns 0x02989981)
    private const int PlayerDataBotDifficultyMin = 0xD8, PlayerDataBotDifficultyMax = 0xDC, PlayerDataBehaviorTreeOverride = 0xA8;
    private static delegate* unmanaged<nint, nint, int, int, nint, byte, nint, void> s_setupBotController;
    // AMvsGameState::SpawnPawns(this, bool bLocalPlay), the implementation (research section 1): hooked so the squad's first
    // pick is the fighter the match starts with. Prologue: mov [rsp+10h],dl; push rbp; push rbx; push rdi (Epic: push rsi
    // where Steam pushes rdi).
    private static uint SpawnPawnsRva => ForBuild(0x029896E0, 0x0293CB30);
    private static byte[] s_spawnPawnsPrologue => ForBuild([0x88, 0x54, 0x24, 0x10, 0x55, 0x53, 0x57], [0x88, 0x54, 0x24, 0x10, 0x55, 0x53, 0x56]);
    private const int GameplayConfigPlayers = 0x70;          // UMvsGameplayConfig::Players, TArray<FGameplayPlayerData>
    private const int GameplayPlayerDataSize = 0x158;

    // ONLINE SQUAD TEST (2026-10-30): the rest of SpawnPawns' per-player setup after ApplyVariant (0x02989B59-0x02989C96), run
    // on a swapped-in fighter as on a match-start one, from its own player data (the victim's, the same on every client).
    private static uint ArmorSetupRva => ForBuild(0x026213C0, 0x028CAB30);           // on the pawn's armor component (class 0x022D8D30), (this)
    private static uint SetTauntsRva => ForBuild(0x02649370, 0x028FFDF0);            // UMvsTauntComponent (class 0x02457BA0), (this, const TArray<UTauntData*>*)
    private static uint ApplyPerksRva => ForBuild(0x02989E30, 0x0293D290);           // AMvsGameState::ApplyPerks(GS, pawn, const TArray<perk>*, bool teammate, bool localPlay)
    private static uint ApplyPlayerBuffsRva => ForBuild(0x0298A2A0, 0x0293D700);     // (GS, pawn, const FGameplayPlayerData*): the player's meta buffs
    private static uint ApplyGemsRva => ForBuild(0x02989190, 0x0293C510);            // (GS, pawn, const TArray<FMvsGemSlotData>*, config + 0x120)
    private static uint SetRingoutVfxRva => ForBuild(0x02648EB0, 0x028FF930);        // UMvsRingoutComponent (class 0x024327B0), (this, URingOutVfxData*)
    private static uint ArmorComponentClassRva => ForBuild(0x022D8D30, 0x022C6EC0);
    private static uint TauntComponentClassRva => ForBuild(0x02457BA0, 0x02445CC0);
    private static uint RingoutComponentClassRva => ForBuild(0x024327B0, 0x024208A0);
    private static readonly byte[] s_armorSetupStart = [0x40, 0x55, 0x48, 0x83, 0xEC, 0x70, 0x83, 0xB9, 0x10, 0x03, 0x00, 0x00, 0x00, 0x48, 0x8B, 0xE9];
    private static readonly byte[] s_setTauntsStart = [0x48, 0x89, 0x74, 0x24, 0x20, 0x41, 0x56, 0x48, 0x83, 0xEC, 0x20, 0x48, 0x8B, 0x81, 0xA8, 0x00];
    private static readonly byte[] s_applyPerksStart = [0x44, 0x88, 0x4C, 0x24, 0x20, 0x55, 0x53, 0x56, 0x57, 0x41, 0x54, 0x41, 0x55, 0x48, 0x8D, 0x6C];
    private static readonly byte[] s_applyPlayerBuffsStart = [0x40, 0x55, 0x53, 0x57, 0x41, 0x54, 0x41, 0x55, 0x48, 0x8D, 0x6C, 0x24, 0xC9, 0x48, 0x81, 0xEC];
    private static readonly byte[] s_applyGemsStart = [0x4C, 0x89, 0x4C, 0x24, 0x20, 0x48, 0x89, 0x54, 0x24, 0x10, 0x55, 0x53, 0x56, 0x57, 0x41, 0x56];
    private static readonly byte[] s_setRingoutVfxStart = [0x48, 0x89, 0x4C, 0x24, 0x08, 0x55, 0x41, 0x55, 0x48, 0x8D, 0x6C, 0x24, 0xB1, 0x48, 0x81, 0xEC];
    // The three component classes' StaticClass (each: mov r11,rsp; sub rsp,78h; mov rax,[rip+..]; then the cached class).
    private static readonly byte[] s_staticClassStart = [0x4C, 0x8B, 0xDC, 0x48, 0x83, 0xEC, 0x78, 0x48, 0x8B, 0x05];
    private const int PlayerDataRingOutVfx = 0x50;
    private const int PlayerDataTaunts = 0x58;
    private const int PlayerDataPerks = 0x68;
    private const int PlayerDataGems = 0x118;
    private const int GameplayConfigGemData = 0x120;          // what SpawnPawns passes ApplyGems as its fourth argument (0x02989BEA)
    private const int GameStateRollbackStateManager = 0x390;
    private const int StateManagerCurrentFrame = 0x420;
    private const int StateManagerLatestFrame = 0x424;        // past the current frame while resimulating
    // UMvsInputComponent (the input buffer): its 600-entry input ring (TArray<uint32>, frame % 600) and last polled frame.
    private const int InputRing = 0x120;
    private const int InputLastPolledFrame = 0x140;
    private const int RingSize = 600;
    /// <summary>AMvsFixedCharacter's UMvsDamageComponent.</summary>
    internal const int PawnDamageComponent = 0x4B8;
    /// <summary>UMvsDamageComponent's damage, FPfgFixedPoint 32.32.</summary>
    internal const int DamageValueOffset = 0xE8;
    // Netcode session players: TArray at +0x610, 0x28 each, the player index at +0 and the input interface at +0x20.
    private const int SessionPlayers = 0x610;
    private const int SessionPlayerStride = 0x28;
    private const int SessionPlayerInput = 0x20;

    private static delegate* unmanaged<nint, void> s_armorSetup;
    private static delegate* unmanaged<nint, nint, void> s_setTaunts;
    private static delegate* unmanaged<nint, nint, nint, byte, byte, void> s_applyPerks;
    private static delegate* unmanaged<nint, nint, nint, void> s_applyPlayerBuffs;
    private static delegate* unmanaged<nint, nint, nint, nint, void> s_applyGems;
    private static delegate* unmanaged<nint, nint, void> s_setRingoutVfx;
    private static delegate* unmanaged<nint> s_armorComponentClass;
    private static delegate* unmanaged<nint> s_tauntComponentClass;
    private static delegate* unmanaged<nint> s_ringoutComponentClass;

    // ONLINE SQUAD TEST: this match's squads by player index, fixed before SpawnPawns (the frozen squads from the server, the
    // same on every client; or, one human without them, the local picks), the server's hash of them, the gameplay config, and
    // SpawnPawns' bLocalPlay (ApplyPerks takes it). Game thread.
    private static Dictionary<int, IReadOnlyList<SquadPicker.MatchPick>> s_squads = [];
    private static string s_squadsHash = "none";
    private static nint s_config;
    private static byte s_localPlay;
    private static GameFunction? s_frameChecksum;
    private static GameFunction? s_desyncFrame;
    private static readonly TimeSpan MatchSquadsWait = TimeSpan.FromSeconds(12);

    // Vtable slots SpawnPawns calls (0x029898AB, 0x02989B1A, 0x02989B41).
    internal const int GameStateSpawnPlayerPawnSlot = 0x798;
    internal const int GameStateRegisterNewPawnSlot = 0x7A8;
    private const int ActorFindComponentByClassSlot = 0x6B0;

    // Layouts (research section 0; the disassembly where quoted).
    private const int GameModeGameState = 0x4F0;
    private const int GameModeGameEndHandler = 0x3B0;         // Respawn 0x02966FF7: no respawn once its +0xE0 is set
    private const int GameEndHandlerEnded = 0xE0;
    internal const int GameStateNetcodeSession = 0x4A0;
    private const int GameStatePlayerInputBuffers = 0x548;    // TArray<TScriptInterface>, {object, interface} each
    private const int GameStateDeferredDisable = 0x575;
    private const int GameStateLocalPlay = 0x531;             // SetupPlayerInput 0x012672A0: every pawn local while set
    private const int InputBufferSetModeSlot = 0x70;          // IPfgRollbackInputBufferInterface vtable: SetMode(uint8)
    private const byte BotInputMode = 3;                      // SetupBotController 0x01266D69 (1 local, 2 remote)
    internal const int ObjectPfgDisabled = 0x30;
    private const int ComponentOwner = 0xA0;                  // ApplyVariant 0x02962518 reads its owner here
    internal const int PawnIsLocalPlayer = 0x351;
    internal const int PawnAlreadyDestroyed = 0x3E0;           // DestroySpawnedActor 0x011F0227
    private const int FixedCharacterVariantComponent = 0x488;
    internal const int PlayerDataCharacter = 0x30;
    internal const int PlayerDataSkin = 0x38;
    internal const int PlayerDataIsBot = 0xA0;
    private const int PlayerDataInputPreferences = 0xEB;      // the byte SpawnPawns passes (0x02989A9C)
    private const int PlayerDataLocalControllerId = 0xF0;
    private const int PlayerDataInputMappingContext = 0xF8;
    private const int PlayerDataForceFeedbackOverride = 0x100;
    internal const int CharacterDataNetcodeCharacter = 0x218;  // TSoftClassPtr NewNetcodeBaseCharacter, 0x30 bytes
    internal const int SoftPtrSize = 0x30;
    internal const int SoftPtrSubPathString = 0x20;            // the FString SpawnPlayerPawn frees (0x0298914A)

    private const int CharacterDataDefaultSkin = 0x1D8;        // TSoftObjectPtr<USkinData> DefaultSkin, 0x30 bytes
    private const int SoftPtrAssetPath = 0x10;                // FTopLevelAssetPath, the two names a soft pointer resolves by
    private const int SoftPtrAssetPathSize = 0x10;

    private static delegate* unmanaged<nint, nint, byte, int, int, nint> s_spawnPlayerPawn;
    private static delegate* unmanaged<nint, nint, void> s_registerNewPawn;
    private static delegate* unmanaged<nint, nint, nint> s_assignPlayerData;
    private static delegate* unmanaged<nint, nint, int, nint, byte, byte, void> s_setupPlayerInput;
    private static delegate* unmanaged<nint, nint, void> s_applyVariant;
    private static delegate* unmanaged<nint> s_variantComponentClass;
    private static delegate* unmanaged<nint, nint, void> s_registerInputBuffer;
    private static delegate* unmanaged<nint, int, nint> s_registeredByIndex;
    private static delegate* unmanaged<nint, byte, void> s_spawnPawns;
    private static delegate* unmanaged<nint, nint, void> s_disable;
    private static nint s_getFightPlaneAddress;
    // StockRulesHooks' gateways to the original Respawn and SetRespawnsRemaining, handed over by Respawn.
    private static delegate* unmanaged<nint, nint, void> s_respawn;
    private static delegate* unmanaged<nint, int, void> s_setRespawns;
    private static nint s_spawnPlayerPawnAddress;
    private static nint s_registerNewPawnAddress;

    private static ILogger? s_log;
    private static ObjectFinder? s_finder;
    private static bool s_ready;
    // KismetSystemLibrary's class default object, found once (a walk) and kept: LoadObject/LoadSoft/LoadClass call through it.
    private static nint s_kismet;
    // The asset paths LoadObject passes as FString, one allocation each for the process (the engine copies what it keeps).
    private static readonly Dictionary<string, nint> s_pathChars = new(StringComparer.Ordinal);
    // GC rooting: checked once against a native class (always in the root set); null until checked.
    private static bool? s_rootSetOk;
    // The KO swap's per-step timing (from the plan's load to the placement).
    private static SwapTimer? s_koTimer;
    private static readonly HashSet<nint> s_rooted = [];
    // This match's: whether the swap is on and the match type. Set at match start (StartMatch), the same on every peer.
    private static bool s_on;
    private static GameImage? s_image;
    private static int s_matchType;

    /// <summary>Whether this match swaps fighters (Hook B runs only then).</summary>
    public static bool On => s_on;

    /// <summary>
    /// Whether a KO runs the swap (StockRulesHooks' Respawn hook asks): Squad Fight, or (2026-11-20, Tuggernuts: "one life a
    /// piece. when your person dies, they are out and youre stuck with the other person") Tag Team, whose KO brings the
    /// partner in for good (<see cref="TagSwap.KoPartner"/>).
    /// </summary>
    internal static bool KoSwaps => s_on || TagSwap.Active;

    // Tag Team's KO rules: only without Squad Fight's world buff, so a Squad Fight match swaps exactly as before.
    private static bool TagTeamKo => !s_on && TagSwap.Active;

    // Tag Team (2026-11-20): the pawns a Tag Team KO swap retired or spawned this match, whose disables get Hook B as Squad
    // Fight's do (a tag's own disables stay TagSwap's). Game thread.
    private static readonly HashSet<nint> s_tagKoPawns = [];

    /// <summary>Tag Team (2026-11-20): whether Apply found every function (TagSwap's tags reuse them).</summary>
    internal static bool Ready => s_ready;

    /// <summary>The object finder, for SquadStats.</summary>
    internal static ObjectFinder? Finder => s_finder;

    /// <summary>The game image (set in Apply), for SwapFx's reflected calls.</summary>
    internal static GameImage? Image => s_image;

    /// <summary>The object finder the squad's fighters are found through.</summary>
    public static void Attach(ObjectFinder finder) => s_finder = finder;

    /// <summary>The Steam or the Epic Games Store value, by the build this game runs (chosen before any hook is applied).</summary>
    internal static uint ForBuild(uint steam, uint epic) => GameBuild.Current.IsEpic ? epic : steam;

    /// <summary>The Steam or the Epic Games Store start bytes, by the build this game runs.</summary>
    internal static byte[] ForBuild(byte[] steam, byte[] epic) => GameBuild.Current.IsEpic ? epic : steam;

    /// <summary>Checks that every function the swap calls starts where and as the research found (Steam's and Epic's builds).</summary>
    public static bool Apply(HookContext c)
    {
        s_log = c.Log;
        var image = c.Image;
        s_image = image;
        CodeWriter.Expect(image.Address(SpawnPlayerPawnRva), s_spawnPlayerPawnStart);
        CodeWriter.Expect(image.Address(RegisterNewPawnRva), s_registerNewPawnStart);
        CodeWriter.Expect(image.Address(PlayerDataAssignRva), s_playerDataAssignStart);
        CodeWriter.Expect(image.Address(SetupPlayerInputRva), s_setupPlayerInputStart);
        CodeWriter.Expect(image.Address(ApplyVariantRva), s_applyVariantStart);
        CodeWriter.Expect(image.Address(VariantComponentClassRva), s_variantComponentClassStart);
        if (GameBuild.Current.IsEpic)
        {
            CodeWriter.Expect(image.Address(EpicSessionPlayerForRva), s_epicSessionPlayerForStart);
            s_sessionPlayerFor = (delegate* unmanaged<nint, int, nint>)image.Address(EpicSessionPlayerForRva);
        }
        else
        {
            CodeWriter.Expect(image.Address(RegisterInputBufferRva), s_registerInputBufferStart);
            s_registerInputBuffer = (delegate* unmanaged<nint, nint, void>)image.Address(RegisterInputBufferRva);
        }

        CodeWriter.Expect(image.Address(SetupBotControllerRva), s_setupBotControllerStart);
        CodeWriter.Expect(image.Address(GetFightPlaneLocationRva), s_getFightPlaneStart);

        s_spawnPlayerPawnAddress = image.Address(SpawnPlayerPawnRva);
        s_registerNewPawnAddress = image.Address(RegisterNewPawnRva);
        s_spawnPlayerPawn = (delegate* unmanaged<nint, nint, byte, int, int, nint>)s_spawnPlayerPawnAddress;
        s_registerNewPawn = (delegate* unmanaged<nint, nint, void>)s_registerNewPawnAddress;
        s_assignPlayerData = (delegate* unmanaged<nint, nint, nint>)image.Address(PlayerDataAssignRva);
        s_setupPlayerInput = (delegate* unmanaged<nint, nint, int, nint, byte, byte, void>)image.Address(SetupPlayerInputRva);
        s_applyVariant = (delegate* unmanaged<nint, nint, void>)image.Address(ApplyVariantRva);
        s_variantComponentClass = (delegate* unmanaged<nint>)image.Address(VariantComponentClassRva);
        s_setupBotController = (delegate* unmanaged<nint, nint, int, int, nint, byte, nint, void>)image.Address(SetupBotControllerRva);
        s_registeredByIndex = (delegate* unmanaged<nint, int, nint>)image.Address(GetRegisteredPawnByPlayerIndexRva);
        s_getFightPlaneAddress = image.Address(GetFightPlaneLocationRva);
        // ONLINE SQUAD TEST: SpawnPawns' setup after ApplyVariant, for swapped-in fighters.
        CodeWriter.Expect(image.Address(ArmorSetupRva), s_armorSetupStart);
        CodeWriter.Expect(image.Address(SetTauntsRva), s_setTauntsStart);
        CodeWriter.Expect(image.Address(ApplyPerksRva), s_applyPerksStart);
        CodeWriter.Expect(image.Address(ApplyPlayerBuffsRva), s_applyPlayerBuffsStart);
        CodeWriter.Expect(image.Address(ApplyGemsRva), s_applyGemsStart);
        CodeWriter.Expect(image.Address(SetRingoutVfxRva), s_setRingoutVfxStart);
        CodeWriter.Expect(image.Address(ArmorComponentClassRva), s_staticClassStart);
        CodeWriter.Expect(image.Address(TauntComponentClassRva), s_staticClassStart);
        CodeWriter.Expect(image.Address(RingoutComponentClassRva), s_staticClassStart);
        s_armorSetup = (delegate* unmanaged<nint, void>)image.Address(ArmorSetupRva);
        s_setTaunts = (delegate* unmanaged<nint, nint, void>)image.Address(SetTauntsRva);
        s_applyPerks = (delegate* unmanaged<nint, nint, nint, byte, byte, void>)image.Address(ApplyPerksRva);
        s_applyPlayerBuffs = (delegate* unmanaged<nint, nint, nint, void>)image.Address(ApplyPlayerBuffsRva);
        s_applyGems = (delegate* unmanaged<nint, nint, nint, nint, void>)image.Address(ApplyGemsRva);
        s_setRingoutVfx = (delegate* unmanaged<nint, nint, void>)image.Address(SetRingoutVfxRva);
        s_armorComponentClass = (delegate* unmanaged<nint>)image.Address(ArmorComponentClassRva);
        s_tauntComponentClass = (delegate* unmanaged<nint>)image.Address(TauntComponentClassRva);
        s_ringoutComponentClass = (delegate* unmanaged<nint>)image.Address(RingoutComponentClassRva);
        // Hook B first: SpawnPawns' hook puts pick 1 in, so it goes in last, once everything else is in place.
        s_disable = (delegate* unmanaged<nint, nint, void>)EntryHook.Install(image.Address(DisableTrackedObjectRva), s_disablePrologue,
            (nint)(delegate* unmanaged<nint, nint, void>)&DisableTrackedObject);
        s_spawnPawns = (delegate* unmanaged<nint, byte, void>)EntryHook.Install(image.Address(SpawnPawnsRva), s_spawnPawnsPrologue,
            (nint)(delegate* unmanaged<nint, byte, void>)&SpawnPawns);
        s_ready = true;
        c.Log.Info($"[SquadSwap] {GameBuild.Current.Name} build: each KO of a human swaps in the next fighter of their squad (the match's frozen squads, every player's, on every client) in matches with world buff {WorldBuff}");
        return true;
    }

    /// <summary>
    /// A new match (from StockRulesHooks' first RegisterCharacter of a game mode): the swap is on when its world buffs have
    /// <see cref="WorldBuff"/>. The squad itself is read at each KO (<see cref="SquadPicker.Squad"/>).
    /// </summary>
    public static void StartMatch(ObjectFinder finder, MatchSettings? settings)
    {
        s_on = false;
        s_tagKoPawns.Clear();
        MatchPointHooks.StartMatch();   // 2026-11-20: the match point announcer's per-match state (every match)
        // Every match's (2026-11-20): BindInput reads it for Tag Team's tags and KO swaps too.
        s_matchType = settings?.MatchType ?? 0;
        SquadStats.StartMatch(settings); // the post-game stats and the HUD's KO marks: every match (tracked in Squad Fight and Tag Team)
        if (!s_ready || settings == null || !settings.HasWorldBuff(WorldBuff))
        {
            return;
        }

        s_on = true;
        s_log?.Info($"[SquadSwap] match start: on (match type {s_matchType}); squads (hash {s_squadsHash}) {Squads()}"
            + (s_squads.Count == 0 ? "; no squads, every respawn stays normal" : ""));
    }

    /// <summary>ONLINE SQUAD TEST: this match's squad of player <paramref name="playerIndex"/> (null: none, normal respawns).</summary>
    internal static IReadOnlyList<SquadPicker.MatchPick>? SquadOf(int playerIndex) =>
        s_squads.TryGetValue(playerIndex, out var squad) && squad.Count > 0 ? squad : null;

    /// <summary>ONLINE SQUAD TEST: <see cref="SquadOf"/> as roster fighters (for the HUDs and the stats).</summary>
    internal static IReadOnlyList<SquadPicker.Fighter>? FightersOf(int playerIndex) =>
        SquadOf(playerIndex) is { } squad ? [.. squad.Select(p => p.Fighter)] : null;

    // SQUAD EOG TEST (2026-10-30): each squad's account id, by player index, as matched at spawn (display only).
    private static Dictionary<int, string> s_squadAccounts = [];

    /// <summary>
    /// SQUAD EOG TEST: the last match's frozen squad of the player with account id <paramref name="accountId"/> (kept after
    /// the match until the next one spawns), or null. For the post-match scene only, never for a swap decision.
    /// </summary>
    internal static IReadOnlyList<SquadPicker.Fighter>? FightersOfAccount(string accountId) =>
        accountId.Length == 0 ? null
            : s_squadAccounts.Where(a => string.Equals(a.Value, accountId, StringComparison.OrdinalIgnoreCase)).Select(a => FightersOf(a.Key)).FirstOrDefault(f => f != null);

    private static nint s_spawnGameState;

    /// <summary>
    /// The game state of the last SpawnPawns (the match's simulation game state, kept after it), 0 before any. For logs and
    /// presentation (MatchPointHooks' frame), never for a swap decision.
    /// </summary>
    internal static nint MatchGameState => s_spawnGameState;

    /// <summary>
    /// ONLINE SQUAD TEST: the local player's index (the netcode session's, as SetupPlayerInput tells local from remote) in the
    /// game state of the last SpawnPawns; -1 when unreadable. For the HUDs only, never for a swap decision.
    /// </summary>
    internal static int LocalPlayerIndex =>
        s_spawnGameState != 0 && CodeWriter.TryRead(s_spawnGameState + GameStateNetcodeSession, out nint session) && session != 0
            && CodeWriter.TryRead(session + Mvs.SessionPlayerIndex, out int index) ? index : -1;

    private static string Squads() =>
        s_squads.Count == 0 ? "[]" : string.Join("; ", s_squads.OrderBy(s => s.Key).Select(s => $"player {s.Key} [{string.Join(", ", s.Value.Select(p => p.Slug))}]"));

    [UnmanagedCallersOnly]
    private static void SpawnPawns(nint gameState, byte localPlay)
    {
        s_localPlay = localPlay;
        s_spawnGameState = gameState;
        HookGuard.Run("SquadSwapFirstPick", 0, static _ => FirstPick());
        s_spawnPawns(gameState, localPlay);
    }

    /// <summary>
    /// Before SpawnPawns, in a Squad Fight match: every human's squad fixed for the match (ONLINE SQUAD TEST,
    /// 2026-10-30): the server's frozen squads (<see cref="SquadPicker.TakeMatchSquads"/>, waited for on this loading screen),
    /// matched to UMvsGameplayConfig.Players by account id (then by player index), so every client holds the same squads by
    /// the same player index; each human's entry gets their pick 1 (CharacterData and skin; the config keeps them
    /// referenced), and every pick of every squad is preloaded. Without frozen squads, one human (no peer to agree with)
    /// plays the local picks; more humans play as picked in character select, with no swaps.
    /// </summary>
    private static void FirstPick()
    {
        s_squads = [];
        s_squadAccounts = [];
        s_squadsHash = "none";
        if (s_finder is not { } finder)
        {
            return;
        }

        nint config = finder.FindInstanceOfClass(finder.FindClass("MvsGameplayConfig"));
        bool read = MatchSettings.TryRead(finder.Memory, config, out var settings);
        // Tag Team (2026-11-20): its squads are frozen and start on pick 1 the same way (the server's size 2).
        if (!read || !(settings.HasWorldBuff(WorldBuff) || settings.HasWorldBuff(TagSwap.WorldBuff)))
        {
            return;
        }

        s_config = config;
        // The swap's frame and checksum log (SYNC lines): found now, on the loading screen.
        if (s_image is { } image)
        {
            s_frameChecksum ??= Reflection.Find(finder, image, "PfgRollbackStateManager", "GetFrameChecksum");
            s_desyncFrame ??= Reflection.Find(finder, image, "PfgFixedGameStateBase", "GetDesyncFrame");
        }

        CodeWriter.TryRead(config + GameplayConfigPlayers, out nint players);
        CodeWriter.TryRead(config + GameplayConfigPlayers + 8, out int count);
        if (players == 0 || count is <= 0 or > 16)
        {
            Log($"spawn: {count} players in the gameplay config; the match starts as picked in character select");
            return;
        }

        // The players of the match, as the config has them: the humans, and (round 7) the bots, whose squads the server
        // freezes too (pick 1 the bot's own fighter, then random ones).
        var everyone = new List<(nint Entry, int Index, string Account, bool Bot)>();
        for (int i = 0; i < count; i++)
        {
            nint entry = players + i * GameplayPlayerDataSize;
            if (CodeWriter.TryRead(entry + PlayerDataIsBot, out byte bot) && CodeWriter.TryRead(entry + PlayerDataCharacter, out nint c) && c != 0)
            {
                CodeWriter.TryRead(entry + Mvs.GameplayPlayerDataPlayerIndex, out int index);
                GameStrings.TryReadFString(finder.Memory, entry + Mvs.GameplayPlayerDataAccountId, out string account);
                everyone.Add((entry, index, account ?? "", bot != 0));
            }
        }

        var humans = everyone.Where(p => !p.Bot).ToList();
        var squads = new Dictionary<int, IReadOnlyList<SquadPicker.MatchPick>>();
        var match = SquadPicker.TakeMatchSquads(MatchSquadsWait);
        if (match != null)
        {
            s_squadsHash = match.Hash;
            foreach (var (_, index, account, isBot) in everyone)
            {
                var player = account.Length > 0 ? match.Players.FirstOrDefault(p => string.Equals(p.AccountId, account, StringComparison.OrdinalIgnoreCase)) : null;
                string how = "account id";
                if (player == null)
                {
                    // A bot only takes a bot's squad by index (and a human a human's).
                    player = match.Players.FirstOrDefault(p => p.PlayerIndex == index && p.Bot == isBot);
                    how = "player index (account id not in the frozen squads)";
                }

                Log($"spawn: {(isBot ? "bot" : "human")} {index} (account {account}): {(player == null ? "NOT in the frozen squads: no squad" : $"squad of {player.AccountId} (server index {player.PlayerIndex}) by {how}: [{string.Join(", ", player.Picks.Select(p => p.Slug))}]")}");
                if (player is { Picks.Count: > 0 })
                {
                    squads[index] = player.Picks;
                }
            }
        }
        else if (humans.Count == 1 && SquadPicker.Squad.Count > 0)
        {
            // One human, no peer to agree with: the local picks, as before the online test (default skins).
            s_squadsHash = "local";
            squads[humans[0].Index] = [.. SquadPicker.Squad.Select(f => new SquadPicker.MatchPick(f.Slug, f.AssetPath, null))];
            Log($"spawn: no frozen squads; one human ({humans[0].Index}): the local picks [{string.Join(", ", SquadPicker.Squad.Select(f => f.Slug))}]");
        }
        else
        {
            Log($"spawn: NO frozen squads and {humans.Count} humans: no squads this match on this client (every respawn normal); "
                + "if the other client got squads, the two simulations will differ from the first KO");
        }

        s_squads = squads;
        s_squadAccounts = everyone.Where(h => squads.ContainsKey(h.Index)).GroupBy(h => h.Index).ToDictionary(g => g.Key, g => g.First().Account);
        // Every pick of every squad (CharacterData, skin, fighter class) loaded and rooted now, on the loading
        // screen, so a KO swap finds them loaded (no blocking load, no garbage-collected pointer mid-match).
        PreloadPicks([.. squads.Values.SelectMany(s => s).DistinctBy(p => (p.AssetPath, p.SkinPath))]);

        foreach (var (entry, index, _, _) in everyone)
        {
            if (!squads.TryGetValue(index, out var squad))
            {
                continue;
            }

            CodeWriter.TryRead(entry + PlayerDataCharacter, out nint character);
            CodeWriter.TryRead(entry + PlayerDataSkin, out nint skin);
            var first = squad[0];
            var (firstCharacter, firstSkin) = LoadPick(first);
            if (firstCharacter == 0 || firstSkin == 0)
            {
                Log($"spawn: human {index}: {first.Slug} did not load (CharacterData 0x{firstCharacter:X}, skin 0x{firstSkin:X}); starts as {Name(character)}");
                continue;
            }

            CodeWriter.TryWrite(entry + PlayerDataCharacter, firstCharacter);
            CodeWriter.TryWrite(entry + PlayerDataSkin, firstSkin);
            Log($"spawn: human {index}: {Name(character)} / {Name(skin)} -> pick 1 {first.Slug} ({Name(firstCharacter)} / {Name(firstSkin)})");
            // 2026-11-05: pick 1's chosen perk set (SpawnPawns applies the entry's perks to the fighter it spawns).
            WritePerks(entry, first.Perks, $"spawn: player {index} pick 1 {first.Slug}");
        }

        Log($"spawn: squads (hash {s_squadsHash}) {Squads()}; bLocalPlay {s_localPlay}");
    }

    /// <summary>
    /// Hook A, from StockRulesHooks' Respawn hook in place of the original: true when the swap ran (the original has then
    /// been called for the victim, whatever happened after), false for a normal respawn (nothing touched).
    /// </summary>
    public static bool Respawn(nint gameMode, nint victim, delegate* unmanaged<nint, nint, void> respawn, delegate* unmanaged<nint, int, void> setRespawns)
    {
        if (!KoSwaps || respawn == null || setRespawns == null)
        {
            return false;
        }

        s_koTimer = new SwapTimer();
        var plan = HookGuard.Run("SquadSwapPlan", (gameMode, victim), static s => Plan(s.gameMode, s.victim), null);
        s_koTimer.Mark("plan+load");
        if (plan == null)
        {
            // ONLINE SQUAD TEST: the determinism line of a respawn that stays normal (compare with the other client's).
            HookGuard.Run("SquadSwapSync", (gameMode, victim), static s => SyncNormal(s.gameMode, s.victim));
            return false;
        }

        // 2026-11-20 (Tuggernuts: "the announcer keeps saying 'match point' every time i swap characters"): from the retire to
        // the placement, a match point announcement is our swap's doing (MatchPointHooks skips it).
        MatchPointHooks.EnterSwap("KO swap", Frames(plan.GameState).Frame);
        try
        {
            // 1-2. Retired the engine's way: 0 lives, then the original Respawn queues DestroySpawnedActor(RespawnLimitReached)
            // (disabled at the end of this frame while the deferred flag is set). Called on the gateway, past our stock rule.
            setRespawns(victim, 0);
            respawn(gameMode, victim);
            CodeWriter.TryRead(victim + PawnAlreadyDestroyed, out byte destroyed);
            Log($"step 2: victim 0x{victim:X} lives 0, original Respawn done; AlreadyDestroyed {destroyed}, {State(plan.GameState, victim, plan.PlayerIndex)}");
            if (destroyed == 0)
            {
                setRespawns(victim, plan.Lives);
                Log($"step 2: the victim was not retired; lives back to {plan.Lives}, no swap (it stays dead this time)");
                return true;
            }

            s_koTimer?.Mark("retire");
            s_respawn = respawn;
            s_setRespawns = setRespawns;
            HookGuard.Run("SquadSwapSpawn", plan, static p => Swap(p));
            return true;
        }
        finally
        {
            MatchPointHooks.ExitSwap();
        }
    }

    // Tag (2026-11-20): Tag Team's KO plan (the partner, its carried damage, the slots out); null in Squad Fight.
    private sealed record SwapPlan(nint GameMode, nint GameState, nint Victim, int PlayerIndex, int Team, int Lives, nint Character, nint Skin, string From, string To, int Pick, bool Bot,
        IReadOnlyList<string>? Perks = null, TagSwap.KoPlan? Tag = null);

    /// <summary>The checks, before anything is touched: null for a normal respawn (logged why).</summary>
    private static SwapPlan? Plan(nint gameMode, nint victim)
    {
        if (!CodeWriter.TryRead(gameMode + GameModeGameState, out nint gameState) || gameState == 0)
        {
            Log("respawn: no game state; normal respawn");
            return null;
        }

        nint data = victim + Mvs.FixedCharacterGameplayPlayerData;
        CodeWriter.TryRead(data + PlayerDataCharacter, out nint character);
        CodeWriter.TryRead(data + PlayerDataIsBot, out byte isBot);
        CodeWriter.TryRead(victim + Mvs.PawnPlayerIndex, out int playerIndex);
        CodeWriter.TryRead(data + Mvs.GameplayPlayerDataTeamIndex, out int team);
        CodeWriter.TryRead(victim + Mvs.PawnRespawnsRemaining, out int lives);
        CodeWriter.TryRead(gameState + GameStateDeferredDisable, out byte deferred);
        CodeWriter.TryRead(victim + PawnIsLocalPlayer, out byte isLocal);
        string characterName = Name(character);
        var (frame, latest) = Frames(gameState);
        string who = $"f {frame}{(latest > frame ? $" RESIM (latest {latest})" : "")} victim 0x{victim:X} ({Name(victim)}) character 0x{character:X} ({characterName}) index {playerIndex} team {team} lives {lives} bot {isBot} local {isLocal}";
        // ONLINE SQUAD TEST: any human, local or remote: every client swaps every player, from the match's frozen squads by
        // player index (simulation state and match data only; IsLocalPlayer matters only to SetupPlayerInput, as at spawn).
        // Round 7: a bot too, when the frozen squads give it one (its new pawn gets an AI controller, as SpawnPawns does).

        // The next fighter: the one after the current fighter in the squad, or the first when the current one was not
        // picked; none after the last.
        if (SquadOf(playerIndex) is not { } squad)
        {
            Log($"respawn: {who}; player {playerIndex} has no squad this match; normal respawn");
            return null;
        }

        int at = -1;
        for (int i = 0; i < squad.Count; i++)
        {
            if (string.Equals(ObjectName(squad[i].AssetPath), characterName, StringComparison.OrdinalIgnoreCase))
            {
                at = i;
                break;
            }
        }

        // Tag Team (2026-11-20, one life a piece): the partner is the slot not KO'd yet, whichever is benched (a player who
        // tagged has pick 2 active and pick 1 benched), with the damage it had when benched; nobody left: a normal respawn.
        TagSwap.KoPlan? tag = null;
        int nextSlot = at + 1;
        if (TagTeamKo)
        {
            // Only a real 0 is out of lives (a stock rule ended it). A custom match counts ringouts to win and its fighters respawn
            // without end (lives -1): the partner comes in on the first KO, and the server's ringout lock (2) ends the match at the
            // second (2026-11-20: a bot at lives -1 came back as itself, "Tag Team: no lives left").
            if (lives == 0)
            {
                Log($"respawn: {who}; Tag Team: no lives left; normal respawn");
                return null;
            }

            tag = TagSwap.KoPartner(victim, playerIndex, squad, who);
            if (tag == null)
            {
                return null;
            }

            nextSlot = tag.Slot;
            if (lives > 1)
            {
                Log($"respawn: {who}; Tag Team: {lives} lives left after this KO, not 1 (the server locks Tag Team to 2 lives a player: is the lock in?); "
                    + "the partner comes in, and a KO of it would then respawn it as itself");
            }
        }
        else if (at + 1 >= squad.Count)
        {
            Log($"respawn: {who}; squad [{string.Join(", ", squad.Select(f => f.Slug))}] has no fighter after this one; normal respawn");
            return null;
        }

        // Found or loaded now, never kept from earlier: the asi's pointers keep nothing alive, and the garbage collector
        // deleted Superman's between the loading screen and the first KO (2026-10-29: both crashes, names "None"). From here
        // on the new pawn's player data references them, which keeps them.
        var next = squad[nextSlot];
        var (nextCharacter, nextSkin) = LoadPick(next);
        if (nextCharacter == 0 || nextSkin == 0 || Name(nextCharacter) == "None" || Name(nextSkin) == "None")
        {
            Log($"respawn: {who}; next {next.Slug}: CharacterData 0x{nextCharacter:X} ({Name(nextCharacter)}) or skin 0x{nextSkin:X} ({Name(nextSkin)}) not usable; normal respawn");
            return null;
        }

        Log($"respawn: {who}; next in squad: {next.Slug} (pick {nextSlot + 1}{(tag != null ? ", Tag Team partner" : "")}), CharacterData 0x{nextCharacter:X} ({Name(nextCharacter)}) skin 0x{nextSkin:X} ({Name(nextSkin)})");

        if (playerIndex is < 0 or >= 16)
        {
            Log($"respawn: {who}; player index out of range; normal respawn");
            return null;
        }

        // The original returns without retiring anyone once the match has ended (0x02967012).
        if (CodeWriter.TryRead(gameMode + GameModeGameEndHandler, out nint endHandler) && endHandler != 0
            && CodeWriter.TryRead(endHandler + ObjectPfgDisabled, out byte endDisabled) && endDisabled == 0
            && CodeWriter.TryRead(endHandler + GameEndHandlerEnded, out byte ended) && ended != 0)
        {
            Log($"respawn: {who}; the match has ended; normal respawn");
            return null;
        }

        CodeWriter.TryRead(gameState, out nint vtable);
        CodeWriter.TryRead(vtable + GameStateSpawnPlayerPawnSlot, out nint spawnSlot);
        CodeWriter.TryRead(vtable + GameStateRegisterNewPawnSlot, out nint registerSlot);
        Log($"step 1: {who}; game state 0x{gameState:X} ({Name(gameState)}) deferred {deferred}; "
            + $"vtable+0x798 0x{spawnSlot:X} ({(spawnSlot == s_spawnPlayerPawnAddress ? "SpawnPlayerPawn" : $"NOT 0x{SpawnPlayerPawnRva:X8}")}), "
            + $"+0x7A8 0x{registerSlot:X} ({(registerSlot == s_registerNewPawnAddress ? "RegisterNewPawn" : $"NOT 0x{RegisterNewPawnRva:X8}")}); "
            + State(gameState, victim, playerIndex));
        if (spawnSlot == 0 || registerSlot == 0)
        {
            Log("step 1: the game state's vtable is unreadable; normal respawn");
            return null;
        }

        return new SwapPlan(gameMode, gameState, victim, playerIndex, team, lives, nextCharacter, nextSkin, characterName, next.Slug, nextSlot + 1, isBot != 0, next.Perks, tag);
    }

    /// <summary>Steps 3 to 9: the next fighter spawned, given the victim's player, input, registration, skin and lives, then placed.</summary>
    private static void Swap(SwapPlan plan)
    {
        var respawn = s_respawn;
        var setRespawns = s_setRespawns;
        nint gameState = plan.GameState;
        nint victim = plan.Victim;
        int index = plan.PlayerIndex;

        // 3 to 8c, the steps a Tag Team tag spawns its fighter with too (SpawnFighter).
        // Tag Team (2026-11-20): the partner comes in with the damage it had when benched (SpawnFighter's step 4c).
        long? carried = plan.Tag?.Damage;
        if (plan.Tag != null)
        {
            s_tagKoPawns.Add(victim);
        }

        nint pawn = SpawnFighter(gameState, victim, 0, index, plan.Team, plan.Bot, plan.Character, plan.Skin, plan.Perks, $"pick {plan.Pick} {plan.To}", carried, s_koTimer);
        if (pawn == 0)
        {
            return;
        }

        if (plan.Tag != null)
        {
            s_tagKoPawns.Add(pawn);
        }

        // 9. The victim's lives, then the original Respawn places it (respawn point, DoRespawn, facing, OnRespawnOccurred).
        // Tag Team: the carried damage stays the player data's starting damage through it (in case the respawn resets the
        // damage from it), then is put back; if the damage still is not the carried one, it is written directly.
        var heldStart = carried is { } hold ? HoldStartingDamage(pawn, hold) : default;
        setRespawns(pawn, plan.Lives);
        respawn(plan.GameMode, pawn);
        CodeWriter.TryRead(pawn + Mvs.PawnRespawnsRemaining, out int lives);
        CodeWriter.TryRead(pawn + Mvs.PawnIsDead, out byte dead);
        Log($"step 9: lives set to {plan.Lives}, original Respawn done; pawn lives {lives} dead {dead}; {State(gameState, pawn, index)}");
        if (carried is { } wanted)
        {
            KeepCarriedDamage(pawn, wanted, heldStart);
        }

        s_koTimer?.Mark("respawn+place");
        Log($"swap done: player {index} is now 0x{pawn:X} ({Name(pawn)})");
        if (plan.Tag != null)
        {
            TagSwap.AfterKoSwap(gameState, victim, pawn, index, plan.Bot, plan.Tag);
        }
        // 10. The retired fighter off the camera (it stays, disabled, where it was KO'd: the camera kept framing it).
        StockRulesHooks.KeepOffCamera(victim);
        // 11. A bot's name on the HUD is its fighter's (bUseCharacterDisplayName), set once at match start: the new fighter's.
        if (plan.Bot)
        {
            HudName(index, plan.Character);
        }

        Log($"timing: {s_koTimer}");
        Sync(gameState, plan.Tag != null ? "tag-ko" : "swap", index,
            $"{plan.From} -> {plan.To} (pick {plan.Pick}{(plan.Tag != null ? $", slot {plan.Tag.VictimSlot} out for good" : "")})", pawn, $"victim lives {plan.Lives}");
    }

    /// <summary>
    /// Tag Team's KO swap (2026-11-20): the player data's StartingDamage (and Handicap in match types 2 and 5) set to
    /// <paramref name="damage"/> for the original Respawn; returns what was there, for <see cref="KeepCarriedDamage"/>.
    /// </summary>
    private static (long Starting, long Handicap) HoldStartingDamage(nint pawn, long damage)
    {
        nint data = pawn + Mvs.FixedCharacterGameplayPlayerData;
        CodeWriter.TryRead(data + PlayerDataStartingDamage, out long starting);
        CodeWriter.TryRead(data + PlayerDataHandicap, out long handicap);
        CodeWriter.TryWrite(data + PlayerDataStartingDamage, damage);
        if (s_matchType is 2 or 5)
        {
            CodeWriter.TryWrite(data + PlayerDataHandicap, damage);
        }

        return (starting, handicap);
    }

    /// <summary>
    /// After the original Respawn of a Tag Team partner: StartingDamage and Handicap put back, and the damage checked against
    /// the carried one; written directly when the respawn left another (no OnDamageChanged: the game's HUD may show the old
    /// figure until the next hit). Logged either way, so a test shows which path it took.
    /// </summary>
    private static void KeepCarriedDamage(nint pawn, long wanted, (long Starting, long Handicap) held)
    {
        nint data = pawn + Mvs.FixedCharacterGameplayPlayerData;
        CodeWriter.TryWrite(data + PlayerDataStartingDamage, held.Starting);
        CodeWriter.TryWrite(data + PlayerDataHandicap, held.Handicap);
        CodeWriter.TryRead(pawn + PawnDamageComponent, out nint damageComponent);
        CodeWriter.TryRead(damageComponent + DamageValueOffset, out long damage);
        if (damage == wanted || damageComponent == 0)
        {
            Log($"step 9b: Tag Team partner's damage after the respawn {Pct(damage)} (carried {Pct(wanted)}); StartingDamage and Handicap back to {Pct(held.Starting)} / {Pct(held.Handicap)}");
            return;
        }

        CodeWriter.TryWrite(damageComponent + DamageValueOffset, wanted);
        CodeWriter.TryRead(damageComponent + DamageValueOffset, out long now);
        Log($"step 9b: the respawn left the Tag Team partner at {Pct(damage)}, not the carried {Pct(wanted)}: written directly, now {Pct(now)} (HUD not notified); "
            + $"StartingDamage and Handicap back to {Pct(held.Starting)} / {Pct(held.Handicap)}");
    }

    // FGameplayPlayerData's starting damage (FPfgFixedPoint), applied at RegisterNewPawn's OnPawnRegistered (0x02620430), and
    // its Handicap, used instead in match types 2 and 5 (Tag Team's carried damage).
    private const int PlayerDataLabStartingDamage = 0x104;
    private const int PlayerDataStartingDamage = 0x108;
    private const int PlayerDataHandicap = 0x110;

    /// <summary>
    /// Steps 3 to 8c of a KO swap, shared with Tag Team's tags (2026-11-20; TagSwap kept its own copy of steps 3 to 8 before):
    /// a new pawn of <paramref name="newCharacter"/> / <paramref name="newSkin"/> for player <paramref name="index"/>, spawned
    /// (SpawnPlayerPawn), given <paramref name="from"/>'s player data with the new character, skin and <paramref name="perks"/>,
    /// its IsLocalPlayer, its input (a bot's AI controller, or SetupPlayerInput and <paramref name="from"/>'s input ring, from
    /// <paramref name="fromBuffer"/> or else the buffer found for it), registered (RegisterNewPawn), its skin applied, the rest of
    /// SpawnPawns' setup and our mutators' buffs. With <paramref name="startDamage"/> (a tag's carried damage) the pawn registers
    /// with that damage, as its StartingDamage (Handicap in match types 2 and 5), put back afterwards. From inside the
    /// simulation, after <paramref name="from"/> was retired; the same calls with the same data on every client. Returns the new
    /// pawn, 0 when the spawn failed (logged; the player then has no fighter).
    /// </summary>
    internal static nint SpawnFighter(nint gameState, nint from, nint fromBuffer, int index, int team, bool bot, nint newCharacter, nint newSkin,
        IReadOnlyList<string>? perks, string pick, long? startDamage, SwapTimer? timer, Action<string>? log = null)
    {
        log ??= Log;

        // 3. SpawnPlayerPawn(GS, TSoftClassPtr*, bIsBot, Team, PlayerIndex) through the vtable, as SpawnPawns calls it, with
        // a copy of the fighter's NewNetcodeBaseCharacter whose SubPathString is empty: the callee frees that FString.
        byte* softClass = stackalloc byte[SoftPtrSize];
        new Span<byte>(softClass, SoftPtrSize).Clear();
        if (!CodeWriter.TryRead(newCharacter + CharacterDataNetcodeCharacter, new Span<byte>(softClass, SoftPtrSubPathString)))
        {
            log("step 3: the fighter's NewNetcodeBaseCharacter unreadable; NO SWAP, the player has no fighter now");
            return 0;
        }

        CodeWriter.TryRead(gameState, out nint vtable);
        CodeWriter.TryRead(vtable + GameStateSpawnPlayerPawnSlot, out nint spawnSlot);
        var spawn = (delegate* unmanaged<nint, nint, byte, int, int, nint>)spawnSlot;
        log($"step 3: SpawnPlayerPawn(0x{gameState:X}, class weak 0x{*(long*)softClass:X16}, bot {(bot ? 1 : 0)}, team {team}, index {index}) via 0x{spawnSlot:X}");
        nint pawn = spawn(gameState, (nint)softClass, bot ? (byte)1 : (byte)0, team, index);
        CodeWriter.TryRead(pawn + Mvs.PawnPlayerIndex, out int newIndex);
        CodeWriter.TryRead(pawn + ObjectPfgDisabled, out byte disabled);
        log($"step 3: new pawn 0x{pawn:X} ({Name(pawn)}) index {newIndex} disabled {disabled}");
        if (pawn == 0)
        {
            log("step 3: SpawnPlayerPawn returned null; NO SWAP, the player has no fighter now");
            return 0;
        }

        timer?.Mark("spawn");
        // 4. The victim's player data, then the fighter's character and skin.
        nint data = pawn + Mvs.FixedCharacterGameplayPlayerData;
        s_assignPlayerData(data, from + Mvs.FixedCharacterGameplayPlayerData);
        CodeWriter.TryWrite(data + PlayerDataCharacter, newCharacter);
        CodeWriter.TryWrite(data + PlayerDataSkin, newSkin);

        CodeWriter.TryRead(data + PlayerDataCharacter, out nint character);
        CodeWriter.TryRead(data + PlayerDataSkin, out nint skin);
        CodeWriter.TryRead(data + Mvs.GameplayPlayerDataPlayerIndex, out int dataIndex);
        CodeWriter.TryRead(data + Mvs.GameplayPlayerDataTeamIndex, out int dataTeam);
        log($"step 4: player data copied; character 0x{character:X} ({Name(character)}) skin 0x{skin:X} ({Name(skin)}) index {dataIndex} team {dataTeam}");
        // 4b. 2026-11-05: the pick's chosen perk set in place of the victim's (step 8b's ApplyPerks reads the pawn's list).
        WritePerks(data, perks, $"step 4b: {pick}", log);

        // 4c. Tag Team (2026-11-20, from TagSwap's step 5): the carried damage where RegisterNewPawn's OnPawnRegistered applies
        // it, StartingDamage, or Handicap in match types 2 and 5; both put back after the registration (step 7), so a later
        // respawn sees what a match-start pawn has.
        CodeWriter.TryRead(data + PlayerDataStartingDamage, out long savedStarting);
        CodeWriter.TryRead(data + PlayerDataHandicap, out long savedHandicap);
        if (startDamage is { } carried)
        {
            CodeWriter.TryRead(data + PlayerDataLabStartingDamage, out int labStarting);
            bool handicapPath = s_matchType is 2 or 5;
            CodeWriter.TryWrite(data + PlayerDataStartingDamage, carried);
            if (handicapPath)
            {
                CodeWriter.TryWrite(data + PlayerDataHandicap, carried);
            }

            log($"step 4c: match type {s_matchType} ({(s_matchType == MatchSettings.LabMatchType ? "lab: LabStartingDamage applies, not ours" : handicapPath ? "Handicap applies" : "StartingDamage applies")}); "
                + $"StartingDamage {Pct(savedStarting)} Handicap {Pct(savedHandicap)} Lab {labStarting} -> {Pct(carried)}");
        }

        // 5. IsLocalPlayer as the victim's.
        CodeWriter.TryRead(from + PawnIsLocalPlayer, out byte local);
        CodeWriter.TryWrite(pawn + PawnIsLocalPlayer, local);
        log($"step 5: IsLocalPlayer {local}");

        timer?.Mark("data");
        // 6. Input, as SpawnPawns' human branch (0x02989A60): a LocalControllerId of -1 is the pawn's index in local play
        // (match type 2), otherwise 0. SetupPlayerInput itself tells local from remote (the session's local player index):
        // a remote player's pawn gets a remote-mode buffer and no PlayerController, as at match start.
        nint victimBuffer = fromBuffer != 0 ? fromBuffer : FindInputBuffer(gameState, from).Buffer;
        // Round 7: a bot's new pawn as SpawnPawns sets a bot up (while the game state has bots enabled): its AI controller,
        // with the player data's difficulty and behavior tree override; no ring copy (its inputs come from its AI).
        if (bot && CodeWriter.TryRead(gameState + GameStateBotsEnabled, out byte botsEnabled) && botsEnabled != 0)
        {
            CodeWriter.TryRead(data + PlayerDataBotDifficultyMin, out int difficultyMin);
            CodeWriter.TryRead(data + PlayerDataBotDifficultyMax, out int difficultyMax);
            long* emptyFunction = stackalloc long[2];
            emptyFunction[0] = 0;
            emptyFunction[1] = 0;
            s_setupBotController(gameState, pawn, difficultyMin, difficultyMax, data + PlayerDataBehaviorTreeOverride, 1, (nint)emptyFunction);
            var (botBuffer, _) = FindInputBuffer(gameState, pawn);
            log($"step 6: a bot: SetupBotController(difficulty {difficultyMin}-{difficultyMax}, behavior tree override, register input); "
                + $"input buffer 0x{botBuffer:X}");
        }
        else
        {
            BindInput(gameState, pawn, "step 6", log);
            // 6b. ONLINE SQUAD TEST: the victim's input ring (and last polled frame) copied into the new buffer:
            // the local client's buffer already holds its inputs for the next input-delay frames, which the other client gets
            // from the network; without the copy, the new local fighter would miss them on this client only. (A tag: ring[f-1]
            // keeps the held taunt, so holding it is not a new press next frame.)
            var (newBuffer, _) = FindInputBuffer(gameState, pawn);
            if (victimBuffer != 0 && newBuffer != 0 && victimBuffer != newBuffer)
            {
                CopyRing(victimBuffer, newBuffer, Frames(gameState).Frame, "step 6b", log);
            }
            else
            {
                log($"step 6b: ring NOT copied (victim buffer 0x{victimBuffer:X}, new 0x{newBuffer:X})");
            }
        }

        timer?.Mark("input");
        // 7. RegisterNewPawn through the vtable (HUD init, OnPawnRegistered, GameMode->RegisterCharacter).
        CodeWriter.TryRead(vtable + GameStateRegisterNewPawnSlot, out nint registerSlot);
        ((delegate* unmanaged<nint, nint, void>)registerSlot)(gameState, pawn);
        log($"step 7: RegisterNewPawn via 0x{registerSlot:X} done; {State(gameState, pawn, index)}");
        if (startDamage is { } wanted)
        {
            CodeWriter.TryWrite(data + PlayerDataStartingDamage, savedStarting);
            CodeWriter.TryWrite(data + PlayerDataHandicap, savedHandicap);
            CodeWriter.TryRead(pawn + PawnDamageComponent, out nint damageComponent);
            CodeWriter.TryRead(damageComponent + DamageValueOffset, out long damage);
            log($"step 7: damage {Pct(damage)}; StartingDamage and Handicap back to {Pct(savedStarting)} / {Pct(savedHandicap)}");
            if (damage != wanted && damageComponent != 0)
            {
                // Not applied by the engine (lab type, or a value it does not take): written directly; no OnDamageChanged, so the
                // HUD may show the old figure until the next hit.
                CodeWriter.TryWrite(damageComponent + DamageValueOffset, wanted);
                CodeWriter.TryRead(damageComponent + DamageValueOffset, out damage);
                log($"step 7: the engine did not apply it; damage written directly: {Pct(damage)} (HUD not notified)");
            }
        }

        timer?.Mark("register");
        // 8. The skin on the variant component.
        ApplySkin(pawn, skin, log);
        timer?.Mark("variant");

        // 8b. ONLINE SQUAD TEST: the rest of SpawnPawns' setup (armor, taunts, perks, player buffs, gems, teammates' perks,
        // ring-out VFX), from the pawn's player data; the same calls with the same data on every client.
        MatchStartSetup(gameState, pawn, "step 8b", log);
        // 8c. The mutators' fighter buffs (Beta Speed's charge dodge and dodge jump cost, Shield HP, Friendly Fire): their world
        // buffs hand them out once, to the fighters there when the match starts, so the new one gets the victim's.
        CopyMutatorBuffs(from, pawn, "step 8c", log);
        timer?.Mark("setup");
        return pawn;
    }

    /// <summary>An FPfgFixedPoint (32.32) as a damage percentage.</summary>
    internal static string Pct(long fixedPoint) => $"{fixedPoint / 4294967296.0:0.##}% (0x{fixedPoint:X})";

    // APfgFixedPawn.ComponentCache, UMvsComponentCache.BuffComponent, UMvsBuffComponent.ActiveBuffs (as FriendlyFireHooks);
    // UMvsBuff.PersistThroughDeath; FMvsBuffCreateData (0x40): BuffClass 0, BuffDuration 8 (FPfgFixedPoint), PersistThroughDeath
    // 0x10, Stacks 0x14, RemoveBrokenBuffsEvenIfBlocked 0x18, Instigator 0x20, TriggerAbilityCooldown 0x28,
    // CooldownAbilityIndex 0x2C, Payload 0x30 (FString, left empty).
    private const int PawnComponentCache = 0x388, ComponentCacheBuff = 0x138, BuffActiveBuffs = 0xF8, BuffPersistThroughDeath = 0x60;
    private const int BuffCreateDataSize = 0x40;
    private const long InfiniteBuffDuration = 9223371487098961920L;   // the game's MvsWorldBuff_Shields "Buff Data" duration
    private const string MutatorBuffPrefix = "MvsBuff_OVS_";
    private static GameFunction? s_createBuff;

    /// <summary>
    /// Squad Fight (2026-11-20, Tuggernuts: "when my second character spawned, with beta speed on, i could no longer dodge off
    /// the stage"): our mutators' world buffs (Beta Speed's movement, Shield HP, Friendly Fire) give every fighter their buff
    /// once, as the world buff is added (OVS_GiveChargeDodge over GetRegisteredPawns), so a fighter swapped in later had none.
    /// Every buff of <paramref name="victim"/> that is ours (MvsBuff_OVS_*) and persists through death goes onto
    /// <paramref name="pawn"/> as the world buffs create it (UMvsBuffComponent::CreateBuff: infinite, persisting, 1 stack),
    /// unless it already has one. Simulation: called in the swap on every client alike.
    /// </summary>
    internal static void CopyMutatorBuffs(nint victim, nint pawn, string step, Action<string>? log = null)
    {
        nint from = ReadPointer(ReadPointer(victim + PawnComponentCache) + ComponentCacheBuff);
        nint to = ReadPointer(ReadPointer(pawn + PawnComponentCache) + ComponentCacheBuff);
        if (from == 0 || to == 0 || s_finder is not { } finder)
        {
            (log ?? Log)($"{step}: buff components 0x{from:X} / 0x{to:X}; mutator buffs NOT copied");
            return;
        }

        s_createBuff ??= Reflection.Find(finder, finder.Image, "MvsBuffComponent", "CreateBuff");
        if (s_createBuff?.Signature.Reflected is not { ParmsSize: >= BuffCreateDataSize } sig)
        {
            (log ?? Log)($"{step}: UMvsBuffComponent::CreateBuff not found; mutator buffs NOT copied");
            return;
        }

        var have = new HashSet<nint>(ActiveBuffs(to).Select(ClassOf));
        var copied = new List<string>();
        Span<byte> parameters = stackalloc byte[sig.ParmsSize];
        foreach (nint buff in ActiveBuffs(from))
        {
            nint cls = ClassOf(buff);
            string name = Name(cls);
            if (cls == 0 || !name.StartsWith(MutatorBuffPrefix, StringComparison.Ordinal) || have.Contains(cls)
                || !CodeWriter.TryRead(buff + BuffPersistThroughDeath, out byte persists) || persists == 0)
            {
                continue;
            }

            parameters.Clear();
            BitConverter.TryWriteBytes(parameters, (long)cls);
            BitConverter.TryWriteBytes(parameters[0x08..], InfiniteBuffDuration);
            parameters[0x10] = 1;
            BitConverter.TryWriteBytes(parameters[0x14..], 1);
            BitConverter.TryWriteBytes(parameters[0x2C..], -1);
            Reflection.Invoke(s_createBuff, to, parameters);
            have.Add(cls);
            copied.Add(name);
        }

        (log ?? Log)($"{step}: mutator buffs from the victim: [{string.Join(", ", copied)}]");
    }

    private static IEnumerable<nint> ActiveBuffs(nint buffComponent)
    {
        nint data = ReadPointer(buffComponent + BuffActiveBuffs);
        if (data == 0 || !CodeWriter.TryRead(buffComponent + BuffActiveBuffs + 8, out int count)
            || !CodeWriter.TryRead(buffComponent + BuffActiveBuffs + 12, out int capacity) || count < 0 || count > capacity || count > 256)
        {
            yield break;
        }

        for (int i = 0; i < count; i++)
        {
            if (ReadPointer(data + i * nint.Size) is var buff and not 0)
            {
                yield return buff;
            }
        }
    }

    private static nint ClassOf(nint obj) => ReadPointer(obj + Mvs.ObjectClassPrivate);

    private static nint ReadPointer(nint address) => address != 0 && CodeWriter.TryRead(address, out nint value) ? value : 0;

    private static GameFunction? s_setUsername;

    /// <summary>
    /// Squad Fight (2026-11-20, Tuggernuts: "when the next character comes alive, its still the first bot name"): a bot's HUD
    /// name is its fighter's display name, which the HUD (UI_Broker_C) gets once at match start; after a bot's swap it gets
    /// the new fighter's, UI_Broker_C::SetUsernameForPlayer(int32 Player_Index, const FText& Username) with the CharacterData's
    /// DisplayName (UHydraSyncedDataAsset +0xA0). The FText goes by value as its bytes: the call copies it (its own
    /// reference), and ProcessEvent never destroys a caller's parameters. Finding the broker walks the object array, so that
    /// runs on a pool thread and the call is posted to the game thread. The HUD is each client's own view: no desync.
    /// </summary>
    internal static void HudName(int playerIndex, nint character)
    {
        ThreadPool.QueueUserWorkItem(static s => HookGuard.Run("SquadHudName", s, static s =>
        {
            if (s_finder is not { } finder)
            {
                return;
            }

            nint broker = finder.FindInstanceOfClass(finder.FindClass("UI_Broker_C"));
            s_setUsername ??= Reflection.Find(finder, finder.Image, "UI_Broker_C", "SetUsernameForPlayer");
            if (broker == 0 || s_setUsername?.Signature.Reflected is not { } sig
                // By type (a Blueprint's parameter names have spaces: "Player Index"; 2026-11-20 the names did not match).
                || sig.Parameters.FirstOrDefault(p => !p.IsReturn && p.Type == "IntProperty") is not { } who
                || sig.Parameters.FirstOrDefault(p => !p.IsReturn && p.Type == "TextProperty") is not { Size: CharacterDisplayNameSize } name)
            {
                string found = s_setUsername?.Signature.Reflected is { } r ? string.Join(", ", r.Parameters.Select(p => $"{p.Type} {p.Name} @{p.Offset} ({p.Size})")) : "none";
                Log($"HUD name: player {s.Index}: broker 0x{broker:X}, SetUsernameForPlayer parameters [{found}]; the HUD keeps the old name");
                return;
            }

            GameThread.Post("SquadHudName", () => HookGuard.Run("SquadHudName", (broker, sig, who, name, s.Index, s.Character), static t =>
            {
                if (s_finder is not { } f || !f.IsLiveOf(t.broker, f.FindClass("UI_Broker_C")) || !f.IsLive(t.Character))
                {
                    return;
                }

                Span<byte> parameters = stackalloc byte[t.sig.ParmsSize];
                parameters.Clear();
                BitConverter.TryWriteBytes(parameters[t.who.Offset..], t.Index);
                if (!CodeWriter.TryRead(t.Character + CharacterDisplayName, parameters.Slice(t.name.Offset, CharacterDisplayNameSize)))
                {
                    return;
                }

                Reflection.Invoke(s_setUsername!, t.broker, parameters);
                Log($"HUD name: player {t.Index} is now {Name(t.Character)}'s display name");
            }));
        }), (Index: playerIndex, Character: character), preferLocal: false);
    }

    private const int CharacterDisplayName = 0xA0;      // UHydraSyncedDataAsset::DisplayName (FText)
    private const int CharacterDisplayNameSize = 0x18;

    /// <summary>ONLINE SQUAD TEST: the simulation's current and latest frame (latest past current while resimulating).</summary>
    internal static (int Frame, int Latest) Frames(nint gameState)
    {
        CodeWriter.TryRead(gameState + GameStateRollbackStateManager, out nint manager);
        int frame = manager != 0 && CodeWriter.TryRead(manager + StateManagerCurrentFrame, out int f) ? f : -1;
        int latest = manager != 0 && CodeWriter.TryRead(manager + StateManagerLatestFrame, out int l) ? l : -1;
        return (frame, latest);
    }

    /// <summary>
    /// ONLINE SQUAD TEST: one "[SquadSwap] SYNC" line per KO respawn and swap, pointer-free so two clients' lines can be
    /// diffed: frame (RESIM when resimulated), player, what happened, the pawn's position, lives and damage after it, the
    /// state manager's frame checksum and the game state's desync frame (GetFrameChecksum, GetDesyncFrame), and the squads'
    /// hash. The last line for a frame and player is the one that stands (a resimulation repeats it).
    /// </summary>
    internal static void Sync(nint gameState, string what, int index, string detail, nint pawn, string extra = "")
    {
        var (frame, latest) = Frames(gameState);
        CodeWriter.TryRead(pawn + Mvs.PawnRespawnsRemaining, out int lives);
        CodeWriter.TryRead(pawn + PawnDamageComponent, out nint damageComponent);
        CodeWriter.TryRead(damageComponent + DamageValueOffset, out long damage);
        string at = TryLocation(pawn, out double x, out double y) ? $"({x:R}, {y:R})" : "(?)";
        Log($"SYNC {what} f {frame}{(latest > frame ? " RESIM" : "")} player {index}: {detail}; at {at} lives {lives} damage 0x{damage:X}"
            + $"{(extra.Length > 0 ? $"; {extra}" : "")}; checksum {Checksum(gameState)} desync frame {DesyncFrame(gameState)}; squads {s_squadsHash}");
    }

    // A respawn that stays normal (no squad, the last pick, a bot): its SYNC line.
    private static void SyncNormal(nint gameMode, nint victim)
    {
        if (!CodeWriter.TryRead(gameMode + GameModeGameState, out nint gameState) || gameState == 0)
        {
            return;
        }

        CodeWriter.TryRead(victim + Mvs.PawnPlayerIndex, out int index);
        CodeWriter.TryRead(victim + Mvs.FixedCharacterGameplayPlayerData + PlayerDataCharacter, out nint character);
        Sync(gameState, "respawn", index, $"{Name(character)} respawns as itself (before the original Respawn)", victim);
    }

    // UPfgRollbackStateManager::GetFrameChecksum() (the netstats widget's), through reflection; "?" when unavailable.
    private static string Checksum(nint gameState)
    {
        if (s_frameChecksum?.Signature.Reflected is not { ReturnValueOffset: >= 0 } sig
            || !CodeWriter.TryRead(gameState + GameStateRollbackStateManager, out nint manager) || manager == 0)
        {
            return "?";
        }

        Span<byte> parameters = stackalloc byte[Math.Max(sig.ParmsSize, 8)];
        parameters.Clear();
        Reflection.Invoke(s_frameChecksum, manager, parameters[..sig.ParmsSize]);
        return $"0x{MemoryMarshal.Read<int>(parameters[sig.ReturnValueOffset..]):X8}";
    }

    // APfgFixedGameStateBase::GetDesyncFrame(); "?" when unavailable.
    private static string DesyncFrame(nint gameState)
    {
        if (s_desyncFrame?.Signature.Reflected is not { ReturnValueOffset: >= 0 } sig)
        {
            return "?";
        }

        Span<byte> parameters = stackalloc byte[Math.Max(sig.ParmsSize, 8)];
        parameters.Clear();
        Reflection.Invoke(s_desyncFrame, gameState, parameters[..sig.ParmsSize]);
        return MemoryMarshal.Read<int>(parameters[sig.ReturnValueOffset..]).ToString();
    }

    /// <summary>
    /// 2026-11-05 (perk sets per fighter): a pick's chosen perks (slugs, frozen with the squad) written into a player data's
    /// Perks (TArray&lt;UMvsPerkHsda*&gt; at +0x68), in place: the same objects on every client, so the simulations agree. Only
    /// when every perk is loaded (<see cref="SquadPerks.Resolve"/>, which roots them) and the array's allocation holds them;
    /// otherwise the list is left as it is (the game's perks). Logged.
    /// </summary>
    private static void WritePerks(nint playerData, IReadOnlyList<string>? perks, string step, Action<string>? log = null)
    {
        if (perks is not { Count: > 0 })
        {
            return;
        }

        var objects = SquadPerks.Resolve(perks);
        CodeWriter.TryRead(playerData + PlayerDataPerks, out nint array);
        CodeWriter.TryRead(playerData + PlayerDataPerks + 8, out int count);
        CodeWriter.TryRead(playerData + PlayerDataPerks + 12, out int max);
        if (objects == null || array == 0 || max < objects.Length)
        {
            (log ?? Log)($"{step}: perks [{string.Join(", ", perks)}] NOT written ({(objects == null ? "not all loaded" : $"array 0x{array:X} holds {max}")}); the game's {count} stay");
            return;
        }

        for (int i = 0; i < objects.Length; i++)
        {
            CodeWriter.TryWrite(array + i * 8, objects[i]);
        }

        CodeWriter.TryWrite(playerData + PlayerDataPerks + 8, objects.Length);
        (log ?? Log)($"{step}: perks [{string.Join(", ", perks)}] written ({count} before)");
    }

    /// <summary>
    /// ONLINE SQUAD TEST: what SpawnPawns does for a fighter after ApplyVariant (0x02989B59-0x02989C96), for a swapped-in
    /// one: the armor component's setup, the taunts, the player's perks (ApplyPerks, bTeammate false), the player's meta
    /// buffs, gems, the perks of every other player of the same team (bTeammate true), and the ring-out VFX, each from the
    /// pawn's own player data (the victim's copy) and the gameplay config, with SpawnPawns' bLocalPlay. The same calls with
    /// the same match data on every client, inside the simulation (they create buffs, tracked by the rollback like any other).
    /// </summary>
    internal static void MatchStartSetup(nint gameState, nint pawn, string step, Action<string>? log = null)
    {
        log ??= Log;
        nint data = pawn + Mvs.FixedCharacterGameplayPlayerData;
        CodeWriter.TryRead(pawn, out nint pawnVtable);
        CodeWriter.TryRead(pawnVtable + ActorFindComponentByClassSlot, out nint findSlot);
        if (findSlot == 0)
        {
            log($"{step}: the pawn's FindComponentByClass is unreadable; setup skipped");
            return;
        }

        var find = (delegate* unmanaged<nint, nint, nint>)findSlot;
        nint armor = find(pawn, s_armorComponentClass());
        if (armor != 0)
        {
            s_armorSetup(armor);
        }

        nint taunts = find(pawn, s_tauntComponentClass());
        if (taunts != 0)
        {
            s_setTaunts(taunts, data + PlayerDataTaunts);
        }

        CodeWriter.TryRead(data + PlayerDataPerks + 8, out int perks);
        s_applyPerks(gameState, pawn, data + PlayerDataPerks, 0, s_localPlay);
        s_applyPlayerBuffs(gameState, pawn, data);
        bool config = s_config != 0 && s_finder?.IsLive(s_config) == true;
        if (config)
        {
            s_applyGems(gameState, pawn, data + PlayerDataGems, s_config + GameplayConfigGemData);
        }

        // Teammates' perks: every other config entry of the pawn's team, as SpawnPawns' loop (0x02989C06).
        int teammates = 0;
        CodeWriter.TryRead(data + Mvs.GameplayPlayerDataTeamIndex, out int team);
        CodeWriter.TryRead(pawn + Mvs.PawnPlayerIndex, out int index);
        if (config && CodeWriter.TryRead(s_config + GameplayConfigPlayers, out nint players) && CodeWriter.TryRead(s_config + GameplayConfigPlayers + 8, out int count)
            && players != 0 && count is > 0 and <= 16)
        {
            for (int i = 0; i < count; i++)
            {
                nint entry = players + i * GameplayPlayerDataSize;
                if (CodeWriter.TryRead(entry + Mvs.GameplayPlayerDataTeamIndex, out int entryTeam) && entryTeam == team
                    && CodeWriter.TryRead(entry + Mvs.GameplayPlayerDataPlayerIndex, out int entryIndex) && entryIndex != index)
                {
                    s_applyPerks(gameState, pawn, entry + PlayerDataPerks, 1, s_localPlay);
                    teammates++;
                }
            }
        }

        nint ringout = find(pawn, s_ringoutComponentClass());
        CodeWriter.TryRead(data + PlayerDataRingOutVfx, out nint vfx);
        if (ringout != 0)
        {
            s_setRingoutVfx(ringout, vfx);
        }

        CodeWriter.TryRead(data + PlayerDataTaunts + 8, out int tauntCount);
        CodeWriter.TryRead(data + PlayerDataGems + 8, out int gems);
        log($"{step}: SpawnPawns' setup: armor component 0x{armor:X}, taunts 0x{taunts:X} ({tauntCount}), perks {perks}, player buffs, "
            + $"gems {(config ? gems.ToString() : "skipped (no gameplay config)")}, {teammates} teammates' perks, ring-out 0x{ringout:X} vfx {Name(vfx)}; local play {s_localPlay}");
    }

    /// <summary>
    /// Step 8: the skin on the variant component, found as SpawnPawns finds it (0x02989B2C), else the field. Moved out of
    /// <see cref="Swap"/> unchanged; <paramref name="log"/> defaults to the "[SquadSwap]" lines.
    /// </summary>
    internal static void ApplySkin(nint pawn, nint skin, Action<string>? log = null)
    {
        log ??= Log;
        if (skin != 0)
        {
            CodeWriter.TryRead(pawn, out nint pawnVtable);
            CodeWriter.TryRead(pawnVtable + ActorFindComponentByClassSlot, out nint findComponent);
            nint variantClass = s_variantComponentClass();
            nint component = findComponent != 0 && variantClass != 0 ? ((delegate* unmanaged<nint, nint, nint>)findComponent)(pawn, variantClass) : 0;
            CodeWriter.TryRead(pawn + FixedCharacterVariantComponent, out nint field);
            if (component == 0)
            {
                component = field;
            }

            log($"step 8: variant component 0x{component:X} (field +0x488 0x{field:X}); ApplyVariant(skin 0x{skin:X})");
            // Its crash (2026-10-29) was the skin the garbage collector had deleted; it is found or loaded at the KO now.
            if (component != 0)
            {
                s_applyVariant(component, skin);
                log("step 8: ApplyVariant done");
            }
        }
        else
        {
            log("step 8: no skin; ApplyVariant skipped");
        }
    }

    /// <summary>SetupPlayerInput(GS, pawn, LocalControllerId, IMC, prefs, ff) from the pawn's own player data.</summary>
    internal static void BindInput(nint gameState, nint pawn, string step, Action<string>? log = null)
    {
        nint data = pawn + Mvs.FixedCharacterGameplayPlayerData;
        CodeWriter.TryRead(data + PlayerDataLocalControllerId, out int controller);
        CodeWriter.TryRead(data + PlayerDataInputMappingContext, out nint mapping);
        CodeWriter.TryRead(data + PlayerDataInputPreferences, out byte preferences);
        CodeWriter.TryRead(data + PlayerDataForceFeedbackOverride, out byte forceFeedback);
        CodeWriter.TryRead(pawn + Mvs.PawnPlayerIndex, out int index);
        int controllerId = controller != -1 ? controller : s_matchType == MatchSettings.LocalPlayMatchType ? index : 0;
        log ??= Log;
        log($"{step}: SetupPlayerInput(0x{gameState:X}, 0x{pawn:X}, controller {controllerId} (data {controller}), IMC 0x{mapping:X} ({Name(mapping)}), prefs {preferences}, ff {forceFeedback})");
        s_setupPlayerInput(gameState, pawn, controllerId, mapping, preferences, forceFeedback);
        log($"{step}: SetupPlayerInput done; {State(gameState, pawn, index)}");
    }

    /// <summary>
    /// Hook B, after DisableTrackedObject(<paramref name="obj"/>), which was the registered pawn of
    /// <paramref name="playerIndex"/> before it: if that index's netcode input is now gone and another pawn is registered
    /// for it, that pawn's input is registered again. Its buffer still in PlayerInputBuffers: only the session entry
    /// (RegisterInputBuffer); otherwise SetupPlayerInput, as at the swap.
    /// </summary>
    public static void AfterDisable(nint gameState, nint obj, int playerIndex)
    {
        if (!KoSwaps || s_registeredByIndex == null)
        {
            return;
        }

        nint input = SessionInput(gameState, playerIndex, out _);
        nint other = s_registeredByIndex(gameState, playerIndex);
        if (input != 0 || other == 0 || other == obj)
        {
            Log($"disable: 0x{obj:X} ({Name(obj)}) index {playerIndex}: input[{playerIndex}] 0x{input:X}, registered 0x{other:X}; nothing to rebind");
            return;
        }

        Log($"disable: 0x{obj:X} ({Name(obj)}) index {playerIndex} cleared the input of registered pawn 0x{other:X} ({Name(other)}); rebinding");
        var (buffer, iface) = FindInputBuffer(gameState, other);
        if (iface != 0 && CodeWriter.TryRead(gameState + GameStateNetcodeSession, out nint session) && session != 0)
        {
            Log($"disable: buffer 0x{buffer:X} still in PlayerInputBuffers; RegisterInputBuffer(0x{session:X}, 0x{iface:X})");
            RegisterInputBuffer(session, iface);
            Log($"disable: rebound; {State(gameState, other, playerIndex)}");
            return;
        }

        if (CodeWriter.TryRead(other + Mvs.FixedCharacterGameplayPlayerData + PlayerDataIsBot, out byte isBot) && isBot != 0)
        {
            RebindBot(gameState, other, playerIndex);
            return;
        }

        BindInput(gameState, other, "disable");
    }

    /// <summary>
    /// A bot's input after the disable cleared it (2026-10-31: the first bot swap froze the match). SetupPlayerInput gives any
    /// pawn that isn't the local player a remote buffer (mode 2, 0x012672D9), which waits for network input that never comes;
    /// SetupBotController's is mode 3 (0x01266D69). Otherwise the two do the same for a remote pawn (player index, add to
    /// PlayerInputBuffers, RegisterInputBuffer), so: SetupPlayerInput, then the buffer's mode set to 3 (interface vtable +0x70).
    /// Never in local play or for the session's own index, where SetupPlayerInput would hand the bot a PlayerController.
    /// </summary>
    private static void RebindBot(nint gameState, nint pawn, int playerIndex)
    {
        CodeWriter.TryRead(gameState + GameStateLocalPlay, out byte localPlay);
        if (!CodeWriter.TryRead(gameState + GameStateNetcodeSession, out nint session) || session == 0
            || !CodeWriter.TryRead(session + Mvs.SessionPlayerIndex, out int localIndex) || localIndex == playerIndex || localPlay != 0)
        {
            Log($"disable (bot): index {playerIndex}: local play {localPlay} or the session's own index; NOT rebound");
            return;
        }

        BindInput(gameState, pawn, "disable (bot)");
        var (buffer, iface) = FindInputBuffer(gameState, pawn);
        if (iface == 0 || !CodeWriter.TryRead(iface, out nint vtable) || !CodeWriter.TryRead(vtable + InputBufferSetModeSlot, out nint setMode) || setMode == 0)
        {
            Log($"disable (bot): buffer 0x{buffer:X} interface 0x{iface:X}: no SetMode; the bot's input stays remote");
            return;
        }

        ((delegate* unmanaged<nint, byte, void>)setMode)(iface, BotInputMode);
        Log($"disable (bot): buffer 0x{buffer:X} mode {BotInputMode} (AI); {State(gameState, pawn, playerIndex)}");
    }

    /// <summary>The pawn's entry in PlayerInputBuffers (a component the pawn owns), or (0, 0).</summary>
    internal static (nint Buffer, nint Interface) FindInputBuffer(nint gameState, nint pawn)
    {
        if (!CodeWriter.TryRead(gameState + GameStatePlayerInputBuffers, out nint items) || !CodeWriter.TryRead(gameState + GameStatePlayerInputBuffers + 8, out int count)
            || items == 0 || count is <= 0 or > 64)
        {
            return (0, 0);
        }

        for (int i = 0; i < count; i++)
        {
            if (CodeWriter.TryRead(items + i * 16, out nint buffer) && buffer != 0 && CodeWriter.TryRead(buffer + ComponentOwner, out nint owner) && owner == pawn
                && CodeWriter.TryRead(items + i * 16 + 8, out nint iface) && iface != 0)
            {
                return (buffer, iface);
            }
        }

        return (0, 0);
    }

    internal static string State(nint gameState, nint pawn, int index)
    {
        CodeWriter.TryRead(gameState + GameStateDeferredDisable, out byte deferred);
        CodeWriter.TryRead(gameState + GameStatePlayerInputBuffers + 8, out int buffers);
        nint input = SessionInput(gameState, index, out int entries);
        nint registered = s_registeredByIndex != null && index is >= 0 and < 16 ? s_registeredByIndex(gameState, index) : 0;
        var (buffer, _) = FindInputBuffer(gameState, pawn);
        return $"deferred {deferred} buffers {buffers} (this pawn's 0x{buffer:X}) session entries {entries} input[{index}] 0x{input:X} "
            + $"registered[{index}] 0x{registered:X}{(registered == pawn ? " (this)" : "")}";
    }

    private static void Log(string line) => s_log?.Info($"[SquadSwap] {line}");

    /// <summary>The object name of an asset path ("/Game/X/character_C017.character_C017" is "character_C017").</summary>
    internal static string ObjectName(string path) => path[(path.LastIndexOf('.') + 1)..];

    /// <summary>
    /// A squad fighter's CharacterData (loaded from <paramref name="assetPath"/>: LoadAsset_Blocking returns it at once when it
    /// is already loaded, so nothing searches the object array first) and its default skin (loaded from the CharacterData's
    /// DefaultSkin soft pointer). Game thread only.
    /// </summary>
    internal static (nint Character, nint Skin) LoadFighter(string assetPath)
    {
        if (s_finder is not { } finder)
        {
            return (0, 0);
        }

        nint character = LoadObject(finder, assetPath);
        Log($"KO: loaded {assetPath}: 0x{character:X} ({Name(character)})");

        if (character == 0)
        {
            return (0, 0);
        }

        // The DefaultSkin soft pointer by its path only (the weak part and the sub-path left empty, so it resolves by path).
        // SQUAD VARIANTS TEST (2026-10-30): the skin chosen in the pregame's variants panel instead, when there is one.
        var soft = new byte[SoftPtrSize];
        if (SquadVariants.ChosenSkinPath(assetPath) is { } chosen)
        {
            chosen.CopyTo(soft, SoftPtrAssetPath);
            return (character, LoadSoft(finder, soft, "the chosen skin of " + ObjectName(assetPath)));
        }

        if (!CodeWriter.TryRead(character + CharacterDataDefaultSkin + SoftPtrAssetPath, soft.AsSpan(SoftPtrAssetPath, SoftPtrAssetPathSize)))
        {
            return (character, 0);
        }

        return (character, LoadSoft(finder, soft, "the default skin of " + ObjectName(assetPath)));
    }

    /// <summary>
    /// ONLINE SQUAD TEST: a frozen pick's CharacterData and skin: the skin the squad froze for it (its asset path), else the
    /// fighter's default skin; never this client's own variant choice, so every client loads the same skin. Game thread only.
    /// </summary>
    internal static (nint Character, nint Skin) LoadPick(SquadPicker.MatchPick pick)
    {
        if (s_finder is not { } finder)
        {
            return (0, 0);
        }

        nint character = LoadObject(finder, pick.AssetPath);
        Log($"KO: loaded {pick.AssetPath}: 0x{character:X} ({Name(character)})");
        if (character == 0)
        {
            return (0, 0);
        }

        if (pick.SkinPath is { Length: > 0 } skinPath)
        {
            nint frozen = LoadObject(finder, skinPath);
            Log($"KO: the frozen skin of {ObjectName(pick.AssetPath)}, {skinPath}: 0x{frozen:X} ({Name(frozen)})");
            return (character, frozen);
        }

        var soft = new byte[SoftPtrSize];
        return CodeWriter.TryRead(character + CharacterDataDefaultSkin + SoftPtrAssetPath, soft.AsSpan(SoftPtrAssetPath, SoftPtrAssetPathSize))
            ? (character, LoadSoft(finder, soft, "the default skin of " + ObjectName(pick.AssetPath)))
            : (character, 0);
    }

    /// <summary>
    /// The object a soft pointer (0x30 bytes) names, loaded if need be (LoadAsset_Blocking, or LoadClassAsset_Blocking for a
    /// soft class pointer). 0 when it does not load.
    /// </summary>
    private static nint LoadSoft(ObjectFinder finder, byte[] soft, string what, string function = "LoadAsset_Blocking")
    {
        var image = s_image;
        nint library = Kismet(finder);
        var load = image == null ? null : Reflection.Find(finder, image, "KismetSystemLibrary", function);
        if (library == 0 || load?.Signature.Reflected is not { ReturnValueOffset: >= 0 } l)
        {
            s_log?.Info($"[SquadSwap] cannot load {what}: {function} is missing");
            return 0;
        }

        Span<byte> parameters = stackalloc byte[l.ParmsSize];
        parameters.Clear();
        int input = l.Parameters.FirstOrDefault(p => !p.IsReturn)?.Offset ?? 0;
        soft.AsSpan(0, Math.Min(soft.Length, l.ReturnValueOffset - input)).CopyTo(parameters[input..]);
        Reflection.Invoke(load, library, parameters);
        nint loaded = MemoryMarshal.Read<nint>(parameters[l.ReturnValueOffset..]);
        Log($"KO: {what}: 0x{loaded:X} ({Name(loaded)})");
        return loaded;
    }

    /// <summary>
    /// The object at <paramref name="path"/>, loaded if need be: KismetSystemLibrary MakeSoftObjectPath,
    /// Conv_SoftObjPathToSoftObjRef, LoadAsset_Blocking, as ServerStatusPanel.LoadClass does for a class. 0 when it does not
    /// load. Game thread only.
    /// </summary>
    internal static unsafe nint LoadObject(ObjectFinder finder, string path, bool asClass = false)
    {
        // asClass loads a class (a widget's _C) the same way, with the class functions.
        var image = s_image;
        nint library = Kismet(finder);
        var make = image == null ? null : Reflection.Find(finder, image, "KismetSystemLibrary", asClass ? "MakeSoftClassPath" : "MakeSoftObjectPath");
        var conv = image == null ? null : Reflection.Find(finder, image, "KismetSystemLibrary", asClass ? "Conv_SoftClassPathToSoftClassRef" : "Conv_SoftObjPathToSoftObjRef");
        var load = image == null ? null : Reflection.Find(finder, image, "KismetSystemLibrary", asClass ? "LoadClassAsset_Blocking" : "LoadAsset_Blocking");
        if (library == 0 || make?.Signature.Reflected is not { } m || conv?.Signature.Reflected is not { } c || load?.Signature.Reflected is not { } l
            || m.ReturnValueOffset < 0 || c.ReturnValueOffset < 0 || l.ReturnValueOffset < 0)
        {
            s_log?.Info($"[SquadSwap] cannot load {path}: a KismetSystemLibrary function is missing");
            return 0;
        }

        // The FString argument: our own characters, alive for the process (the engine copies what it keeps), one per path.
        if (!s_pathChars.TryGetValue(path, out nint chars))
        {
            chars = Marshal.StringToHGlobalUni(path);
            s_pathChars[path] = chars;
        }
        var text = new FString { Data = (char*)chars, Count = path.Length + 1, Max = path.Length + 1 };
        Span<byte> first = stackalloc byte[m.ParmsSize];
        first.Clear();
        int input = m.Parameters.FirstOrDefault(p => !p.IsReturn)?.Offset ?? 0;
        MemoryMarshal.Write(first[input..], in text);
        Reflection.Invoke(make, library, first);

        Span<byte> second = stackalloc byte[c.ParmsSize];
        second.Clear();
        first.Slice(m.ReturnValueOffset, Math.Min(m.ParmsSize - m.ReturnValueOffset, c.ReturnValueOffset)).CopyTo(second);
        Reflection.Invoke(conv, library, second);

        Span<byte> third = stackalloc byte[l.ParmsSize];
        third.Clear();
        second.Slice(c.ReturnValueOffset, Math.Min(c.ParmsSize - c.ReturnValueOffset, l.ReturnValueOffset)).CopyTo(third);
        Reflection.Invoke(load, library, third);
        return MemoryMarshal.Read<nint>(third[l.ReturnValueOffset..]);
    }

    /// <summary>
    /// KismetSystemLibrary's class default object: found by one object walk the first time (at the first preload, on a
    /// loading screen), then kept; looked for again only if the object array no longer lists it.
    /// </summary>
    private static nint Kismet(ObjectFinder finder)
    {
        if (s_kismet == 0 || !finder.IsLive(s_kismet))
        {
            s_kismet = finder.FindDefaultObject(finder.FindClass("KismetSystemLibrary"));
        }

        return s_kismet;
    }

    /// <summary>The fighter class a CharacterData names (NewNetcodeBaseCharacter, a soft class pointer), loaded if need be.</summary>
    internal static nint LoadFighterClass(nint character)
    {
        if (s_finder is not { } finder || character == 0)
        {
            return 0;
        }

        var soft = new byte[SoftPtrSize];
        if (!CodeWriter.TryRead(character + CharacterDataNetcodeCharacter + SoftPtrAssetPath, soft.AsSpan(SoftPtrAssetPath, SoftPtrAssetPathSize)))
        {
            return 0;
        }

        return LoadSoft(finder, soft, "the fighter class of " + Name(character), "LoadClassAsset_Blocking");
    }

    /// <summary>
    /// At match load (the SpawnPawns hook, on the loading screen), each frozen pick's CharacterData, skin (the frozen one, else
    /// the default) and fighter class are loaded and put in the garbage collector's root set (<see cref="Root"/>), so a KO swap
    /// mid-match neither waits on a blocking load nor holds a pointer the collector has freed. Rooted for the session.
    /// </summary>
    internal static void PreloadPicks(IReadOnlyList<SquadPicker.MatchPick> squad)
    {
        long started = Environment.TickCount64;
        foreach (var fighter in squad)
        {
            var (character, skin) = LoadPick(fighter);
            nint fighterClass = LoadFighterClass(character);
            bool c = Root(character), s = Root(skin), k = Root(fighterClass);
            Log($"preload: {fighter.Slug}: CharacterData 0x{character:X} ({Name(character)}) rooted {c}, skin 0x{skin:X} ({Name(skin)}) rooted {s}, "
                + $"class 0x{fighterClass:X} ({Name(fighterClass)}) rooted {k}");
            // Swap hitch (2026-10-29: a fighter's first RegisterNewPawn took 86 ms, later ones 3 ms): what the CharacterData
            // and the skin name by soft reference (HUD portraits and icons, the skin's meshes and materials, ...), loaded and
            // rooted now, so a first KO swap does not load them mid-match.
            PreloadReferences(character, fighter.Slug + " CharacterData");
            PreloadReferences(skin, fighter.Slug + " skin");
            // Swap hitch (a registration probe, 30 Oct: a fighter's first registration of a session loaded 74-85 montages, 50-74 ms
            // of its 59-82 ms): the montages its registration's CacheAnimations loads, loaded and rooted now.
            PreloadBranchMontages(fighterClass, fighter.Slug);
            // Round 6 (2026-10-30: registrations still sync-loaded 8-42 montages a fighter: hit reacts, evades, parries, item
            // pickups and throws, an emote): what the fighter class's default object and its default components (hit reacts,
            // parry, interact, ...) name by soft reference, maps included, loaded and rooted now.
            PreloadFighterDefaults(fighterClass, fighter.Slug);
        }

        Log($"preload: {squad.Count} picks in {Environment.TickCount64 - started} ms; {s_rooted.Count} objects rooted this session");
    }

    /// <summary>
    /// Swap hitch: every asset <paramref name="obj"/> names by soft reference, loaded (LoadAsset_Blocking /
    /// LoadClassAsset_Blocking) and rooted: its class's SoftObjectProperty and SoftClassProperty fields, those inside its
    /// struct fields (two levels) and arrays of soft references. Through the class's FField lists, no object walk. At most
    /// 400 a fighter; logged with the time it took.
    /// </summary>
    private static (int Found, int Loaded) PreloadReferences(nint obj, string what, HashSet<(long, long)>? shared = null, List<string>? sharedNames = null, bool log = true)
    {
        if (s_finder is not { } finder || obj == 0 || !CodeWriter.TryRead(obj + Mvs.ObjectClassPrivate, out nint uclass) || uclass == 0)
        {
            return (0, 0);
        }

        long started = Environment.TickCount64;
        int found = 0, loaded = 0;
        var seen = shared ?? new HashSet<(long, long)>();
        var names = sharedNames ?? new List<string>();

        void Load(nint softPtr, bool asClass)
        {
            var soft = new byte[SoftPtrSize];
            if (!finder.Memory.TryRead(softPtr + SoftPtrAssetPath, soft.AsSpan(SoftPtrAssetPath, SoftPtrAssetPathSize)))
            {
                return;
            }

            long package = BitConverter.ToInt64(soft, SoftPtrAssetPath), asset = BitConverter.ToInt64(soft, SoftPtrAssetPath + 8);
            if (package == 0 || !seen.Add((package, asset)))
            {
                return;
            }

            // Never a map (a level package loaded as an asset would be a world).
            string packageName = finder.Names.ToString(new FName { Index = (int)package, Number = (int)(package >> 32) }) ?? "";
            if (packageName.Contains("/Maps/", StringComparison.OrdinalIgnoreCase) || packageName.Contains("/Levels/", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            found++;
            nint result = LoadSoftQuiet(finder, soft, asClass ? "LoadClassAsset_Blocking" : "LoadAsset_Blocking");
            if (result != 0)
            {
                loaded++;
                Root(result, quiet: true);
                if (names.Count < 12)
                {
                    names.Add(Name(result));
                }
            }
        }

        void Visit(nint container, nint structure, int depth)
        {
            for (int up = 0; structure != 0 && up < 16; up++)
            {
                finder.Memory.TryRead(structure + Reflection.UStructChildProperties, out nint field);
                for (int guard = 0; field != 0 && guard < 2048 && found < 400; guard++)
                {
                    finder.Memory.TryRead(field + Reflection.FFieldClassPrivate, out nint fieldClass);
                    finder.Memory.TryRead(fieldClass, out FName typeName);
                    string type = finder.Names.ToString(typeName) ?? "";
                    finder.Memory.TryRead(field + Reflection.FPropertyOffset, out int offset);
                    finder.Memory.TryRead(field + Reflection.FPropertyArrayDim, out int dim);
                    finder.Memory.TryRead(field + Reflection.FPropertyElementSize, out int size);
                    dim = Math.Clamp(dim, 1, 64);
                    for (int i = 0; i < dim; i++)
                    {
                        nint at = container + offset + i * size;
                        if (type is "SoftObjectProperty" or "SoftClassProperty")
                        {
                            Load(at, type == "SoftClassProperty");
                        }
                        else if (type == "StructProperty" && depth < 2 && finder.Memory.TryRead(field + PropertyInner, out nint inner) && inner != 0)
                        {
                            Visit(at, inner, depth + 1);
                        }
                        else if (type == "ArrayProperty" && finder.Memory.TryRead(field + PropertyInner, out nint innerField) && innerField != 0)
                        {
                            finder.Memory.TryRead(innerField + Reflection.FFieldClassPrivate, out nint innerClass);
                            finder.Memory.TryRead(innerClass, out FName innerType);
                            string innerName = finder.Names.ToString(innerType) ?? "";
                            finder.Memory.TryRead(innerField + Reflection.FPropertyElementSize, out int innerSize);
                            if (innerName is "SoftObjectProperty" or "SoftClassProperty" && innerSize > 0 && finder.Memory.TryRead(at, out nint data)
                                && finder.Memory.TryRead(at + 8, out int count) && data != 0 && count is > 0 and <= 256)
                            {
                                for (int e = 0; e < count; e++)
                                {
                                    Load(data + e * innerSize, innerName == "SoftClassProperty");
                                }
                            }
                        }
                        else if (type == "MapProperty" && finder.Memory.TryRead(field + MapPropertyValueProp, out nint valueField) && valueField != 0)
                        {
                            // Round 6: a TMap whose values are soft references (e.g. montages by name): each allocated element's value.
                            finder.Memory.TryRead(valueField + Reflection.FFieldClassPrivate, out nint valueClass);
                            finder.Memory.TryRead(valueClass, out FName valueType);
                            string valueName = finder.Names.ToString(valueType) ?? "";
                            finder.Memory.TryRead(field + MapPropertyLayoutValueOffset, out int valueOffset);
                            finder.Memory.TryRead(field + MapPropertyLayoutSize, out int elementSize);
                            if (valueName is "SoftObjectProperty" or "SoftClassProperty" && elementSize > 0 && valueOffset >= 0 && valueOffset < elementSize)
                            {
                                foreach (nint element in MapElements(at, elementSize, 256))
                                {
                                    Load(element + valueOffset, valueName == "SoftClassProperty");
                                }
                            }
                        }
                    }

                    finder.Memory.TryRead(field + Reflection.FFieldNext, out field);
                }

                finder.Memory.TryRead(structure + Mvs.StructSuperStruct, out structure);
            }
        }

        Visit(obj, uclass, 0);
        if (log)
        {
            Log($"preload: {what}: {found} soft references, {loaded} loaded and rooted in {Environment.TickCount64 - started} ms (first: {string.Join(", ", names)})");
        }

        return (found, loaded);
    }

    // FMapProperty (UE 5.1): KeyProp +0x78, ValueProp +0x80, MapLayout +0x88 (ValueOffset; SetLayout: HashNextIdOffset,
    // HashIndexOffset, Size). A TMap in memory: its TSparseArray (Data, ArrayNum, ArrayMax, AllocationFlags: 4 inline words at
    // +0x10, secondary pointer +0x20, NumBits +0x28, MaxBits +0x2C).
    private const int MapPropertyValueProp = 0x80;
    private const int MapPropertyLayoutValueOffset = 0x88;
    private const int MapPropertyLayoutSize = 0x94;

    /// <summary>Round 6: the allocated elements of the TMap at <paramref name="map"/> (element stride <paramref name="size"/>).</summary>
    private static List<nint> MapElements(nint map, int size, int max)
    {
        var elements = new List<nint>();
        if (!CodeWriter.TryRead(map, out nint data) || !CodeWriter.TryRead(map + 8, out int num) || data == 0 || num <= 0 || num > 4096
            || !CodeWriter.TryRead(map + 0x2C, out int maxBits))
        {
            return elements;
        }

        nint bits = map + 0x10;
        if (maxBits > 128 && !CodeWriter.TryRead(map + 0x20, out bits))
        {
            return elements;
        }

        for (int i = 0; bits != 0 && i < num && elements.Count < max; i++)
        {
            if (CodeWriter.TryRead(bits + (i / 32) * 4, out uint word) && (word & (1u << (i % 32))) != 0)
            {
                elements.Add(data + i * size);
            }
        }

        return elements;
    }

    /// <summary>
    /// Round 6 (swap hitch): every asset the fighter class's default object names by soft reference, and every one its default
    /// components name (the object fields of the default object whose value is its own subobject: hit reacts, parry, interact,
    /// ...), loaded and rooted. One log line per fighter.
    /// </summary>
    private static void PreloadFighterDefaults(nint fighterClass, string slug)
    {
        if (s_finder is not { } finder || fighterClass == 0 || !CodeWriter.TryRead(fighterClass + ClassDefaultObject, out nint cdo) || cdo == 0)
        {
            return;
        }

        long started = Environment.TickCount64;
        var seen = new HashSet<(long, long)>();
        var names = new List<string>();
        var (found, loaded) = PreloadReferences(cdo, "", seen, names, log: false);
        int components = 0;
        var visited = new HashSet<nint>();
        for (nint structure = fighterClass, up = 0; structure != 0 && up < 32; up++)
        {
            finder.Memory.TryRead(structure + Reflection.UStructChildProperties, out nint field);
            for (int guard = 0; field != 0 && guard < 2048; guard++)
            {
                finder.Memory.TryRead(field + Reflection.FFieldClassPrivate, out nint fieldClass);
                finder.Memory.TryRead(fieldClass, out FName typeName);
                finder.Memory.TryRead(field + Reflection.FPropertyOffset, out int offset);
                if (finder.Names.ToString(typeName) == "ObjectProperty" && finder.Memory.TryRead(cdo + offset, out nint value) && value != 0
                    && CodeWriter.TryRead(value + Mvs.ObjectOuterPrivate, out nint outer) && outer == cdo && visited.Add(value))
                {
                    components++;
                    var (f, l) = PreloadReferences(value, "", seen, names, log: false);
                    found += f;
                    loaded += l;
                }

                finder.Memory.TryRead(field + Reflection.FFieldNext, out field);
            }

            finder.Memory.TryRead(structure + Mvs.StructSuperStruct, out structure);
        }

        Log($"preload: {slug} fighter defaults: default object and {components} default components, {found} soft references, {loaded} loaded and rooted "
            + $"in {Environment.TickCount64 - started} ms (first: {string.Join(", ", names)})");
    }

    // Swap hitch: what FightCharacterBase's CacheAnimations walks (Blueprint bytecode; SDK dump), from the fighter class's
    // default object (UClass::ClassDefaultObject +0x120): Branches +0x7F0, CacheBranches +0x7F8, CacheFads +0x808 (FADs),
    // BranchesOverride +0x820. UPfgBranchGroup: Branches +0x40 (FPfgBranchData, 0x20 each, Action the FAD at +0); SubGroups
    // +0x50. UPfgFixedAnimDataAsset: ReferenceMontage +0x50 (TSoftObjectPtr<UAnimMontage>), what CacheAnimations loads
    // synchronously (UPfgBranchManager::CacheAnimations 0x011DC9C0 -> 0x011F83E0 -> LoadSynchronous 0x00EE4E10).
    private const int ClassDefaultObject = 0x120;
    private const int FighterBranches = 0x7F0;
    private const int FighterCacheBranches = 0x7F8;
    private const int FighterCacheFads = 0x808;
    private const int FighterBranchesOverride = 0x820;
    private const int BranchGroupBranches = 0x40;
    private const int BranchGroupSubGroups = 0x50;
    private const int BranchDataSize = 0x20;
    private const int AnimDataReferenceMontage = 0x50;
    private const int AnimDataDependencies = 0x140;   // UPfgFixedAnimDataAsset::Dependencies, TArray<UPfgFixedAnimDataAsset*>
    // Round 8b: UBlueprintGeneratedClass (SDK dump): ComponentTemplates +0x260, SimpleConstructionScript +0x290,
    // InheritableComponentHandler +0x298. USimpleConstructionScript::AllNodes +0x48; USCS_Node::ComponentTemplate +0x40.
    // UInheritableComponentHandler::Records +0x38, FComponentOverrideRecord 0x78 each, ComponentTemplate at +0x08.
    private const int BlueprintComponentTemplates = 0x260;
    private const int BlueprintConstructionScript = 0x290;
    private const int BlueprintInheritableComponentHandler = 0x298;
    private const int ConstructionScriptAllNodes = 0x48;
    private const int ScsNodeComponentTemplate = 0x40;
    private const int ComponentHandlerRecords = 0x38;
    private const int ComponentOverrideRecordSize = 0x78;
    private const int ComponentOverrideRecordTemplate = 0x08;

    /// <summary>
    /// Swap hitch: on the loading screen, each montage a fighter's first registration would load mid-match. Its
    /// OnRegisterPawn's CacheAnimations runs UPfgBranchManager::CacheAnimations on every branch group the fighter names, which
    /// LoadSynchronous's each branch's FAD ReferenceMontage, then follows the montage's notifies into further branch groups
    /// and each group's SubGroups. The same walk here, from the fighter class's default object (no pawn needed; no object
    /// array walk): every ReferenceMontage loaded (LoadAsset_Blocking) and rooted; a loaded montage's notifies (reflection,
    /// <see cref="NotifyBranchGroups"/>) give the further groups. Each object's class is checked by name before its layout is
    /// read. At most 64 groups deep and 2000 FADs a fighter; logged with the time it took.
    /// </summary>
    private static void PreloadBranchMontages(nint fighterClass, string slug)
    {
        if (s_finder is not { } finder || fighterClass == 0 || !CodeWriter.TryRead(fighterClass + ClassDefaultObject, out nint cdo) || cdo == 0)
        {
            Log($"preload: {slug} branch montages: no fighter class default object (class 0x{fighterClass:X})");
            return;
        }

        long started = Environment.TickCount64;
        var groups = new HashSet<nint>();
        var fads = new HashSet<nint>();
        int loaded = 0, failed = 0;
        var pending = new Stack<nint>();

        // 2026-10-30 (swap hitch): a fighter's groups are Blueprint subclasses of PfgBranchGroup (MvsBranchGroup_BaseDefault_C,
        // Base_TerrainTech_BranchGroup_C, ...), so the class chain is checked, not the class's own name.
        void Group(nint group)
        {
            if (group != 0 && !groups.Contains(group) && IsBranchGroup(group))
            {
                pending.Push(group);
            }
        }

        void Fad(nint fad)
        {
            if (fad == 0 || fads.Count >= 2000 || !fads.Add(fad) || ClassName(fad) != "PfgFixedAnimDataAsset")
            {
                return;
            }

            var soft = new byte[SoftPtrSize];
            if (!CodeWriter.TryRead(fad + AnimDataReferenceMontage + SoftPtrAssetPath, soft.AsSpan(SoftPtrAssetPath, SoftPtrAssetPathSize))
                || BitConverter.ToInt64(soft, SoftPtrAssetPath) == 0)
            {
                return;
            }

            nint montage = LoadSoftQuiet(finder, soft, "LoadAsset_Blocking");
            if (montage == 0)
            {
                failed++;
                return;
            }

            loaded++;
            Root(montage, quiet: true);
            foreach (nint further in NotifyBranchGroups(finder, montage))
            {
                Group(further);
            }

            // 2026-10-30 (swap hitch): the FADs this one depends on (UPfgFixedAnimDataAsset::Dependencies), which a registration
            // loads too. The fads set and its 2000 cap stop cycles.
            foreach (nint dependency in PointerArray(fad + AnimDataDependencies, 1024))
            {
                Fad(dependency);
            }
        }

        // The fighter's own groups and FADs, as its CacheAnimations and CacheFads name them.
        CodeWriter.TryRead(cdo + FighterBranches, out nint branches);
        CodeWriter.TryRead(cdo + FighterBranchesOverride, out nint branchesOverride);
        Group(branches);
        Group(branchesOverride);
        foreach (nint group in PointerArray(cdo + FighterCacheBranches, 256))
        {
            Group(group);
        }

        foreach (nint fad in PointerArray(cdo + FighterCacheFads, 512))
        {
            Fad(fad);
        }

        // Round 8 (2026-10-31, the Deck: a swap still sync-loaded 22 montages, Garnet's 75 ms of a 133 ms swap: hit reacts,
        // parries, tumbles, item throws, the default emote): the groups and FADs the default object's components and their
        // instanced subobjects point at (hit react / parry branch group sources, the emote component's EmoteBranchAction, ...).
        int seeded = groups.Count + pending.Count + fads.Count;
        var visited = new HashSet<nint>();
        AnimSeeds(finder, cdo, cdo, Group, Fad, visited, 0);
        // Round 8b (the Deck, same day: Iron Giant still loaded his hit reacts, parries and tumbles): a Blueprint fighter's
        // components are not the default object's subobjects. They are templates the class owns: its own (ComponentTemplates,
        // SimpleConstructionScript nodes) and its overrides of a parent Blueprint's (InheritableComponentHandler records, e.g.
        // IronGiant_Fighter's BaseReactAbilitySystem_GEN_VARIABLE, whose BasicHitReact_Branches is
        // IronGiant_HitReact_BranchGroup). Every Blueprint class up the chain, each template walked as the default object is.
        int templates = 0;
        for (nint cls = fighterClass, up = 0; cls != 0 && up < 16 && ClassName(cls) == "BlueprintGeneratedClass"; up++)
        {
            foreach (nint template in PointerArray(cls + BlueprintComponentTemplates, 512))
            {
                templates++;
                AnimSeeds(finder, template, template, Group, Fad, visited, 0);
            }

            if (CodeWriter.TryRead(cls + BlueprintConstructionScript, out nint scs) && scs != 0)
            {
                foreach (nint node in PointerArray(scs + ConstructionScriptAllNodes, 512))
                {
                    if (CodeWriter.TryRead(node + ScsNodeComponentTemplate, out nint template) && template != 0)
                    {
                        templates++;
                        AnimSeeds(finder, template, template, Group, Fad, visited, 0);
                    }
                }
            }

            if (CodeWriter.TryRead(cls + BlueprintInheritableComponentHandler, out nint handler) && handler != 0
                && CodeWriter.TryRead(handler + ComponentHandlerRecords, out nint records) && CodeWriter.TryRead(handler + ComponentHandlerRecords + 8, out int count)
                && records != 0 && count is > 0 and <= 512)
            {
                for (int i = 0; i < count; i++)
                {
                    if (CodeWriter.TryRead(records + i * ComponentOverrideRecordSize + ComponentOverrideRecordTemplate, out nint template) && template != 0)
                    {
                        templates++;
                        AnimSeeds(finder, template, template, Group, Fad, visited, 0);
                    }
                }
            }

            CodeWriter.TryRead(cls + Mvs.StructSuperStruct, out cls);
        }

        seeded = groups.Count + pending.Count + fads.Count - seeded;

        while (pending.Count > 0 && groups.Count < 512)
        {
            nint group = pending.Pop();
            if (!groups.Add(group))
            {
                continue;
            }

            if (CodeWriter.TryRead(group + BranchGroupBranches, out nint data) && CodeWriter.TryRead(group + BranchGroupBranches + 8, out int count) && data != 0 && count is > 0 and <= 4096)
            {
                for (int i = 0; i < count; i++)
                {
                    if (CodeWriter.TryRead(data + i * BranchDataSize, out nint fad))
                    {
                        Fad(fad);
                    }
                }
            }

            foreach (nint sub in PointerArray(group + BranchGroupSubGroups, 1024))
            {
                Group(sub);
            }
        }

        Log($"preload: {slug} branch montages: {groups.Count} branch groups, {fads.Count} FADs ({seeded} seeded from components and {templates} component templates), {loaded} montages loaded and rooted"
            + $"{(failed > 0 ? $", {failed} did not load" : "")} in {Environment.TickCount64 - started} ms (default object 0x{cdo:X} {Name(cdo)})");
    }

    /// <summary>
    /// Round 8: every object property of <paramref name="obj"/> (single, arrays, map values, one struct level down) whose value
    /// is a branch group (<paramref name="group"/>) or a FAD (<paramref name="fad"/>); a value inside the fighter's default
    /// object (a default component, an instanced branch group source, ...) is walked the same way, at most 4 deep.
    /// </summary>
    private static void AnimSeeds(ObjectFinder finder, nint obj, nint cdo, Action<nint> group, Action<nint> fad, HashSet<nint> visited, int depth)
    {
        if (obj == 0 || depth > 4 || visited.Count > 2000 || !visited.Add(obj) || !CodeWriter.TryRead(obj + Mvs.ObjectClassPrivate, out nint uclass) || uclass == 0)
        {
            return;
        }

        void Value(nint value)
        {
            if (value == 0 || value == obj)
            {
                return;
            }

            if (IsBranchGroup(value))
            {
                group(value);
            }
            else if (ClassName(value) == "PfgFixedAnimDataAsset")
            {
                fad(value);
            }
            else if (Inside(value, cdo))
            {
                AnimSeeds(finder, value, cdo, group, fad, visited, depth + 1);
            }
        }

        void Fields(nint container, nint structure, bool nested)
        {
            for (int up = 0; structure != 0 && up < 32; up++)
            {
                finder.Memory.TryRead(structure + Reflection.UStructChildProperties, out nint field);
                for (int guard = 0; field != 0 && guard < 2048; guard++)
                {
                    finder.Memory.TryRead(field + Reflection.FFieldClassPrivate, out nint fieldClass);
                    finder.Memory.TryRead(fieldClass, out FName typeName);
                    string type = finder.Names.ToString(typeName) ?? "";
                    finder.Memory.TryRead(field + Reflection.FPropertyOffset, out int offset);
                    nint at = container + offset;
                    if (type == "ObjectProperty" && CodeWriter.TryRead(at, out nint value))
                    {
                        Value(value);
                    }
                    else if (type == "StructProperty" && !nested && finder.Memory.TryRead(field + PropertyInner, out nint inner) && inner != 0)
                    {
                        Fields(at, inner, nested: true);
                    }
                    else if (type == "ArrayProperty" && finder.Memory.TryRead(field + PropertyInner, out nint innerField) && innerField != 0)
                    {
                        finder.Memory.TryRead(innerField + Reflection.FFieldClassPrivate, out nint innerClass);
                        finder.Memory.TryRead(innerClass, out FName innerType);
                        string innerName = finder.Names.ToString(innerType) ?? "";
                        if (innerName == "ObjectProperty")
                        {
                            foreach (nint item in PointerArray(at, 1024))
                            {
                                Value(item);
                            }
                        }
                        // Round 8c (the Deck: items were the last montages a swap loaded): an array of structs, each element's
                        // fields, e.g. MvsEquipComponent.ItemStateConfigs [{ItemState, BranchGroup, AttachSocket}].
                        else if (innerName == "StructProperty" && finder.Memory.TryRead(innerField + PropertyInner, out nint elementStruct) && elementStruct != 0
                            && finder.Memory.TryRead(innerField + Reflection.FPropertyElementSize, out int elementSize) && elementSize > 0
                            && CodeWriter.TryRead(at, out nint data) && CodeWriter.TryRead(at + 8, out int count) && data != 0 && count is > 0 and <= 256)
                        {
                            for (int e = 0; e < count; e++)
                            {
                                Fields(data + e * elementSize, elementStruct, nested: true);
                            }
                        }
                    }
                    else if (type == "MapProperty" && finder.Memory.TryRead(field + MapPropertyValueProp, out nint valueField) && valueField != 0)
                    {
                        finder.Memory.TryRead(valueField + Reflection.FFieldClassPrivate, out nint valueClass);
                        finder.Memory.TryRead(valueClass, out FName valueType);
                        finder.Memory.TryRead(field + MapPropertyLayoutValueOffset, out int valueOffset);
                        finder.Memory.TryRead(field + MapPropertyLayoutSize, out int elementSize);
                        if (finder.Names.ToString(valueType) == "ObjectProperty" && elementSize > 0 && valueOffset >= 0 && valueOffset < elementSize)
                        {
                            foreach (nint element in MapElements(at, elementSize, 256))
                            {
                                if (CodeWriter.TryRead(element + valueOffset, out nint item))
                                {
                                    Value(item);
                                }
                            }
                        }
                    }

                    finder.Memory.TryRead(field + Reflection.FFieldNext, out field);
                }

                finder.Memory.TryRead(structure + Mvs.StructSuperStruct, out structure);
            }
        }

        Fields(obj, uclass, nested: false);
    }

    /// <summary>Whether <paramref name="cdo"/> is on <paramref name="obj"/>'s outer chain (a subobject of it).</summary>
    private static bool Inside(nint obj, nint cdo)
    {
        nint outer = obj;
        for (int i = 0; i < 8 && CodeWriter.TryRead(outer + Mvs.ObjectOuterPrivate, out outer) && outer != 0; i++)
        {
            if (outer == cdo)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The non-null pointers of a TArray of object pointers at <paramref name="array"/> (at most <paramref name="max"/>).</summary>
    private static List<nint> PointerArray(nint array, int max)
    {
        var items = new List<nint>();
        if (CodeWriter.TryRead(array, out nint data) && CodeWriter.TryRead(array + 8, out int count) && data != 0 && count > 0 && count <= max)
        {
            for (int i = 0; i < count; i++)
            {
                if (CodeWriter.TryRead(data + i * 8, out nint item) && item != 0)
                {
                    items.Add(item);
                }
            }
        }

        return items;
    }

    /// <summary>The name of <paramref name="obj"/>'s class ("" when unreadable).</summary>
    private static string ClassName(nint obj) =>
        CodeWriter.TryRead(obj + Mvs.ObjectClassPrivate, out nint uclass) && uclass != 0 ? Name(uclass) : "";

    // Per class: whether it is PfgBranchGroup or derives from it (the preload runs on the game thread only).
    private static readonly Dictionary<nint, bool> s_branchGroupClasses = [];

    /// <summary>
    /// Whether <paramref name="obj"/>'s class is PfgBranchGroup or a subclass of it (fighters' groups are Blueprint subclasses):
    /// the class's SuperStruct chain, up to 32 levels, cached per class.
    /// </summary>
    private static bool IsBranchGroup(nint obj)
    {
        if (!CodeWriter.TryRead(obj + Mvs.ObjectClassPrivate, out nint uclass) || uclass == 0)
        {
            return false;
        }

        if (s_branchGroupClasses.TryGetValue(uclass, out bool known))
        {
            return known;
        }

        bool found = false;
        nint cls = uclass;
        for (int depth = 0; cls != 0 && depth < 32 && !found; depth++)
        {
            found = Name(cls) == "PfgBranchGroup";
            if (!CodeWriter.TryRead(cls + Mvs.StructSuperStruct, out cls))
            {
                break;
            }
        }

        s_branchGroupClasses[uclass] = found;
        return found;
    }

    /// <summary>
    /// The branch groups a loaded montage's notifies name (what CacheAnimations follows through its notifies' branch
    /// interface): through reflection, the montage's struct and array fields (two levels: Notifies, FAnimNotifyEvent) to its
    /// notify objects (an object field whose value's class name has "Notify"), and in those, every object field holding a
    /// PfgBranchGroup. No object array walk.
    /// </summary>
    private static List<nint> NotifyBranchGroups(ObjectFinder finder, nint montage)
    {
        var found = new List<nint>();
        var notifies = new HashSet<nint>();

        void Fields(nint container, nint structure, int depth, bool inNotify)
        {
            for (int up = 0; structure != 0 && up < 16; up++)
            {
                finder.Memory.TryRead(structure + Reflection.UStructChildProperties, out nint field);
                for (int guard = 0; field != 0 && guard < 2048; guard++)
                {
                    finder.Memory.TryRead(field + Reflection.FFieldClassPrivate, out nint fieldClass);
                    finder.Memory.TryRead(fieldClass, out FName typeName);
                    string type = finder.Names.ToString(typeName) ?? "";
                    finder.Memory.TryRead(field + Reflection.FPropertyOffset, out int offset);
                    nint at = container + offset;
                    if (type == "ObjectProperty" && finder.Memory.TryRead(at, out nint value) && value != 0)
                    {
                        string valueClass = ClassName(value);
                        if (IsBranchGroup(value))
                        {
                            found.Add(value);
                        }
                        else if (!inNotify && valueClass.Contains("Notify", StringComparison.OrdinalIgnoreCase) && notifies.Count < 256 && notifies.Add(value)
                            && finder.Memory.TryRead(value + Mvs.ObjectClassPrivate, out nint notifyClass))
                        {
                            Fields(value, notifyClass, 0, inNotify: true);
                        }
                    }
                    else if (type == "StructProperty" && depth < 2 && finder.Memory.TryRead(field + PropertyInner, out nint inner) && inner != 0)
                    {
                        Fields(at, inner, depth + 1, inNotify);
                    }
                    else if (type == "ArrayProperty" && depth < 2 && finder.Memory.TryRead(field + PropertyInner, out nint innerField) && innerField != 0)
                    {
                        finder.Memory.TryRead(innerField + Reflection.FFieldClassPrivate, out nint innerClass);
                        finder.Memory.TryRead(innerClass, out FName innerType);
                        string innerName = finder.Names.ToString(innerType) ?? "";
                        finder.Memory.TryRead(innerField + Reflection.FPropertyElementSize, out int innerSize);
                        if (finder.Memory.TryRead(at, out nint data) && finder.Memory.TryRead(at + 8, out int count) && data != 0 && count is > 0 and <= 1024 && innerSize > 0)
                        {
                            if (innerName == "StructProperty" && finder.Memory.TryRead(innerField + PropertyInner, out nint innerStruct) && innerStruct != 0)
                            {
                                for (int e = 0; e < count; e++)
                                {
                                    Fields(data + e * innerSize, innerStruct, depth + 1, inNotify);
                                }
                            }
                            else if (innerName == "ObjectProperty")
                            {
                                for (int e = 0; e < count; e++)
                                {
                                    if (finder.Memory.TryRead(data + e * innerSize, out nint item) && item != 0 && IsBranchGroup(item))
                                    {
                                        found.Add(item);
                                    }
                                }
                            }
                        }
                    }

                    finder.Memory.TryRead(field + Reflection.FFieldNext, out field);
                }

                finder.Memory.TryRead(structure + Mvs.StructSuperStruct, out structure);
            }
        }

        if (finder.Memory.TryRead(montage + Mvs.ObjectClassPrivate, out nint montageClass))
        {
            Fields(montage, montageClass, 0, inNotify: false);
        }

        return found;
    }

    /// <summary>LoadSoft without its per-object log line (the preload logs one summary).</summary>
    private static nint LoadSoftQuiet(ObjectFinder finder, byte[] soft, string function)
    {
        var image = s_image;
        nint library = Kismet(finder);
        var load = image == null ? null : Reflection.Find(finder, image, "KismetSystemLibrary", function);
        if (library == 0 || load?.Signature.Reflected is not { ReturnValueOffset: >= 0 } l)
        {
            return 0;
        }

        Span<byte> parameters = stackalloc byte[l.ParmsSize];
        parameters.Clear();
        int input = l.Parameters.FirstOrDefault(p => !p.IsReturn)?.Offset ?? 0;
        soft.AsSpan(0, Math.Min(soft.Length, l.ReturnValueOffset - input)).CopyTo(parameters[input..]);
        Reflection.Invoke(load, library, parameters);
        return MemoryMarshal.Read<nint>(parameters[l.ReturnValueOffset..]);
    }

    /// <summary>FStructProperty::Struct / FArrayProperty::Inner: the first field after FProperty (0x78 bytes in UE 5.1).</summary>
    private const int PropertyInner = 0x78;

    /// <summary>
    /// Puts <paramref name="obj"/> in the garbage collector's root set: EInternalObjectFlags::RootSet (1 &lt;&lt; 30, UE 5.1) on its
    /// FUObjectItem's Flags (+8), the item found from the object's InternalIndex (<see cref="ObjectFinder.ObjectItem"/>), as
    /// UObjectBase::AddToRoot does. The bit is checked once on a native class, which the engine always roots; if it is not
    /// set there, nothing is rooted. False when it could not be done (logged).
    /// </summary>
    internal static bool Root(nint obj, bool quiet = false)
    {
        if (s_finder is not { } finder || obj == 0)
        {
            return false;
        }

        if (s_rootSetOk == null)
        {
            nint native = finder.FindClass("KismetSystemLibrary");
            nint item = finder.ObjectItem(native);
            bool read = CodeWriter.TryRead(item + ObjectArray.ItemFlagsOffset, out int flags);
            s_rootSetOk = item != 0 && read && (flags & ObjectArray.RootSetFlag) != 0;
            Log($"root: check on native class 0x{native:X} ({Name(native)}): item 0x{item:X} flags 0x{flags:X8}; "
                + (s_rootSetOk == true ? $"RootSet 0x{ObjectArray.RootSetFlag:X8} is set, as expected" : "RootSet NOT set there: rooting is OFF this session"));
        }

        if (s_rootSetOk != true)
        {
            return false;
        }

        nint objectItem = finder.ObjectItem(obj);
        if (objectItem == 0 || !CodeWriter.TryRead(objectItem + ObjectArray.ItemFlagsOffset, out int before))
        {
            Log($"root: 0x{obj:X} ({Name(obj)}): no object array item (item 0x{objectItem:X}); not rooted");
            return false;
        }

        if ((before & ObjectArray.RootSetFlag) == 0)
        {
            // Atomically, as the engine sets item flags (the GC and the loader may set others concurrently).
            Interlocked.Or(ref *(int*)(objectItem + ObjectArray.ItemFlagsOffset), ObjectArray.RootSetFlag);
        }

        CodeWriter.TryRead(objectItem + ObjectArray.ItemFlagsOffset, out int after);
        s_rooted.Add(obj);
        if (!quiet)
        {
            Log($"root: 0x{obj:X} ({Name(obj)}) item 0x{objectItem:X} flags 0x{before:X8} -> 0x{after:X8}");
        }

        return (after & ObjectArray.RootSetFlag) != 0;
    }

    /// <summary>
    /// APfgFixedGameStateBase::DisableTrackedObject, entry hooked for Hook B (and Tag Team's): in a Squad Fight match, when <paramref name="obj"/>
    /// is the registered pawn of its player index (read before the original, which unregisters it), <see cref="AfterDisable"/>
    /// runs after the original. Outside such a match it only passes the call through.
    /// </summary>
    [UnmanagedCallersOnly]
    private static void DisableTrackedObject(nint gameState, nint obj)
    {
        // Tag Team (2026-11-20): Hook B also for the pawns a Tag Team KO swap retired or spawned (the KO swap's input
        // pairing is the same as Squad Fight's); a tag's own disables stay TagSwap's, below.
        bool koHook = s_on || (TagSwap.Active && s_tagKoPawns.Contains(obj));
        int index = koHook ? HookGuard.Run("SquadSwapDisableIndex", (gameState, obj), static s => RegisteredIndex(s.gameState, s.obj), -1) : -1;
        s_disable(gameState, obj);
        if (index >= 0)
        {
            HookGuard.Run("SquadSwapDisable", (gameState, obj, index), static s => AfterDisable(s.gameState, s.obj, s.index));
        }

        // Tag Team (2026-11-20): Hook B for tags (any object; it returns at once unless obj is one side of a tag). The KO
        // swap's own Hook B above is off in a Tag Team match (no Squad Fight world buff).
        if (TagSwap.Active)
        {
            HookGuard.Run("TagSwapDisable", (gameState, obj), static s => TagSwap.AfterDisable(s.gameState, s.obj));
        }
    }

    /// <summary>Tag Team (2026-11-20): GetRegisteredPawnByPlayerIndex(GS, index), 0 before Apply.</summary>
    internal static nint RegisteredPawn(nint gameState, int index) =>
        s_registeredByIndex != null && index is >= 0 and < 16 ? s_registeredByIndex(gameState, index) : 0;

    /// <summary>
    /// Tag Team (2026-11-20): UPfgNetcodeSession::RegisterInputBuffer(session, iface). On Epic, where it is inlined, its three
    /// steps: the interface's player index, the session's player entry for it (found or added), the interface in the entry.
    /// </summary>
    internal static void RegisterInputBuffer(nint session, nint iface)
    {
        if (session == 0 || iface == 0)
        {
            return;
        }

        if (s_registerInputBuffer != null)
        {
            s_registerInputBuffer(session, iface);
            return;
        }

        if (s_sessionPlayerFor == null || !CodeWriter.TryRead(iface, out nint vtable)
            || !CodeWriter.TryRead(vtable + InputInterfacePlayerIndexSlot, out nint getPlayerIndex) || getPlayerIndex == 0)
        {
            return;
        }

        int index = ((delegate* unmanaged<nint, int>)getPlayerIndex)(iface);
        nint entry = s_sessionPlayerFor(session, index);
        if (entry != 0)
        {
            *(nint*)(entry + SessionPlayerInput) = iface;
        }
    }

    // The player index of obj when it is the pawn GetRegisteredPawnByPlayerIndex finds for the index it holds, else -1.
    private static int RegisteredIndex(nint gameState, nint obj) =>
        s_registeredByIndex != null && CodeWriter.TryRead(obj + Mvs.PawnPlayerIndex, out int index) && index is >= 0 and < 16
            && s_registeredByIndex(gameState, index) == obj ? index : -1;

    /// <summary>The netcode session's input interface for player <paramref name="index"/> (0 when none), and how many entries it has.</summary>
    internal static nint SessionInput(nint gameState, int index, out int entries)
    {
        entries = 0;
        if (!CodeWriter.TryRead(gameState + GameStateNetcodeSession, out nint session) || session == 0
            || !CodeWriter.TryRead(session + SessionPlayers, out nint data) || !CodeWriter.TryRead(session + SessionPlayers + 8, out entries))
        {
            return 0;
        }

        for (int i = 0; i < entries && i < 16; i++)
        {
            if (CodeWriter.TryRead(data + i * SessionPlayerStride, out int playerIndex) && playerIndex == index)
            {
                return CodeWriter.TryRead(data + i * SessionPlayerStride + SessionPlayerInput, out nint input) ? input : 0;
            }
        }

        return 0;
    }

    /// <summary>An object's name for the log lines: "-" for none, "?" when unreadable.</summary>
    internal static string Name(nint obj) =>
        obj == 0 ? "-" : CodeWriter.TryRead(obj + Mvs.ObjectNamePrivate, out FName name) ? s_finder?.Names.ToString(name) ?? $"#{name.Index}" : "?";

    /// <summary>The 600-entry input ring and the last polled frame of one input component copied into another.</summary>
    internal static void CopyRing(nint from, nint to, int frame, string step, Action<string>? log = null)
    {
        log ??= Log;
        CodeWriter.TryRead(from + InputRing, out nint source);
        CodeWriter.TryRead(from + InputRing + 8, out int sourceCount);
        CodeWriter.TryRead(to + InputRing, out nint target);
        CodeWriter.TryRead(to + InputRing + 8, out int targetCount);
        if (source == 0 || target == 0 || sourceCount != RingSize || targetCount != RingSize)
        {
            log($"{step}: ring NOT copied: 0x{source:X} ({sourceCount}) -> 0x{target:X} ({targetCount})");
            return;
        }

        var a = new uint[RingSize];
        var b = new uint[RingSize];
        CodeWriter.TryRead(source, MemoryMarshal.AsBytes(a.AsSpan()));
        CodeWriter.TryRead(target, MemoryMarshal.AsBytes(b.AsSpan()));
        int differing = 0;
        for (int i = 0; i < RingSize; i++)
        {
            if (a[i] != b[i])
            {
                differing++;
            }
        }

        bool written = CodeWriter.TryWrite(target, MemoryMarshal.AsBytes(a.AsSpan()));
        CodeWriter.TryRead(from + InputLastPolledFrame, out int sourcePolled);
        CodeWriter.TryRead(to + InputLastPolledFrame, out int targetPolled);
        if (sourcePolled > targetPolled)
        {
            CodeWriter.TryWrite(to + InputLastPolledFrame, sourcePolled);
        }

        int at = Math.Max(frame, 1);
        log($"{step}: ring 0x{from:X} -> 0x{to:X} {(written ? "copied" : "WRITE FAILED")}, {differing} of {RingSize} entries differed; "
            + $"ring[f {at}] 0x{a[at % RingSize]:X8} [f-1] 0x{a[(at - 1) % RingSize]:X8} [f+1] 0x{a[(at + 1) % RingSize]:X8} [f+2] 0x{a[(at + 2) % RingSize]:X8}; last polled {sourcePolled} (target had {targetPolled})");
    }

    /// <summary>The pawn's fight-plane location (GetFightPlaneLocation through its transform interface), when the call is the one
    /// Apply checked.</summary>
    private static bool TryLocation(nint pawn, out double x, out double y)
    {
        x = y = 0;
        var location = new Fixed2();
        if (s_getFightPlaneAddress == 0 || !CodeWriter.TryRead(pawn + PawnTransformInterface, out nint transform)
            || !CodeWriter.TryRead(transform + TransformGetFightPlaneSlot, out nint get) || get != s_getFightPlaneAddress)
        {
            return false;
        }

        ((delegate* unmanaged<nint, Fixed2*, Fixed2*>)get)(pawn + PawnTransformInterface, &location);
        x = location.X / 4294967296.0;
        y = location.Y / 4294967296.0;
        return true;
    }

    /// <summary>Per-step wall-clock timing of a KO swap or a tag: each Mark is the time since the previous.</summary>
    internal sealed class SwapTimer
    {
        private readonly System.Diagnostics.Stopwatch _watch = System.Diagnostics.Stopwatch.StartNew();
        private readonly List<string> _parts = [];
        private double _last;

        public void Mark(string step)
        {
            double now = _watch.Elapsed.TotalMilliseconds;
            _parts.Add($"{step} {now - _last:0.0}");
            _last = now;
        }

        public override string ToString() => $"{string.Join(", ", _parts)}; total {_watch.Elapsed.TotalMilliseconds:0.0} ms";
    }

    /// <summary>FPfgFixedVector2D: two FPfgFixedPoint (32.32).</summary>
    private struct Fixed2
    {
        public long X;
        public long Y;
    }
}
