using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OpenVersus.Memory;
using OpenVersus.Net;
using Microsoft.Extensions.Logging;

namespace OpenVersus.Game;

/// <summary>
/// SQUAD FIGHT (Tuggernuts 2026-10-29): the pregame squad picker. In a
/// custom lobby with the Squad Fight mutator, the pregame screen (<see cref="PreMatchScreen"/>) shows the Squad test pak's
/// WBP_OVS_SquadPicker: three cards for the player's picks and a roster grid of every fighter, with the game's own
/// character-select portraits. Built as <see cref="ServerStatusPanel"/> is (the widget's class loaded from the pak, created,
/// put on screen, fed through its functions); what a Blueprint cannot do is here: asking the server (GET /ovs/squad: whether
/// the lobby plays Squad Fight, the roster, the saved picks), reading the widget's clicks (its OVS_Clicked: a cell's index, or
/// -2 for CLEAR), keeping the picks, and saving them (POST /ovs/squad/picks). A click on a picked fighter takes it out.
/// Layout (2026-10-30): the widget is only the bar along the bottom (roster, CLEAR; no text); the squad stands in the
/// game's own scene (<see cref="SquadScene"/>, names on top of the banners), and the game's READY / EDIT PERKS, nameplates and
/// perks are laid out around the bar (<see cref="SquadFaceOff"/>), put back when the picker leaves.
/// Controller (2026-10-30): the widget's cells and CLEAR are focusable (D-pad / stick move, A picks, X clears; the Blueprint
/// does that); here: focus is put on the roster as the pregame opens when the last input was a gamepad (OVS_FocusGrid, retried
/// for <see cref="FocusFor"/> while the game's own screen takes focus), EDIT PERKS' Down leads into the roster and the roster's
/// Up back to EDIT PERKS (OVS_SetExit), and each focus move is logged.
/// Anything that fails leaves the picker off and is logged once; it never touches gameplay.
/// </summary>
public sealed unsafe class SquadPicker(string serverUrl, IHttpTransport http, ObjectFinder finder, GameImage image, ILogger log)
{
    /// <summary>The widget class in the Squad test pak.</summary>
    public const string WidgetClassPath = "/OVSExperimental/UI/WBP_OVS_SquadPicker.WBP_OVS_SquadPicker_C";
    /// <summary>The pregame screen (versus and perks), the only one the picker shows on.</summary>
    public const string PreMatchScreen = "ScreenId.PreMatch.BaseScreen";
    private const string CustomGameScreen = "ScreenId.Frontend.CustomGame";
    private const string WidgetClassName = "WBP_OVS_SquadPicker_C";
    private const int Cells = 48;
    private const int Cards = 3;   // the most fighters a mode takes (the server's "size" says how many)
    // UCharacterData::CharacterSelectPortraitMaterial, TSoftObjectPtr<UMaterialInstance> (the character-select grid's portrait),
    // and CollectionsPortraitMaterial (the collection screen's, the banners' art).
    private const int CharacterSelectPortrait = 0x958;
    private const int CollectionsPortrait = 0x928;
    private const int SoftPtrSize = 0x30;
    private const int SoftPtrAssetPath = 0x10;   // FTopLevelAssetPath, the two names a soft pointer resolves by
    private const int SoftPtrAssetPathSize = 0x10;
    // ESlateVisibility: Collapsed; SelfHitTestInvisible (drawn, the root takes no mouse, its buttons do).
    private const byte Collapsed = 1, SelfHitTestInvisible = 4;
    private static readonly TimeSpan FetchEvery = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan TickOnScreen = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan TickElsewhere = TimeSpan.FromSeconds(1);

    /// <summary>A fighter of the roster: its slug and its CharacterData's asset path.</summary>
    public sealed record Fighter(string Slug, string AssetPath);
    private sealed record State(bool Active, IReadOnlyList<Fighter> Roster, IReadOnlyList<string> Picks, int Size);

    private static volatile IReadOnlyList<Fighter> s_squad = [];

    /// <summary>The local player's squad in pick order, as last picked (or saved on the server). SquadSwap reads it at a KO.</summary>
    public static IReadOnlyList<Fighter> Squad => s_squad;

    /// <summary>Another human of the lobby (or its match): their account id, team, and saved picks (roster fighters).</summary>
    /// <summary>Another player's picks; a bot of the match (round 7) with Bot set and its player index.</summary>
    public sealed record Squadmate(string AccountId, int Team, IReadOnlyList<Fighter> Picks, bool Bot = false, int PlayerIndex = -1);

    private static volatile IReadOnlyList<Squadmate> s_others = [];

    /// <summary>
    /// SQUAD HUD TEST (2026-10-30, the server shares each other's picks): the other humans' squads, as GET /ovs/squad last
    /// answered them ("others"); the match HUD shows them on their side.
    /// </summary>
    public static IReadOnlyList<Squadmate> Others => s_others;

    /// <summary>A pick of a frozen match squad: slug (as picked), CharacterData asset path, and the chosen skin's path (null: default).</summary>
    public sealed record MatchPick(string Slug, string AssetPath, string? SkinPath)
    {
        /// <summary>The pick as a roster fighter (slug and asset path, without the skin).</summary>
        public Fighter Fighter => new(Slug, AssetPath);
    }

    /// <summary>A human of the match with their frozen squad: account id, player index and team as the server launched the match.</summary>
    public sealed record MatchPlayer(string AccountId, int PlayerIndex, int Team, IReadOnlyList<MatchPick> Picks, bool Bot = false);

    /// <summary>
    /// ONLINE SQUAD TEST (2026-10-30): every human's squad for this match, frozen once by the server (GET /ovs/squad "match"),
    /// the same copy on every client: <paramref name="Hash"/> is an FNV-1a of the JSON the server sent, so two clients' logs can
    /// be compared at a glance.
    /// </summary>
    public sealed record MatchSquads(string MatchId, int Size, IReadOnlyList<MatchPlayer> Players, string Hash);

    // ONLINE SQUAD TEST: the frozen squads for the coming match (null until they arrive), and the loop's orders: lock this
    // player's squad (once per match) and poll until frozen. Static: SquadSwap's SpawnPawns hook waits on them.
    private static volatile MatchSquads? s_match;
    private static readonly ManualResetEventSlim s_matchArrived = new(false);
    private static readonly AutoResetEvent s_wake = new(false);
    private static volatile bool s_lockRequested;
    private static volatile bool s_lockToSend;
    private static long s_matchWantedUntil;   // Environment.TickCount64; poll GET /ovs/squad until then (or frozen)
    private static readonly TimeSpan MatchPollEvery = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MatchPollFor = TimeSpan.FromSeconds(30);

    /// <summary>
    /// ONLINE SQUAD TEST: this player's squad locked for the coming match (POST /ovs/squad/picks with "lock") and the frozen
    /// squads polled for, once per match; <paramref name="why"/> is logged. From the game thread (the pregame ending, or the
    /// match's load) or anywhere.
    /// </summary>
    public static void RequestLock(string why)
    {
        Interlocked.Exchange(ref s_matchWantedUntil, Environment.TickCount64 + (long)MatchPollFor.TotalMilliseconds);
        if (!s_lockRequested)
        {
            s_lockRequested = true;
            s_lockToSend = true;
            s_staticLog?.Info($"[SquadPicker] match squads: locking ({why})");
        }

        s_wake.Set();
    }

    /// <summary>
    /// ONLINE SQUAD TEST, from SquadSwap's SpawnPawns hook (game thread, the match's loading screen): the frozen squads for
    /// this match, waiting up to <paramref name="timeout"/> for them (locking first if the pregame did not); null when they
    /// did not come. Taken once: the next match locks and fetches its own.
    /// </summary>
    public static MatchSquads? TakeMatchSquads(TimeSpan timeout)
    {
        long started = Environment.TickCount64;
        if (s_match == null)
        {
            RequestLock("the match is loading");
            s_matchArrived.Wait(timeout);
        }

        var match = s_match;
        s_staticLog?.Info(match != null
            ? $"[SquadPicker] match squads: taken for match {match.MatchId} (hash {match.Hash}) after {Environment.TickCount64 - started} ms"
            : $"[SquadPicker] match squads: NOT frozen after {Environment.TickCount64 - started} ms (server unreachable, or not a recorded Squad Fight match)");
        ResetMatch();
        return match;
    }

    // A new pregame or a taken snapshot: the next match locks and fetches anew.
    private static void ResetMatch()
    {
        s_match = null;
        s_matchArrived.Reset();
        s_lockRequested = false;
        s_lockToSend = false;
        Interlocked.Exchange(ref s_matchWantedUntil, 0);
    }

    private static ILogger? s_staticLog;

    private CancellationTokenSource? _stopping;
    private volatile State? _state;
    // Game thread writes, the loop reads: the lobby or pregame shows (fetch then), and picks to save (JSON body).
    private volatile bool _wantState;
    private volatile bool _onPicker;
    private volatile string? _picksToSave;
    private volatile bool _failed;
    private string _othersLogged = "";
    // Game thread only.
    private readonly List<string> _picks = [];
    private bool _picksAdopted;
    private nint _class;
    private nint _widget;
    private nint _widgetLibrary;
    private SquadScene? _scene;   // SQUAD SCENE TEST
    private bool _sceneShown;     // SQUAD SCENE TEST
    private SquadEogScene? _eog;  // SQUAD EOG TEST
    private int _clickedOffset = -1;
    private int _focusedOffset = -1;   // OVS_Focused (the focused cell, -1 none); -1 here when the pak's widget predates it
    private int _inputTypeOffset = -1; // OVS_InputType (what OVS_FocusGrid read: -1 no subsystem, 0 mouse, 1 gamepad, 2 touch)
    private GameFunction? _create, _addToViewport, _isInViewport, _setVisibility, _setCell, _setExit, _focusGrid, _screenId, _displayName;
    private GameFunction? _setVariant, _setVariantArrows;   // round 3: the variants panel
    private SquadVariants? _variants;
    // Off (Tuggernuts, 2026-10-30): no variants panel for now (skin choice can come back as a feature); picks use default skins.
    private static readonly bool s_variantsPanel = false;
    private bool _variantsHidden;
    // Controller and layout (2026-10-30), game thread only.
    private SceneEngine? _ui;            // calls on our widget with parameters by name
    private SquadFaceOff? _faceOff;      // the game's pregame widgets around the bar
    // Round 5: the pregame's state machine (its current state, logged when it changes) and whether the game's perks screen is
    // up (the perk modal open, or the face-off screen not active), to put our camera back when it closes.
    private nint _pregameState;
    private bool? _perkView;
    private long _cameraAgainAt;
    private nint _laidOut;               // the widget the exit and entry cell were last given to
    private bool _focusReported;
    private nint _exitGiven;
    private bool _focusArmed;            // a new pregame: focus the roster (if on a gamepad)
    private DateTime _focusUntil = DateTime.MinValue;
    private int _lastFocused = -1;
    private readonly Dictionary<int, int> _cellOffsets = [];
    private const int VariantClick = 100, PrevClick = -3, NextClick = -4;   // OVS_Clicked codes of the variants panel
    private const int EntryCell = 7;     // the top row's middle (16 a row): where focus lands, and where EDIT PERKS' Down leads
    private static readonly TimeSpan FocusFor = TimeSpan.FromSeconds(2);
    private string _shown = "";
    private string _lastScreen = "";
    private readonly Dictionary<string, byte[]> _portraits = [];
    private readonly Dictionary<string, byte[]> _banners = [];
    private readonly Dictionary<string, string> _names = [];
    private readonly Dictionary<string, nint> _strings = [];
    private readonly HashSet<string> _logged = [];

    /// <summary>Starts the fetch-and-update thread.</summary>
    public void Start()
    {
        if (_stopping != null || Urls.Join(serverUrl, "/ovs/squad") is not { } stateUrl || Urls.Join(serverUrl, "/ovs/squad/picks") is not { } picksUrl)
        {
            return;
        }

        _stopping = new CancellationTokenSource();
        s_staticLog = log;
        CancellationToken token = _stopping.Token;
        new Thread(() => Loop(stateUrl, picksUrl, token)) { IsBackground = true, Name = "OVS squad picker" }.Start();
        log.Info("[SquadPicker] Started (SQUAD TEST build)");
    }

    /// <summary>Tells the thread to stop.</summary>
    public void Stop() => _stopping?.Cancel();

    private void Loop(Uri stateUrl, Uri picksUrl, CancellationToken token)
    {
        var lastFetch = DateTime.MinValue;
        // ONLINE SQUAD TEST: the loop keeps running when the picker's widget failed (_failed), for the match squads' lock and poll.
        while (!token.IsCancellationRequested)
        {
            if (_picksToSave is { } body)
            {
                _picksToSave = null;
                var saved = http.Post(picksUrl, "application/json", Encoding.UTF8.GetBytes(body), TimeSpan.FromSeconds(5));
                log.Info($"[SquadPicker] picks {body}: {(saved.Ok ? "saved" : saved.Error ?? $"HTTP {saved.Status} {Encoding.UTF8.GetString(saved.Body)}")}");
            }

            // ONLINE SQUAD TEST: this player's squad locked for the match (after any pick still to save, above), then polled
            // until the server has frozen every squad.
            bool wantMatch = s_match == null && Environment.TickCount64 < Interlocked.Read(ref s_matchWantedUntil);
            if (s_lockToSend)
            {
                s_lockToSend = false;
                SendLock(picksUrl);
            }

            if (wantMatch && s_match == null && DateTime.UtcNow - lastFetch >= MatchPollEvery)
            {
                lastFetch = DateTime.UtcNow;
                Fetch(stateUrl);
            }
            else if (_wantState && !_failed && DateTime.UtcNow - lastFetch >= FetchEvery)
            {
                lastFetch = DateTime.UtcNow;
                Fetch(stateUrl);
            }

            if (Engine.IsUp && !_failed)
            {
                GameThread.Post("SquadPicker", () => Hooking.HookGuard.Run("SquadPicker", this, static p => p.Update()));
            }

            WaitHandle.WaitAny([token.WaitHandle, s_wake], wantMatch ? MatchPollEvery : _onPicker ? TickOnScreen : TickElsewhere);
        }
    }

    // ONLINE SQUAD TEST: POST /ovs/squad/picks {picks, lock: true}: the picker's picks as they stand; the answer's "match" may
    // already be the frozen squads.
    private void SendLock(Uri picksUrl)
    {
        // Only this pregame's picks: the saved ones are last match's (each pregame starts empty since 2026-10-30).
        var picks = s_squad.Select(f => f.Slug).ToList();
        using var body = new MemoryStream();
        using (var json = new Utf8JsonWriter(body))
        {
            json.WriteStartObject();
            json.WriteStartArray("picks");
            foreach (string pick in picks)
            {
                json.WriteStringValue(pick);
            }

            json.WriteEndArray();
            json.WriteBoolean("lock", true);
            json.WriteEndObject();
        }

        string text = Encoding.UTF8.GetString(body.ToArray());
        var result = http.Post(picksUrl, "application/json", body.ToArray(), TimeSpan.FromSeconds(5));
        log.Info($"[SquadPicker] match squads: lock {text}: {(result.Ok ? Encoding.UTF8.GetString(result.Body) : result.Error ?? $"HTTP {result.Status} {Encoding.UTF8.GetString(result.Body)}")}");
        if (result.Ok)
        {
            try
            {
                using var doc = JsonDocument.Parse(result.Body);
                ReadMatch(doc.RootElement);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            {
                log.Info($"[SquadPicker] match squads: the lock's answer is not the expected JSON: {e.Message}");
            }
        }
    }

    // ONLINE SQUAD TEST: "match" of GET /ovs/squad or of a lock's answer; frozen squads are kept (once) for SquadSwap.
    private void ReadMatch(JsonElement root)
    {
        if (!root.TryGetProperty("match", out var match) || match.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        string raw = match.GetRawText();
        if (!match.TryGetProperty("frozen", out var frozen) || frozen.ValueKind != JsonValueKind.True)
        {
            LogOnce("match-wait:" + raw, $"[SquadPicker] match squads: not frozen yet: {raw}");
            return;
        }

        if (s_match != null || Interlocked.Read(ref s_matchWantedUntil) == 0)
        {
            return;
        }

        var players = new List<MatchPlayer>();
        var none = JsonDocument.Parse("[]").RootElement;
        foreach (var p in (match.TryGetProperty("players", out var list) && list.ValueKind == JsonValueKind.Array ? list : none).EnumerateArray())
        {
            var picks = new List<MatchPick>();
            foreach (var k in (p.TryGetProperty("picks", out var pl) && pl.ValueKind == JsonValueKind.Array ? pl : none).EnumerateArray())
            {
                if (k.TryGetProperty("slug", out var s) && s.GetString() is { Length: > 0 } slug && k.TryGetProperty("assetPath", out var a) && a.GetString() is { Length: > 0 } path)
                {
                    picks.Add(new MatchPick(slug, path, k.TryGetProperty("skin", out var skin) && skin.ValueKind == JsonValueKind.String ? skin.GetString() : null));
                }
            }

            players.Add(new MatchPlayer(p.TryGetProperty("accountId", out var id) ? id.GetString() ?? "" : "",
                p.TryGetProperty("playerIndex", out var pi) && pi.TryGetInt32(out int index) ? index : -1,
                p.TryGetProperty("team", out var t) && t.TryGetInt32(out int team) ? team : -1, picks,
                p.TryGetProperty("bot", out var b) && b.ValueKind == JsonValueKind.True));
        }

        uint hash = 2166136261;
        foreach (byte b in Encoding.UTF8.GetBytes(raw))
        {
            hash = (hash ^ b) * 16777619;
        }

        var squads = new MatchSquads(match.TryGetProperty("matchId", out var m) ? m.GetString() ?? "" : "",
            match.TryGetProperty("size", out var z) && z.TryGetInt32(out int size) ? size : 0, players, hash.ToString("X8"));
        s_match = squads;
        s_matchArrived.Set();
        log.Info($"[SquadPicker] match squads: FROZEN for match {squads.MatchId} (hash {squads.Hash}, size {squads.Size}): "
            + string.Join("; ", players.Select(p => $"player {p.PlayerIndex} {p.AccountId} team {p.Team} [{string.Join(", ", p.Picks.Select(k => k.Slug + (k.SkinPath != null ? $" ({k.SkinPath})" : "")))}]")));
    }

    private void Fetch(Uri url)
    {
        var result = http.Get(url, TimeSpan.FromSeconds(5));
        if (!result.Ok)
        {
            LogOnce("fetch", $"[SquadPicker] /ovs/squad: {result.Error ?? $"HTTP {result.Status}"} (logged once)");
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(result.Body);
            var root = doc.RootElement;
            var roster = new List<Fighter>();
            if (root.TryGetProperty("roster", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in list.EnumerateArray())
                {
                    if (f.TryGetProperty("slug", out var s) && f.TryGetProperty("assetPath", out var p) && s.GetString() is { Length: > 0 } slug && p.GetString() is { Length: > 0 } path)
                    {
                        roster.Add(new Fighter(slug, path));
                    }
                }
            }

            var picks = root.TryGetProperty("picks", out var pk) && pk.ValueKind == JsonValueKind.Array
                ? pk.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToList()
                : [];
            bool active = root.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.True;
            // How many fighters the lobby's mode takes (the server's "size"; Squad Fight 3), at most the widget's cards.
            int size = root.TryGetProperty("size", out var z) && z.ValueKind == JsonValueKind.Number && z.TryGetInt32(out int n) ? Math.Clamp(n, 1, Cards) : Cards;
            var previous = _state;
            _state = new State(active, roster, picks, size);
            // SQUAD HUD TEST: the other humans' picks ("others": [{accountId, team, picks}]), each pick a roster fighter.
            var others = new List<Squadmate>();
            if (root.TryGetProperty("others", out var list2) && list2.ValueKind == JsonValueKind.Array)
            {
                foreach (var o in list2.EnumerateArray())
                {
                    if (o.TryGetProperty("accountId", out var idElement) && idElement.GetString() is { Length: > 0 } id)
                    {
                        int team = o.TryGetProperty("team", out var t) && t.TryGetInt32(out int ti) ? ti : -1;
                        var theirs = o.TryGetProperty("picks", out var tp) && tp.ValueKind == JsonValueKind.Array
                            ? tp.EnumerateArray().Select(e => e.GetString()).Select(slug => roster.FirstOrDefault(f => f.Slug == slug)).OfType<Fighter>().ToList()
                            : [];
                        // Round 7: a bot of the match ("bot": true, its "playerIndex"), its squad chosen by the server.
                        bool bot = o.TryGetProperty("bot", out var bo) && bo.ValueKind == JsonValueKind.True;
                        int otherIndex = o.TryGetProperty("playerIndex", out var opi) && opi.TryGetInt32(out int oi) ? oi : -1;
                        others.Add(new Squadmate(id, team, theirs, bot, otherIndex));
                    }
                }
            }

            string othersText = string.Join("; ", others.Select(o => $"{o.AccountId}{(o.Bot ? $" (bot, player {o.PlayerIndex})" : "")} team {o.Team} [{string.Join(", ", o.Picks.Select(f => f.Slug))}]"));
            if (othersText != _othersLogged)
            {
                _othersLogged = othersText;
                log.Info($"[SquadPicker] the lobby's other squads: {(others.Count == 0 ? "none" : othersText)}");
            }

            s_others = others;
            ReadMatch(root); // ONLINE SQUAD TEST: the match's frozen squads, when the player plays one
            if (previous == null || previous.Active != active || previous.Roster.Count != roster.Count || previous.Size != size)
            {
                log.Info($"[SquadPicker] /ovs/squad: active {active}, size {size}, {roster.Count} fighters, saved picks [{string.Join(", ", picks)}]");
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            LogOnce("parse", $"[SquadPicker] /ovs/squad is not the expected JSON: {e.Message} (logged once)");
        }
    }

    // Game thread: on the pregame screen of a Squad Fight lobby, the picker on screen with the picks; elsewhere, hidden.
    private void Update()
    {
        if (finder.GaveUpOnObjectArray)
        {
            Fail("the object array could not be opened");
            return;
        }

        var (frontend, stateWidget) = GameUi.FrontendState();
        string screen = stateWidget != 0 ? ScreenId(frontend) : "";
        if (screen != _lastScreen)
        {
            string was = _lastScreen;
            _lastScreen = screen;
            // A new pregame starts from the picks the server has (saved in the lobby, or in the last pregame).
            if (screen == PreMatchScreen)
            {
                _picksAdopted = false;
                _focusArmed = true;
                _pregameState = 0;
                _perkView = null;
                _cameraAgainAt = 0;
                ResetMatch(); // ONLINE SQUAD TEST: a new match's squads are locked and frozen anew
            }
            else if (was == PreMatchScreen && _state is { Active: true })
            {
                // ONLINE SQUAD TEST: the pregame is over: this player's squad locked for the match, the frozen squads fetched.
                RequestLock($"the pregame ended (now on \"{screen}\")");
            }
        }

        _wantState = screen is PreMatchScreen or CustomGameScreen;
        // SQUAD EOG TEST: the post-match scene shows the whole squad with each fighter's damage (SquadEogScene); every screen.
        if (_eog == null)
        {
            _eog = new SquadEogScene(finder, image, log);
            // SQUAD EOG TEST: the post-match screen's fighters and damage come from the match's per-fighter stats (Squad
            // Fight); the asset paths from the squad the match used (the frozen one online, 2026-10-30: a frozen pick
            // the local picks do not have, Finn for c16, was dropped), from the picks only when the stats have none.
            SquadEogScene.StatsSource = static () => OpenVersus.Hooks.SquadStats.Fighters
                .Select(f => new SquadEogScene.EogFighter(f.Slug, f.AssetPath ?? Squad.FirstOrDefault(s => s.Slug == f.Slug)?.AssetPath, f.DamageDealt, f.Kos))
                .ToArray();
        }
        _eog.Update(stateWidget, screen);
        // Round 5 (Tuggernuts: "can we remove the overlays when the match loads?"): the pregame ends when its state machine
        // goes to TransitioningToGameplay (READY/perks time over, the match loading behind the fading pregame); the screen id
        // changes only once the match's world is up, ~12 s later (2026-10-30 log), so our bar was over the whole fade.
        bool ending = screen == PreMatchScreen && _state is { Active: true } && PregameEnding(stateWidget);
        bool show = screen == PreMatchScreen && _state is { Active: true } && !ending;
        // In a Squad lobby, each fighter's data is loaded ahead, one per tick, so the pregame opens without loading all of
        // them at once (1041 ms on the game thread, 2026-10-29). The fast tick runs until they are all in.
        bool warming = screen == CustomGameScreen && _state is { Active: true } lobby && WarmOne(lobby);
        _onPicker = show || warming;
        if (!show || _state is not { } state)
        {
            Hide();
            // Round 5: the pregame is ending: the bar (and the perk rows on banners 2 and 3, which are in it) gone; the game's
            // widgets and the scene are left as they are (they fade out with the pregame, and are forgotten when the screen
            // changes, as before).
            if (ending)
            {
                return;
            }

            // SQUAD LAYOUT TEST: still on a pregame that is no longer Squad Fight: the game's widgets back as they were. Leaving the
            // pregame: they are left alone (the screen dies with the pregame's world, and putting them back during its fade-out
            // would flash the old nameplates); every pregame builds a fresh screen, so a normal one is never touched.
            if (screen == PreMatchScreen)
            {
                _faceOff?.Restore();
            }
            else
            {
                _faceOff?.Forget();
            }
            // SQUAD SCENE TEST: the pregame's world is going away; the scene forgets it.
            if (_sceneShown)
            {
                _sceneShown = false;
                _scene?.OnHide();
            }

            return;
        }

        if (!_picksAdopted)
        {
            _picksAdopted = true;
            _picks.Clear();
            // Tuggernuts (2026-10-30): each pregame starts with no picks, not the last match's; the server's saved picks are
            // cleared too, so the other players' banners don't show the old ones.
            if (state.Picks.Count > 0)
            {
                _picksToSave = "{\"picks\":[]}";
            }

            // 2026-10-31 (Tuggernuts: the pregame "still loaded with remembering the enemies fighters"): the other squads fetched
            // in the lobby are the last match's; the scene shows none until a fetch made in this pregame says otherwise.
            s_others = [];
            _othersLogged = "";
            log.Info("[SquadPicker] pregame: the lobby's other squads dropped until the next fetch");

            _shown = "";
        }

        // SQUAD SCENE TEST: the picks shown in the game's own pregame scene (SquadScene), not in our overlay's banners.
        _scene ??= new SquadScene(finder, image, log);
        if (!EnsureWidget(stateWidget))
        {
            return;
        }

        SetVisibility(SelfHitTestInvisible);
        if (!_sceneShown)
        {
            _sceneShown = true;
            _scene.OnShow(stateWidget);
        }

        HandleClick(state);
        Refresh(state);
        Layout(state, stateWidget);
        _scene.Tick(stateWidget); // SQUAD SCENE TEST: retries picks the scene was not ready for
    }

    // Round 5: whether the pregame's state machine is in TransitioningToGameplay (the pregame is over, the match loading).
    // Its current state is logged when it changes.
    private bool PregameEnding(nint stateWidget)
    {
        _ui ??= new SceneEngine(finder, image, log, "SquadPicker");
        nint current = _ui.PreMatchState(stateWidget);
        bool ending = current != 0 && _ui.IsA(current, "MvsPreMatchTransitioningToGameplayState");
        if (current != _pregameState)
        {
            _pregameState = current;
            string cls = current != 0 && ObjectHeader.TryRead(finder.Memory, current, out var header) ? _ui.ObjectName(header.ClassPrivate) : "none";
            log.Info($"[SquadPicker] pregame state: {cls} (0x{current:X}){(ending ? ": the pregame is over, the bar and its perk rows hidden" : "")}");
        }

        return ending;
    }

    // Round 5 (Tuggernuts: the banners cut off after EDIT PERKS): the game's perks screen is up while the selecting-perks
    // state's ActiveSelectPerksModal is active, or while the face-off screen is not active (the screen's BP_OnActivated moves
    // the camera to Camera_Default when it comes back). When that ends, our squad camera again (SquadScene), and once more
    // half a second later in case the game's own move lands after ours. Each change logged.
    private void WatchPerkView(nint stateWidget)
    {
        if (_ui == null)
        {
            return;
        }

        nint modal = _ui.CachedProperty(_pregameState, "ActiveSelectPerksModal");
        bool modalOpen = modal != 0 && finder.IsLive(modal) && _ui.CachedByte(modal, "bIsActive") is > 0;
        nint screen = _ui.CachedProperty(stateWidget, "BaseWidget");
        byte? screenActive = _ui.CachedByte(screen, "bIsActive");
        bool perkView = modalOpen || screenActive == 0;
        if (perkView != _perkView)
        {
            bool closed = _perkView == true && !perkView;
            log.Info($"[SquadPicker] perks screen {(perkView ? "open" : "closed")}: perk modal 0x{modal:X} active {modalOpen}, "
                + $"face-off 0x{screen:X} active {(screenActive is { } a ? a.ToString() : "?")}");
            _perkView = perkView;
            if (closed)
            {
                _scene?.ReapplyCamera("the perks screen closed");
                _cameraAgainAt = Environment.TickCount64 + 500;
            }
        }

        if (_cameraAgainAt != 0 && Environment.TickCount64 >= _cameraAgainAt)
        {
            _cameraAgainAt = 0;
            if (_perkView == false)
            {
                _scene?.ReapplyCamera("the perks screen closed, 0.5 s later");
            }
        }
    }

    // SQUAD LAYOUT TEST (2026-10-30): the game's pregame widgets around the bar, the gamepad's way in and out
    // (EDIT PERKS' Down to the entry cell, the roster's Up to EDIT PERKS), focus on the roster as the pregame opens, and each
    // focus move logged. Cheap when nothing changed.
    private void Layout(State state, nint stateWidget)
    {
        _ui ??= new SceneEngine(finder, image, log, "SquadPicker");
        _faceOff ??= new SquadFaceOff(finder, image, log);
        int entry = Math.Clamp(EntryCell, 0, Math.Max(0, Math.Min(state.Roster.Count, Cells) - 1));
        nint entryCell = CellWidget(entry);
        if (_laidOut != _widget)
        {
            _laidOut = _widget;
            _exitGiven = 0;
            log.Info($"[SquadPicker] layout: entry cell {entry} (0x{entryCell:X}), OVS_Focused at +0x{_focusedOffset:X}, OVS_InputType at +0x{_inputTypeOffset:X}");
        }

        _faceOff.Apply(stateWidget, entryCell);
        if (_setExit != null && _faceOff.ExitTarget != _exitGiven)
        {
            _exitGiven = _faceOff.ExitTarget;
            _ui.Call(_setExit, _widget, ("Target", _exitGiven));
            log.Info($"[SquadPicker] the roster's Up leads to 0x{_exitGiven:X}");
        }

        int focused = Focused();
        if (_focusArmed && _focusGrid != null)
        {
            _focusArmed = false;
            _focusReported = false;
            _focusUntil = DateTime.UtcNow + FocusFor;
            log.Info($"[SquadPicker] pad: focusing cell {entry} (for {FocusFor.TotalSeconds:0} s, while it does not stick)");
        }

        // The game's screen gives READY focus as it activates, possibly after we did: ask again until a cell has it.
        if (focused < 0 && DateTime.UtcNow < _focusUntil && _focusGrid != null)
        {
            // Always (Tuggernuts, round 3): the roster takes focus as the pregame opens whatever the last input was; a mouse
            // still clicks anything, focus only decides where a pad or keyboard starts.
            _ui.Call(_focusGrid, _widget, ("Index", entry), ("Always", true));
        }
        else if (!_focusReported && _focusGrid != null && (focused >= 0 || DateTime.UtcNow >= _focusUntil))
        {
            // Why the roster did or did not get focus: what the widget's OVS_FocusGrid read from CommonInputSubsystem.
            _focusReported = true;
            int input = _inputTypeOffset >= 0 && finder.Memory.TryRead(_widget + _inputTypeOffset, out int t) ? t : -3;
            log.Info($"[SquadPicker] pad: entry focus {(focused >= 0 ? $"on cell {focused}" : "not taken")}; last input type {input} "
                + "(-1 no input subsystem, 0 mouse/keyboard, 1 gamepad, 2 touch, -2 never asked, -3 old widget); "
                + "from READY, Down twice (EDIT PERKS, then the roster) also gets in");
        }

        LayoutVariants(state, stateWidget, focused);
        _faceOff.CopyPerks(_widget, name => PropertyOffset(_class, name), _picks.Count);
        WatchPerkView(stateWidget);

        if (focused != _lastFocused)
        {
            _lastFocused = focused;
            if (focused >= 0)
            {
                _focusUntil = DateTime.MinValue;
            }

            log.Info(focused >= 0
                ? $"[SquadPicker] pad focus: cell {focused} ({(focused < state.Roster.Count ? state.Roster[focused].Slug : "?")})"
                : "[SquadPicker] pad focus: off the roster");
        }
    }

    // SQUAD VARIANTS TEST (round 3): the current pick (the last picked, or the picked fighter whose cell has focus), its
    // skins loading one a tick, and the panel shown as it should be.
    private void LayoutVariants(State state, nint stateWidget, int focused)
    {
        if (!s_variantsPanel)
        {
            if (!_variantsHidden && _setVariant != null && _setVariantArrows != null)
            {
                for (int i = 0; i < SquadVariants.Slots; i++)
                {
                    _ui!.Call(_setVariant, _widget, ("Slot", i), ("Icon", new byte[0x30]), ("Visible", false), ("Selected", false), ("Pick", 0));
                }

                _ui!.Call(_setVariantArrows, _widget, ("Prev", false), ("Next", false));
                _variantsHidden = true;
            }

            return;
        }

        _variants ??= new SquadVariants(finder, image, log, path => LoadObject(path));
        string? slug = focused >= 0 && focused < state.Roster.Count && _picks.Contains(state.Roster[focused].Slug) ? state.Roster[focused].Slug
            : _variants.Current is { } current && _picks.Contains(current.Slug) ? current.Slug
            : _picks.LastOrDefault();
        var fighter = slug == null ? null : state.Roster.FirstOrDefault(f => f.Slug == slug);
        _variants.SetCurrent(fighter, slug == null ? 0 : _picks.IndexOf(slug) + 1);
        _variants.Tick(stateWidget);
        if (_setVariant == null || _setVariantArrows == null)
        {
            return;
        }

        _variants.Show(
            (slot, icon, visible, selected, pick) => _ui!.Call(_setVariant, _widget, ("Slot", slot), ("Icon", icon ?? new byte[0x30]), ("Visible", visible),
                ("Selected", selected), ("Pick", pick)),
            (prev, next) => _ui!.Call(_setVariantArrows, _widget, ("Prev", prev), ("Next", next)));
    }

    // OVS_Focused (the cell with keyboard/gamepad focus, kept by the widget's Tick), or -1.
    private int Focused() =>
        _focusedOffset >= 0 && finder.Memory.TryRead(_widget + _focusedOffset, out int focused) ? focused : -1;

    // Our widget's Cell<index> button (its variable), or 0.
    private nint CellWidget(int index)
    {
        if (!_cellOffsets.TryGetValue(index, out int offset))
        {
            offset = PropertyOffset(_class, $"Cell{index}");
            _cellOffsets[index] = offset;
        }

        return offset >= 0 && finder.Memory.TryRead(_widget + offset, out nint cell) ? cell : 0;
    }

    // The widget's OVS_Clicked: a cell's index (its fighter goes in the next free card, or out if it is in one), -2 for CLEAR.
    private void HandleClick(State state)
    {
        if (_clickedOffset < 0 || !finder.Memory.TryRead(_widget + _clickedOffset, out int clicked) || clicked == -1)
        {
            return;
        }

        CodeWriter.TryWrite(_widget + _clickedOffset, -1);
        if (clicked == -2)
        {
            _picks.Clear();
        }
        else if (clicked >= 0 && clicked < state.Roster.Count)
        {
            string slug = state.Roster[clicked].Slug;
            if (!_picks.Remove(slug) && _picks.Count < state.Size)
            {
                _picks.Add(slug);
                _variants?.SetCurrent(state.Roster[clicked], _picks.Count);   // a new pick is the current one
            }
        }
        else if (clicked is >= VariantClick and < VariantClick + SquadVariants.Slots || clicked is PrevClick or NextClick)
        {
            // SQUAD VARIANTS TEST: a variant chosen for the current pick (the scene follows on Refresh), or a page turned.
            if (clicked is PrevClick or NextClick)
            {
                _variants?.Page(clicked == PrevClick ? -1 : 1);
            }
            else
            {
                _variants?.Choose(clicked - VariantClick);
            }

            return;
        }
        else
        {
            return;
        }

        log.Info($"[SquadPicker] click {clicked}: picks [{string.Join(", ", _picks)}]");
        using var body = new MemoryStream();
        using (var json = new Utf8JsonWriter(body))
        {
            json.WriteStartObject();
            json.WriteStartArray("picks");
            foreach (string pick in _picks)
            {
                json.WriteStringValue(pick);
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        _picksToSave = Encoding.UTF8.GetString(body.ToArray());
    }

    // The cells and cards, again only when the roster or the picks changed.
    private void Refresh(State state)
    {
        string shown = string.Join(",", state.Roster.Select(f => f.Slug)) + "|" + string.Join(",", _picks) + "|" + state.Size + "|" + SquadVariants.ChoicesKey;
        if (shown == _shown)
        {
            return;
        }

        _shown = shown;
        s_squad = _picks.Select(p => state.Roster.FirstOrDefault(f => f.Slug == p)).OfType<Fighter>().ToArray();
        _scene?.OnPicks(s_squad); // SQUAD SCENE TEST
        for (int i = 0; i < Cells; i++)
        {
            if (i < state.Roster.Count)
            {
                var fighter = state.Roster[i];
                SetCell(i, Portrait(fighter), true, _picks.IndexOf(fighter.Slug) + 1);
            }
            else
            {
                SetCell(i, null, false, 0);
            }
        }

    }

    // CharacterData's character-select portrait and collections portrait as soft pointers by path only (the weak part and the
    // sub-path left empty, so they resolve by path): kept per fighter, so each CharacterData is loaded once a session.
    private byte[] Portrait(Fighter fighter)
    {
        Art(fighter);
        return _portraits[fighter.Slug];
    }

    private bool _sceneLookupWarm;
    private int _variantsWarm;

    // The next fighter whose art is not loaded yet, loaded now: true while some are left.
    private bool WarmOne(State state)
    {
        var next = state.Roster.FirstOrDefault(f => !_portraits.ContainsKey(f.Slug));
        if (next == null)
        {
            // The pregame and post-match scenes look their manager up with this; found once here, not in the pregame.
            if (!_sceneLookupWarm)
            {
                _sceneLookupWarm = true;
                Reflection.Find(finder, image, "Actor", "GetComponentByClass");
                Reflection.Find(finder, image, "GameplayStatics", "GetGameMode");
                return true;
            }

            // The variants panel's two library functions, one a tick.
            if (_variantsWarm < SquadVariants.Statics.Length)
            {
                var (cls, fn) = SquadVariants.Statics[_variantsWarm++];
                Reflection.Find(finder, image, cls, fn);
                return true;
            }

            return false;
        }

        Art(next);
        LogOnce("warm", $"[SquadPicker] loading the {state.Roster.Count} fighters' art ahead, one per tick, in the lobby");
        return true;
    }

    private void Art(Fighter fighter)
    {
        if (_portraits.ContainsKey(fighter.Slug))
        {
            return;
        }

        var portrait = new byte[SoftPtrSize];
        var banner = new byte[SoftPtrSize];
        nint character = LoadObject(fighter.AssetPath);
        if (character != 0)
        {
            finder.Memory.TryRead(character + CharacterSelectPortrait + SoftPtrAssetPath, portrait.AsSpan(SoftPtrAssetPath, SoftPtrAssetPathSize));
            finder.Memory.TryRead(character + CollectionsPortrait + SoftPtrAssetPath, banner.AsSpan(SoftPtrAssetPath, SoftPtrAssetPathSize));
            _names[fighter.Slug] = DisplayName(character) ?? fighter.Slug;
        }
        else
        {
            LogOnce("load:" + fighter.Slug, $"[SquadPicker] {fighter.AssetPath} did not load");
        }

        _portraits[fighter.Slug] = portrait;
        _banners[fighter.Slug] = banner;
    }

    private string Name(Fighter fighter) => _names.TryGetValue(fighter.Slug, out var name) ? name : fighter.Slug;

    // UCharacterData::GetRewardDisplayName(): the fighter's name as the game shows it.
    private string? DisplayName(nint character)
    {
        _displayName ??= Reflection.Find(finder, image, "CharacterData", "GetRewardDisplayName");
        if (_displayName?.Signature.Reflected is not { ReturnValueOffset: >= 0 } sig)
        {
            return null;
        }

        Span<byte> parameters = stackalloc byte[Math.Max(sig.ParmsSize, 16)];
        parameters.Clear();
        Reflection.Invoke(_displayName, character, parameters[..sig.ParmsSize]);
        fixed (byte* p = parameters)
        {
            return GameStrings.TryReadFString(finder.Memory, (nint)(p + sig.ReturnValueOffset), out string name) && name.Length > 0 ? name : null;
        }
    }

    // OVS_SetCell(Index, Portrait, Visible, Pick).
    private void SetCell(int index, byte[]? portrait, bool visible, int pick)
    {
        var sig = _setCell!.Signature.Reflected!;
        Span<byte> parameters = stackalloc byte[sig.ParmsSize];
        parameters.Clear();
        foreach (var p in sig.Parameters)
        {
            switch (p.Name.ToLowerInvariant())
            {
                case "index":
                    BitConverter.TryWriteBytes(parameters[p.Offset..], index);
                    break;
                case "portrait":
                    portrait?.AsSpan(0, Math.Min(portrait.Length, p.Size)).CopyTo(parameters[p.Offset..]);
                    break;
                case "visible":
                    parameters[p.Offset] = (byte)(visible ? 1 : 0);
                    break;
                case "pick":
                    BitConverter.TryWriteBytes(parameters[p.Offset..], pick);
                    break;
            }
        }

        Reflection.Invoke(_setCell, _widget, parameters);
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

    private void Hide()
    {
        if (_widget != 0 && finder.IsLive(_widget))
        {
            SetVisibility(Collapsed);
        }
    }

    // As ServerStatusPanel.EnsureWidget: the class loaded once, a widget created and added whenever there is none.
    private bool EnsureWidget(nint worldContext)
    {
        if (_widget != 0 && finder.IsLive(_widget) && InViewport())
        {
            return true;
        }

        _widget = 0;
        _shown = "";
        if (_class == 0 || !finder.IsLive(_class) || ObjectName(_class) != WidgetClassName)
        {
            _class = LoadObject(WidgetClassPath, asClass: true);
            if (_class == 0)
            {
                Fail($"the widget class {WidgetClassPath} did not load (is the Squad test pak installed?)");
                return false;
            }

            _setCell = Reflected("OVS_SetCell");
            // 2026-10-30: the roster's way up, focus; optional (an older pak's widget has none of them).
            _setExit = Reflected("OVS_SetExit");
            _focusGrid = Reflected("OVS_FocusGrid");
            _setVariant = Reflected("OVS_SetVariant");
            _setVariantArrows = Reflected("OVS_SetVariantArrows");
            _clickedOffset = PropertyOffset(_class, "OVS_Clicked");
            _focusedOffset = PropertyOffset(_class, "OVS_Focused");
            _inputTypeOffset = PropertyOffset(_class, "OVS_InputType");
            _cellOffsets.Clear();
            _create = Reflection.Find(finder, image, "WidgetBlueprintLibrary", "Create");
            _addToViewport = Reflection.Find(finder, image, "UserWidget", "AddToViewport");
            _isInViewport = Reflection.Find(finder, image, "Widget", "IsInViewport");
            _setVisibility = Reflection.Find(finder, image, "Widget", "SetVisibility");
            _widgetLibrary = finder.FindDefaultObject(finder.FindClass("WidgetBlueprintLibrary"));
            if (_setCell?.Signature.Reflected == null || _clickedOffset < 0 || _create?.Signature.Reflected == null
                || _addToViewport == null || _isInViewport == null || _setVisibility == null || _widgetLibrary == 0)
            {
                Fail($"missing: OVS_SetCell {_setCell != null}, OVS_Clicked at {_clickedOffset}, engine functions " +
                    $"{_create != null}/{_addToViewport != null}/{_isInViewport != null}/{_setVisibility != null}, library 0x{_widgetLibrary:X}");
                return false;
            }

            log.Info($"[SquadPicker] {_setCell.Signature.Reflected}; OVS_Clicked at +0x{_clickedOffset:X}; "
                + $"OVS_SetExit {_setExit != null}, OVS_FocusGrid {_focusGrid != null}, OVS_Focused at {_focusedOffset}");
        }

        var create = _create!.Signature.Reflected!;
        Span<byte> parameters = stackalloc byte[create.ParmsSize];
        parameters.Clear();
        foreach (var p in create.Parameters)
        {
            if (string.Equals(p.Name, "WorldContextObject", StringComparison.OrdinalIgnoreCase))
            {
                BitConverter.TryWriteBytes(parameters[p.Offset..], (long)worldContext);
            }
            else if (string.Equals(p.Name, "WidgetType", StringComparison.OrdinalIgnoreCase))
            {
                BitConverter.TryWriteBytes(parameters[p.Offset..], (long)_class);
            }
        }

        Reflection.Invoke(_create, _widgetLibrary, parameters);
        _widget = create.ReturnValueOffset >= 0 ? (nint)BitConverter.ToInt64(parameters[create.ReturnValueOffset..]) : 0;
        if (_widget == 0)
        {
            LogOnce("create", "[SquadPicker] WidgetBlueprintLibrary::Create returned no widget (logged once)");
            _class = 0;
            return false;
        }

        CodeWriter.TryWrite(_widget + _clickedOffset, -1);
        Span<byte> z = stackalloc byte[Math.Max(_addToViewport!.Signature.Reflected!.ParmsSize, 4)];
        z.Clear();
        // Above the pregame screen and the server panel (5).
        BitConverter.TryWriteBytes(z, 20);
        Reflection.Invoke(_addToViewport, _widget, z[.._addToViewport.Signature.Reflected.ParmsSize]);
        log.Info("[SquadPicker] picker on screen");
        _variants?.Invalidate();
        _variantsHidden = false;
        return true;
    }

    private GameFunction? Reflected(string functionName)
    {
        nint function = finder.FindFunction(_class, functionName);
        return function == 0 ? null : new GameFunction
        {
            Name = $"{WidgetClassName}::{functionName}",
            Address = function,
            Source = FunctionSource.Reflected,
            Image = image,
            Origin = "loaded class",
            Signature = new FunctionSignature { Reflected = Reflection.Describe(finder.Memory, finder.Names, function, WidgetClassName, functionName, _class) },
        };
    }

    // A class's property by name (the class and its parents): its offset, or -1.
    private int PropertyOffset(nint uclass, string name)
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

    private bool InViewport()
    {
        var sig = _isInViewport?.Signature.Reflected;
        if (sig is not { ReturnValueOffset: >= 0 })
        {
            return false;
        }

        Span<byte> parameters = stackalloc byte[sig.ParmsSize];
        parameters.Clear();
        Reflection.Invoke(_isInViewport!, _widget, parameters);
        return parameters[sig.ReturnValueOffset] != 0;
    }

    private void SetVisibility(byte visibility)
    {
        if (_setVisibility?.Signature.Reflected is not { ParmsSize: >= 1 } sig)
        {
            return;
        }

        Span<byte> parameters = stackalloc byte[sig.ParmsSize];
        parameters.Clear();
        parameters[0] = visibility;
        Reflection.Invoke(_setVisibility, _widget, parameters);
    }

    // An object (or, asClass, a class) by its path, as Blueprints load one: KismetSystemLibrary MakeSoftObjectPath /
    // MakeSoftClassPath, the conversion to a soft reference, LoadAsset_Blocking / LoadClassAsset_Blocking. 0 when it fails.
    private nint LoadObject(string path, bool asClass = false)
    {
        nint library = finder.FindDefaultObject(finder.FindClass("KismetSystemLibrary"));
        var make = Reflection.Find(finder, image, "KismetSystemLibrary", asClass ? "MakeSoftClassPath" : "MakeSoftObjectPath");
        var conv = Reflection.Find(finder, image, "KismetSystemLibrary", asClass ? "Conv_SoftClassPathToSoftClassRef" : "Conv_SoftObjPathToSoftObjRef");
        var load = Reflection.Find(finder, image, "KismetSystemLibrary", asClass ? "LoadClassAsset_Blocking" : "LoadAsset_Blocking");
        if (library == 0 || make?.Signature.Reflected is not { } m || conv?.Signature.Reflected is not { } c || load?.Signature.Reflected is not { } l
            || m.ReturnValueOffset < 0 || c.ReturnValueOffset < 0 || l.ReturnValueOffset < 0)
        {
            return 0;
        }

        var text = FStringOf(path);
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
        return (nint)BitConverter.ToInt64(third[l.ReturnValueOffset..]);
    }

    // UMvsFrontendManager::GetCurrentScreenId(), as ServerStatusPanel reads it.
    private string ScreenId(nint frontend)
    {
        if (frontend == 0)
        {
            return "";
        }

        _screenId ??= Reflection.Find(finder, image, "MvsFrontendManager", "GetCurrentScreenId");
        if (_screenId?.Signature.Reflected is not { ReturnValueOffset: >= 0 } sig)
        {
            return "";
        }

        Span<byte> parameters = stackalloc byte[Math.Max(sig.ParmsSize, 8)];
        parameters.Clear();
        Reflection.Invoke(_screenId, frontend, parameters[..sig.ParmsSize]);
        var name = MemoryMarshal.Read<FName>(parameters[sig.ReturnValueOffset..]);
        return name.Index == 0 ? "" : finder.Names.ToString(name) ?? "";
    }

    private string? ObjectName(nint obj) =>
        ObjectHeader.TryRead(finder.Memory, obj, out var header) ? finder.Names.ToString(header.Name) : null;

    private void Fail(string why)
    {
        _failed = true;
        _onPicker = false;
        log.Warn($"[SquadPicker] off: {why}");
    }

    private void LogOnce(string key, string line)
    {
        lock (_logged)
        {
            if (!_logged.Add(key))
            {
                return;
            }
        }

        log.Info(line);
    }
}
