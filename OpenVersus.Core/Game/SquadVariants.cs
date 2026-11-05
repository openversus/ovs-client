using System.Runtime.InteropServices;
using OpenVersus.Memory;
using Microsoft.Extensions.Logging;

namespace OpenVersus.Game;

/// <summary>
/// SQUAD FIGHT (Tuggernuts 2026-10-30): the picker's
/// variants panel (the reference image's VARIANTS, icons only): the skins the player owns of the current squad pick's fighter,
/// three at a time, and the one chosen for that pick. The chosen skin is what the pick uses in the pregame's 3D scene
/// (<see cref="SquadScene"/>, through <see cref="ChosenSoftSkin"/>) and in the match (SquadSwap.LoadFighter, through <see cref="ChosenSkinPath"/>); without a choice, the fighter's default skin, as before.
/// <para>Where the skins come from: the game's own list of a fighter's skins, UMvsUtils::GetEnabledSkinDataSoftPtrs(slug)
/// (soft pointers, nothing loaded), each SkinData then loaded one per picker tick (never all at once: the user is
/// hitch-sensitive) for its VariantIconMaterial and kept only when the player owns it, as the game's own inventory says
/// (UMvsUiUtils::GetInventoryManager, UInventoryManager::HasSkinByAsset; on OpenVersus everything is owned by default but
/// End Game's paid items). Choices last for the session (by fighter), not on the server.</para>
/// Game thread only. The static library functions are found once (warmed in the lobby by <see cref="SquadPicker"/>), an
/// object's own functions on its class chain; no object walks.
/// </summary>
internal sealed unsafe class SquadVariants(ObjectFinder finder, GameImage image, ILogger log, Func<string, nint> load)
{
    public const int Slots = 3;
    private const int SoftPtrSize = 0x30, SoftPtrAssetPath = 0x10, AssetPathSize = 0x10;
    private const int CharacterDataDefaultSkin = 0x1D8;

    /// <summary>The static functions this needs, for the lobby warm-up (one lookup each).</summary>
    public static readonly (string Class, string Function)[] Statics = [("MvsUtils", "GetEnabledSkinDataSoftPtrs"), ("MvsUiUtils", "GetInventoryManager")];

    private sealed class Skin(byte[] path, string name)
    {
        public byte[] Path { get; } = path;          // FTopLevelAssetPath (package, asset), 16 bytes
        public string Name { get; } = name;
        public bool Loaded { get; set; }
        public bool Owned { get; set; }
        public byte[] Icon { get; set; } = new byte[SoftPtrSize];   // VariantIconMaterial, path only
    }

    // Session-wide: each fighter's skins (by slug), and the choices, by slug and by CharacterData asset path.
    private static readonly Dictionary<string, List<Skin>> s_skins = [];
    private static readonly Dictionary<string, Skin> s_chosen = [];
    private static readonly Dictionary<string, byte[]> s_chosenByAsset = [];

    private readonly SceneEngine _e = new(finder, image, log, "SquadVariants");
    private readonly HashSet<string> _logged = [];
    private nint _inventory;
    private int _page;
    private string _shown = "";

    /// <summary>The current pick (whose skins the panel shows), or null.</summary>
    public SquadPicker.Fighter? Current { get; private set; }

    /// <summary>The current pick's place in the squad (1, 2, 3), for the selected rim's colour.</summary>
    public int CurrentPick { get; private set; }

    /// <summary>The chosen skins, as text: changes when a choice does (the picker refreshes the scene on it).</summary>
    public static string ChoicesKey => string.Join(",", s_chosen.Select(c => $"{c.Key}={c.Value.Name}"));

    /// <summary>The skin chosen for the fighter whose CharacterData is at <paramref name="assetPath"/> (its FTopLevelAssetPath), or null.</summary>
    public static byte[]? ChosenSkinPath(string assetPath) => s_chosenByAsset.TryGetValue(assetPath, out var path) ? path : null;

    /// <summary>The skin chosen for <paramref name="slug"/> as a soft pointer (path only, 0x30 bytes), or null.</summary>
    public static byte[]? ChosenSoftSkin(string slug)
    {
        if (!s_chosen.TryGetValue(slug, out var skin))
        {
            return null;
        }

        var soft = new byte[SoftPtrSize];
        skin.Path.CopyTo(soft, SoftPtrAssetPath);
        return soft;
    }

    /// <summary>Makes <paramref name="fighter"/> (pick number <paramref name="pick"/>) the current pick; its first page shows.</summary>
    public void SetCurrent(SquadPicker.Fighter? fighter, int pick)
    {
        if (fighter?.Slug == Current?.Slug && pick == CurrentPick)
        {
            return;
        }

        if (fighter?.Slug != Current?.Slug)
        {
            _page = 0;
            log.Info($"[SquadVariants] current pick: {fighter?.Slug ?? "none"} (pick {pick})");
        }

        Current = fighter;
        CurrentPick = pick;
    }

    /// <summary>One step of loading (one SkinData of the current fighter); call each picker tick.</summary>
    public void Tick(nint context)
    {
        if (Current is not { } fighter || context == 0)
        {
            return;
        }

        var skins = Skins(fighter.Slug, context);
        if (skins?.FirstOrDefault(s => !s.Loaded) is { } next)
        {
            LoadSkin(next, context);
            // Round 4 (Tuggernuts asked why the panel showed one Rick icon): what the panel can show, once all are loaded.
            if (skins.All(s => s.Loaded))
            {
                log.Info($"[SquadVariants] {fighter.Slug}: {skins.Count(s => s.Owned)} of {skins.Count} skins owned, shown in the panel "
                    + $"[{string.Join(", ", skins.Where(s => s.Owned).Select(s => s.Name.Split('.').Last()))}]");
            }
        }
    }

    /// <summary>The previous (-1) or next (+1) page.</summary>
    public void Page(int delta)
    {
        int pages = Math.Max(1, (Visible().Count + Slots - 1) / Slots);
        _page = Math.Clamp(_page + delta, 0, pages - 1);
        log.Info($"[SquadVariants] page {_page + 1} of {pages}");
    }

    /// <summary>The variant in panel slot <paramref name="slot"/> chosen for the current pick; false when there is none.</summary>
    public bool Choose(int slot)
    {
        var visible = Visible();
        int index = _page * Slots + slot;
        if (Current is not { } fighter || slot < 0 || slot >= Slots || index >= visible.Count)
        {
            return false;
        }

        var skin = visible[index];
        s_chosen[fighter.Slug] = skin;
        s_chosenByAsset[fighter.AssetPath] = skin.Path;
        log.Info($"[SquadVariants] {fighter.Slug} (pick {CurrentPick}) takes skin {skin.Name}");
        return true;
    }

    /// <summary>
    /// The panel as it should be: per slot (visible, icon, selected) and the arrows; the setters are called only
    /// when something changed since the last call.
    /// </summary>
    public void Show(Action<int, byte[]?, bool, bool, int> setVariant, Action<bool, bool> setArrows)
    {
        var visible = Visible();
        byte[]? selected = Current is { } fighter ? (s_chosen.TryGetValue(fighter.Slug, out var c) ? c.Path : DefaultSkinPath(fighter)) : null;
        int pages = Math.Max(1, (visible.Count + Slots - 1) / Slots);
        _page = Math.Clamp(_page, 0, pages - 1);
        var slots = Enumerable.Range(0, Slots).Select(i => _page * Slots + i < visible.Count ? visible[_page * Slots + i] : null).ToArray();
        string shown = $"{Current?.Slug}|{CurrentPick}|{_page}|{string.Join(",", slots.Select(s => s?.Name ?? "-"))}|{(selected == null ? "" : Convert.ToHexString(selected))}";
        if (shown == _shown)
        {
            return;
        }

        _shown = shown;
        for (int i = 0; i < Slots; i++)
        {
            var skin = slots[i];
            setVariant(i, skin?.Icon, skin != null, skin != null && selected != null && skin.Path.AsSpan().SequenceEqual(selected), CurrentPick);
        }

        setArrows(_page > 0, _page < pages - 1);
    }

    /// <summary>Forces the next <see cref="Show"/> to set everything (the widget was made again).</summary>
    public void Invalidate() => _shown = "";

    private List<Skin> Visible() =>
        Current is { } fighter && s_skins.TryGetValue(fighter.Slug, out var skins) ? [.. skins.Where(s => s.Loaded && s.Owned)] : [];

    // The fighter's skins, from the game's own list (once per fighter per session).
    private List<Skin>? Skins(string slug, nint context)
    {
        if (s_skins.TryGetValue(slug, out var known))
        {
            return known;
        }

        var list = Reflection.Find(finder, image, Statics[0].Class, Statics[0].Function);
        if (list?.Signature.Reflected is not { ReturnValueOffset: >= 0 } sig)
        {
            LogOnce("list", "[SquadVariants] UMvsUtils::GetEnabledSkinDataSoftPtrs missing: no variants");
            return null;
        }

        var name = Marshal.StringToHGlobalUni(slug);   // kept: the call may keep nothing, but it is one small string a fighter
        var text = new FString { Data = (char*)name, Count = slug.Length + 1, Max = slug.Length + 1 };
        var raw = new byte[sizeof(FString)];
        MemoryMarshal.Write(raw, in text);
        var call = _e.Call(list, context, ("CharacterSlug", raw), ("WorldContextObject", context), ("bEnableDebugData", false));
        nint data = MemoryMarshal.Read<nint>(call.Bytes.AsSpan(sig.ReturnValueOffset));
        int count = MemoryMarshal.Read<int>(call.Bytes.AsSpan(sig.ReturnValueOffset + 8));
        var skins = new List<Skin>();
        for (int i = 0; data != 0 && i < count && i < 256; i++)
        {
            var path = new byte[AssetPathSize];
            CodeWriter.TryRead(data + i * SoftPtrSize + SoftPtrAssetPath, path);
            skins.Add(new Skin(path, PathText(path)));
        }

        s_skins[slug] = skins;
        log.Info($"[SquadVariants] {slug}: {skins.Count} skins in the game's list ({string.Join(", ", skins.Select(s => s.Name.Split('.').Last()))})");
        return skins;
    }

    // One SkinData loaded: its variant icon, and whether the player owns it.
    private void LoadSkin(Skin skin, nint context)
    {
        skin.Loaded = true;
        nint data = load(skin.Name);
        if (data == 0)
        {
            log.Info($"[SquadVariants] {skin.Name} did not load");
            return;
        }

        if (ObjectHeader.TryRead(finder.Memory, data, out var header) && _e.PropertyOffset(header.ClassPrivate, "VariantIconMaterial") is >= 0 and var icon)
        {
            CodeWriter.TryRead(data + icon + SoftPtrAssetPath, skin.Icon.AsSpan(SoftPtrAssetPath, AssetPathSize));
        }

        skin.Owned = Owns(data, context, skin.Name);
    }

    // UInventoryManager::HasSkinByAsset; owned when the inventory cannot say (logged once).
    private bool Owns(nint skinData, nint context, string name)
    {
        if (_inventory == 0 || !finder.IsLive(_inventory))
        {
            var get = Reflection.Find(finder, image, Statics[1].Class, Statics[1].Function);
            _inventory = get == null ? 0 : _e.Call(get, context, ("WorldContextObject", context)).Return();
        }

        if (_inventory == 0 || _e.FunctionOn(_inventory, "HasSkinByAsset") is not { } has)
        {
            LogOnce("inventory", "[SquadVariants] no inventory manager (or HasSkinByAsset): every skin counts as owned");
            return true;
        }

        var call = _e.Call(has, _inventory, ("Skin", skinData));
        bool success = call.Read<byte>("Success") != 0;
        bool owned = call.Read<byte>("HasSkin") != 0;
        if (!success)
        {
            LogOnce("owns:" + name, $"[SquadVariants] the inventory could not say whether {name} is owned: shown");
        }

        return !success || owned;
    }

    // The fighter's default skin's path (CharacterData DefaultSkin), when its CharacterData is loaded; null otherwise.
    private byte[]? DefaultSkinPath(SquadPicker.Fighter fighter)
    {
        if (s_defaults.TryGetValue(fighter.Slug, out var known))
        {
            return known;
        }

        nint character = load(fighter.AssetPath);
        var path = new byte[AssetPathSize];
        var found = character != 0 && CodeWriter.TryRead(character + CharacterDataDefaultSkin + SoftPtrAssetPath, path) ? path : null;
        s_defaults[fighter.Slug] = found;
        return found;
    }

    private static readonly Dictionary<string, byte[]?> s_defaults = [];

    private string PathText(byte[] path)
    {
        var package = MemoryMarshal.Read<FName>(path);
        var asset = MemoryMarshal.Read<FName>(path.AsSpan(8));
        return $"{finder.Names.ToString(package)}.{finder.Names.ToString(asset)}";
    }

    private void LogOnce(string key, string line)
    {
        if (_logged.Add(key))
        {
            log.Info(line);
        }
    }
}
