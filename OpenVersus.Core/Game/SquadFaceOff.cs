using OpenVersus.Memory;
using Microsoft.Extensions.Logging;

namespace OpenVersus.Game;

/// <summary>
/// SQUAD FIGHT (Tuggernuts 2026-10-30): the game's own pregame
/// widgets laid out around the picker's bottom bar, and the gamepad's way between them and the bar. The pregame's 2D layer is
/// WBP_FaceOffScreen (native UMvsFaceOffScreen, the state widget's BaseWidget), laid out at 2560x1440 and scaled to the screen;
/// in a 1v1 its TwoPlayerModeWidget holds each player's nameplate, stat trackers, perks and gems. Here, while the picker is up:
/// <list type="bullet">
/// <item>the 2D nameplates (and the stat trackers above them) at the banners' feet are collapsed: the names go to the top of
/// the banners instead, on the banners' own 3D name plates (SquadScene; Tuggernuts: "putting the name at the TOP of the
/// banner instead");</item>
/// <item>each player's perks (with their gems, the overlay that holds both) move from above the banner onto the player's
/// banner, low down, where Tuggernuts' reference image has them (render translation);</item>
/// <item>READY / EDIT PERKS (their column, ReadyEditButtonContainer) move up a little, clear of the bar (render translation);
/// they already sit centred under the VS, as in the reference;</item>
/// <item>EDIT PERKS' Down goes to a picker cell (an explicit navigation rule). The column is a closed focus island (every way out
/// is the game's native NavigateAwayFromCenter), so without this the pad could never reach the bar; the bar's way back up is
/// the picker's own OVS_NavigateUp, which answers <see cref="ExitTarget"/>.</item>
/// </list>
/// Everything is put back (<see cref="Restore"/>) if the picker goes away while the same pregame screen stays up; once the
/// pregame is over the screen is only forgotten (<see cref="Forget"/>): it dies with the pregame's world, and every pregame
/// builds a fresh one, so a normal pregame is never touched. Render translations, visibility and navigation are only ever set, never animated by the
/// game on these widgets (WBP_FaceOffScreen and its two-player layout have no widget animations). Game thread only. Functions
/// are found on each object's own class chain, never by an object walk.
/// </summary>
internal sealed class SquadFaceOff(ObjectFinder finder, GameImage image, ILogger log)
{
    // ---- Knobs, in the face-off screen's own units (2560x1440; the picker's bar is 300 of 1080 = 400 of 1440, top at 1040) ----
    /// <summary>READY / EDIT PERKS up, clear of the bar (the column's bottom is 400 above the screen's bottom, so at 1040).</summary>
    private const double ReadyLift = 74.0;
    /// <summary>
    /// Round 3: the bar is 340 of 1080 (top at 68.5%, 986 of 1440), so READY / EDIT PERKS go up 74 (their bottom from 1040 to
    /// 966) and the VS (its overlay, the parent of VersusTextBlock) up 50 so READY still clears it.
    /// </summary>
    private const double VsLift = 50.0;
    /// <summary>
    /// Player one's perks (and gems): from their place above the banner (the row's centre about x 890, y 180, measured on the
    /// 2026-10-30 screenshot) onto the main banner, low down, where the reference has them (about 41% across, the main banner's
    /// centre with SquadScene's camera, and 62% down). Player two's mirror it (X negated). Estimates: tune from a screenshot.
    /// </summary>
    private const double PerksX = 160.0, PerksY = 690.0;   // round 3: 603 (58% down); round 4: 690, near the banner's bottom
    /// <summary>
    /// Round 4 (Tuggernuts: "copy like the 2nd and 3rd fighter with no background"): each player's perk row drawn at the
    /// size of the picker's copies on banners 2 and 3 (their 75 / 56 against the game's 100 / 75 at 2560 wide: x0.75, the
    /// row's render scale about its centre), with no backing behind the icons (<see cref="HideBacking"/>).
    /// </summary>
    private const double PerksScale = 0.75;
    /// <summary>Round 4 (Tuggernuts: "decrease the size of play and edit perks button"): READY / EDIT PERKS at x0.75, scaled
    /// about the column's top centre so they stay right under the VS.</summary>
    private const double ReadyScale = 0.75;
    // ------------------------------------------------------------------------------------------------------------------------

    private static readonly string[] Collapse = ["PlayerOneNameplate", "PlayerTwoNameplate", "PlayerOneStatTrackers", "PlayerTwoStatTrackers"];
    private static readonly (string Perks, double Side)[] PerkSets = [("PlayerOnePerks", 1.0), ("PlayerTwoPerks", -1.0)];
    private const byte Collapsed = 1;      // ESlateVisibility
    private const byte NavigateDown = 3;   // EUINavigation::Down
    private const byte RuleEscape = 0;     // EUINavigationRule::Escape

    private readonly SceneEngine _e = new(finder, image, log, "SquadFaceOff");
    private readonly List<(nint Widget, byte Visibility)> _hidden = [];
    private readonly List<(nint Widget, double X, double Y)> _moved = [];
    // Round 4: render scales and pivots set (to put back), and the perk rows' backings hidden or made clear.
    private readonly List<(nint Widget, byte[] Scale, byte[] Pivot)> _scaled = [];
    private readonly List<(nint Border, byte[] Color)> _cleared = [];
    private nint _screen;
    private nint _perks;
    private nint _entryCell;
    private nint _perkSet;          // player one's WBP_PerkSet_Faceoff (copied onto banners 2 and 3)
    private string _perksShown = "";
    private static readonly string[] PerkIcons = ["SignaturePerkIcon", "AbilityPerkIcon", "StrongAbilityPerkIcon", "TeamPerkIcon"];
    private const int BrushResourceObject = 0x90;   // FSlateBrush::ResourceObject

    /// <summary>Where Up out of the picker's bar goes: the game's EDIT PERKS button (READY when there is none), or 0.</summary>
    public nint ExitTarget { get; private set; }

    /// <summary>
    /// Lays the face-off screen of <paramref name="stateWidget"/> (the pregame's state widget) out for the bar, once per screen;
    /// <paramref name="entryCell"/> is the picker cell EDIT PERKS' Down goes to (set again when the picker's widget changes).
    /// Cheap when nothing changed (one property read).
    /// </summary>
    public void Apply(nint stateWidget, nint entryCell)
    {
        nint screen = stateWidget == 0 ? 0 : _e.Property<nint>(stateWidget, "BaseWidget");
        if (screen == 0)
        {
            _e.LogOnce("noscreen", "the pregame state widget has no BaseWidget (face-off screen) yet");
            return;
        }

        if (screen != _screen)
        {
            Restore();
            _screen = screen;
            Lay(screen);
        }

        if (_perks != 0 && entryCell != 0 && entryCell != _entryCell && _e.FunctionOn(_perks, "SetNavigationRuleExplicit") is { } explicitRule)
        {
            _entryCell = entryCell;
            _e.Call(explicitRule, _perks, ("Direction", NavigateDown), ("InWidget", entryCell));
            _e.Log($"EDIT PERKS (0x{_perks:X}) Down -> picker cell 0x{entryCell:X}");
        }
    }

    /// <summary>
    /// Round 3 (Tuggernuts: perk icons on all three of the player's banners, as the reference): the picker's PerkRow1 / PerkRow2
    /// (banners 2 and 3) get the textures of player one's perk icons (each UMvsPerkIcon's IconWidget brush resource; the
    /// game loads them a moment after the screen opens, so this runs every tick and acts only when something changed), and
    /// row N shows while the squad has more than N picks. <paramref name="offset"/> finds a picker variable's offset.
    /// </summary>
    public void CopyPerks(nint picker, Func<string, int> offset, int picks)
    {
        if (_perkSet == 0 || picker == 0 || !finder.IsLive(_perkSet))
        {
            return;
        }

        var textures = new nint[PerkIcons.Length];
        for (int k = 0; k < PerkIcons.Length; k++)
        {
            nint icon = _e.Property<nint>(_perkSet, PerkIcons[k]);
            nint image = icon == 0 ? 0 : _e.Property<nint>(icon, "IconWidget");
            int brush = image != 0 && ObjectHeader.TryRead(finder.Memory, image, out var h) ? _e.PropertyOffset(h.ClassPrivate, "Brush") : -1;
            textures[k] = brush >= 0 ? SceneEngine.Read<nint>(image + brush + BrushResourceObject) : 0;
        }

        string shown = $"{picker:X}|{picks}|{string.Join(",", textures.Select(t => t.ToString("X")))}";
        if (shown == _perksShown)
        {
            return;
        }

        _perksShown = shown;
        for (int row = 1; row <= 2; row++)
        {
            int rowOffset = offset($"PerkRow{row}");
            nint rowWidget = rowOffset >= 0 ? SceneEngine.Read<nint>(picker + rowOffset) : 0;
            for (int k = 0; k < PerkIcons.Length; k++)
            {
                int imageOffset = offset($"PerkRow{row}_{k}");
                nint image = imageOffset >= 0 ? SceneEngine.Read<nint>(picker + imageOffset) : 0;
                if (image != 0 && textures[k] != 0 && _e.FunctionOn(image, "SetBrushResourceObject") is { } set)
                {
                    _e.Call(set, image, ("ResourceObject", textures[k]));
                }

                if (image != 0)
                {
                    SetVisibility(image, textures[k] != 0 ? (byte)4 : (byte)2);   // SelfHitTestInvisible, or Hidden with no perk there
                }
            }

            if (rowWidget != 0)
            {
                SetVisibility(rowWidget, picks > row ? (byte)4 : Collapsed);
            }
        }

        _e.Log($"perks copied to banners 2 and 3: textures [{string.Join(", ", textures.Select(t => $"0x{t:X} ({_e.ObjectName(t)})"))}], {picks} picks");
    }

    /// <summary>Puts back what <see cref="Apply"/> changed, if the screen is still alive; forgets it either way.</summary>
    public void Restore()
    {
        if (_screen == 0)
        {
            return;
        }

        bool live = finder.IsLive(_screen);
        if (live)
        {
            foreach (var (widget, visibility) in _hidden.Where(h => finder.IsLive(h.Widget)))
            {
                SetVisibility(widget, visibility);
            }

            foreach (var (widget, x, y) in _moved.Where(m => finder.IsLive(m.Widget)))
            {
                SetTranslation(widget, x, y);
            }

            foreach (var (widget, scale, pivot) in _scaled.Where(s => finder.IsLive(s.Widget)))
            {
                SetVector(widget, "SetRenderScale", "Scale", scale);
                SetVector(widget, "SetRenderTransformPivot", "Pivot", pivot);
            }

            foreach (var (border, color) in _cleared.Where(c => finder.IsLive(c.Border)))
            {
                if (_e.FunctionOn(border, "SetBrushColor") is { } setColor)
                {
                    _e.Call(setColor, border, ("InBrushColor", color));
                }
            }

            if (_perks != 0 && finder.IsLive(_perks) && _e.FunctionOn(_perks, "SetNavigationRuleBase") is { } baseRule)
            {
                _e.Call(baseRule, _perks, ("Direction", NavigateDown), ("Rule", RuleEscape));
            }
        }

        _e.Log($"face-off 0x{_screen:X} {(live ? "restored" : "gone with its world")}: {_hidden.Count} shown again, {_moved.Count} moved back, "
            + $"{_scaled.Count} scaled back, {_cleared.Count} backings back" + (_perks != 0 ? ", EDIT PERKS' Down back to escape" : ""));
        _hidden.Clear();
        _moved.Clear();
        _scaled.Clear();
        _cleared.Clear();
        _screen = 0;
        _perks = 0;
        _perkSet = 0;
        _perksShown = "";
        _entryCell = 0;
        ExitTarget = 0;
    }

    /// <summary>Forgets the screen without touching it (it is going away with the pregame's world).</summary>
    public void Forget()
    {
        if (_screen != 0)
        {
            _e.Log($"face-off 0x{_screen:X} left as it is (the pregame is over)");
        }

        _hidden.Clear();
        _moved.Clear();
        _scaled.Clear();
        _cleared.Clear();
        _screen = 0;
        _perks = 0;
        _perkSet = 0;
        _perksShown = "";
        _entryCell = 0;
        ExitTarget = 0;
    }

    private void Lay(nint screen)
    {
        nint two = _e.Property<nint>(screen, "TwoPlayerModeWidget");
        var done = new List<string>();
        if (two != 0)
        {
            foreach (string name in Collapse)
            {
                nint widget = _e.Property<nint>(two, name);
                if (widget != 0 && Visibility(widget) is { } before && before != Collapsed)
                {
                    _hidden.Add((widget, before));
                    SetVisibility(widget, Collapsed);
                    done.Add($"{name} collapsed (was {before})");
                }
            }

            // The perks and the gems share one overlay (the perks' parent): moved together, as the game arranges them.
            foreach (var (name, side) in PerkSets)
            {
                nint perks = _e.Property<nint>(two, name);
                nint holder = perks != 0 && _e.FunctionOn(perks, "GetParent") is { } parentOf ? _e.Call(parentOf, perks).Return() : 0;
                if (Move(holder, side * PerksX, PerksY))
                {
                    done.Add($"{name} ({_e.ObjectName(holder)}) by ({side * PerksX}, {PerksY})");
                }

                // Round 4: the copies' size and no backing (the row and its gems keep their places in the holder).
                if (Scale(holder, PerksScale, 0.5, 0.5))
                {
                    done.Add($"{name} scaled x{PerksScale}");
                }

                if (perks != 0)
                {
                    done.Add($"{name} backing: {HideBacking(perks, holder)}");
                }
            }
        }

        nint ready = _e.Property<nint>(screen, "ReadyButton");
        _perks = _e.Property<nint>(screen, "EditPerksButton");
        nint column = ready != 0 && _e.FunctionOn(ready, "GetParent") is { } getParent ? _e.Call(getParent, ready).Return() : 0;
        if (Move(column, 0.0, -ReadyLift))
        {
            done.Add($"READY / EDIT PERKS ({_e.ObjectName(column)}) up {ReadyLift}");
        }

        if (Scale(column, ReadyScale, 0.5, 0.0))
        {
            done.Add($"READY / EDIT PERKS scaled x{ReadyScale} about their top centre");
        }

        nint versus = _e.Property<nint>(screen, "VersusTextBlock");
        nint vsGroup = versus != 0 && _e.FunctionOn(versus, "GetParent") is { } vsParent ? _e.Call(vsParent, versus).Return() : 0;
        if (Move(vsGroup, 0.0, -VsLift))
        {
            done.Add($"VS ({_e.ObjectName(vsGroup)}) up {VsLift}");
        }

        _perkSet = two != 0 ? _e.Property<nint>(two, "PlayerOnePerks") : 0;
        ExitTarget = _perks != 0 ? _perks : ready;
        _e.Log($"face-off 0x{screen:X} ({_e.ObjectName(screen)}): two-player layout 0x{two:X}, READY 0x{ready:X}, EDIT PERKS 0x{_perks:X}; "
            + (done.Count > 0 ? string.Join("; ", done) : "nothing changed"));
    }

    private byte? Visibility(nint widget)
    {
        var get = _e.FunctionOn(widget, "GetVisibility");
        return get?.Signature.Reflected is { ReturnValueOffset: >= 0 } sig ? _e.Call(get, widget).Bytes[sig.ReturnValueOffset] : null;
    }

    private void SetVisibility(nint widget, byte visibility)
    {
        if (_e.FunctionOn(widget, "SetVisibility") is { } set)
        {
            _e.Call(set, widget, ("InVisibility", visibility));
        }
    }

    // The widget's render translation moved by (dx, dy) (its own units), remembering where it was.
    private bool Move(nint widget, double dx, double dy)
    {
        if (widget == 0 || !ObjectHeader.TryRead(finder.Memory, widget, out var header))
        {
            return false;
        }

        // UWidget::RenderTransform is an FWidgetTransform; its Translation (FVector2D, two doubles) comes first.
        int transform = _e.PropertyOffset(header.ClassPrivate, "RenderTransform");
        double x = transform >= 0 ? SceneEngine.Read<double>(widget + transform) : 0.0;
        double y = transform >= 0 ? SceneEngine.Read<double>(widget + transform + 8) : 0.0;
        if (!SetTranslation(widget, x + dx, y + dy))
        {
            return false;
        }

        _moved.Add((widget, x, y));
        return true;
    }

    // Round 4: the widget's render scale set to (scale, scale) about the pivot (fractions of its size), remembering both.
    private bool Scale(nint widget, double scale, double pivotX, double pivotY)
    {
        if (widget == 0 || !ObjectHeader.TryRead(finder.Memory, widget, out var header))
        {
            return false;
        }

        // FWidgetTransform: Translation, then Scale (FVector2D each); RenderTransformPivot an FVector2D.
        int transform = _e.PropertyOffset(header.ClassPrivate, "RenderTransform");
        int pivotAt = _e.PropertyOffset(header.ClassPrivate, "RenderTransformPivot");
        var oldScale = new byte[16];
        var oldPivot = new byte[16];
        if (transform < 0 || pivotAt < 0 || !CodeWriter.TryRead(widget + transform + 16, oldScale) || !CodeWriter.TryRead(widget + pivotAt, oldPivot))
        {
            return false;
        }

        if (!SetVector(widget, "SetRenderTransformPivot", "Pivot", Vector(pivotX, pivotY)) || !SetVector(widget, "SetRenderScale", "Scale", Vector(scale, scale)))
        {
            return false;
        }

        _scaled.Add((widget, oldScale, oldPivot));
        return true;
    }

    private static byte[] Vector(double x, double y)
    {
        var bytes = new byte[16];
        BitConverter.TryWriteBytes(bytes.AsSpan(0, 8), x);
        BitConverter.TryWriteBytes(bytes.AsSpan(8, 8), y);
        return bytes;
    }

    private bool SetVector(nint widget, string function, string parameter, byte[] value)
    {
        if (_e.FunctionOn(widget, function) is not { } set)
        {
            return false;
        }

        _e.Call(set, widget, (parameter, value));
        return true;
    }

    /// <summary>
    /// Round 4: the backing behind a player's perk row (round 3's screenshot: a dark strip behind the icons; the picker's copies
    /// have none). Every image in the perk set's own widget tree and in the holder's (the overlay with the gems), but not inside
    /// a nested user widget (each perk icon, the gems), is hidden; every border there gets a clear brush (a border holds what is
    /// inside it, so it is not hidden). What was found is logged, so the next test shows what the backing was.
    /// </summary>
    private string HideBacking(nint perkSet, nint holder)
    {
        var found = new List<string>();
        var seen = new HashSet<nint>();
        nint tree = _e.Property<nint>(perkSet, "WidgetTree");
        nint root = tree != 0 ? _e.Property<nint>(tree, "RootWidget") : 0;
        foreach (nint start in new[] { root, holder })
        {
            foreach (nint widget in Descendants(start, seen))
            {
                if (IsA(widget, "Image") && Visibility(widget) is { } before && before != Collapsed && before != 2)
                {
                    _hidden.Add((widget, before));
                    SetVisibility(widget, 2);   // Hidden: keeps its space, so nothing moves
                    found.Add($"image {_e.ObjectName(widget)} hidden");
                }
                else if (IsA(widget, "Border") && ObjectHeader.TryRead(finder.Memory, widget, out var h)
                    && _e.PropertyOffset(h.ClassPrivate, "BrushColor") is >= 0 and var colorAt && _e.FunctionOn(widget, "SetBrushColor") is { } setColor)
                {
                    var color = new byte[16];
                    CodeWriter.TryRead(widget + colorAt, color);
                    _cleared.Add((widget, color));
                    _e.Call(setColor, widget, ("InBrushColor", new byte[16]));   // (0, 0, 0, 0)
                    found.Add($"border {_e.ObjectName(widget)} cleared");
                }
            }
        }

        return found.Count == 0 ? $"none found (root 0x{root:X}, holder 0x{holder:X})" : string.Join(", ", found);
    }

    // A widget and everything under it in its own tree (panel slots' content), not entering nested user widgets (each has its
    // own tree) or any widget twice.
    private IEnumerable<nint> Descendants(nint widget, HashSet<nint> seen)
    {
        var stack = new Stack<nint>();
        if (widget != 0)
        {
            stack.Push(widget);
        }

        while (stack.Count > 0 && seen.Count < 512)
        {
            nint w = stack.Pop();
            if (!seen.Add(w))
            {
                continue;
            }

            yield return w;
            if (IsA(w, "UserWidget") || !ObjectHeader.TryRead(finder.Memory, w, out var header) || _e.PropertyOffset(header.ClassPrivate, "Slots") is not (>= 0 and var slotsAt))
            {
                continue;
            }

            nint slots = SceneEngine.Read<nint>(w + slotsAt);
            int count = SceneEngine.Read<int>(w + slotsAt + 8);
            for (int i = 0; slots != 0 && i < count && i < 64; i++)
            {
                nint slot = SceneEngine.Read<nint>(slots + i * 8);
                nint content = slot != 0 ? _e.Property<nint>(slot, "Content") : 0;
                if (content != 0)
                {
                    stack.Push(content);
                }
            }
        }
    }

    // Whether the object's class is, or derives from, the native class named (e.g. "Image", "Border", "UserWidget").
    private bool IsA(nint obj, string className)
    {
        if (!ObjectHeader.TryRead(finder.Memory, obj, out var header))
        {
            return false;
        }

        nint cls = header.ClassPrivate;
        for (int depth = 0; cls != 0 && depth < 32; depth++)
        {
            if (_e.ObjectName(cls) == className)
            {
                return true;
            }

            cls = SceneEngine.Read<nint>(cls + Mvs.StructSuperStruct);
        }

        return false;
    }

    private bool SetTranslation(nint widget, double x, double y)
    {
        if (_e.FunctionOn(widget, "SetRenderTranslation") is not { } set)
        {
            return false;
        }

        var translation = new byte[16];
        BitConverter.TryWriteBytes(translation.AsSpan(0, 8), x);
        BitConverter.TryWriteBytes(translation.AsSpan(8, 8), y);
        _e.Call(set, widget, ("Translation", translation));
        return true;
    }
}
