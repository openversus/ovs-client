using System.Runtime.InteropServices;
using OpenVersus.Game;
using OpenVersus.Hooking;
using OpenVersus.Memory;
using Microsoft.Extensions.Logging;

namespace OpenVersus.Hooks;

/// <summary>
/// Squad Fight: per-fighter stats for the post-game screen (Tuggernuts 2026-10-29). In a Squad Fight (or, 2026-11-20, Tag Team) match, the damage each
/// of the local player's fighters DEALT while it was the active one (the sum of the opponents' damage increases on the frames
/// it was active) and its KOs (an opponent going down while it was active). Fed from this class's UMvsInputComponent::FixedTick
/// post-hook (<see cref="Apply"/>), every simulated frame, reading only memory (no object walk). Steam's and Epic's builds.
/// <para>
/// API for the end-of-game screen: <see cref="Fighters"/> (one entry per squad slot, in pick order), <see cref="Mode"/> and
/// <see cref="MatchSerial"/>. The snapshot is replaced (never mutated) as the match goes and kept after it ends, until the next
/// match starts, so the post-match screen reads the finished match's numbers. Safe to read from any thread.
/// </para>
/// </summary>
public static unsafe class SquadStats
{
    // UMvsInputComponent::FixedTick (this = component + 0xC0), entry hooked; the post-hook runs after the original returns.
    // Epic 0x028E5940 (2026-11-24): UMvsInputComponent's vtable slot there, the same instructions and prologue.
    private static uint InputFixedTickRva => SquadSwap.ForBuild(0x02633A70u, 0x028E5940u);
    // mov [rsp+18h], rbx; push rsi; push rdi; push r12; push r14; push r15; sub rsp, 20h
    private static readonly byte[] s_fixedTickPrologue = [0x48, 0x89, 0x5C, 0x24, 0x18, 0x56, 0x57, 0x41, 0x54, 0x41, 0x56, 0x41, 0x57, 0x48, 0x83, 0xEC, 0x20];
    private const int InputFixedTickInterface = 0xC0;
    private const int InputGameState = 0x1B8;
    private const int GameStateStateManager = 0x390;
    private const int StateManagerCurrentFrame = 0x420;
    private static delegate* unmanaged<nint, nint, void> s_fixedTick;

    /// <summary>Tag Team (2026-11-20): whether the FixedTick hook is in (TagSwap's tags run from it).</summary>
    internal static bool Hooked => s_fixedTick != null;

    /// <summary>One fighter of the local player's squad: its slot (pick order), slug as the game sent it, damage dealt in percent
    /// points, KOs, and simulated frames it was the active fighter.</summary>
    // AssetPath (SQUAD EOG TEST): its CharacterData's path, from the squad the match used (the frozen one online).
    public sealed record FighterStat(int Slot, string Slug, double DamageDealt, int Kos, int FramesActive, string? AssetPath = null);

    private static volatile IReadOnlyList<FighterStat> s_fighters = [];
    private static volatile string? s_mode;
    private static int s_serial;

    // Game thread only.
    private static bool s_tracking;
    private static int s_team = -1;
    private static int s_activeSlot = -1;
    private static int s_lastFrame = int.MinValue;
    private static readonly Dictionary<nint, (long Damage, bool Dead)> s_opponents = [];
    private static int s_dropsLogged;
    private static double[] s_damage = [];
    private static int[] s_kos = [];
    private static int[] s_frames = [];
    private static string[] s_slugs = [];
    private static string[] s_assetPaths = [];   // SQUAD EOG TEST: each slot's CharacterData path (the match's squad)
    private static volatile IReadOnlyList<SquadPicker.Fighter> s_localSquad = [];

    /// <summary>SQUAD EOG TEST: the local squad this match used (the frozen one online, else the picks); kept until the next match.</summary>
    internal static IReadOnlyList<SquadPicker.Fighter> LocalSquad => s_localSquad;
    // SQUAD HUD TEST (2026-10-30): which of the local squad are down (KO'd), the human's player index and pawn, when the
    // simulation last ticked. Game thread writes; the HUD reads on the game thread.
    private static bool[] s_down = [];
    private static volatile bool[] s_downShown = [];
    private static int s_humanIndex = -1;
    private static nint s_humanPawn;
    private static long s_humanTicked;
    private const int MaxPlayers = 4;
    private static readonly nint[] s_pawnOf = new nint[MaxPlayers];

    /// <summary>The local player's fighters with what each dealt; empty outside Squad Fight matches.</summary>
    public static IReadOnlyList<FighterStat> Fighters => s_fighters;

    /// <summary>"squad_fight", "tag_team" (2026-11-20), or null when the last match was neither.</summary>
    public static string? Mode => s_mode;

    /// <summary>Goes up by one at each match start, so a screen can tell whether its numbers are the latest match's.</summary>
    public static int MatchSerial => s_serial;

    /// <summary>SQUAD HUD TEST: per squad slot (pick order), whether that fighter is down (KO'd); Squad Fight only.</summary>
    internal static IReadOnlyList<bool> Down => s_downShown;

    /// <summary>SQUAD HUD TEST: the local human's player index (0 left, 1 right), -1 before their first frame.</summary>
    internal static int HumanIndex => s_humanIndex;

    /// <summary>SQUAD HUD TEST: the local human's current pawn (a world context for the HUD), 0 before their first frame.</summary>
    internal static nint HumanPawn => s_humanPawn;

    /// <summary>SQUAD HUD TEST: milliseconds since the human's last simulated frame (long.MaxValue before any).</summary>
    internal static long HumanIdleMs => s_humanTicked == 0 ? long.MaxValue : Environment.TickCount64 - s_humanTicked;

    /// <summary>SQUAD HUD TEST: another player's current pawn by player index (0 when none seen yet this match).</summary>
    internal static nint PawnOf(int playerIndex) => playerIndex is >= 0 and < MaxPlayers ? s_pawnOf[playerIndex] : 0;

    // SQUAD TEST round 4 (Tuggernuts: Gizmo, pick 1, got "DMG 0"): which fighter the damage goes to, and each KO's numbers.
    private static ILogger? s_log;

    /// <summary>The logger for the "[SquadStats]" lines (SquadHud.Start passes it).</summary>
    internal static void AttachLog(ILogger log) => s_log = log;

    private static void Log(string line) => s_log?.Info($"[SquadStats] {line}");

    /// <summary>Whether this match is tracked (the FixedTick hook feeds <see cref="Human"/> and <see cref="Opponent"/> then).</summary>
    internal static bool Tracking => s_tracking;

    /// <summary>Hooks UMvsInputComponent::FixedTick (Steam's and Epic's builds), for the per-fighter stats of Squad Fight matches.</summary>
    public static bool Apply(HookContext c)
    {
        s_log ??= c.Log;
        s_fixedTick = (delegate* unmanaged<nint, nint, void>)EntryHook.Install(c.Image.Address(InputFixedTickRva), s_fixedTickPrologue,
            (nint)(delegate* unmanaged<nint, nint, void>)&FixedTick);
        return true;
    }

    [UnmanagedCallersOnly]
    private static void FixedTick(nint tickInterface, nint context)
    {
        s_fixedTick(tickInterface, context);
        if (s_tracking)
        {
            HookGuard.Run("SquadStatsFixedTick", tickInterface, static t => AfterFixedTick(t - InputFixedTickInterface));
        }

        // Tag Team (2026-11-20): the tag's trigger, after the stats saw this frame (one entry hook on FixedTick, shared).
        if (TagSwap.Active)
        {
            HookGuard.Run("TagFixedTick", tickInterface, static t => TagSwap.AfterFixedTick(t - InputFixedTickInterface));
        }
    }

    // After one input component's FixedTick: the local human's fighter feeds Human; every other fighter (a remote human, a
    // bot) feeds Opponent.
    private static void AfterFixedTick(nint component)
    {
        if (!CodeWriter.TryRead(component + Mvs.ActorComponentOwner, out nint pawn) || pawn == 0)
        {
            return;
        }

        if (!CodeWriter.TryRead(pawn + SquadSwap.PawnIsLocalPlayer, out byte local) || local == 0
            || !CodeWriter.TryRead(pawn + Mvs.FixedCharacterGameplayPlayerData + SquadSwap.PlayerDataIsBot, out byte bot) || bot != 0)
        {
            Opponent(pawn);
            return;
        }

        CodeWriter.TryRead(component + InputGameState, out nint gameState);
        CodeWriter.TryRead(gameState + GameStateStateManager, out nint stateManager);
        if (gameState == 0 || stateManager == 0 || !CodeWriter.TryRead(stateManager + StateManagerCurrentFrame, out int frame))
        {
            return;
        }

        Human(pawn, frame);
    }

    // Each pawn's squad slot (from its CharacterData's name among the picks), cached per match.
    private static readonly Dictionary<nint, int> s_slotOf = [];

    /// <summary>
    /// The squad slot of <paramref name="pawn"/>: its CharacterData's name among its player's picks this match (the frozen
    /// squad, else the local picks), once per pawn, then cached; -1 when it is not one of the picks. Game thread.
    /// </summary>
    private static int SlotOf(nint pawn)
    {
        if (s_slotOf.TryGetValue(pawn, out int slot))
        {
            return slot;
        }

        CodeWriter.TryRead(pawn + Mvs.PawnPlayerIndex, out int index);
        IReadOnlyList<SquadPicker.Fighter> squad = SquadSwap.FightersOf(index) ?? SquadPicker.Squad;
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

    /// <summary>A new match (SquadSwap.StartMatch, every match): tracked with the Squad Fight or (2026-11-20) Tag Team world buff.</summary>
    internal static void StartMatch(MatchSettings? settings)
    {
        s_serial++;
        s_opponents.Clear();
        s_dropsLogged = 0;
        s_dealt.Clear();
        s_inPlay.Clear();
        s_dealtByPlayer = new Dictionary<int, IReadOnlyDictionary<string, double>>();
        s_team = -1;
        s_activeSlot = -1;
        s_lastFrame = int.MinValue;
        s_slotOf.Clear();
        bool squad = settings?.HasWorldBuff(SquadSwap.WorldBuff) == true, tag = !squad && settings?.HasWorldBuff(TagSwap.WorldBuff) == true;
        s_tracking = squad || tag;
        s_mode = squad ? "squad_fight" : tag ? "tag_team" : null;
        // ONLINE SQUAD TEST: the local player's frozen squad for this match (what the swaps use), else the local picks.
        var squadPicks = SquadSwap.FightersOf(SquadSwap.LocalPlayerIndex) ?? SquadPicker.Squad;
        int n = s_tracking ? squadPicks.Count : 0;
        s_slugs = [.. squadPicks.Take(n).Select(f => f.Slug)];
        s_assetPaths = [.. squadPicks.Take(n).Select(f => f.AssetPath)];
        s_localSquad = [.. squadPicks.Take(n)];
        s_damage = new double[n];
        s_kos = new int[n];
        s_frames = new int[n];
        s_down = new bool[n];
        s_downShown = [.. s_down];
        s_humanIndex = -1;
        s_humanPawn = 0;
        Array.Clear(s_pawnOf);
        s_humanTicked = 0;
        Publish();
        if (squad)
        {
            OpenVersus.Game.SquadHud.MatchStart(squadPicks); // SQUAD HUD TEST: the HUD's class and portraits, on the loading screen
        }
    }

    /// <summary>The local human's active fighter this frame (its squad slot, from its CharacterData; -1 when not a pick).</summary>
    internal static void Human(nint pawn, int frame)
    {
        Sample(pawn);   // round 6: the game's dealt counter, every player
        int slot = SlotOf(pawn);
        if (s_team < 0 && CodeWriter.TryRead(pawn + Mvs.FixedCharacterGameplayPlayerData + Mvs.GameplayPlayerDataTeamIndex, out int team))
        {
            s_team = team;
        }

        if (slot != s_activeSlot)
        {
            // Round 4: which fighter the damage goes to from here (-1: the pawn's CharacterData is none of the picks).
            CodeWriter.TryRead(pawn + Mvs.FixedCharacterGameplayPlayerData + SquadSwap.PlayerDataCharacter, out nint character);
            Log($"active fighter: pawn 0x{pawn:X} ({SquadSwap.Name(pawn)}), CharacterData {SquadSwap.Name(character)}, slot {slot}"
                + $"{(slot >= 0 && slot < s_slugs.Length ? $" ({s_slugs[slot]})" : " (not a pick: its damage is not counted)")}, was slot {s_activeSlot}; "
                + $"team {s_team}, frame {frame}, opponents seen {s_opponents.Count}");
            s_activeSlot = slot;
        }

        // SQUAD HUD TEST: in Squad Fight a KO brings the next pick, so every pick before the active one is down; the active
        // one is down while its pawn is dead (its KO, and the last pick's at the end). Marks only ever go on.
        s_humanPawn = pawn;
        s_humanTicked = Environment.TickCount64;
        if (s_humanIndex < 0 && CodeWriter.TryRead(pawn + Mvs.PawnPlayerIndex, out int humanIndex))
        {
            s_humanIndex = humanIndex;
        }

        if (s_mode == "squad_fight" && slot >= 0 && slot < s_down.Length)
        {
            bool changed = false;
            for (int i = 0; i < slot; i++)
            {
                changed |= !s_down[i];
                s_down[i] = true;
            }

            if (CodeWriter.TryRead(pawn + Mvs.PawnIsDead, out byte dead) && dead != 0 && !s_down[slot])
            {
                s_down[slot] = true;
                changed = true;
                // Round 4: one line per KO of a squad fighter, with what was counted for it.
                Log($"KO: slot {slot} ({s_slugs[slot]}) down after {s_frames[slot]} frames active: damage dealt {s_damage[slot]:0.##}, KOs {s_kos[slot]}; "
                    + $"all [{string.Join(", ", s_slugs.Select((s, i) => $"{s} {s_damage[i]:0.##}"))}]; "
                    // 2026-10-30 (c036 "dealt 0" after 577 frames): the opponents' damage as last seen, to tell no hits from no reads.
                    + $"opponents [{string.Join(", ", s_opponents.Select(o => $"{SquadSwap.Name(o.Key)} {o.Value.Damage / 4294967296.0:0.##}{(o.Value.Dead ? " dead" : "")}"))}]");
            }

            if (changed)
            {
                s_downShown = [.. s_down];
            }
        }

        if (frame != s_lastFrame && slot >= 0 && slot < s_frames.Length)
        {
            s_lastFrame = frame;
            s_frames[slot]++;
            if (s_frames[slot] % 60 == 0)
            {
                Publish();
            }
        }
    }

    /// <summary>
    /// An opponent's frame: its damage increase since its last frame goes to the active slot; its going down (IsDead 0 -> 1) is a
    /// KO for the active slot. A teammate (same team as the human) is skipped. Damage that drops (a respawn) only resets the base.
    /// </summary>
    internal static void Opponent(nint pawn)
    {
        Sample(pawn);   // round 6: the game's dealt counter, every player (a teammate too)
        // SQUAD HUD TEST: every other player's current pawn, by player index (the HUD shows their squad on their side).
        if (CodeWriter.TryRead(pawn + Mvs.PawnPlayerIndex, out int otherIndex) && otherIndex is >= 0 and < MaxPlayers)
        {
            s_pawnOf[otherIndex] = pawn;
        }

        if (s_team >= 0 && CodeWriter.TryRead(pawn + Mvs.FixedCharacterGameplayPlayerData + Mvs.GameplayPlayerDataTeamIndex, out int team) && team == s_team)
        {
            return;
        }

        if (!CodeWriter.TryRead(pawn + SquadSwap.PawnDamageComponent, out nint component) || component == 0
            || !CodeWriter.TryRead(component + SquadSwap.DamageValueOffset, out long damage))
        {
            return;
        }

        CodeWriter.TryRead(pawn + Mvs.PawnIsDead, out byte deadByte);
        bool dead = deadByte != 0;
        if (!s_opponents.TryGetValue(pawn, out var last))
        {
            s_opponents[pawn] = (damage, dead);
            Log($"opponent pawn 0x{pawn:X} ({SquadSwap.Name(pawn)}) first seen: damage {damage / 4294967296.0:0.##}, dead {dead}, active slot {s_activeSlot}, our team {s_team}");
            return;
        }

        int slot = s_activeSlot;
        bool changed = false;
        if (slot >= 0 && slot < s_damage.Length)
        {
            if (damage > last.Damage)
            {
                s_damage[slot] += (damage - last.Damage) / 4294967296.0;
                changed = true;
            }

            if (dead && !last.Dead)
            {
                s_kos[slot]++;
                changed = true;
            }
        }

        // 2026-10-30 (online "DMG 0"): each opponent KO with what was captured, and a drop while alive (a rollback's correction
        // or a heal: the drop is not taken back from anyone), the first few per match, so a test shows what the counts rest on.
        if (dead && !last.Dead)
        {
            Log($"opponent KO: {SquadSwap.Name(pawn)} (0x{pawn:X}) down carrying {last.Damage / 4294967296.0:0.##} damage; credited to slot {slot}"
                + $"{(slot >= 0 && slot < s_slugs.Length ? $" ({s_slugs[slot]})" : " (none: not counted)")}; "
                + $"all [{string.Join(", ", s_slugs.Select((s, i) => $"{s} {s_damage[i]:0.##}"))}]");
        }
        else if (!dead && !last.Dead && damage < last.Damage && s_dropsLogged < 5)
        {
            s_dropsLogged++;
            Log($"opponent {SquadSwap.Name(pawn)} damage dropped while alive: {last.Damage / 4294967296.0:0.##} -> {damage / 4294967296.0:0.##} (rollback or heal; base reset), active slot {slot}");
        }

        s_opponents[pawn] = (damage, dead);
        if (changed)
        {
            Publish();
        }
    }

    // ---- Round 6: the game's own dealt-damage counter, per fighter, for every player ----
    // Each fighter pawn's UMvsCharacterStatsTrackerComponent (AMvsFixedCharacter +0x4D8, a UPfgStatsComponent: Stats, a
    // TMap<FGameplayTag, UPfgStat*> at +0xF0) holds "Stat.Game.Character.TotalDamageDealt", what the post-match Total Damage
    // shows (the game shows the last pawn's: 37 in the 2026-10-30 test, our old count 37.93). It is simulation state, so
    // every client reads the same numbers. A fighter's credit is its pawn's counter increase while in play: the value when the
    // pawn is first seen (its swap-in), then the latest value each frame (so at its KO, its swap-out, and the match's end).
    private const int PawnStatsTracker = 0x4D8;
    private const int StatsComponentStats = 0xF0;
    private const int StatValue = 0x50;          // UPfgFixedPointStat::Value (32.32) / UPfgCountStat::Count (int)
    private const int FloatStatValue = 0x48;     // UPfgFloatStat::Value
    private const string DealtTag = "Stat.Game.Character.TotalDamageDealt";

    private sealed class PawnDealt
    {
        public int Player;
        public string Character = "";
        public nint Stat;
        public string StatKind = "";
        public double Baseline, Latest;
        public bool Dead;
        public int Looks;
    }

    private static readonly Dictionary<nint, PawnDealt> s_dealt = [];
    private static readonly Dictionary<int, nint> s_inPlay = [];
    private static FName s_dealtTag;
    private static volatile IReadOnlyDictionary<int, IReadOnlyDictionary<string, double>> s_dealtByPlayer =
        new Dictionary<int, IReadOnlyDictionary<string, double>>();

    /// <summary>
    /// Round 6: what each fighter of player <paramref name="playerIndex"/> dealt this match (or the last one), by its
    /// CharacterData's object name (case-insensitive), from the game's own counter; null when nothing was read for them.
    /// </summary>
    internal static IReadOnlyDictionary<string, double>? DealtOf(int playerIndex) =>
        s_dealtByPlayer.TryGetValue(playerIndex, out var dealt) ? dealt : null;

    /// <summary>Round 6: the same for one fighter (by its CharacterData asset path), or null.</summary>
    internal static double? DealtBy(int playerIndex, string? assetPath) =>
        assetPath != null && DealtOf(playerIndex) is { } dealt ? dealt.GetValueOrDefault(SquadSwap.ObjectName(assetPath), 0.0) : null;

    /// <summary>
    /// Tag Team's Break recharge (2026-11-20): the game's TotalDamageDealt counter of <paramref name="pawn"/> as this frame's
    /// <see cref="Sample"/> read it (the FixedTick hook samples every fighter before TagSwap runs); false while it is not found.
    /// </summary>
    internal static bool TryDealtCounter(nint pawn, out double value)
    {
        value = 0;
        if (!s_tracking || !s_dealt.TryGetValue(pawn, out var p) || p.Stat == 0)
        {
            return false;
        }

        value = p.Latest;
        return true;
    }

    // Every fighter pawn's frame (the FixedTick hook, local, remote and bots): its counter read, its swap-in and KO logged.
    private static void Sample(nint pawn)
    {
        if (!s_dealt.TryGetValue(pawn, out var p))
        {
            CodeWriter.TryRead(pawn + Mvs.PawnPlayerIndex, out int player);
            CodeWriter.TryRead(pawn + Mvs.FixedCharacterGameplayPlayerData + SquadSwap.PlayerDataCharacter, out nint character);
            p = new PawnDealt { Player = player, Character = SquadSwap.Name(character) };
            s_dealt[pawn] = p;
            FindDealtStat(pawn, p);
            p.Baseline = p.Latest = ReadStat(p);
            string previous = "";
            if (s_inPlay.TryGetValue(player, out nint before) && before != pawn && s_dealt.TryGetValue(before, out var old))
            {
                previous = $"; out: {old.Character} counter {old.Baseline:0.##} -> {old.Latest:0.##} (credited {old.Latest - old.Baseline:0.##})";
            }

            s_inPlay[player] = pawn;
            Log($"dealt: player {player} in: {p.Character} (pawn 0x{pawn:X}) counter {p.Baseline:0.##}"
                + $"{(p.Stat == 0 ? $" (no {DealtTag} stat found yet)" : $" ({p.StatKind})")}{previous}");
            PublishDealt();
        }

        if (p.Stat == 0 && p.Looks < 120)
        {
            FindDealtStat(pawn, p);
            if (p.Stat != 0)
            {
                p.Baseline = ReadStat(p);
                Log($"dealt: player {p.Player} {p.Character}: {DealtTag} found after {p.Looks} looks ({p.StatKind}), counter {p.Baseline:0.##}");
            }
        }

        double value = ReadStat(p);
        CodeWriter.TryRead(pawn + Mvs.PawnIsDead, out byte deadByte);
        bool dead = deadByte != 0;
        bool changed = value != p.Latest;
        p.Latest = value;
        if (dead && !p.Dead)
        {
            Log($"dealt: player {p.Player} KO: {p.Character} counter {p.Baseline:0.##} -> {p.Latest:0.##} (credited {p.Latest - p.Baseline:0.##}); "
                + $"player {p.Player} so far [{string.Join(", ", (DealtOfNow(p.Player)).Select(d => $"{d.Key} {d.Value:0.##}"))}]");
        }

        p.Dead = dead;
        if (changed)
        {
            PublishDealt();
        }
    }

    private static void FindDealtStat(nint pawn, PawnDealt p)
    {
        p.Looks++;
        if (SquadSwap.Finder is not { } finder || !CodeWriter.TryRead(pawn + PawnStatsTracker, out nint tracker) || tracker == 0)
        {
            return;
        }

        if (s_dealtTag.Index == 0)
        {
            s_dealtTag = finder.Names.Find(DealtTag);
            if (s_dealtTag.Index == 0)
            {
                return;
            }
        }

        nint map = tracker + StatsComponentStats;
        if (!CodeWriter.TryRead(map, out nint data) || !CodeWriter.TryRead(map + 8, out int num) || data == 0 || num is <= 0 or > 1024
            || !CodeWriter.TryRead(map + 0x2C, out int maxBits))
        {
            return;
        }

        nint bits = map + 0x10;
        if (maxBits > 128 && !CodeWriter.TryRead(map + 0x20, out bits))
        {
            return;
        }

        // TPair<FGameplayTag, UPfgStat*> elements, 0x18 each with the hash links.
        for (int i = 0; bits != 0 && i < num; i++)
        {
            if (!CodeWriter.TryRead(bits + (i / 32) * 4, out uint word) || (word & (1u << (i % 32))) == 0
                || !CodeWriter.TryRead(data + i * 0x18, out FName tag) || tag.Index != s_dealtTag.Index || tag.Number != s_dealtTag.Number)
            {
                continue;
            }

            CodeWriter.TryRead(data + i * 0x18 + 8, out nint stat);
            if (stat != 0 && CodeWriter.TryRead(stat + Mvs.ObjectClassPrivate, out nint statClass))
            {
                p.Stat = stat;
                p.StatKind = SquadSwap.Name(statClass);
            }

            return;
        }
    }

    private static double ReadStat(PawnDealt p)
    {
        if (p.Stat == 0)
        {
            return 0.0;
        }

        return p.StatKind switch
        {
            "PfgCountStat" => CodeWriter.TryRead(p.Stat + StatValue, out int count) ? count : 0.0,
            "PfgFloatStat" => CodeWriter.TryRead(p.Stat + FloatStatValue, out float f) ? f : 0.0,
            _ => CodeWriter.TryRead(p.Stat + StatValue, out long fixedValue) ? fixedValue / 4294967296.0 : 0.0,
        };
    }

    // Each player's fighters' credits, summed by CharacterData name (a fighter's later pawns, e.g. a respawn as itself, add up).
    private static Dictionary<string, double> DealtOfNow(int player)
    {
        var dealt = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in s_dealt.Values.Where(p => p.Player == player))
        {
            dealt[p.Character] = (dealt.TryGetValue(p.Character, out double d) ? d : 0.0) + (p.Latest - p.Baseline);
        }

        return dealt;
    }

    private static void PublishDealt()
    {
        // Only players whose counter was found (else the old count stands for them).
        s_dealtByPlayer = s_dealt.Values.Where(p => p.Stat != 0).Select(p => p.Player).Distinct()
            .ToDictionary(player => player, player => (IReadOnlyDictionary<string, double>)DealtOfNow(player));
        Publish();
    }

    private static void Publish() =>
        // Round 6: the game's own counter when it was read for the local player, else the old count (opponents' damage increases).
        s_fighters = [.. s_slugs.Select((slug, i) => new FighterStat(i, slug, Math.Round(DealtBy(s_humanIndex, s_assetPaths[i]) ?? s_damage[i], 2), s_kos[i], s_frames[i], s_assetPaths[i]))];
}
