using System.Runtime.InteropServices;
using OpenVersus.Game;
using OpenVersus.Hooking;
using OpenVersus.Memory;
using Microsoft.Extensions.Logging;

namespace OpenVersus.Hooks;

/// <summary>
/// Squad Fight and Tag Team (Tuggernuts 2026-11-20: "the announcer keeps saying 'match point' every time i swap characters"):
/// the match point announcer, UMvsAudioFunctionLibrary::PlayMatchPointAnnouncer(WorldContextObject, int32 TeamIndex), entry
/// hooked. PandaGameState_C's DisplayMatchPointClient / DisplayMatchPointServer reach it through its exec thunk (0x022E3030,
/// found in the native registration table: the dump's 0x022E3530 is another build's), which only reads the two parameters and
/// calls this implementation; nothing else in the game calls it. Steam's and Epic's builds.
/// <para>
/// Every call logs one "[MatchPoint]" line: the simulated frame, the team, PandaGameState_C's IsMatchPoint, TeamKnockouts and
/// KnockoutsToWin, and where it came relative to our swaps (inside a KO swap or a tag, or how many frames after the last one).
/// In a Squad Fight or Tag Team match it is skipped:
/// <list type="bullet">
/// <item>while a KO swap (SquadSwap) or a tag (TagSwap) runs: their RegisterNewPawn (HUD init, OnPawnRegistered,
/// GameMode::RegisterCharacter) is what the game never does mid-match on its own;</item>
/// <item>within <see cref="AfterTagFrames"/> simulated frames after a tag or a KO swap (the broker re-announces 1 s after each);</item>
/// <item>after it has played once for that team this match (a team only becomes match point once: ringouts only go up).</item>
/// </list>
/// Presentation only: the announcer is audio, nothing of the simulation is read for the decision except the frame number, and
/// nothing is written, so skipping it cannot desync. Every other mode passes straight through (logged).
/// </para>
/// </summary>
public static unsafe class MatchPointHooks
{
    // UMvsAudioFunctionLibrary::PlayMatchPointAnnouncer(UObject* WorldContextObject, int32 TeamIndex), the implementation the
    // exec thunk 0x022E3030 calls (at 0x022E30D7). test rcx, rcx; je rel32 (the null-context return): 9 bytes, ending in the
    // rel32 conditional jump EntryHook rewrites.
    // Epic (2026-11-24): 0x029365D0, called at 0x022D1267 by its thunk 0x022D11C0; the same instructions and prologue.
    private static uint PlayMatchPointRva => SquadSwap.ForBuild(0x02665FA0u, 0x029365D0u);
    private static readonly byte[] s_playMatchPointPrologue = [0x48, 0x85, 0xC9, 0x0F, 0x84, 0x6C, 0x02, 0x00, 0x00];
    // The exec thunk's call to it, checked so a build where the thunk calls something else is caught at Apply.
    private static uint ThunkCallRva => SquadSwap.ForBuild(0x022E30D7u, 0x022D1267u);

    /// <summary>
    /// Simulated frames after a tag or a KO swap in which a match point announcement is skipped (2 seconds). The game's HUD
    /// broker re-announces 59-60 frames after each one (2026-11-20 test: every false call came then, 1 s was the edge); a real
    /// match point comes with the ringout, before the swap's respawn.
    /// </summary>
    public const int AfterTagFrames = 120;

    // PandaGameState_C (CppSDK dump): TeamKnockouts TArray<int32> +0x3C0, IsMatchPoint bool +0x3F0, KnockoutsToWin int32 +0x428.
    private const int PandaTeamKnockouts = 0x3C0;
    private const int PandaIsMatchPoint = 0x3F0;
    private const int PandaKnockoutsToWin = 0x428;
    private const string PandaGameStateClass = "PandaGameState_C";

    private static delegate* unmanaged<nint, int, void> s_original;
    private static ILogger? s_log;

    // Game thread only.
    private static int s_swapDepth;
    private static string s_swapKind = "";
    private static int s_lastSwapFrame = int.MinValue;
    private static string s_lastSwapKind = "";
    private static int s_lastTagFrame = int.MinValue;
    private static long s_lastSwapTick;
    private static long s_lastTagTick;
    private static readonly HashSet<int> s_playedTeams = [];
    private static int s_calls;

    /// <summary>Hooks the announcer's implementation (Steam's and Epic's builds; its prologue and the thunk's call checked first).</summary>
    public static bool Apply(HookContext c)
    {
        s_log = c.Log;
        nint function = c.Image.Address(PlayMatchPointRva);
        nint thunkCall = c.Image.Address(ThunkCallRva);
        if (*(byte*)thunkCall != CallSite.CallOpcode || CallSite.Destination(thunkCall) != function)
        {
            c.Log.Info($"[MatchPoint] off: the exec thunk's call at 0x{ThunkCallRva:X8} does not go to 0x{PlayMatchPointRva:X8} in this build");
            return false;
        }

        s_original = (delegate* unmanaged<nint, int, void>)EntryHook.Install(function, s_playMatchPointPrologue,
            (nint)(delegate* unmanaged<nint, int, void>)&PlayMatchPoint, endsInConditionalJump: true);
        c.Log.Info("[MatchPoint] in: every match point announcement is logged; in Squad Fight and Tag Team it is skipped inside a swap or tag, "
            + $"{AfterTagFrames} frames after a tag or KO swap, and after the first for a team");
        return true;
    }

    /// <summary>A new match (SquadSwap.StartMatch, every match): no team has had its match point yet, no swap seen.</summary>
    internal static void StartMatch()
    {
        s_swapDepth = 0;
        s_swapKind = "";
        s_lastSwapFrame = int.MinValue;
        s_lastSwapKind = "";
        s_lastTagFrame = int.MinValue;
        s_lastSwapTick = 0;
        s_lastTagTick = 0;
        s_playedTeams.Clear();
        s_calls = 0;
    }

    /// <summary>A KO swap or a tag starts (<paramref name="kind"/> "KO swap" or "tag"), at simulated frame <paramref name="frame"/>.</summary>
    internal static void EnterSwap(string kind, int frame)
    {
        s_swapDepth++;
        s_swapKind = kind;
        s_lastSwapFrame = frame;
        s_lastSwapKind = kind;
        s_lastSwapTick = Environment.TickCount64;
        if (kind == "tag")
        {
            s_lastTagFrame = frame;
            s_lastTagTick = s_lastSwapTick;
        }
    }

    /// <summary>The KO swap or tag <see cref="EnterSwap"/> started has finished (whatever happened in it).</summary>
    internal static void ExitSwap()
    {
        if (s_swapDepth > 0)
        {
            s_swapDepth--;
        }
    }

    [UnmanagedCallersOnly]
    private static void PlayMatchPoint(nint worldContext, int teamIndex)
    {
        bool play = HookGuard.Run("MatchPointAnnouncer", (worldContext, teamIndex), static s => Decide(s.worldContext, s.teamIndex), true);
        if (play)
        {
            s_original(worldContext, teamIndex);
        }
    }

    // Whether this announcement plays; logs one line either way.
    private static bool Decide(nint worldContext, int teamIndex)
    {
        s_calls++;
        bool ours = SquadSwap.KoSwaps;
        nint simState = SquadSwap.MatchGameState;
        var (frame, latest) = simState != 0 ? SquadSwap.Frames(simState) : (-1, -1);
        string state = Panda(worldContext, teamIndex);
        string where = s_swapDepth > 0 ? $"INSIDE our {s_swapKind}"
            : s_lastSwapFrame == int.MinValue ? "no swap or tag yet this match"
            : $"{frame - s_lastSwapFrame} frames ({Environment.TickCount64 - s_lastSwapTick} ms) after our last {s_lastSwapKind} (f {s_lastSwapFrame})";
        string at = $"#{s_calls} f {frame}{(latest > frame ? " RESIM" : "")} team {teamIndex}; {state}; {where}";

        if (!ours)
        {
            Log($"{at}: not a Squad Fight or Tag Team match, played");
            return true;
        }

        // After a tag or a KO swap (2026-11-20: the window covers both). The frame unreadable: the window by the clock instead.
        bool afterSwap = s_lastSwapFrame != int.MinValue
            && (frame >= 0 ? frame >= s_lastSwapFrame && frame - s_lastSwapFrame <= AfterTagFrames : Environment.TickCount64 - s_lastSwapTick <= AfterTagFrames * 1000 / 60);
        string? skip = s_swapDepth > 0 ? $"inside our {s_swapKind}"
            : afterSwap ? $"{frame - s_lastSwapFrame} frames after our {s_lastSwapKind} (window {AfterTagFrames})"
            : s_playedTeams.Contains(teamIndex) ? $"already played for team {teamIndex} this match"
            : null;
        if (skip != null)
        {
            Log($"{at}: SKIPPED, {skip}");
            return false;
        }

        s_playedTeams.Add(teamIndex);
        Log($"{at}: PLAYED (the first for team {teamIndex} this match)");
        return true;
    }

    // PandaGameState_C's match point state, when the world context is one (it is, from DisplayMatchPoint*).
    private static string Panda(nint worldContext, int teamIndex)
    {
        if (worldContext == 0 || !CodeWriter.TryRead(worldContext + Mvs.ObjectClassPrivate, out nint cls))
        {
            return "world context unreadable";
        }

        string className = SquadSwap.Name(cls);
        if (className != PandaGameStateClass)
        {
            return $"world context 0x{worldContext:X} ({SquadSwap.Name(worldContext)}, a {className}, not {PandaGameStateClass})";
        }

        CodeWriter.TryRead(worldContext + PandaIsMatchPoint, out byte isMatchPoint);
        CodeWriter.TryRead(worldContext + PandaKnockoutsToWin, out int toWin);
        CodeWriter.TryRead(worldContext + PandaTeamKnockouts, out nint knockouts);
        CodeWriter.TryRead(worldContext + PandaTeamKnockouts + 8, out int teams);
        var counts = new List<string>();
        for (int i = 0; knockouts != 0 && i < teams && i < 8; i++)
        {
            counts.Add(CodeWriter.TryRead(knockouts + i * 4, out int k) ? k.ToString() : "?");
        }

        return $"IsMatchPoint {isMatchPoint} TeamKnockouts [{string.Join(", ", counts)}] KnockoutsToWin {toWin}"
            + (teamIndex >= 0 && teamIndex < counts.Count && int.TryParse(counts[teamIndex], out int mine) && toWin > 0
                ? $" (team {teamIndex} {mine} of {toWin}{(mine == toWin - 1 ? ": one from winning" : "")})" : "");
    }

    private static void Log(string line) => s_log?.Info($"[MatchPoint] {line}");
}
