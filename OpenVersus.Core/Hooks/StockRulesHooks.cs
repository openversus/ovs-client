using System.Runtime.InteropServices;
using OpenVersus.Game;
using OpenVersus.Hooking;
using OpenVersus.Memory;
using Microsoft.Extensions.Logging;

namespace OpenVersus.Hooks;

/// <summary>
/// Stock rules in the game (<see cref="StockRules"/>): in Free For All, and in a 2v2 with the
/// Individual Stocks mutator, every fighter has lives from the server's ringout count and a
/// fighter out of lives is not respawned; in Free For All the last one standing wins. Entry hooks
/// on four native functions of this build; the C++ client's StockDiagnostics, without its
/// diagnostics. The game mode's first character is also where each match's settings are read, so
/// <see cref="FriendlyFireHooks"/> is told of every match from here.
/// <list type="bullet">
/// <item>AMvsGameModeBase::RegisterCharacter: a new game mode starts a match (the mode, lives and
/// mutators come from UMvsGameplayConfig); each fighter is recorded.</item>
/// <item>AMvsGameModeBase::PlayerDied: on a fighter's first death RespawnsRemaining (-1, unlimited)
/// becomes lives - 1; a death at 0 puts it out; in FFA, when one fighter is left, EndMatch(its team).</item>
/// <item>APfgFixedPawn::DoRespawn: skipped for a fighter at 0, which the native code would revive.</item>
/// <item>UMvsGameModeDefaultGameEndHandlerComponent::AttemptEndMatch: in FFA the game's score-based
/// end is skipped until these rules end the match.</item>
/// </list>
/// Every peer runs the same rules on the same simulated state, so they agree. The hooks run on the
/// game thread; the HUD update is posted to it to run after the simulation step.
/// </summary>
public static unsafe class StockRulesHooks
{
    // The patterns live here, not in OpenVersus.toml: the stock rules are the server's to turn on, not a player's.
    // Each is the start of the function, whole instructions from the game's only build with rel32 targets and
    // RIP-relative displacements as wildcards, and matches once there (StockRulesHooksTests has the bytes). The
    // functions are the C++ client's (StockDiagnostics.cpp): RVAs 0x02966870, 0x02966E20, 0x011E4F70, 0x02967BE0,
    // 0x011FC980 and 0x02966FC0.
    /// <summary>AMvsGameModeBase::PlayerDied.</summary>
    internal const string PlayerDiedPattern = "48 85 D2 0F 84 ? ? ? ? 48 8B C4 48 89 48 08 55 41 54 41 56";
    /// <summary>AMvsGameModeBase::RegisterCharacter.</summary>
    internal const string RegisterCharacterPattern = "40 53 56 57 48 81 EC C0 00 00 00 48 8B 05 ? ? ? ? 48 33 C4 48 89 84 24 B0 00 00 00 48 8B FA";
    /// <summary>APfgFixedPawn::DoRespawn.</summary>
    internal const string DoRespawnPattern = "8B 81 80 03 00 00 85 C0 7E 08 FF C8 89 81 80 03 00 00";
    /// <summary>UMvsGameModeDefaultGameEndHandlerComponent::AttemptEndMatch.</summary>
    internal const string AttemptEndMatchPattern = "40 56 48 83 EC 50 80 B9 E0 00 00 00 00 48 8B F1";
    /// <summary>APfgFixedPawn::SetRespawnsRemaining: mov [rcx+0x380], edx; ret, and the padding after it.</summary>
    internal const string SetRespawnsRemainingPattern = "89 91 80 03 00 00 C3 CC CC CC CC CC CC CC CC CC";
    /// <summary>AMvsGameModeBase::Respawn.</summary>
    internal const string RespawnPattern = "48 85 D2 0F 84 ? ? ? ? 55 41 56 41 57 48 8D 6C 24 B9 48 81 EC 00 01 00 00";

    // The instructions the entry hooks move, at least five bytes each.
    // test rdx, rdx; je rel32
    internal static readonly byte[] s_playerDiedPrologue = [0x48, 0x85, 0xD2, 0x0F, 0x84, 0x9A, 0x05, 0x00, 0x00];
    // push rbx; push rsi; push rdi; sub rsp, 0xC0
    internal static readonly byte[] s_registerCharacterPrologue = [0x40, 0x53, 0x56, 0x57, 0x48, 0x81, 0xEC, 0xC0, 0x00, 0x00, 0x00];
    // mov eax, [rcx+0x380]
    internal static readonly byte[] s_doRespawnPrologue = [0x8B, 0x81, 0x80, 0x03, 0x00, 0x00];
    // push rsi; sub rsp, 0x50
    internal static readonly byte[] s_attemptEndMatchPrologue = [0x40, 0x56, 0x48, 0x83, 0xEC, 0x50];
    // test rdx, rdx; je rel32
    internal static readonly byte[] s_respawnPrologue = [0x48, 0x85, 0xD2, 0x0F, 0x84, 0xE3, 0x02, 0x00, 0x00];

    // The Epic Games Store's build (GameBuild): the other patterns match it as they are; PlayerDied saves other registers
    // (push r12; push r13; push r14; sub rsp, 0x60; mov r13, rcx), and both test-rdx functions' je reach elsewhere.
    // AMvsGameModeBase::PlayerDied is Epic's 0x028F7690, the function both of its callers that Steam's build shares
    // (Steam 0x02638627 and 0x02638679) call there.
    /// <summary>AMvsGameModeBase::PlayerDied in the Epic Games Store's build.</summary>
    internal const string EpicPlayerDiedPattern = "48 85 D2 0F 84 ? ? ? ? 41 54 41 55 41 56 48 83 EC 60 4C 8B E9";
    internal static readonly byte[] s_epicPlayerDiedPrologue = [0x48, 0x85, 0xD2, 0x0F, 0x84, 0x54, 0x05, 0x00, 0x00];
    internal static readonly byte[] s_epicRespawnPrologue = [0x48, 0x85, 0xD2, 0x0F, 0x84, 0xD3, 0x02, 0x00, 0x00];

    private static delegate* unmanaged<nint, nint, nint, void> s_playerDied;
    private static delegate* unmanaged<nint, nint, void> s_registerCharacter;
    private static delegate* unmanaged<nint, void> s_doRespawn;
    private static delegate* unmanaged<nint, void> s_attemptEndMatch;
    private static delegate* unmanaged<nint, int, void> s_setRespawnsRemaining;
    private static delegate* unmanaged<nint, nint, void> s_respawn;
    private static delegate* unmanaged<nint, nint, nint, void> s_getEnemyPawns;
    private static bool s_enemyPawnsTried;
    // A fighter out of lives taken out of its teammates' Allies: (the Allies array, the fighter), for putting it back when
    // the fighter is registered again. Game thread.
    private static readonly List<(nint Allies, nint Pawn)> s_alliesRemoved = [];
    // Fighters kept dead and taken off the camera's framing; a rematch that reuses one puts it back.
    private static readonly HashSet<nint> s_offCamera = [];
    private static CameraTargets? s_camera;
    private static nint s_guardedMatch;   // the match GuardCamera runs for (under s_offCamera's lock)

    private static ILogger? s_log;
    private static ObjectFinder? s_finder;
    private static nint s_gameMode;
    private static StockRules? s_match;
    private static bool s_endBlockLogged;
    private static HudTargets? s_hud;
    private static nint s_hudLoggedFor;
    private static Timer? s_hudSeedTimer;
    private static int s_hudSeedTicks;
    // How long after a match starts the lives are sent to the HUD once a second: the HUD appears
    // some seconds in (about 12 s in the first tests), and the game zeroes its scores when it does.
    private const int HudSeedSeconds = 20;
    private static long s_hudSequence;
    private static long s_hudApplied;

    /// <summary>
    /// Hooks the five functions. False, with nothing hooked, when a pattern is missing; a
    /// <see cref="PatchException"/> when this build's code is not what the disassembly found.
    /// </summary>
    public static bool Apply(HookContext c)
    {
        s_log = c.Log;
        c.Log.Info("==Stock Rules==");
        var image = c.Image;
        bool epic = GameBuild.Current.IsEpic;
        var playerDied = c.Patterns.Find("StocksPlayerDied", epic ? EpicPlayerDiedPattern : PlayerDiedPattern);
        var registerCharacter = c.Patterns.Find("StocksRegisterCharacter", RegisterCharacterPattern);
        var doRespawn = c.Patterns.Find("StocksDoRespawn", DoRespawnPattern);
        var attemptEndMatch = c.Patterns.Find("StocksAttemptEndMatch", AttemptEndMatchPattern);
        var setRespawns = c.Patterns.Find("StocksSetRespawnsRemaining", SetRespawnsRemainingPattern);
        var respawn = c.Patterns.Find("StocksRespawn", RespawnPattern);
        if (!playerDied.Found || !registerCharacter.Found || !doRespawn.Found || !attemptEndMatch.Found || !setRespawns.Found || !respawn.Found)
        {
            c.Log.Error("Stock rules: a function they need was not found; nothing is hooked and FFA and 2v2 Individual Stocks will not work");
            return false;
        }

        s_setRespawnsRemaining = (delegate* unmanaged<nint, int, void>)setRespawns.Address;
        GameFunctions.Register("APfgFixedPawn::SetRespawnsRemaining", setRespawns, FunctionSource.Pattern, "StocksSetRespawnsRemaining", "void APfgFixedPawn::SetRespawnsRemaining(APfgFixedPawn* this, int32 limit)", image);

        s_playerDied = (delegate* unmanaged<nint, nint, nint, void>)Hook(image, "AMvsGameModeBase::PlayerDied", playerDied, epic ? s_epicPlayerDiedPrologue : s_playerDiedPrologue, (nint)(delegate* unmanaged<nint, nint, nint, void>)&PlayerDied, "void AMvsGameModeBase::PlayerDied(AMvsGameModeBase* this, AMvsFixedCharacter* victim, AMvsFixedCharacter* attacker)", endsInConditionalJump: true);
        s_registerCharacter = (delegate* unmanaged<nint, nint, void>)Hook(image, "AMvsGameModeBase::RegisterCharacter", registerCharacter, s_registerCharacterPrologue, (nint)(delegate* unmanaged<nint, nint, void>)&RegisterCharacter, "void AMvsGameModeBase::RegisterCharacter(AMvsGameModeBase* this, APfgFixedPawn* character)");
        s_doRespawn = (delegate* unmanaged<nint, void>)Hook(image, "APfgFixedPawn::DoRespawn", doRespawn, s_doRespawnPrologue, (nint)(delegate* unmanaged<nint, void>)&DoRespawn, "void APfgFixedPawn::DoRespawn(APfgFixedPawn* this)");
        s_respawn = (delegate* unmanaged<nint, nint, void>)Hook(image, "AMvsGameModeBase::Respawn", respawn, epic ? s_epicRespawnPrologue : s_respawnPrologue, (nint)(delegate* unmanaged<nint, nint, void>)&Respawn, "void AMvsGameModeBase::Respawn(AMvsGameModeBase* this, AMvsFixedCharacter* victim)", endsInConditionalJump: true);
        s_attemptEndMatch = (delegate* unmanaged<nint, void>)Hook(image, "UMvsGameModeDefaultGameEndHandlerComponent::AttemptEndMatch", attemptEndMatch, s_attemptEndMatchPrologue, (nint)(delegate* unmanaged<nint, void>)&AttemptEndMatch, "void UMvsGameModeDefaultGameEndHandlerComponent::AttemptEndMatch(UMvsGameModeDefaultGameEndHandlerComponent* this)");

        c.Log.Success("Stock rules hooked");
        return true;
    }

    /// <summary>The object finder the rules read the gameplay config and HUD through; until it is attached they stay off.</summary>
    public static void Attach(ObjectFinder finder) => s_finder = finder;

    private static nint Hook(GameImage image, string name, PatternHit hit, byte[] prologue, nint hook, string declaration, bool endsInConditionalJump = false)
    {
        nint gateway = EntryHook.Install(hit.Address, prologue, hook, endsInConditionalJump);
        GameFunctions.Register(name, gateway, FunctionSource.Pattern, $"{hit.Name} at 0x{hit.Address:X}, entry hooked; this is the gateway to the original", declaration, image);
        return gateway;
    }

    [UnmanagedCallersOnly]
    private static void RegisterCharacter(nint gameMode, nint character)
    {
        s_registerCharacter(gameMode, character);
        HookGuard.Run("StocksRegisterCharacter", (gameMode, character), static s => OnRegisterCharacter(s.gameMode, s.character));
    }

    [UnmanagedCallersOnly]
    private static void PlayerDied(nint gameMode, nint victim, nint attacker)
    {
        int respawns = HookGuard.Run("StocksPlayerDied", victim, static v => BeforeDeath(v), int.MinValue);
        s_playerDied(gameMode, victim, attacker);
        if (respawns != int.MinValue)
        {
            HookGuard.Run("StocksPlayerDied", (gameMode, victim, respawns), static s => AfterDeath(s.gameMode, s.victim, s.respawns));
        }
    }

    [UnmanagedCallersOnly]
    private static void DoRespawn(nint pawn)
    {
        bool skip = HookGuard.Run("StocksDoRespawn", pawn, static p => s_match is { } match && TryReadInt(p + Mvs.PawnRespawnsRemaining, out int respawns) && match.SkipsRespawn(p, respawns), false);
        if (!skip)
        {
            s_doRespawn(pawn);
        }
    }

    /// <summary>
    /// The respawn timer of a fighter with no respawns left: the game would destroy the pawn
    /// (DestroySpawnedActor, RespawnLimitReached), which takes that player's input source out of the
    /// netcode session. The local client then becomes a spectator: it stops sending input, stalls on
    /// server-confirmed frames and runs behind, which is where online stock matches desynced. Skipped
    /// for a fighter out of lives, so it just stays dead. Decided from the pawn's RespawnsRemaining,
    /// which is rollback state, so every client decides alike.
    /// </summary>
    [UnmanagedCallersOnly]
    private static void Respawn(nint gameMode, nint victim)
    {
        bool keepDead = HookGuard.Run("StocksRespawn", victim, static v => s_match is { } match && match.IsFighter(v) && TryReadInt(v + Mvs.PawnRespawnsRemaining, out int respawns) && respawns == 0, false);
        if (keepDead)
        {
            HookGuard.Run("StocksRespawnAllies", victim, static v => RemoveFromAllies(v));
            HookGuard.Run("StocksRespawnCamera", victim, static v => TakeOffCamera(v));
            return;
        }

        // Squad Fight: a Squad Fight match swaps the fighter here; the gateways are passed so the swap runs the original itself.
        // Tag Team (2026-11-20): its KO brings the partner in for good, through the same swap.
        if (SquadSwap.KoSwaps && HookGuard.Run("SquadSwapRespawn", (gameMode, victim), static s => SquadSwap.Respawn(s.gameMode, s.victim, s_respawn, s_setRespawnsRemaining), false))
        {
            return;
        }

        s_respawn(gameMode, victim);
    }

    [UnmanagedCallersOnly]
    private static void AttemptEndMatch(nint component)
    {
        bool block = HookGuard.Run("StocksAttemptEndMatch", component, static _ => s_match is { LastFighterWins: true, Ended: false }, false);
        if (block)
        {
            if (!s_endBlockLogged)
            {
                s_endBlockLogged = true;
                s_log?.Debug("[FFA] the game's score-based match end is held until one fighter is left");
            }

            return;
        }

        s_attemptEndMatch(component);
    }

    /// <summary>
    /// A new game mode is a new match: read its settings, turn on the stock rules it has, and tell
    /// <see cref="FriendlyFireHooks"/>. Then record the character if it is a fighter.
    /// </summary>
    private static void OnRegisterCharacter(nint gameMode, nint character)
    {
        var finder = s_finder;
        if (finder == null || character == 0)
        {
            return;
        }

        if (gameMode != s_gameMode)
        {
            s_gameMode = gameMode;
            var settings = ReadSettings(finder);
            s_match = settings != null ? StartMatch(finder, settings) : null;
            FriendlyFireHooks.StartMatch(finder, gameMode, settings);
            GameSpeedHooks.StartMatch(finder, gameMode, settings);
            SquadSwap.StartMatch(finder, settings);
            TagSwap.StartMatch(finder, settings);   // Tag Team (2026-11-20): after SquadSwap, whose squads it tags with
            s_endBlockLogged = false;
            if (s_match != null)
            {
                StartHudSeeding();
            }
        }

        if (s_match is not { } match || !IsFighter(finder, character))
        {
            return;
        }

        nint data = character + Mvs.FixedCharacterGameplayPlayerData;
        match.Register(character, ReadInt(data + Mvs.GameplayPlayerDataPlayerIndex), ReadInt(data + Mvs.GameplayPlayerDataTeamIndex));
        bool wasOffCamera;
        lock (s_offCamera)
        {
            wasOffCamera = s_offCamera.Remove(character);
        }
        if (wasOffCamera)
        {
            SetOnCamera(character, on: true);
        }

        PutBackInAllies(finder, character);
    }

    /// <summary>
    /// A fighter out of lives out of its teammates' Allies, as destroying it did. Kept alive (dead), it stayed in there, and
    /// Velma's Mark (Mvs_Velma_Mark_Projectile, which homes on the nearest of Allies) went to the dead teammate (Tuggernuts,
    /// 2026-10-17, in 2v2 Individual Stocks). Called where the game would have destroyed it, at its respawn timer
    /// (<see cref="Respawn"/>): simulation, seconds after the death, past any rollback that could undo it, so every peer
    /// takes it out on the same frame. Game thread.
    /// </summary>
    private static void RemoveFromAllies(nint victim)
    {
        if (s_match is not { } match)
        {
            return;
        }

        foreach (nint fighter in match.Pawns)
        {
            if (fighter != victim && CodeWriter.TryRead(fighter + Mvs.FixedCharacterTeamComponent, out nint team) && team != 0)
            {
                nint allies = team + Mvs.TeamComponentAllies;
                if (RemoveWhere(allies, victim, static (pawn, v) => pawn == v) > 0)
                {
                    s_alliesRemoved.Add((allies, victim));
                    MatchRulesLog.Line("stocks: a fighter out of lives taken out of a teammate's allies");
                }
            }
        }
    }

    /// <summary>
    /// A fighter registered again (a new game reusing its pawn) back in the Allies it was taken out of, if it is not there
    /// already. The team component must still be one: this writes a pointer into it, and an address kept from an earlier
    /// match may hold another object by now, which the object array alone (<see cref="ObjectFinder.IsLive"/>) cannot tell.
    /// </summary>
    private static void PutBackInAllies(ObjectFinder finder, nint character)
    {
        nint teamClass = 0;
        for (int i = s_alliesRemoved.Count - 1; i >= 0; i--)
        {
            var (allies, pawn) = s_alliesRemoved[i];
            if (pawn != character)
            {
                continue;
            }

            s_alliesRemoved.RemoveAt(i);
            nint team = allies - Mvs.TeamComponentAllies;
            if (teamClass == 0)
            {
                teamClass = finder.FindClass("MvsTeamComponent");
            }

            if (teamClass != 0 && finder.IsLive(team) && CodeWriter.TryRead(team + Mvs.ObjectClassPrivate, out nint cls) && ObjectFinder.Inherits(finder.Memory, cls, teamClass)
                && CodeWriter.TryRead(allies, out nint data) && CodeWriter.TryRead(allies + 8, out int count)
                && CodeWriter.TryRead(allies + 12, out int max) && data != 0 && count >= 0 && count < max && !Contains(data, count, character)
                && CodeWriter.TryWrite(data + count * sizeof(nint), character) && CodeWriter.TryWrite(allies + 8, count + 1))
            {
                MatchRulesLog.Line("stocks: a fighter registered again is back in a teammate's allies");
            }
        }
    }

    private static bool Contains(nint data, int count, nint pawn)
    {
        for (int i = 0; i < count; i++)
        {
            if (CodeWriter.TryRead(data + i * sizeof(nint), out nint item) && item == pawn)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Takes the pointers <paramref name="drop"/> picks out of the TArray at <paramref name="array"/>, in place and in order
    /// (the allocation stays; only the count goes down). Returns how many; 0, with nothing written, when it cannot be read.
    /// </summary>
    private static int RemoveWhere<T>(nint array, T state, Func<nint, T, bool> drop)
    {
        if (!CodeWriter.TryRead(array, out nint data) || !CodeWriter.TryRead(array + 8, out int count) || data == 0 || count is <= 0 or > 64)
        {
            return 0;
        }

        Span<nint> items = stackalloc nint[count];
        for (int i = 0; i < count; i++)
        {
            if (!CodeWriter.TryRead(data + i * sizeof(nint), out items[i]))
            {
                return 0;
            }
        }

        int kept = 0;
        foreach (nint item in items)
        {
            if (!drop(item, state))
            {
                if (items[kept] != item)
                {
                    CodeWriter.TryWrite(data + kept * sizeof(nint), item);
                }

                items[kept++] = item;
            }
        }

        if (kept != count)
        {
            CodeWriter.TryWrite(array + 8, kept);
        }

        return count - kept;
    }

    /// <summary>
    /// PfgFunctionLibrary::GetEnemyPawns without the fighters out of lives, as when they were destroyed: Velma's bubble
    /// (Mvs_Velma_HitAlly_Projectile) picks its target from it and went to an eliminated fighter. Its UFunction's exec thunk
    /// is swapped for <see cref="GetEnemyPawns"/>, once, when the first stock match loads; Blueprints call it through there.
    /// </summary>
    private static void HookEnemyPawns(ObjectFinder finder)
    {
        if (s_enemyPawnsTried)
        {
            return;
        }

        s_enemyPawnsTried = true;
        var function = Reflection.Find(finder, finder.Image, "PfgFunctionLibrary", "GetEnemyPawns");
        if (function?.Signature.Reflected is not { NativeFunc: not 0, ReturnValueOffset: >= 0 } sig)
        {
            s_log?.Warn("[Stocks] PfgFunctionLibrary::GetEnemyPawns not found; fighters out of lives stay targets of homing moves");
            return;
        }

        s_getEnemyPawns = (delegate* unmanaged<nint, nint, nint, void>)sig.NativeFunc;
        CodeWriter.SwapPointer(sig.UFunction + Reflection.UFunctionFunc, sig.NativeFunc, (nint)(delegate* unmanaged<nint, nint, nint, void>)&GetEnemyPawns);
        s_log?.Debug($"[Stocks] the exec thunk of GetEnemyPawns (0x{sig.NativeFunc:X}) wrapped");
    }

    /// <summary>
    /// The exec thunk (UObject* context, FFrame&amp; stack, TArray&lt;APfgFixedPawn*&gt;* result): the game's, then the fighters
    /// out of lives (dead with no respawns left, both simulation state, so every peer drops the same ones) taken out of the
    /// result.
    /// </summary>
    [UnmanagedCallersOnly]
    private static void GetEnemyPawns(nint context, nint stack, nint result)
    {
        s_getEnemyPawns(context, stack, result);
        if (s_match != null && result != 0)
        {
            HookGuard.Run("StocksEnemyPawns", result, static r => RemoveWhere(r, 0, static (pawn, _) => IsOutOfLives(pawn)));
        }
    }

    private static bool IsOutOfLives(nint pawn) =>
        s_match is { } match && match.IsFighter(pawn) && CodeWriter.TryRead(pawn + Mvs.PawnIsDead, out byte dead) && dead != 0
        && TryReadInt(pawn + Mvs.PawnRespawnsRemaining, out int respawns) && respawns == 0;

    /// <summary>
    /// A fighter out of lives off the camera, once (at its last death or at its respawn timer, whichever comes first), then
    /// kept off by <see cref="GuardCamera"/>.
    /// </summary>
    private static void TakeOffCamera(nint victim)
    {
        bool first;
        lock (s_offCamera)
        {
            first = s_offCamera.Add(victim);
        }

        if (first)
        {
            MatchRulesLog.Line("stocks: a fighter out of lives is kept dead (not destroyed) and taken off the camera");
            SetOnCamera(victim, on: false);
            GuardCamera(s_gameMode);
        }
    }

    /// <summary>
    /// Squad Fight (2026-11-20, Tuggernuts: "the camera stays where he died"): the fighter a swap retired is kept disabled, as
    /// an eliminated one is here, so it goes off the camera the same way and <see cref="GuardCamera"/> keeps it (and what it
    /// left framed) off. A rollback that undoes the KO gives it lives again, and the guard puts it back.
    /// </summary>
    internal static void KeepOffCamera(nint pawn) => TakeOffCamera(pawn);

    /// <summary>
    /// Tag Team (2026-11-20): a fighter tagged in is on the camera, even when its pawn's address is one the off-camera set
    /// still holds (a pawn a rollback threw away, its memory reused). <see cref="OnRegisterCharacter"/> does the same only in
    /// matches with stock rules.
    /// </summary>
    internal static void PutBackOnCamera(nint pawn)
    {
        bool wasOff;
        lock (s_offCamera)
        {
            wasOff = s_offCamera.Remove(pawn);
        }

        if (wasOff)
        {
            MatchRulesLog.Line("tag: a fighter tagged in was in the off-camera set; back on the camera");
            SetOnCamera(pawn, on: true);
        }
    }

    /// <summary>
    /// Keeps the fighters out of lives off the camera for the rest of the match: twice a second, one that is framed again is
    /// taken off again. Testers saw the camera zoom in on an eliminated Iron Giant (after Rage Mode, on the live server); it
    /// never happened on a LAN, where the camera log showed him off for good: something (most likely a rollback over his
    /// death) puts the fighter back after the one removal. The camera is each client's own view, so this cannot desync. One
    /// guard per match; it ends when the match's fighters are gone with its level (or when the next match registers), and
    /// not before: the fighters it watches are kept alive, dead, until then.
    /// </summary>
    private static void GuardCamera(nint gameMode)
    {
        lock (s_offCamera)
        {
            if (s_guardedMatch == gameMode)
            {
                return;
            }

            s_guardedMatch = gameMode;
        }

        new Thread(() => HookGuard.Run("StocksCameraGuard", gameMode, static match =>
        {
            try
            {
                while (s_gameMode == match)
                {
                    Thread.Sleep(500);
                    nint[] off;
                    lock (s_offCamera)
                    {
                        off = [.. s_offCamera];
                    }

                    if (off.Length == 0 || s_finder is not { } finder)
                    {
                        continue;
                    }

                    // None of them is an object any more: the match is over. Left running until the next match registered,
                    // the guard scanned every object for the dead cameras twice a second, through the results screens and
                    // the menu (and warned "camera not found" each time).
                    if (!off.Any(pawn => finder.IsLive(pawn) && IsFighter(finder, pawn)))
                    {
                        break;
                    }

                    if (FindCamera(match) is not { } camera)
                    {
                        continue;
                    }

                    GameThread.Post("StocksCameraGuard", () => HookGuard.Run("StocksCameraGuard", (camera, off), static t =>
                    {
                        foreach (nint pawn in t.off)
                        {
                            if (s_finder is not { } f || !f.IsLive(pawn) || !IsFighter(f, pawn))
                            {
                                continue;
                            }

                            // A death a rollback undid: the fighter has lives again, so it goes back on the camera. Tag Team
                            // (2026-11-20): a fighter tagged out keeps its lives but is disabled; it goes back only when it is
                            // enabled again (a rollback that undid the tag).
                            if (TryReadInt(pawn + Mvs.PawnRespawnsRemaining, out int respawns) && respawns > 0
                                && CodeWriter.TryRead(pawn + SquadSwap.ObjectPfgDisabled, out byte disabled) && disabled == 0)
                            {
                                lock (s_offCamera)
                                {
                                    s_offCamera.Remove(pawn);
                                }

                                MatchRulesLog.Line($"stocks: a fighter taken off the camera has {respawns} lives again (a rollback); back on the camera");
                                CallCamera(t.camera, pawn, on: true);
                                continue;
                            }

                            if (t.camera.Cameras.Where(cam => IsCamera(f, cam)).Any(cam => IsRegistered(t.camera, cam, pawn)))
                            {
                                MatchRulesLog.Line("stocks: a fighter out of lives was back on the camera (a rollback?); taken off again");
                                CallCamera(t.camera, pawn, on: false);
                            }
                        }

                        TakeOffCameraWhatTheyLeft(t.camera, t.off);
                    }));
                }
            }
            finally
            {
                EndCameraGuard(match);
            }
        }))
        { IsBackground = true, Name = "OVS stocks camera guard" }.Start();
    }

    /// <summary>
    /// The guard for <paramref name="match"/> is over: a later match whose game mode lands at the same address gets a guard
    /// of its own (<see cref="s_guardedMatch"/> is not left pointing here), and the fighters that are gone leave the
    /// off-camera set, so the next guard does not read through their old addresses. One still alive stays, for a rematch
    /// that reuses it (<see cref="OnRegisterCharacter"/> puts it back on the camera).
    /// </summary>
    private static void EndCameraGuard(nint match)
    {
        var finder = s_finder;
        lock (s_offCamera)
        {
            if (s_guardedMatch == match)
            {
                s_guardedMatch = 0;
            }

            if (finder != null)
            {
                s_offCamera.RemoveWhere(pawn => !finder.IsLive(pawn) || !IsFighter(finder, pawn));
            }
        }
    }

    /// <summary>
    /// What a fighter out of lives left framed: an actor the camera tracks whose owner or instigator is that fighter. Iron
    /// Giant spawns Mvs_SpawnedKeepOnCamera actors (IronGiant_Fighter references the class) that the camera frames; eliminated,
    /// he is off the camera but they stayed where he died, and every screen zoomed out to the corner (Tuggernuts, 2026-10-14,
    /// in Rage Mode; the camera log showed two of them at the top left). Read from the camera's TrackedActors (MvsCamera
    /// 0xA38, FMvsTrackedActorState 0x20 each, the actor first; AActor Owner 0x150, Instigator 0x190: the game's dump).
    /// Game thread.
    /// </summary>
    private static void TakeOffCameraWhatTheyLeft(CameraTargets camera, nint[] off)
    {
        if (s_finder is not { } finder || off.Length == 0)
        {
            return;
        }

        var memory = finder.Memory;
        var left = new List<nint>();
        foreach (nint cam in camera.Cameras.Where(cam => IsCamera(finder, cam)))
        {
            if (!memory.TryRead(cam + Mvs.CameraTrackedActors, out nint data) || !memory.TryRead(cam + Mvs.CameraTrackedActors + 8, out int count) || count is < 0 or > 64)
            {
                continue;
            }

            for (int i = 0; i < count; i++)
            {
                if (memory.TryRead(data + i * Mvs.CameraTrackedActorSize, out nint actor) && actor != 0 && !off.Contains(actor) && !left.Contains(actor)
                    && ((memory.TryRead(actor + Mvs.ActorOwner, out nint owner) && off.Contains(owner))
                        || (memory.TryRead(actor + Mvs.ActorInstigator, out nint instigator) && off.Contains(instigator))))
                {
                    left.Add(actor);
                }
            }
        }

        foreach (nint actor in left)
        {
            MatchRulesLog.Line("stocks: an actor of a fighter out of lives was framed by the camera; taken off it");
            CallCamera(camera, actor, on: false);
        }
    }

    /// <summary>
    /// Takes a fighter kept dead off the camera's framing (or puts it back, for a rematch that reuses
    /// it), as destroying it did: otherwise the camera keeps zooming out to frame where it died.
    /// Finding the camera walks the object array, so that runs on a pool thread (cached per match)
    /// and only the call is posted to the game thread. The camera is each client's own view, not
    /// gameplay, so this cannot desync. Tag Team (2026-11-20): the call made is the one the off-camera set says when it runs
    /// (<paramref name="on"/> is what the caller asked, for the log only): a tag and a rollback undoing it in one frame ask
    /// off and on for the same fighter, and the two pool items can run in either order.
    /// </summary>
    private static void SetOnCamera(nint pawn, bool on)
    {
        ThreadPool.QueueUserWorkItem(static s => HookGuard.Run("StocksCamera", s, static s =>
        {
            if (FindCamera(s.GameMode) is { } camera)
            {
                GameThread.Post("StocksCamera", () => HookGuard.Run("StocksCamera", (camera, s.Pawn, s.On), static t =>
                {
                    bool off;
                    lock (s_offCamera)
                    {
                        off = s_offCamera.Contains(t.Pawn);
                    }

                    if (off == t.On)
                    {
                        s_log?.Debug($"[Stocks] camera: asked {(t.On ? "on" : "off")}, the off-camera set now says {(off ? "off" : "on")}");
                    }

                    CallCamera(t.camera, t.Pawn, on: !off);
                }));
            }
        }), (Pawn: pawn, On: on, GameMode: s_gameMode), preferLocal: false);
    }

    /// <summary>The match's cameras and their functions: cached while they are alive, otherwise found again. Off the game thread.</summary>
    private static CameraTargets? FindCamera(nint gameMode)
    {
        var finder = s_finder;
        if (finder == null)
        {
            return null;
        }

        if (s_camera is { } cached && cached.GameMode == gameMode && cached.Cameras.Length > 0 && cached.Cameras.All(cam => IsCamera(finder, cam)))
        {
            return cached;
        }

        var camera = new CameraTargets(
            gameMode,
            finder.FindInstancesOfClass(finder.FindClass("MvsCamera")).ToArray(),
            Reflection.Find(finder, finder.Image, "MvsCamera", "UnRegisterActorWithCamera"),
            Reflection.Find(finder, finder.Image, "MvsCamera", "RegisterActorWithCamera"),
            Reflection.Find(finder, finder.Image, "MvsCamera", "IsActorRegistered"));
        s_camera = camera;
        if (camera.Cameras.Length == 0 || !TakesActorFirst(camera.Unregister))
        {
            s_log?.Warn($"[Stocks] camera not found ({camera.Cameras.Length} camera(s)); a fighter out of lives stays framed");
        }
        return camera;
    }

    /// <summary>
    /// UnRegisterActorWithCamera(AActor*) or RegisterActorWithCamera(AActor*, int32 OptionalPlayerIndexCamera)
    /// on each camera, the actor first in both (checked against the reflected parameters). Registering
    /// skips a camera that already frames the actor. Game thread.
    /// </summary>
    private static void CallCamera(CameraTargets camera, nint pawn, bool on)
    {
        var function = on ? camera.Register : camera.Unregister;
        if (s_finder is not { } finder || !finder.IsLiveOf(pawn, finder.FindClass("Actor")) || !TakesActorFirst(function))
        {
            return;
        }

        var sig = function!.Signature.Reflected!;
        Span<byte> parameters = stackalloc byte[sig.ParmsSize];
        int calls = 0;
        foreach (nint cam in camera.Cameras.Where(cam => IsCamera(finder, cam)))
        {
            if (on && IsRegistered(camera, cam, pawn))
            {
                continue;
            }

            parameters.Clear();
            BitConverter.TryWriteBytes(parameters, (long)pawn);
            if (on && sig.Parameters.FirstOrDefault(p => !p.IsReturn && p.Type == "IntProperty") is { } index)
            {
                BitConverter.TryWriteBytes(parameters[index.Offset..], -1);
            }

            Reflection.Invoke(function, cam, parameters);
            calls++;
        }

        s_log?.Debug($"[Stocks] fighter {(on ? "back on" : "off")} camera ({calls} of {camera.Cameras.Length} cameras)");
    }

    private static bool IsRegistered(CameraTargets camera, nint cam, nint pawn)
    {
        if (!TakesActorFirst(camera.IsRegistered) || camera.IsRegistered!.Signature.Reflected is not { ReturnValueOffset: >= 8 } sig)
        {
            return false;
        }

        Span<byte> parameters = stackalloc byte[sig.ParmsSize];
        parameters.Clear();
        BitConverter.TryWriteBytes(parameters, (long)pawn);
        Reflection.Invoke(camera.IsRegistered, cam, parameters);
        return parameters[sig.ReturnValueOffset] != 0;
    }

    private static bool TakesActorFirst(GameFunction? function) =>
        function?.Signature.Reflected is { ParmsSize: >= 8 and <= 16 } sig
        && sig.Parameters.FirstOrDefault(p => !p.IsReturn) is { Type: "ObjectProperty", Offset: 0 };

    private sealed record CameraTargets(nint GameMode, nint[] Cameras, GameFunction? Unregister, GameFunction? Register, GameFunction? IsRegistered);

    private static nint TryReadPointer(nint address) => address != 0 && CodeWriter.TryRead(address, out nint value) ? value : 0;

    /// <summary>The match's settings from UMvsGameplayConfig, or null (logged) when they cannot be read.</summary>
    private static MatchSettings? ReadSettings(ObjectFinder finder)
    {
        nint config = finder.FindInstanceOfClass(finder.FindClass("MvsGameplayConfig"));
        if (!MatchSettings.TryRead(finder.Memory, config, out var settings))
        {
            s_log?.Warn("[Stocks] gameplay config unreadable; stock rules and friendly fire off for this match");
            MatchRulesLog.Line("match: gameplay config unreadable");
            return null;
        }

        MatchRulesLog.Line($"match: {settings}");
        return settings;
    }

    private static StockRules? StartMatch(ObjectFinder finder, MatchSettings settings)
    {
        if (StockRules.For(settings) is not { } match)
        {
            return null;
        }

        // Resolved now, not at the final death, so the object scan happens while the match loads.
        if (match.LastFighterWins && Reflection.Find(finder, finder.Image, "MvsGameModeBase", "EndMatch") == null)
        {
            s_log?.Warn("[Stocks] AMvsGameModeBase::EndMatch not found; stock rules off for this match");
            return null;
        }

        HookGuard.Run("StocksEnemyPawnsHook", finder, static f => HookEnemyPawns(f));

        s_log?.Info($"[Stocks] {match.Name} stock rules on: {match.Lives} lives each (server ringouts {settings.NumRingouts})");
        MatchRulesLog.Line($"stocks: {match.Name}, {match.Lives} lives each");
        return match;
    }

    /// <summary>
    /// Before the game handles a death: on a fighter's first, RespawnsRemaining goes from unlimited
    /// to lives - 1. Returns what it is then (lives left after this death), or int.MinValue when
    /// the rules are off or the victim is not a fighter.
    /// </summary>
    private static int BeforeDeath(nint victim)
    {
        if (s_match is not { Ended: false } match || !match.IsFighter(victim))
        {
            return int.MinValue;
        }

        if (!TryReadInt(victim + Mvs.PawnRespawnsRemaining, out int respawns))
        {
            return int.MinValue;
        }

        if (respawns == -1)
        {
            s_setRespawnsRemaining(victim, match.InitialRespawns);
            respawns = match.InitialRespawns;
        }

        return respawns;
    }

    private static void AfterDeath(nint gameMode, nint victim, int respawns)
    {
        if (s_match is not { } match)
        {
            return;
        }

        int? winningTeam = match.Died(victim, respawns);
        MatchRulesLog.Line($"stocks: death, {respawns} lives left, {match.EliminatedCount}/{match.FighterCount} out");
        if (respawns == 0)
        {
            s_log?.Info($"[Stocks] fighter out ({match.EliminatedCount}/{match.FighterCount})");
            // Off the camera from the last death, not only at the respawn timer (Respawn), and kept off (GuardCamera).
            TakeOffCamera(victim);
        }

        // The HUD's player scores show each fighter's own lives: in FFA, and in 2v2 Individual Stocks too (Tuggernuts: "the
        // free-for-all UI of showing how many lives each person has"), where the game would show team scores.
        PostLivesToHud(match);

        if (winningTeam is not int team)
        {
            return;
        }

        var endMatch = GameFunctions.Find("MvsGameModeBase::EndMatch");
        if (endMatch == null)
        {
            return;
        }

        s_log?.Info($"[FFA] one fighter left; ending the match for team {team}");
        Span<byte> parameters = stackalloc byte[4];
        BitConverter.TryWriteBytes(parameters, team);
        Reflection.Invoke(endMatch, gameMode, parameters);
    }

    /// <summary>
    /// Shows lives in the HUD's score for each player. Finding the HUD walks the whole object
    /// array (about 150,000 objects), too slow for the game thread: it runs on a pool thread, once
    /// per match (the objects are cached and checked for being alive after that), and only the
    /// calls are posted to the game thread, after the simulation step. Whether the game overwrites
    /// the score afterwards is what the first matches are to show.
    /// </summary>
    private static void PostLivesToHud(StockRules match)
    {
        var update = new HudUpdate(s_gameMode, match.LivesLeft(), match.PlayerIndexes.ToArray(), match.Lives, Interlocked.Increment(ref s_hudSequence),
            ShowScores: !match.LastFighterWins);
        ThreadPool.QueueUserWorkItem(static u => HookGuard.Run("FfaLivesHud", u, static u =>
        {
            if (FindHud(u.GameMode) is { } hud)
            {
                GameThread.Post("FfaLivesHud", () => HookGuard.Run("FfaLivesHud", (hud, u), static s => PushLivesToHud(s.hud, s.u)));
            }
        }), update, preferLocal: false);
    }

    /// <summary>
    /// Sends the lives to the HUD once a second for the first <see cref="HudSeedSeconds"/> seconds of
    /// a match, so the scores show full lives from the start instead of the game's 0 until the first
    /// death. Runs on a timer thread; each send is <see cref="PostLivesToHud"/>.
    /// </summary>
    private static void StartHudSeeding()
    {
        s_hudSeedTimer?.Dispose();
        s_hudSeedTicks = 0;
        s_hudSeedTimer = new Timer(static _ => HookGuard.Run("FfaLivesHudSeed", 0, static _ => SeedHudTick()), null, 1000, 1000);
    }

    private static void SeedHudTick()
    {
        if (s_match is not { Ended: false } match || ++s_hudSeedTicks > HudSeedSeconds)
        {
            Interlocked.Exchange(ref s_hudSeedTimer, null)?.Dispose();
            return;
        }

        PostLivesToHud(match);
    }

    /// <summary>The HUD objects for this match: cached while they are alive, otherwise found again. Off the game thread.</summary>
    private static HudTargets? FindHud(nint gameMode)
    {
        var finder = s_finder;
        if (finder == null)
        {
            return null;
        }

        if (s_hud is { } cached && cached.GameMode == gameMode && cached.Broker != 0 && cached.Widgets.Length > 0 && IsAlive(finder, cached))
        {
            return cached;
        }

        var hud = new HudTargets(
            gameMode,
            finder.FindInstanceOfClass(finder.FindClass("UI_Broker_C")),
            finder.FindInstancesOfClass(finder.FindClass("UI_IGv3_PlayerScore_C")).ToArray(),
            Reflection.Find(finder, finder.Image, "UI_Broker_C", "SetMaxScoreForPlayer"),
            Reflection.Find(finder, finder.Image, "UI_Broker_C", "SetScoreForPlayer"),
            Reflection.Find(finder, finder.Image, "UI_IGv3_PlayerScore_C", "OnScore"),
            Reflection.Find(finder, finder.Image, "Widget", "SetVisibility"));
        s_hud = hud;
        if (hud.Widgets.Length == 0 || s_hudLoggedFor == gameMode)
        {
            return hud;
        }

        s_hudLoggedFor = gameMode;
        s_log?.Info($"[FFA] HUD found: broker={(hud.Broker != 0 ? "yes" : "no")} score widgets={hud.Widgets.Length} "
            + $"setMax={TakesPlayerAndScore(hud.SetMax)} setScore={TakesPlayerAndScore(hud.SetScore)} onScore={TakesPlayerAndScore(hud.OnScore)}");
        return hud;
    }

    // Still the broker and score widgets cached: at the end of a match they are destroyed and their slots reused (the server
    // panel's crash, 2026-10-31), so a live slot is not enough.
    private static bool IsAlive(ObjectFinder finder, HudTargets hud) =>
        finder.IsLiveOf(hud.Broker, finder.FindClass("UI_Broker_C"))
        && hud.Widgets.All(w => finder.IsLiveOf(w, finder.FindClass("UI_IGv3_PlayerScore_C")));

    private static void PushLivesToHud(HudTargets hud, HudUpdate u)
    {
        // A later death's update may already have been applied; an older one must not undo it.
        if (u.Sequence < s_hudApplied || s_finder is not { } finder || !IsAlive(finder, hud))
        {
            return;
        }

        s_hudApplied = u.Sequence;
        int highest = u.Players.Select(p => u.Lives[p]).DefaultIfEmpty(0).Max();
        bool tied = u.Players.Count(p => u.Lives[p] == highest) > 1;
        int calls = 0;
        Span<byte> parameters = stackalloc byte[16];
        foreach (int player in u.Players)
        {
            // (int32 player, int32 score, bool leader, bool tied): the C++ client's layout, checked
            // against each function's reflected parameters before the call.
            parameters.Clear();
            BitConverter.TryWriteBytes(parameters, player);
            BitConverter.TryWriteBytes(parameters[4..], u.MaxLives);
            calls += Call(hud.SetMax, hud.Broker, parameters);

            BitConverter.TryWriteBytes(parameters[4..], u.Lives[player]);
            // The leader's crown (over the fighter's head and on the portrait) is FFA's: in 2v2 Individual Stocks nobody leads
            // (Tuggernuts: "get rid of the crown above each person's head"; with equal lives every fighter wore one).
            bool leads = !u.ShowScores && u.Lives[player] == highest;
            parameters[8] = (byte)(leads ? 1 : 0);
            parameters[9] = (byte)(leads && tied ? 1 : 0);
            calls += Call(hud.SetScore, hud.Broker, parameters);
            foreach (nint widget in hud.Widgets)
            {
                calls += Call(hud.OnScore, widget, parameters);
            }
        }

        // 2v2 Individual Stocks: the portraits' score numbers, which a team HUD keeps hidden (it shows team dots), are shown,
        // as in FFA. Pushed with every update, so a layout refresh that hides them again is undone by the next one.
        if (u.ShowScores && hud.SetVisibility?.Signature.Reflected is { ParmsSize: >= 1 } visibility)
        {
            Span<byte> visible = stackalloc byte[visibility.ParmsSize];
            visible.Clear();
            visible[0] = SelfHitTestInvisible;
            foreach (nint widget in hud.Widgets)
            {
                Reflection.Invoke(hud.SetVisibility!, widget, visible);
                calls++;
            }
        }

        s_log?.Debug($"[FFA] lives to HUD: {string.Join(" ", u.Players.Select(p => $"p{p}={u.Lives[p]}"))}; calls={calls}");
    }

    private static int Call(GameFunction? function, nint target, Span<byte> parameters)
    {
        if (target == 0 || !TakesPlayerAndScore(function))
        {
            return 0;
        }

        Reflection.Invoke(function!, target, parameters[..function!.Signature.Reflected!.ParmsSize]);
        return 1;
    }

    // ESlateVisibility::SelfHitTestInvisible: drawn, never takes the mouse (as the HUD's own widgets).
    private const byte SelfHitTestInvisible = 4;

    private sealed record HudTargets(nint GameMode, nint Broker, nint[] Widgets, GameFunction? SetMax, GameFunction? SetScore, GameFunction? OnScore,
        GameFunction? SetVisibility);

    private sealed record HudUpdate(nint GameMode, int[] Lives, int[] Players, int MaxLives, long Sequence, bool ShowScores);

    /// <summary>Whether a HUD function starts with (int32 player, int32 score), the layout the push writes.</summary>
    private static bool TakesPlayerAndScore(GameFunction? function)
    {
        if (function?.Signature.Reflected is not { } sig || sig.ParmsSize > 16)
        {
            return false;
        }

        var ints = sig.Parameters.Where(p => !p.IsReturn).Take(2).ToArray();
        return ints.Length == 2 && ints.All(p => p.Type == "IntProperty") && ints[0].Offset == 0 && ints[1].Offset == 4;
    }

    // A camera cached for this match that still is one: a destroyed camera's slot is given to the next object created.
    private static bool IsCamera(ObjectFinder finder, nint cam) => finder.IsLiveOf(cam, finder.FindClass("MvsCamera"));

    private static bool IsFighter(ObjectFinder finder, nint pawn)
    {
        nint fighterClass = finder.FindClass("MvsFixedCharacter");
        return fighterClass != 0 && ObjectHeader.TryRead(finder.Memory, pawn, out var header) && ObjectFinder.Inherits(finder.Memory, header.ClassPrivate, fighterClass);
    }

    private static bool TryReadInt(nint address, out int value) => CodeWriter.TryRead(address, out value);

    // For fields where an unreadable value only means the fighter is not tracked or the rules stay off.
    private static int ReadInt(nint address) => TryReadInt(address, out int value) ? value : -1;
}
