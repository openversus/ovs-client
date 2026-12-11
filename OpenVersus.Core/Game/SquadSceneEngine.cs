using System.Runtime.InteropServices;
using OpenVersus.Memory;
using Microsoft.Extensions.Logging;

namespace OpenVersus.Game;

/// <summary>A vector or a rotator (pitch, yaw, roll) as UE5 passes them: three doubles. SQUAD TEST.</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct SceneVec(double X, double Y, double Z)
{
    public static SceneVec operator +(SceneVec a, SceneVec b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

    public override string ToString() => $"({X:0}, {Y:0}, {Z:0})";
}

/// <summary>A ProcessEvent parameter block after the call: return value and out parameters by name. SQUAD TEST.</summary>
internal sealed class SceneCall(GameFunction function, byte[] bytes)
{
    public byte[] Bytes => bytes;

    public nint Return()
    {
        var sig = function.Signature.Reflected!;
        return sig.ReturnValueOffset >= 0 ? MemoryMarshal.Read<nint>(bytes.AsSpan(sig.ReturnValueOffset)) : 0;
    }

    public T Read<T>(string name) where T : unmanaged
    {
        var p = function.Signature.Reflected!.Parameters.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
        return p == null || p.Offset + System.Runtime.CompilerServices.Unsafe.SizeOf<T>() > bytes.Length ? default : MemoryMarshal.Read<T>(bytes.AsSpan(p.Offset));
    }
}

/// <summary>
/// SQUAD FIGHT: what <see cref="SquadScene"/> (pregame) and <see cref="SquadEogScene"/>
/// (post-match) share: the AC_MenuSceneManager of the current pregame or post-match world, and its Blueprint functions
/// called through ProcessEvent with parameters by name.
/// <para>No object walks (Tuggernuts, 2026-10-29: a walk of the object array costs about 0.7 s, a visible hitch): a Blueprint's or
/// an instance's functions are found on its own class chain (UStruct::Children), never by searching every object; static
/// library functions go through <see cref="Reflection.Find"/>, whose registry keeps them for the session, and are called
/// on any live object rather than on their class default object (a static native function does not read its context).
/// <see cref="Prewarm"/> registers those few from a quiet screen (the lobby), one lookup per call.</para>
/// Game thread only.
/// </summary>
internal sealed unsafe class SceneEngine(ObjectFinder finder, GameImage image, ILogger log, string prefix)
{
    public const string ManagerClassPath = "/Game/Panda_Main/Frontend/SceneManager/AC_MenuSceneManager.AC_MenuSceneManager_C";
    public const string ManagerClassName = "AC_MenuSceneManager_C";

    public const int PlayerDataSize = 0x158;                 // FGameplayPlayerData
    public const int PlayerDataCharacter = 0x30;
    public const int PlayerDataSkin = 0x38;
    public const int PlayerDataTeamIndex = 0x98;
    public const int PlayerDataPlayerIndex = 0x9C;
    public const int PlayerDataIsBot = 0xA0;
    private const int CharacterDataDefaultSkin = 0x1D8;      // TSoftObjectPtr<USkinData>, 0x30 bytes
    public const int SoftPtrSize = 0x30;
    private const int SoftPtrAssetPath = 0x10;
    private const int SoftPtrAssetPathSize = 0x10;
    // TMap -> TSet -> TSparseArray: Data (pointer, ArrayNum), AllocationFlags (TBitArray: 4 inline words, secondary
    // pointer, NumBits, MaxBits), FirstFreeIndex, NumFreeIndices. A TPair<FName, Object*> element is 0x18 bytes.
    private const int SparseArrayNum = 0x08;
    private const int SparseBitsInline = 0x10;
    private const int SparseBitsSecondary = 0x20;
    private const int SparseBitsMax = 0x2C;
    private const int SparseArrayNumFree = 0x34;
    private const int NamePtrElement = 0x18;
    private const int StructChildren = 0x58;                 // UStruct::Children (UField*), after SuperStruct at 0x50
    private const int FieldNext = 0x38;                      // UField::Next (SDK: UObject is 0x38 here)

    // Static library functions (registered once per session) and the ones Prewarm registers.
    private static readonly (string Class, string Function)[] Statics =
    [
        ("GameplayStatics", "GetGameMode"),
        ("KismetSystemLibrary", "MakeSoftObjectPath"),
        ("KismetSystemLibrary", "Conv_SoftObjPathToSoftObjRef"),
        ("KismetSystemLibrary", "LoadAsset_Blocking"),
        ("KismetSystemLibrary", "MakeSoftClassPath"),
        ("KismetSystemLibrary", "Conv_SoftClassPathToSoftClassRef"),
        ("KismetSystemLibrary", "LoadClassAsset_Blocking"),
    ];

    // Per session: functions by (class, name) from class chains; soft pointers of fighters' default skins by asset path.
    private static readonly Dictionary<(nint Class, string Function), GameFunction?> s_classFunctions = [];
    private static readonly Dictionary<string, byte[]> s_skins = [];
    private static int s_prewarmed;

    private readonly HashSet<string> _logged = [];
    private readonly Dictionary<string, nint> _strings = [];
    private nint _context;
    private nint _managerClass;
    private int _sortedPlayerData = -1, _localPlayerIndex = -1, _matchMode = -1, _tagToPreviewer = -1, _tagToBanner = -1, _lightingMap = -1,
        _localPlayerWin = -1;

    /// <summary>The scene manager found by the last <see cref="EnsureManager"/>, or 0.</summary>
    public nint Manager { get; private set; }

    /// <summary>
    /// Registers one more of the static library functions (a walk of the object array the first time each is asked for in
    /// a session, so: from a screen where a hitch does not matter). True once all are registered.
    /// </summary>
    public static bool Prewarm(ObjectFinder finder, GameImage image, ILogger log)
    {
        while (s_prewarmed < Statics.Length)
        {
            var (cls, fn) = Statics[s_prewarmed++];
            if (GameFunctions.Find($"{cls}::{fn}") != null)
            {
                continue;
            }

            var found = Reflection.Find(finder, image, cls, fn);
            log.Info($"[SquadScene] prewarm {cls}::{fn}: {(found != null ? "registered" : "missing")}");
            return false;
        }

        return true;
    }

    /// <summary>Forgets the manager (its world is going away); nothing in it is touched.</summary>
    public void Forget()
    {
        Manager = 0;
        _context = 0;
    }

    // ---- The manager ----

    /// <summary>The game mode's AC_MenuSceneManager in <paramref name="context"/>'s world, as WBP_FaceOffScreen finds it.</summary>
    public bool EnsureManager(nint context, out bool isNew)
    {
        isNew = false;
        _context = context;
        if (context == 0)
        {
            return false;
        }

        var getGameMode = Reflection.Find(finder, image, "GameplayStatics", "GetGameMode");
        if (getGameMode == null)
        {
            LogOnce("engine", "GameplayStatics::GetGameMode missing: cannot look");
            return false;
        }

        // A static function: called on the context object, which it does not read.
        nint gameMode = Call(getGameMode, context, ("WorldContextObject", context)).Return();
        if (gameMode == 0)
        {
            LogOnce("gamemode", "no game mode in this world (yet)");
            return false;
        }

        if (_managerClass == 0 || !finder.IsLive(_managerClass) || ObjectName(_managerClass) != ManagerClassName)
        {
            _managerClass = Load(ManagerClassPath, asClass: true);
            Log($"manager class {ManagerClassPath}: 0x{_managerClass:X}");
            if (_managerClass == 0)
            {
                return false;
            }

            _sortedPlayerData = PropertyOffset(_managerClass, "SortedPlayerData");
            _localPlayerIndex = PropertyOffset(_managerClass, "LocalPlayerIndex");
            _matchMode = PropertyOffset(_managerClass, "MatchMode");
            _tagToPreviewer = PropertyOffset(_managerClass, "TagToPreviewer");
            _tagToBanner = PropertyOffset(_managerClass, "TagToBanner");
            _lightingMap = PropertyOffset(_managerClass, "LightingMap");
            _localPlayerWin = PropertyOffset(_managerClass, "LocalPlayerWin");
            Log($"manager offsets: SortedPlayerData +0x{_sortedPlayerData:X}, LocalPlayerIndex +0x{_localPlayerIndex:X}, MatchMode +0x{_matchMode:X}, "
                + $"TagToPreviewer +0x{_tagToPreviewer:X}, TagToBanner +0x{_tagToBanner:X}, LightingMap +0x{_lightingMap:X}, LocalPlayerWin +0x{_localPlayerWin:X}");
        }

        // FunctionOn's class walk misses this native AActor function; Reflection.Find caches it (warmed in the lobby).
        var getComponent = Reflection.Find(finder, image, "Actor", "GetComponentByClass") ?? FunctionOn(gameMode, "GetComponentByClass");
        nint manager = getComponent == null ? 0 : Call(getComponent, gameMode, ("ComponentClass", _managerClass)).Return();
        if (manager == 0)
        {
            LogOnce("manager", $"game mode 0x{gameMode:X} ({ObjectName(gameMode)}) has no {ManagerClassName}");
            return false;
        }

        if (manager != Manager)
        {
            Manager = manager;
            isNew = true;
            var (count, local, team) = LocalPlayer(out _);
            Log($"manager 0x{manager:X} on {ObjectName(gameMode)}: MatchMode '{MatchMode()}', LocalPlayerIndex {local}, SortedPlayerData {count}, "
                + $"local team {team}");
        }

        return true;
    }

    // Round 5: property offsets by (class, name) for the per-tick reads below (a class's layout does not change).
    private readonly Dictionary<(nint Class, string Name), int> _offsets = [];

    /// <summary>
    /// SQUAD TEST round 5: the pregame's current state (<paramref name="context"/>'s world: game mode -> GameState
    /// (AMvsPreMatchGameState) -> StateMachine -> CurrentState, a UMvsPreMatchState), or 0. Cheap enough for every picker tick.
    /// </summary>
    public nint PreMatchState(nint context)
    {
        var getGameMode = context == 0 ? null : Reflection.Find(finder, image, "GameplayStatics", "GetGameMode");
        nint gameMode = getGameMode == null ? 0 : Call(getGameMode, context, ("WorldContextObject", context)).Return();
        nint gameState = CachedProperty(gameMode, "GameState");
        nint machine = CachedProperty(gameState, "StateMachine");
        return CachedProperty(machine, "CurrentState");
    }

    /// <summary>An object property read through the offset cache (0 when the object or the property is not there).</summary>
    public nint CachedProperty(nint obj, string name)
    {
        if (obj == 0 || !ObjectHeader.TryRead(finder.Memory, obj, out var header))
        {
            return 0;
        }

        if (!_offsets.TryGetValue((header.ClassPrivate, name), out int offset))
        {
            offset = PropertyOffset(header.ClassPrivate, name);
            _offsets[(header.ClassPrivate, name)] = offset;
        }

        return offset < 0 ? 0 : Read<nint>(obj + offset);
    }

    /// <summary>A byte property read through the offset cache (null when the object or the property is not there).</summary>
    public byte? CachedByte(nint obj, string name)
    {
        if (obj == 0 || !ObjectHeader.TryRead(finder.Memory, obj, out var header))
        {
            return null;
        }

        if (!_offsets.TryGetValue((header.ClassPrivate, name), out int offset))
        {
            offset = PropertyOffset(header.ClassPrivate, name);
            _offsets[(header.ClassPrivate, name)] = offset;
        }

        return offset < 0 ? null : Read<byte>(obj + offset);
    }

    /// <summary>Whether <paramref name="obj"/>'s class is, or derives from, the class named <paramref name="className"/>.</summary>
    public bool IsA(nint obj, string className)
    {
        if (obj == 0 || !ObjectHeader.TryRead(finder.Memory, obj, out var header))
        {
            return false;
        }

        nint cls = header.ClassPrivate;
        for (int depth = 0; cls != 0 && depth < 32; depth++)
        {
            if (ObjectName(cls) == className)
            {
                return true;
            }

            cls = Read<nint>(cls + Mvs.StructSuperStruct);
        }

        return false;
    }

    public string MatchMode() =>
        Manager != 0 && _matchMode >= 0 && GameStrings.TryReadFString(finder.Memory, Manager + _matchMode, out string mode) ? mode : "";

    public bool LocalPlayerWin() => Manager != 0 && _localPlayerWin >= 0 && Read<byte>(Manager + _localPlayerWin) != 0;

    /// <summary>SortedPlayerData's count, LocalPlayerIndex, the local player's TeamIndex, and the address of their FGameplayPlayerData.</summary>
    public (int Count, int Local, int Team) LocalPlayer(out nint playerData)
    {
        playerData = 0;
        if (Manager == 0 || _sortedPlayerData < 0 || _localPlayerIndex < 0)
        {
            return (0, -1, 0);
        }

        nint data = Read<nint>(Manager + _sortedPlayerData);
        int count = Read<int>(Manager + _sortedPlayerData + 8);
        int local = Read<int>(Manager + _localPlayerIndex);
        if (data == 0 || local < 0 || local >= count)
        {
            return (count, local, 0);
        }

        playerData = data + local * PlayerDataSize;
        return (count, local, Read<int>(playerData + PlayerDataTeamIndex));
    }

    /// <summary>
    /// SQUAD TEST round 4: the other player of a two-player SortedPlayerData (the opponent in a 1v1): its TeamIndex, whether it
    /// is a bot, and the address of its FGameplayPlayerData (0 when there is not exactly one other player).
    /// </summary>
    public (int Team, bool Bot) Opponent(out nint playerData)
    {
        playerData = 0;
        if (Manager == 0 || _sortedPlayerData < 0 || _localPlayerIndex < 0)
        {
            return (0, false);
        }

        nint data = Read<nint>(Manager + _sortedPlayerData);
        int count = Read<int>(Manager + _sortedPlayerData + 8);
        int local = Read<int>(Manager + _localPlayerIndex);
        if (data == 0 || count != 2 || local is < 0 or > 1)
        {
            return (0, false);
        }

        playerData = data + (1 - local) * PlayerDataSize;
        return (Read<int>(playerData + PlayerDataTeamIndex), Read<byte>(playerData + PlayerDataIsBot) != 0);
    }

    /// <summary>
    /// SQUAD TEST round 4: the skin a player data holds (its USkinData, a hard pointer) as a soft pointer by path (the package's
    /// name and the asset's), as the scene's functions take it; null when there is none.
    /// </summary>
    public byte[]? SoftSkinOf(nint playerData)
    {
        nint skin = playerData != 0 ? Read<nint>(playerData + PlayerDataSkin) : 0;
        if (skin == 0 || !ObjectHeader.TryRead(finder.Memory, skin, out var header) || header.Outer == 0
            || !ObjectHeader.TryRead(finder.Memory, header.Outer, out var package))
        {
            return null;
        }

        var soft = new byte[SoftPtrSize];
        FName packageName = package.Name, assetName = header.Name;
        MemoryMarshal.Write(soft.AsSpan(SoftPtrAssetPath), in packageName);
        MemoryMarshal.Write(soft.AsSpan(SoftPtrAssetPath + 8), in assetName);
        return soft;
    }

    public SceneCall? CallManager(string function, params (string Name, object Value)[] args)
    {
        if (Manager == 0)
        {
            return null;
        }

        var f = ClassFunction(_managerClass, function);
        return f == null ? null : Call(f, Manager, args);
    }

    public nint Preview(string tag) => CallManager("GetCharacterPreviewByTag", ("PlayerTag", Name(tag)))?.Return() ?? 0;

    public nint Point(string tag) => CallManager("FindTagPoint", ("Key", Name(tag)))?.Read<nint>("TargetPoint") ?? 0;

    /// <summary>The banner the manager spawned at <paramref name="tag"/> (TagToBanner), or 0.</summary>
    public nint Banner(string tag) => MapFind(_tagToBanner, tag);

    public string Counts() => $"TagToPreviewer {MapCount(_tagToPreviewer)}, TagToBanner {MapCount(_tagToBanner)}, LightingMap {MapCount(_lightingMap)}";

    public int LightingCount() => MapCount(_lightingMap);

    private int MapCount(int offset) =>
        Manager == 0 || offset < 0 ? -1 : Read<int>(Manager + offset + SparseArrayNum) - Read<int>(Manager + offset + SparseArrayNumFree);

    // A TMap<FName, Object*> member of the manager, looked up by its key: the allocated elements read in place.
    private nint MapFind(int offset, string key)
    {
        if (Manager == 0 || offset < 0)
        {
            return 0;
        }

        nint map = Manager + offset;
        nint data = Read<nint>(map);
        int num = Read<int>(map + SparseArrayNum);
        int maxBits = Read<int>(map + SparseBitsMax);
        nint bits = maxBits > 128 ? Read<nint>(map + SparseBitsSecondary) : map + SparseBitsInline;
        FName want = Name(key);
        for (int i = 0; data != 0 && bits != 0 && i < num && i < 4096; i++)
        {
            uint word = Read<uint>(bits + (i / 32) * 4);
            if ((word & (1u << (i % 32))) == 0)
            {
                continue;
            }

            var name = Read<FName>(data + i * NamePtrElement);
            if (name.Index == want.Index && name.Number == want.Number)
            {
                return Read<nint>(data + i * NamePtrElement + 8);
            }
        }

        return 0;
    }

    // ---- Actors ----

    public SceneVec Location(nint actor)
    {
        var get = FunctionOn(actor, "K2_GetActorLocation");
        return get == null ? default : Call(get, actor).Read<SceneVec>("ReturnValue");
    }

    /// <summary>Moves the tagged point (and what is attached to it) to <paramref name="location"/>, rotation <paramref name="rotation"/>.</summary>
    public void MovePoint(string tag, SceneVec location, SceneVec rotation)
    {
        nint point = Point(tag);
        if (point == 0)
        {
            Log($"FindTagPoint({tag}): none, not moved");
            return;
        }

        var move = FunctionOn(point, "K2_SetActorLocationAndRotation");
        if (move == null)
        {
            Log("K2_SetActorLocationAndRotation missing");
            return;
        }

        SceneVec before = Location(point);
        Call(move, point, ("NewLocation", location), ("NewRotation", rotation), ("bSweep", false), ("bTeleport", true));
        Log($"moved {tag} (0x{point:X}) from {before} to {Location(point)}, rotation {rotation}");
    }

    // ---- Functions without object walks ----

    /// <summary>The UFunction <paramref name="function"/> on <paramref name="obj"/>'s class or a parent class.</summary>
    public GameFunction? FunctionOn(nint obj, string function)
    {
        if (obj == 0 || !ObjectHeader.TryRead(finder.Memory, obj, out var header))
        {
            return null;
        }

        nint cls = header.ClassPrivate;
        for (int depth = 0; cls != 0 && depth < 32; depth++)
        {
            if (ClassFunction(cls, function, logMissing: false) is { } f)
            {
                return f;
            }

            cls = Read<nint>(cls + Mvs.StructSuperStruct);
        }

        LogOnce($"fn:{function}", $"{ObjectName(obj)} has no function {function}");
        return null;
    }

    /// <summary>The UFunction <paramref name="function"/> declared on <paramref name="uclass"/> itself: its Children list, not the object array.</summary>
    public GameFunction? ClassFunction(nint uclass, string function, bool logMissing = true)
    {
        if (s_classFunctions.TryGetValue((uclass, function), out var known))
        {
            return known;
        }

        FName want = finder.Names.Find(function);
        nint found = 0;
        nint field = Read<nint>(uclass + StructChildren);
        nint native = image.Address(GameBuild.Current.UFunctionVTableNativeRva), blueprint = image.Address(GameBuild.Current.UFunctionVTableBlueprintRva);
        for (int guard = 0; want.Index != 0 && field != 0 && guard < 2048; guard++)
        {
            if (ObjectHeader.TryRead(finder.Memory, field, out var h) && h.Name.Index == want.Index && h.Name.Number == want.Number
                && h.Outer == uclass && (h.VTable == native || h.VTable == blueprint))
            {
                found = field;
                break;
            }

            field = Read<nint>(field + FieldNext);
        }

        string className = ObjectName(uclass);
        GameFunction? f = found == 0 ? null : new GameFunction
        {
            Name = $"{className}::{function}",
            Address = found,
            Source = FunctionSource.Reflected,
            Image = image,
            Origin = "class children",
            Signature = new FunctionSignature { Reflected = Reflection.Describe(finder.Memory, finder.Names, found, className, function, uclass) },
        };
        s_classFunctions[(uclass, function)] = f;
        if (f != null || logMissing)
        {
            Log(f == null ? $"{className}::{function} not found" : $"{f.Signature.Reflected}");
        }

        return f;
    }

    /// <summary>
    /// Lays the arguments out by the reflected parameter names (a name the function does not have is logged, once), then
    /// calls through ProcessEvent. Values: FName, bool, byte, int, double, nint (an object), SceneVec, FText, byte[] (raw bytes).
    /// </summary>
    public SceneCall Call(GameFunction function, nint target, params (string Name, object Value)[] args)
    {
        var sig = function.Signature.Reflected!;
        var bytes = new byte[Math.Max(sig.ParmsSize, 8)];
        foreach (var (name, value) in args)
        {
            var p = sig.Parameters.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (p == null)
            {
                LogOnce($"param:{function.Name}:{name}", $"{function.Name} has no parameter {name} ({sig}); left zero");
                continue;
            }

            var into = bytes.AsSpan(p.Offset, Math.Min(p.Size, bytes.Length - p.Offset));
            switch (value)
            {
                case FName n:
                    MemoryMarshal.Write(into, in n);
                    break;
                case bool b:
                    into[0] = (byte)(b ? 1 : 0);
                    break;
                case byte v:
                    into[0] = v;
                    break;
                case int i:
                    MemoryMarshal.Write(into, in i);
                    break;
                case double d:
                    MemoryMarshal.Write(into, in d);
                    break;
                case nint o:
                    MemoryMarshal.Write(into, in o);
                    break;
                case SceneVec v:
                    MemoryMarshal.Write(into, in v);
                    break;
                case FText t:
                    MemoryMarshal.Write(into, in t);
                    break;
                case byte[] raw:
                    raw.AsSpan(0, Math.Min(raw.Length, into.Length)).CopyTo(into);
                    break;
            }
        }

        Reflection.Invoke(function, target, bytes.AsSpan(0, sig.ParmsSize));
        return new SceneCall(function, bytes);
    }

    // ---- Assets ----

    /// <summary>
    /// An object (or, asClass, a class) by its path, as Blueprints load one: MakeSoftObjectPath / MakeSoftClassPath, the
    /// conversion to a soft reference, LoadAsset_Blocking / LoadClassAsset_Blocking. Already loaded assets come straight back.
    /// </summary>
    public nint Load(string path, bool asClass = false)
    {
        var make = Reflection.Find(finder, image, "KismetSystemLibrary", asClass ? "MakeSoftClassPath" : "MakeSoftObjectPath");
        var conv = Reflection.Find(finder, image, "KismetSystemLibrary", asClass ? "Conv_SoftClassPathToSoftClassRef" : "Conv_SoftObjPathToSoftObjRef");
        var load = Reflection.Find(finder, image, "KismetSystemLibrary", asClass ? "LoadClassAsset_Blocking" : "LoadAsset_Blocking");
        nint target = _context != 0 ? _context : Manager;
        if (target == 0 || make?.Signature.Reflected is not { } m || conv?.Signature.Reflected is not { } c || load?.Signature.Reflected is not { } l
            || m.ReturnValueOffset < 0 || c.ReturnValueOffset < 0 || l.ReturnValueOffset < 0)
        {
            LogOnce("load", "cannot load: no context or a KismetSystemLibrary function is missing");
            return 0;
        }

        var text = FStringOf(path);
        Span<byte> first = stackalloc byte[m.ParmsSize];
        first.Clear();
        int input = m.Parameters.FirstOrDefault(p => !p.IsReturn)?.Offset ?? 0;
        MemoryMarshal.Write(first[input..], in text);
        Reflection.Invoke(make, target, first);

        Span<byte> second = stackalloc byte[c.ParmsSize];
        second.Clear();
        first.Slice(m.ReturnValueOffset, Math.Min(m.ParmsSize - m.ReturnValueOffset, c.ReturnValueOffset)).CopyTo(second);
        Reflection.Invoke(conv, target, second);

        Span<byte> third = stackalloc byte[l.ParmsSize];
        third.Clear();
        second.Slice(c.ReturnValueOffset, Math.Min(c.ParmsSize - c.ReturnValueOffset, l.ReturnValueOffset)).CopyTo(third);
        Reflection.Invoke(load, target, third);
        return MemoryMarshal.Read<nint>(third[l.ReturnValueOffset..]);
    }

    /// <summary>A fighter's CharacterData, loaded by path (0 when it does not load).</summary>
    public nint Character(string assetPath) => Load(assetPath);

    /// <summary>A fighter's default skin as a soft pointer, path only (the preview loads the skin itself). Kept per fighter.</summary>
    public byte[]? SkinOf(string slug, string assetPath)
    {
        if (s_skins.TryGetValue(assetPath, out var known))
        {
            return known;
        }

        nint character = Character(assetPath);
        if (character == 0)
        {
            Log($"{slug}: {assetPath} did not load");
            return null;
        }

        var soft = new byte[SoftPtrSize];
        CodeWriter.TryRead(character + CharacterDataDefaultSkin + SoftPtrAssetPath, soft.AsSpan(SoftPtrAssetPath, SoftPtrAssetPathSize));
        Log($"{slug}: CharacterData 0x{character:X}, default skin {SkinPath(soft)}");
        s_skins[assetPath] = soft;
        return soft;
    }

    public string SkinPath(byte[] soft)
    {
        var package = MemoryMarshal.Read<FName>(soft.AsSpan(SoftPtrAssetPath));
        var asset = MemoryMarshal.Read<FName>(soft.AsSpan(SoftPtrAssetPath + 8));
        return $"{finder.Names.ToString(package)}.{finder.Names.ToString(asset)}";
    }

    // ---- Small helpers ----

    public FName Name(string text)
    {
        var name = finder.Names.Find(text);
        return name.Index != 0 ? name : UE.MakeName(text);
    }

    public static T Read<T>(nint address) where T : unmanaged => CodeWriter.TryRead(address, out T value) ? value : default;

    public string ObjectName(nint obj) =>
        obj != 0 && ObjectHeader.TryRead(finder.Memory, obj, out var header) ? finder.Names.ToString(header.Name) ?? "?" : "none";

    /// <summary>A class's property by name (the class and its parents): its offset, or -1.</summary>
    public int PropertyOffset(nint uclass, string name)
    {
        for (int depth = 0; uclass != 0 && depth < 32; depth++)
        {
            finder.Memory.TryRead(uclass + Reflection.UStructChildProperties, out nint field);
            for (int guard = 0; field != 0 && guard < 1024; guard++)
            {
                if (finder.Memory.TryRead(field + Reflection.FFieldNamePrivate, out FName fieldName)
                    && string.Equals(finder.Names.ToString(fieldName), name, StringComparison.OrdinalIgnoreCase)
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

    /// <summary>An object's property by name, read as T (default when it has none).</summary>
    public T Property<T>(nint obj, string name) where T : unmanaged
    {
        if (obj == 0 || !ObjectHeader.TryRead(finder.Memory, obj, out var header))
        {
            return default;
        }

        int offset = PropertyOffset(header.ClassPrivate, name);
        return offset < 0 ? default : Read<T>(obj + offset);
    }

    // An FString argument: our own characters, kept for the session per text (the engine copies what it keeps).
    private FString FStringOf(string text)
    {
        if (!_strings.TryGetValue(text, out nint chars))
        {
            chars = Marshal.StringToHGlobalUni(text);
            _strings[text] = chars;
        }

        return new FString { Data = (char*)chars, Count = text.Length + 1, Max = text.Length + 1 };
    }

    public void Log(string line) => log.Info($"[{prefix}] {line}");

    public void LogOnce(string key, string line)
    {
        if (_logged.Add(key))
        {
            Log(line + " (logged once)");
        }
    }
}
