using System.Runtime.InteropServices;
using OpenVersus.Game;
using OpenVersus.Hooking;
using OpenVersus.Memory;
using Microsoft.Extensions.Logging;

namespace OpenVersus.Hooks;

/// <summary>
/// TAG TEAM (2026-11-20, Tuggernuts: "some visual when swapping characters ... and some maybe sound effect when swapping"):
/// 2026-11-21, our own smoke cloud, PS_OVS_TagSmoke (cooked into the Tag pak: one sprite of the game's shared cartoon smoke
/// flipbook, T_SmokeRadial_4x4, the one Arya's cloud uses; none of her own look), and the item spawn sound
/// (sfx_shared_item_generic_enter). Tuggernuts: "at frame one of the change, it honestly needs to cover completely ... it takes
/// ... 4 frames [to change]. And then that 4th frame ... scaled big enough for the new character": the smoke starts on the
/// press (<see cref="Smoke"/>), where the fighter stands; TagSwap swaps TagSwap.TagDelayFrames game frames later, when the
/// flipbook is on its full puff, sized over a tall fighter (the effect's own timing and size).
/// Loaded and rooted at match start (<see cref="MatchStart"/>, the loading screen); played through the game's own calls:
/// UMvsFunctionLibrary::MvsSpawnVFXWithTransform and UAkGameplayStatics::PostEvent. Presentation only
/// (nothing the simulation reads), so each client plays it on its own: once per (player, press frame), so a rollback that runs
/// the press again does not smoke twice, and a press first seen in a resimulation still smokes once.
/// </summary>
internal static class SwapFx
{
    private const string VfxPath = "/OVSExperimental/Mutators/TagTeam/PS_OVS_TagSmoke.PS_OVS_TagSmoke";
    // 2026-11-21, Tuggernuts (after the sound test and its WAVs): "i like clone return the most but making it a bit quieter".
    // 2026-11-22, Tuggernuts: made "the shield way" (as the shield cracks' sounds): our own Wwise bank ovs_tag_swap in the Tag
    // Team pak, the game's clone return at -4.4 dB baked into it (can-x20-main scripts/wwise/build_tag_swap_bank.py), its event
    // posted on the fighter tagging out through Wwise's UAkGameplayStatics::PostEvent, the call the shield cracks use (their
    // Blueprint posts on the buff's Owner), with bStopWhenAttachedToDestroyed off, so the fighter's retirement 4 frames after
    // the press does not cut it. Client 18:33's own spawned emitter played unheard; client 18:29's MvsPostEventAtLocation
    // returned -1 for our event on every tag (2026-11-23 test, no sound).
    private const string SfxPath = "/OVSExperimental/Mutators/TagTeam/Audio/sfx_ovs_tag_swap.sfx_ovs_tag_swap";
    private const int SpawnDataSize = 0xF8;              // FMvsParticleSpawnData
    private const int SpawnDataTemplate = 0x00;          // UParticleSystem* ParticleTemplate
    private const int SpawnDataAutoActivate = 0x08;      // bool bAutoActivate
    // bool bAutoTick: on (client 22:00 had it off: the effect froze on its first frame and never went away; the particle
    // manager only ticks the effects it spawns itself). PS_OVS_TagSmoke is one-shot (1 sprite, 1 loop).
    private const int SpawnDataAutoTick = 0x09;
    private const int SpawnDataRelativeScale = 0x40;     // FVector RelativeScale
    private const double Scale = 1.0;                    // the effect is sized itself (scaling the firework smoke did nothing)
    // A tag's location is the fighter's feet (the log's Z is the floor): the cloud is centred SmokeRaise above them.
    private const double SmokeRaise = 150.0;

    // 2026-11-21, Tuggernuts: "the frame 1 t pose". The fighter tagged in is spawned mid-frame, after the frame's animation
    // ticks, so its first drawn frame is its mesh's reference pose. It is hidden (AActor::SetActorHiddenInGame, presentation
    // only) from the swap until HiddenFrames frames later, under the smoke.
    private const int HiddenFrames = 2;
    // 2026-11-21, Tuggernuts (pak 85): "the emote kinda starts to come up? feel like it didnt do that before": the up taunt that
    // tags now plays for the TagSwap.TagDelayFrames before the swap. The fighter tagging out is hidden from OldHiddenFrom frames
    // after the press (the puff nearly full) until the swap (and shown again if it ticks on after: a cancelled or undone tag).
    private const int OldHiddenFrom = 2;

    private static ILogger? s_log;
    private static nint s_vfx, s_sfx, s_vfxLibrary, s_akStatics;
    private static GameFunction? s_spawn, s_post, s_location, s_hide, s_setFloat;
    // 2026-11-21, Tuggernuts (pak 86's smoke drew red for both): "blue current red for opponent is better". The smoke's
    // material is team-coloured by the system's Team parameter (as the game's own smoke): TeamMine for the local player's
    // tags, TeamOpponent for the other's. Pak 85 (every dynamic parameter 1) drew blue, pak 86 (Team 0) red.
    private const float TeamMine = 1f;
    private const float TeamOpponent = 0f;
    private static FName s_teamName;
    private static readonly HashSet<(int Index, int Frame)> s_played = [];
    private static readonly HashSet<string> s_once = [];
    // A fighter we hide, by pawn: hidden from From (on its first tick at or after it), shown on its first tick at or after Until.
    private static readonly Dictionary<nint, (int From, int Until, bool Hidden)> s_hideWindow = [];

    /// <summary>From TagSwap.StartMatch (game thread, the loading screen) in a Tag Team match.</summary>
    internal static void MatchStart(ObjectFinder finder, ILogger? log) => HookGuard.Run("SwapFxMatchStart", (finder, log), static s =>
    {
        s_log = s.log;
        s_played.Clear();
        s_hideWindow.Clear();
        var finder = s.finder;
        if (SquadSwap.Image is not { } image)
        {
            Once("image", "no game image; no tag smoke");
            return;
        }

        if (s_vfx == 0 || !finder.IsLive(s_vfx))
        {
            s_vfx = SquadSwap.LoadObject(finder, VfxPath);
            SquadSwap.Root(s_vfx, quiet: true);
        }

        if (s_sfx == 0 || !finder.IsLive(s_sfx))
        {
            s_sfx = SquadSwap.LoadObject(finder, SfxPath);
            SquadSwap.Root(s_sfx, quiet: true);
        }

        s_spawn ??= Reflection.Find(finder, image, "MvsFunctionLibrary", "MvsSpawnVFXWithTransform");
        s_post ??= Reflection.Find(finder, image, "AkGameplayStatics", "PostEvent");
        s_location ??= Reflection.Find(finder, image, "Actor", "K2_GetActorLocation");
        s_hide ??= Reflection.Find(finder, image, "Actor", "SetActorHiddenInGame");
        s_setFloat ??= Reflection.Find(finder, image, "FXSystemComponent", "SetFloatParameter");
        s_teamName = finder.Names.Find("Team");
        s_vfxLibrary = finder.FindDefaultObject(finder.FindClass("MvsFunctionLibrary"));
        s_akStatics = finder.FindDefaultObject(finder.FindClass("AkGameplayStatics"));
        Log($"match start: smoke 0x{s_vfx:X} ({SquadSwap.Name(s_vfx)}), sound 0x{s_sfx:X} ({SquadSwap.Name(s_sfx)}); "
            + $"spawn [{s_spawn?.Signature.Reflected?.ToString() ?? "missing"}] on 0x{s_vfxLibrary:X}; "
            + $"post [{s_post?.Signature.Reflected?.ToString() ?? "missing"}] on 0x{s_akStatics:X}; location {(s_location != null ? "ok" : "missing")}; "
            + $"hide {(s_hide != null ? "ok" : "missing")}");
    });

    /// <summary>From TagSwap's per-fighter tick (game thread): hides and shows the fighters a tag hides, on their frames.</summary>
    internal static void AfterTick(nint pawn, int frame) => HookGuard.Run("SwapFxTick", (pawn, frame), static t =>
    {
        if (!s_hideWindow.TryGetValue(t.pawn, out var window))
        {
            return;
        }

        if (t.frame >= window.Until)
        {
            s_hideWindow.Remove(t.pawn);
            Log($"f {t.frame}: 0x{t.pawn:X} shown ({SetHidden(t.pawn, false)})");
        }
        else if (t.frame >= window.From && !window.Hidden)
        {
            s_hideWindow[t.pawn] = window with { Hidden = true };
            Log($"f {t.frame}: 0x{t.pawn:X} (tagging out) {SetHidden(t.pawn, true)} until the swap");
        }
    });

    private static string SetHidden(nint actor, bool hidden)
    {
        if (s_hide?.Signature.Reflected is not { } sig || sig.Parameters.FirstOrDefault(p => !p.IsReturn && p.Type == "BoolProperty") is not { } flag)
        {
            Once("hide", "SetActorHiddenInGame missing; the tagged-in fighter is not hidden");
            return "no hide call";
        }

        Span<byte> parameters = stackalloc byte[Math.Max(sig.ParmsSize, 1)];
        parameters.Clear();
        parameters[flag.Offset] = hidden ? (byte)1 : (byte)0;
        Reflection.Invoke(s_hide!, actor, parameters);
        return hidden ? "hidden" : "visible";
    }

    /// <summary>From a tag's swap (game thread), after the new fighter is placed: it is hidden for its first frames.</summary>
    internal static void Hide(nint pawn, int frame) => HookGuard.Run("SwapFxHide", (pawn, frame), static t =>
    {
        // Hidden on every run of the swap (a resimulated swap spawns a new pawn too), shown HiddenFrames later.
        string hide = SetHidden(t.pawn, true);
        s_hideWindow[t.pawn] = (t.frame, t.frame + HiddenFrames, true);
        Log($"f {t.frame}: tagged-in fighter 0x{t.pawn:X} {hide} until f {t.frame + HiddenFrames}");
    });

    /// <summary>
    /// From a tag press (game thread), once allowed: the smoke and its sound where <paramref name="pawn"/> (the fighter about to
    /// be tagged out) stands.
    /// </summary>
    internal static void Smoke(nint pawn, int index, int frame) => HookGuard.Run("SwapFx", (pawn, index, frame), static t =>
    {
        // The fighter tagging out, hidden under the puff until the swap (every run of the press: a resimulated one too).
        if (!s_hideWindow.ContainsKey(t.pawn))
        {
            s_hideWindow[t.pawn] = (t.frame + OldHiddenFrom, t.frame + TagSwap.TagDelayFrames + 1, false);
        }

        if (!s_played.Add((t.index, t.frame)))
        {
            return;
        }

        if (s_location?.Signature.Reflected is not { ReturnValueOffset: >= 0 } where)
        {
            Once("location", "K2_GetActorLocation missing; no tag smoke");
            return;
        }

        Span<byte> at = stackalloc byte[where.ParmsSize];
        at.Clear();
        Reflection.Invoke(s_location, t.pawn, at);
        var location = MemoryMarshal.Read<Vec>(at[where.ReturnValueOffset..]);
        string vfx = SpawnPop(t.pawn, location with { Z = location.Z + SmokeRaise });   // Z is up
        string sfx = PostSound(t.pawn).Line;
        Log($"f {t.frame} player {t.index}: smoke at ({location.X:0}, {location.Y:0}, {location.Z:0}) raised {SmokeRaise:0}: {vfx}; {sfx}");
    });

    private static string SpawnPop(nint owner, Vec location)
    {
        if (s_vfx == 0 || s_vfxLibrary == 0 || s_spawn?.Signature.Reflected is not { } sig)
        {
            return "no pop (asset or call missing)";
        }

        var world = sig.Parameters.FirstOrDefault(p => !p.IsReturn && p.Type == "ObjectProperty");
        var data = sig.Parameters.FirstOrDefault(p => !p.IsReturn && p.Type == "StructProperty" && p.Size == SpawnDataSize);
        var vectors = sig.Parameters.Where(p => !p.IsReturn && p.Type == "StructProperty" && p.Size == 0x18).ToList();
        if (world == null || data == null || vectors.Count != 3)
        {
            Once("spawnsig", $"MvsSpawnVFXWithTransform is not as expected [{sig}]; no pop");
            return "no pop (signature)";
        }

        // The spawn data: the template, auto-activated and auto-ticked, scale 1, everything else zero (no attachment, no skin VFX, empty maps).
        Span<byte> parameters = stackalloc byte[sig.ParmsSize];
        parameters.Clear();
        MemoryMarshal.Write(parameters[world.Offset..], in owner);
        var spawnData = parameters.Slice(data.Offset, SpawnDataSize);
        MemoryMarshal.Write(spawnData[SpawnDataTemplate..], in s_vfx);
        spawnData[SpawnDataAutoActivate] = 1;
        spawnData[SpawnDataAutoTick] = 1;
        var one = new Vec(Scale, Scale, Scale);
        MemoryMarshal.Write(spawnData[SpawnDataRelativeScale..], in one);
        MemoryMarshal.Write(parameters[vectors[0].Offset..], in location);   // VfxLocation
        // vectors[1]: VfxRotation, zero
        MemoryMarshal.Write(parameters[vectors[2].Offset..], in one);        // VfxScale
        Reflection.Invoke(s_spawn!, s_vfxLibrary, parameters);
        nint component = sig.ReturnValueOffset >= 0 ? MemoryMarshal.Read<nint>(parameters[sig.ReturnValueOffset..]) : 0;
        return $"smoke component 0x{component:X}, {SetTeam(component, owner)}";
    }

    /// <summary>The smoke's Team parameter: blue (TeamMine) for the local player's fighter, red (TeamOpponent) for another's.</summary>
    private static string SetTeam(nint component, nint owner)
    {
        if (component == 0 || s_teamName.Index == 0 || s_setFloat?.Signature.Reflected is not { } sig)
        {
            Once("team", $"no Team parameter (component 0x{component:X}, name {s_teamName.Index}, SetFloatParameter {(s_setFloat != null ? "ok" : "missing")}); the smoke keeps its default colour");
            return "team default";
        }

        var name = sig.Parameters.FirstOrDefault(p => !p.IsReturn && p.Type == "NameProperty");
        var value = sig.Parameters.FirstOrDefault(p => !p.IsReturn && p.Type == "FloatProperty");
        if (name == null || value == null)
        {
            Once("teamsig", $"SetFloatParameter is not as expected [{sig}]; the smoke keeps its default colour");
            return "team default";
        }

        CodeWriter.TryRead(owner + SquadSwap.PawnIsLocalPlayer, out byte local);
        float team = local != 0 ? TeamMine : TeamOpponent;
        Span<byte> parameters = stackalloc byte[sig.ParmsSize];
        parameters.Clear();
        MemoryMarshal.Write(parameters[name.Offset..], in s_teamName);
        MemoryMarshal.Write(parameters[value.Offset..], in team);
        Reflection.Invoke(s_setFloat!, component, parameters);
        return $"Team {team} ({(local != 0 ? "mine, blue" : "opponent, red")})";
    }

    /// <summary>The tag sound, our sfx_ovs_tag_swap (quieter in its bank), posted on the fighter tagging out through Wwise's
    /// UAkGameplayStatics::PostEvent, as the shield cracks' sounds: no callback, no external sources, not stopped when the
    /// fighter is destroyed. Wwise returns the playing id, 0 when it did not play.</summary>
    private static (int Playing, string Line) PostSound(nint owner)
    {
        if (s_sfx == 0 || s_akStatics == 0 || s_post?.Signature.Reflected is not { } sig)
        {
            return (0, "no sound (asset or call missing)");
        }

        var objects = sig.Parameters.Where(p => !p.IsReturn && p.Type == "ObjectProperty").ToList();
        if (objects.Count != 2 || sig.ReturnValueOffset < 0)
        {
            Once("postsig", $"PostEvent is not as expected [{sig}]; no sound");
            return (0, "no sound (signature)");
        }

        // AkEvent, Actor; everything else zero: CallbackMask 0, no callback, no external sources, bStopWhenAttachedToDestroyed
        // off, no EventName (the event asset names it).
        Span<byte> parameters = stackalloc byte[sig.ParmsSize];
        parameters.Clear();
        MemoryMarshal.Write(parameters[objects[0].Offset..], in s_sfx);
        MemoryMarshal.Write(parameters[objects[1].Offset..], in owner);
        Reflection.Invoke(s_post!, s_akStatics, parameters);
        int playing = MemoryMarshal.Read<int>(parameters[sig.ReturnValueOffset..]);
        return (playing, $"clone return on the fighter, Wwise playing id {playing}");
    }

    private static void Once(string key, string line)
    {
        if (s_once.Add(key))
        {
            Log(line + " (logged once)");
        }
    }

    private static void Log(string line) => s_log?.Info($"[SwapFx] {line}");

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Vec(double X, double Y, double Z);
}
