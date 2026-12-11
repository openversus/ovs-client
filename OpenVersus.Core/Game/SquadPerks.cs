using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenVersus.Memory;

namespace OpenVersus.Game;

/// <summary>
/// SQUAD FIGHT perk sets per fighter (2026-11-05, Tuggernuts' mockup: EDIT PERKS shows arrows on each fighter's perk row that
/// cycle its sets; then "just the 3 custom perk slots"). A fighter's three sets are the player's custom pages for that
/// character (GET /ovs/squad "perkPages", saved by the game's perks screen); a page never saved is the game's default custom
/// set (perk_set_default_custom), as the game shows it. The bar gets every set's icons up front (OVS_SetPerkSetIcon) and each
/// row's set (OVS_SetPerkChoice), and its arrows step the set itself, at once ("sorta laggy" when this class did it on its
/// 200 ms tick); here the bar's OVS_PerkChoice is read back, and the chosen set of each pick goes to the server with the
/// picks ("perks": {slug: [perk slugs]}). It comes back frozen in the match's squads, where <see cref="Hooks.SquadSwap"/>
/// writes it into the fighter's perk list before the game applies perks (pick 1 at match start, the others at their swap).
/// The perks are the game's UMvsPerkHsda data assets, which the game loads only as it needs them (7 were in memory in the
/// pregame). So every perk, the default custom set, and every perk's icon texture are loaded here, as Blueprints load primary
/// assets: the asset manager's list of each primary asset type (GetPrimaryAssetIdList, "MvsPerkHsda" and "MvsPerkSetHsda" in
/// the game's DefaultGame.ini), each one's soft reference loaded (LoadAsset_Blocking), one a tick in the lobby
/// (<see cref="WarmOne"/>), the rest at once if the pregame comes first; each is rooted (kept for the session) and found by
/// its Slug (UMvsHydraSyncDataAsset +0x60) as it loads: no walk of the object array (0.7 s). Game thread only, except the
/// static snapshots for the save bodies (<see cref="ChosenPerks"/>).
/// </summary>
internal sealed class SquadPerks
{
    /// <summary>Sets per fighter: the three custom pages.</summary>
    public const int Sets = 3;
    // UMvsHydraSyncDataAsset::Slug; UMvsPerkHsda::Category (EMvsPerkCategory: 0 Ability, 1 StrongAbility, 2 Team, 3
    // Signature) and Icon (TSoftObjectPtr<UTexture2D>); UMvsPerkSetHsda's four perks (TSoftObjectPtr<UMvsPerkHsda>).
    private const int HsdaSlug = 0x60;
    private const int PerkCategory = 0xA8;
    private const int PerkIcon = 0x160;
    private const int SoftPtrSize = 0x30;
    private const int SoftPtrWeak = 0x10;        // the weak pointer and its tag: not ours to copy, the path resolves it
    private const int SoftPtrAssetName = 0x18;   // FSoftObjectPath's FTopLevelAssetPath.AssetName (after the weak pointer and PackageName)
    private const int PrimaryAssetIdSize = 0x10; // FPrimaryAssetId: PrimaryAssetType (an FName) and PrimaryAssetName
    private static readonly int[] SetPerkFields = [0xA8, 0xD8, 0x108, 0x138];   // signature, team, strong ability, ability
    private const string DefaultCustom = "perk_set_default_custom";

    /// <summary>The bar's icon slot of each category (its rows: signature, ability, strong ability, team).</summary>
    private static readonly int[] SlotOfCategory = [1, 2, 3, 0];

    private static SquadPerks? s_instance;
    // The player's custom pages: character slug -> page 0..2 -> perk slugs (null: never saved); and a version that changes
    // with their content, so the bar is fed again only then.
    private static volatile Dictionary<string, List<string>?[]> s_pages = new(StringComparer.OrdinalIgnoreCase);
    private static volatile string s_pagesText = "";
    // Each pick's chosen set, resolved to perk slugs (fighter slug -> perks), for the save and lock bodies (any thread).
    private static readonly ConcurrentDictionary<string, string[]> s_chosen = new(StringComparer.Ordinal);

    private readonly ObjectFinder _finder;
    private readonly GameImage _image;
    private readonly ILogger _log;
    private readonly Dictionary<string, nint> _bySlug = new(StringComparer.Ordinal);
    private readonly Dictionary<string, nint> _byName = new(StringComparer.OrdinalIgnoreCase);
    private List<string>? _defaultCustom;
    private readonly Dictionary<string, int> _choice = new(StringComparer.Ordinal);
    private readonly HashSet<string> _logged = [];
    private List<byte[]>? _perkIds, _setIds;   // the asset manager's lists, loaded front to back
    private int _perksLoaded, _setsLoaded, _iconsLoaded;
    private readonly List<nint> _perks = [];   // in load order, for the icons' loading
    private long _warmStarted;
    private string _fed = "";

    public SquadPerks(ObjectFinder finder, GameImage image, ILogger log)
    {
        _finder = finder;
        _image = image;
        _log = log;
        s_instance = this;
    }

    /// <summary>The perks (slugs) chosen for each pick, as last fed or read from the bar.</summary>
    public static IReadOnlyDictionary<string, string[]> ChosenPerks => s_chosen;

    /// <summary>The player's custom pages, from GET /ovs/squad "perkPages" ({character: {"0": {Perks: [...]}, ...}}).</summary>
    public static void SetPages(JsonElement perkPages)
    {
        string text = perkPages.ValueKind == JsonValueKind.Object ? perkPages.GetRawText() : "";
        if (text == s_pagesText)
        {
            return;
        }

        var pages = new Dictionary<string, List<string>?[]>(StringComparer.OrdinalIgnoreCase);
        if (perkPages.ValueKind == JsonValueKind.Object)
        {
            foreach (var character in perkPages.EnumerateObject())
            {
                var byIndex = new List<string>?[Sets];
                if (character.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var page in character.Value.EnumerateObject())
                    {
                        if (int.TryParse(page.Name, out int index) && index is >= 0 and < Sets && page.Value.ValueKind == JsonValueKind.Object
                            && page.Value.TryGetProperty("Perks", out var perks) && perks.ValueKind == JsonValueKind.Array)
                        {
                            byIndex[index] = [.. perks.EnumerateArray().Select(p => p.ValueKind == JsonValueKind.String ? p.GetString() : null).OfType<string>()];
                        }
                    }
                }

                pages[character.Name] = byIndex;
            }
        }

        s_pages = pages;
        s_pagesText = text;
    }

    /// <summary>A new pregame screen (a new bar): its rows are fed again.</summary>
    public void Invalidate() => _fed = "";

    /// <summary>The set (0-2) chosen for a pick; 0 (custom page 1) until the player steps it.</summary>
    public int Choice(string slug) => _choice.TryGetValue(slug, out int index) ? index : 0;

    /// <summary>Everything loaded: every perk, the default custom set, every perk's icon.</summary>
    public bool Ready => _perkIds != null && _setIds != null && _perksLoaded >= _perkIds.Count && _setsLoaded >= _setIds.Count && _iconsLoaded >= _perks.Count;

    /// <summary>
    /// One step of the loading, from the lobby's tick: the two lists first, then one perk, then (once every perk is in) one
    /// perk set, then one perk's icon. True while some are left.
    /// </summary>
    public bool WarmOne()
    {
        if (_perkIds == null || _setIds == null)
        {
            _warmStarted = Environment.TickCount64;
            _perkIds = Ids("MvsPerkHsda");
            _setIds = Ids("MvsPerkSetHsda");
            _log.Info($"[SquadPerks] loading {_perkIds.Count} perks, {_setIds.Count} perk sets and the perks' icons, one a tick");
            return true;
        }

        if (_perksLoaded < _perkIds.Count)
        {
            nint perk = LoadId(_perkIds[_perksLoaded++]);
            if (perk != 0 && GameStrings.TryReadFString(_finder.Memory, perk + HsdaSlug, out string slug) && slug.Length > 0)
            {
                _bySlug[slug] = perk;
                _perks.Add(perk);
                if (ObjectHeader.TryRead(_finder.Memory, perk, out var header) && _finder.Names.ToString(header.Name) is { Length: > 0 } name)
                {
                    _byName[name] = perk;
                }
            }

            return true;
        }

        if (_setsLoaded < _setIds.Count)
        {
            ReadSet(LoadId(_setIds[_setsLoaded++]));
            return true;
        }

        if (_iconsLoaded < _perks.Count)
        {
            nint perk = _perks[_iconsLoaded++];
            if (_finder.IsLive(perk))
            {
                var icon = new byte[SoftPtrSize];
                CodeWriter.TryRead(perk + PerkIcon, icon);
                Array.Clear(icon, 0, SoftPtrWeak);
                LoadSoft(icon);
            }

            if (_iconsLoaded >= _perks.Count)
            {
                _log.Info($"[SquadPerks] {_bySlug.Count} perks and their icons loaded in {Environment.TickCount64 - _warmStarted} ms; "
                    + $"default custom set [{string.Join(", ", _defaultCustom ?? [])}]");
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// The bar's perk rows, when the picks (or the pages) changed: every set's icons (OVS_SetPerkSetIcon(Row, Set, Slot, Icon,
    /// Visible)), rows 0-2 in pick order, then each row's set (OVS_SetPerkChoice(Row, Set)); the chosen sets kept for the save
    /// bodies. False when the perks are not loaded (logged once).
    /// </summary>
    public bool Feed(SceneEngine ui, GameFunction setIcon, GameFunction setChoice, nint widget, IReadOnlyList<string> picks)
    {
        string key = string.Join("|", picks) + "#" + s_pagesText.Length + ":" + s_pagesText.GetHashCode();
        if (key == _fed)
        {
            return true;
        }

        if (!EnsureLoaded())
        {
            return false;
        }

        _fed = key;
        foreach (string gone in s_chosen.Keys.Where(k => !picks.Contains(k)).ToList())
        {
            s_chosen.TryRemove(gone, out _);
        }

        for (int row = 0; row < 3 && row < picks.Count; row++)
        {
            for (int set = 0; set < Sets; set++)
            {
                var shown = new bool[4];
                foreach (string slug in SetPerks(picks[row], set) ?? [])
                {
                    nint perk = Perk(slug);
                    if (perk == 0)
                    {
                        LogOnce("missing:" + slug, $"[SquadPerks] perk {slug} is not loaded; its icon stays empty (logged once)");
                        continue;
                    }

                    int category = SceneEngine.Read<byte>(perk + PerkCategory);
                    int slot = category is >= 0 and < 4 ? SlotOfCategory[category] : -1;
                    if (slot < 0 || shown[slot])
                    {
                        continue;
                    }

                    var icon = new byte[SoftPtrSize];
                    CodeWriter.TryRead(perk + PerkIcon, icon);
                    Array.Clear(icon, 0, SoftPtrWeak);
                    ui.Call(setIcon, widget, ("Row", row), ("Set", set), ("Slot", slot), ("Icon", icon), ("Visible", true));
                    shown[slot] = true;
                }

                for (int slot = 0; slot < 4; slot++)
                {
                    if (!shown[slot])
                    {
                        ui.Call(setIcon, widget, ("Row", row), ("Set", set), ("Slot", slot), ("Visible", false));
                    }
                }
            }

            int choice = Choice(picks[row]);
            ui.Call(setChoice, widget, ("Row", row), ("Set", choice));
            s_chosen[picks[row]] = [.. SetPerks(picks[row], choice) ?? []];
        }

        _log.Info($"[SquadPerks] rows fed: {string.Join("; ", picks.Take(3).Select(p => $"{p} set {Choice(p) + 1} [{string.Join(", ", s_chosen.TryGetValue(p, out var s) ? s : [])}]"))}");
        return true;
    }

    /// <summary>
    /// The bar's OVS_PerkChoice (TArray&lt;int&gt; at <paramref name="choiceOffset"/>) read back: a row the player stepped takes
    /// that set (logged); true when any did, so the picks are saved again.
    /// </summary>
    public bool ReadChoices(nint widget, int choiceOffset, IReadOnlyList<string> picks)
    {
        if (choiceOffset < 0 || _fed.Length == 0)
        {
            return false;
        }

        nint data = SceneEngine.Read<nint>(widget + choiceOffset);
        int count = SceneEngine.Read<int>(widget + choiceOffset + 8);
        bool changed = false;
        for (int row = 0; data != 0 && row < count && row < 3 && row < picks.Count; row++)
        {
            int set = SceneEngine.Read<int>(data + row * 4);
            if (set is < 0 or >= Sets || set == Choice(picks[row]))
            {
                continue;
            }

            _choice[picks[row]] = set;
            var perks = SetPerks(picks[row], set) ?? [];
            s_chosen[picks[row]] = [.. perks];
            _log.Info($"[SquadPerks] {picks[row]}: custom set {set + 1} of {Sets}: [{string.Join(", ", perks)}]");
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// The loaded perks for these slugs (game thread), each rooted so the garbage collector keeps it for the match; null
    /// when any is not found (the game's own perks are left then).
    /// </summary>
    public static nint[]? Resolve(IReadOnlyList<string>? slugs)
    {
        if (slugs is not { Count: > 0 } || s_instance is not { } perks || !perks.EnsureLoaded())
        {
            return null;
        }

        var found = new nint[slugs.Count];
        for (int i = 0; i < slugs.Count; i++)
        {
            found[i] = perks.Perk(slugs[i]);
            if (found[i] == 0)
            {
                perks.LogOnce("resolve:" + slugs[i], $"[SquadPerks] perk {slugs[i]} is not loaded; that fighter keeps the game's perks (logged once)");
                return null;
            }

            Hooks.SquadSwap.Root(found[i], quiet: true);
        }

        return found;
    }

    // A fighter's custom page (or the default custom set when it was never saved).
    private List<string>? SetPerks(string character, int index) =>
        s_pages.TryGetValue(character, out var pages) && index is >= 0 and < Sets && pages[index] is { Count: > 0 } page ? page : _defaultCustom;

    private nint Perk(string slug) => _bySlug.TryGetValue(slug, out nint perk) && _finder.IsLive(perk) ? perk : 0;

    // Everything loaded: what the lobby did not get to is loaded now (logged with the time it took).
    private bool EnsureLoaded()
    {
        if (!Ready)
        {
            long started = Environment.TickCount64;
            int before = _bySlug.Count;
            while (WarmOne())
            {
            }

            _log.Info($"[SquadPerks] the rest loaded at once ({_bySlug.Count - before} perks, {Environment.TickCount64 - started} ms): the pregame came before the lobby's loading ended");
        }

        if (_bySlug.Count == 0 || _defaultCustom == null)
        {
            LogOnce("loaded", $"[SquadPerks] no perks: {_bySlug.Count} loaded, default custom set {(_defaultCustom != null ? "found" : "missing")} (logged once)");
            return false;
        }

        return true;
    }

    // The asset manager's primary asset ids of a type (GetPrimaryAssetIdList; its out array is the engine's, left to it).
    private List<byte[]> Ids(string type)
    {
        var ids = new List<byte[]>();
        var list = Reflection.Find(_finder, _image, "KismetSystemLibrary", "GetPrimaryAssetIdList");
        if (list?.Signature.Reflected is not { } sig || sig.Parameters.Count < 2)
        {
            LogOnce("ids", "[SquadPerks] KismetSystemLibrary::GetPrimaryAssetIdList not found; no perks are loaded here (logged once)");
            return ids;
        }

        Span<byte> parameters = stackalloc byte[sig.ParmsSize];
        parameters.Clear();
        FName name = _finder.Names.Find(type);
        MemoryMarshal.Write(parameters[sig.Parameters[0].Offset..], in name);
        Reflection.Invoke(list, sig.OwnerClass, parameters);
        int at = sig.Parameters[1].Offset;
        nint data = MemoryMarshal.Read<nint>(parameters[at..]);
        int count = MemoryMarshal.Read<int>(parameters[(at + 8)..]);
        for (int i = 0; data != 0 && i < count && i < 4096; i++)
        {
            var id = new byte[PrimaryAssetIdSize];
            CodeWriter.TryRead(data + i * PrimaryAssetIdSize, id);
            ids.Add(id);
        }

        return ids;
    }

    // A primary asset loaded by id (GetSoftObjectReferenceFromPrimaryAssetId, then LoadAsset_Blocking) and rooted; 0 when not.
    private nint LoadId(byte[] id)
    {
        var soft = Reflection.Find(_finder, _image, "KismetSystemLibrary", "GetSoftObjectReferenceFromPrimaryAssetId");
        if (soft?.Signature.Reflected is not { ReturnValueOffset: >= 0 } s)
        {
            LogOnce("soft", "[SquadPerks] GetSoftObjectReferenceFromPrimaryAssetId not found; no perks are loaded here (logged once)");
            return 0;
        }

        Span<byte> parameters = stackalloc byte[s.ParmsSize];
        parameters.Clear();
        id.CopyTo(parameters[s.Parameters[0].Offset..]);
        Reflection.Invoke(soft, s.OwnerClass, parameters);
        return LoadSoft(parameters.Slice(s.ReturnValueOffset, SoftPtrSize).ToArray());
    }

    // A soft reference loaded (LoadAsset_Blocking) and rooted; 0 when it does not load.
    private nint LoadSoft(byte[] softPointer)
    {
        var load = Reflection.Find(_finder, _image, "KismetSystemLibrary", "LoadAsset_Blocking");
        if (load?.Signature.Reflected is not { ReturnValueOffset: >= 0 } l)
        {
            LogOnce("load", "[SquadPerks] LoadAsset_Blocking not found; no perks are loaded here (logged once)");
            return 0;
        }

        Span<byte> parameters = stackalloc byte[l.ParmsSize];
        parameters.Clear();
        softPointer.AsSpan(0, Math.Min(softPointer.Length, SoftPtrSize)).CopyTo(parameters[l.Parameters[0].Offset..]);
        Reflection.Invoke(load, l.OwnerClass, parameters);
        nint asset = MemoryMarshal.Read<nint>(parameters[l.ReturnValueOffset..]);
        if (asset != 0)
        {
            Hooks.SquadSwap.Root(asset, quiet: true);
        }

        return asset;
    }

    // The default custom set's four perks, by their soft pointers' asset names (the other sets are not used here).
    private void ReadSet(nint set)
    {
        if (set == 0 || !GameStrings.TryReadFString(_finder.Memory, set + HsdaSlug, out string slug) || slug != DefaultCustom)
        {
            return;
        }

        var perks = new List<string>();
        foreach (int field in SetPerkFields)
        {
            FName asset = SceneEngine.Read<FName>(set + field + SoftPtrAssetName);
            if (_finder.Names.ToString(asset) is { Length: > 0 } name && _byName.TryGetValue(name, out nint perk)
                && GameStrings.TryReadFString(_finder.Memory, perk + HsdaSlug, out string perkSlug) && perkSlug.Length > 0)
            {
                perks.Add(perkSlug);
            }
        }

        _defaultCustom = perks;
    }

    private void LogOnce(string key, string line)
    {
        if (_logged.Add(key))
        {
            _log.Info(line);
        }
    }
}
