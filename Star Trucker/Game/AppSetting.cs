#if SELFTESTS
using System.Text;
using UnityEngine.EventSystems;
#endif
using HarmonyLib;
using Il2Cpp;
using Il2CppTMPro;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace SpotifyRadio.Game;

/// <summary>
/// "Radio Music App" in the game's Settings > Audio, right under "Custom Radio Filter" (1.1.0, tracker Notes 65):
/// pick the music app in game instead of editing CaptureApp in MelonPreferences.cfg.
///
/// The row is a copy of the game's own Custom Radio Filter selector (same look, arrows, gamepad left / right and sounds);
/// only its text and its choices are the mod's. The list shows Spotify, the app picked now, every known music app or
/// browser that is running, has played something, or is installed, and any other app playing sound right now or shown in
/// Windows' media controls (see MusicApps; the scan runs in the background when the menu opens and only reads names).
/// A choice applies once it has stayed on one app for a second (or when the screen closes), so arrowing through the list
/// doesn't start a capture of every app passed. The app is saved to CaptureApp.
/// </summary>
internal static class AppSetting
{
    private const string RowName = "Button_Option_Selector [SpotifyRadio Music App]";
    private const string Label = "Radio Music App";
    private const string VanillaLabel = "Custom Radio Filter";
    private const float ApplyAfterSeconds = 1f;   // a choice must stay this long on one app before it is applied
#if SELFTESTS
    public const string CheckKey = "settings-row-label";
    public const string FilterRowKey = "settings-filter-row";
    private const float SettleSeconds = 0.3f;     // the settled judgement: the row has been selected this long (the first look is at once)
    private const float JudgeCooldownSeconds = 2f; // at most one verdict per this long (moving on and off the row quickly)
    private const int FilterRowAfterFrames = 2;    // settings-filter-row: judged this many frames after the screen opened
    private const float FilterRowWaitSeconds = 2f; // ... or, if the screen is not shown yet, at the latest this long after
#endif

    private sealed class Row
    {
        public GameObject Go = null!;
        public AudioScreen Screen = null!;
        public ItemListChooser Chooser = null!;
        public MenuButton Button = null!;
        public List<string> Apps = new();
        public HashSet<string> OldLabels = new(StringComparer.Ordinal);
#if SELFTESTS
        public GameObject Original = null!;
        public bool CheckPending, Judged;
        public float NextJudge, SelectedSince = -1f;
        public IntPtr LastSelected;   // the selected object last frame, and whether it was our row (selection test without
        public bool LastWasOurs;      // IsChildOf while the selection stays put)
        public int Corrections;       // times the game's translation wrote over our label since the screen opened (OwnLabel)
        public bool FilterRowPending; // settings-filter-row waits for its look this screen opening
        public int FilterRowFrame;
        public float FilterRowDeadline;
#endif
    }

    private sealed class ScanResult
    {
        public IntPtr Screen;
        public List<string> Apps = null!;
    }

    private static readonly Dictionary<IntPtr, Row> Rows = new(); // per AudioScreen instance (main menu, pause menu)
    private static bool _pruneDue;
#if SELFTESTS
    private static bool _anyCheckPending;
#endif
    private static volatile ScanResult? _scan;
    private static string? _pendingApp;
    private static float _pendingAt;

    private static bool IsChoiceText(ItemListChooser c, TMP_Text t) =>
        Same(t, c.displayChoice) || Same(t, c.additionalDisplayChoice) || Same(t, c.displayChoice2) ||
        Same(t, c.additionalDisplayChoice2) || t.name.Contains("Item_Label");

    private static bool Same(TMP_Text t, TMP_Text? o) => o != null && o.Pointer == t.Pointer;

    /// <summary>
    /// Every text of our row that names the vanilla setting (its own label, a second label shown while the row is
    /// selected, ...) says "Radio Music App". Found by the old words as well as by object name, so a label the name
    /// filter doesn't know can't keep "Custom Radio Filter".
    /// </summary>
    private static int ApplyLabels(Row row)
    {
        int changed = 0;
        foreach (var t in row.Go.GetComponentsInChildren<TMP_Text>(true))
        {
            if (IsChoiceText(row.Chooser, t)) continue;
            string text = (t.text ?? "").Trim();
            bool byName = t.name.EndsWith("_Label", StringComparison.Ordinal);
            if (!byName && !(text.Length > 0 && row.OldLabels.Contains(text))) continue;
            if (text != Label) { t.text = Label; changed++; }
        }
        return changed;
    }

    /// <summary>
    /// Takes every StringTableLookup off our cloned row (both halves, active or not), disabled first then destroyed at
    /// once, and counts what is left. Only ever called on our clone, never on the game's own row.
    /// </summary>
    private static void StripLookups(GameObject go)
    {
        int found = 0;
        try
        {
            foreach (var l in go.GetComponentsInChildren<StringTableLookup>(true))
            {
                if (l == null) continue;
                found++;
                try { l.enabled = false; } catch { /* destroyed below anyway */ }
                Object.DestroyImmediate(l);
            }
            int left = 0;
            foreach (var l in go.GetComponentsInChildren<StringTableLookup>(true))
            {
                if (l == null) continue;
                left++;
                Object.Destroy(l); // end of frame at the latest, still before the first draw of an inactive half
            }
            Log.Debug($"Audio settings: removed {found} StringTableLookup(s) from the new row{(left > 0 ? $"; {left} survived DestroyImmediate (Destroy queued)" : "")}.");
        }
        catch (Exception e) { Log.Warn("Audio settings: could not remove the row's StringTableLookup: " + e.Message); }
    }

    private static Row? Ensure(AudioScreen screen)
    {
        if (Rows.TryGetValue(screen.Pointer, out var row) && row.Go != null && !row.Go.WasCollected) return row;
        var filter = screen.customRadioFilterMenuButton;
        if (filter == null) { Log.Debug("Audio settings: no Custom Radio Filter row to copy."); return null; }

        var parent = filter.transform.parent;
        var existing = parent.Find(RowName);
        var go = existing != null ? existing.gameObject : Object.Instantiate(filter.gameObject, parent, false);
        go.name = RowName;
        go.transform.SetSiblingIndex(filter.transform.GetSiblingIndex() + 1);
        go.SetActive(true);

        // Own label: the copied StringTableLookup (the game's localisation component: Awake / Apply write its StringId's
        // string-table text into the label's TextMeshProUGUI) would put "Custom Radio Filter" back the first time the
        // inactive "On" half is shown (its Awake runs on first activation). Removed on OUR clone only, before it is drawn.
        StripLookups(go);

        var chooser = go.GetComponentInChildren<ItemListChooser>(true);
        var button = go.GetComponent<MenuButton>();
        if (chooser == null || button == null)
        {
            Object.Destroy(go);
            Log.Warn("Audio settings: the copied row has no selector; music app setting not added.");
            return null;
        }
        row = new Row { Go = go, Screen = screen, Chooser = chooser, Button = button };
#if SELFTESTS
        row.Original = filter.gameObject;
#endif

        // The words the vanilla row shows (in the player's language): its labels, not its choices.
        row.OldLabels.Add(VanillaLabel);
        var origChooser = filter.GetComponentInChildren<ItemListChooser>(true);
        foreach (var t in filter.gameObject.GetComponentsInChildren<TMP_Text>(true))
        {
            if (origChooser != null && IsChoiceText(origChooser, t)) continue;
            string text = (t.text ?? "").Trim();
            if (text.Length > 0) row.OldLabels.Add(text);
        }
        ApplyLabels(row);
        if (Log.Verbose) DumpTexts(row);

        chooser.onChanged = new Action(() => OnChanged(screen.Pointer));
        Rows[screen.Pointer] = row;
        Log.Debug("Audio settings: 'Radio Music App' row added.");
        return row;
    }

    /// <summary>VerboseLog: every text of the new row with its object path and the components on that object.</summary>
    private static void DumpTexts(Row row)
    {
        try
        {
            foreach (var t in row.Go.GetComponentsInChildren<TMP_Text>(true))
            {
                string kinds = string.Join(", ", t.gameObject.GetComponents<Component>().Select(c => c == null ? "?" : c.ToString()));
                Log.Debug($"Audio settings: row text '{HiFiDiagnostics.PathOf(t.transform)}' = '{t.text}' " +
                          $"(active {t.gameObject.activeInHierarchy}{(IsChoiceText(row.Chooser, t) ? ", choice text" : "")}) on [{kinds}]");
            }
        }
        catch (Exception e) { Log.Debug("Audio settings: row text dump failed: " + e.Message); }
    }

    /// <summary>The screen opened: show the list we have at once, fill in the full list when the background scan is done.</summary>
    private static void Refresh(AudioScreen screen)
    {
        var row = Ensure(screen);
        if (row == null) return;
        FlushPending(); // a choice from the last visit is applied before the list is built again
        var mod = SpotifyRadioMod.I;
        string current = Config.AppProcessName;
#if SELFTESTS
        row.CheckPending = Log.Verbose; // selftest settings-row-label: only with VerboseLog on
        _anyCheckPending |= row.CheckPending;
        row.Judged = false;
        row.SelectedSince = -1f;
        row.LastSelected = IntPtr.Zero;
        row.LastWasOurs = false;
        row.Corrections = 0;
        row.FilterRowPending = Log.Verbose; // selftest settings-filter-row: once per opening, VerboseLog only
        row.FilterRowFrame = Time.frameCount + FilterRowAfterFrames;
        row.FilterRowDeadline = Time.unscaledTime + FilterRowWaitSeconds;
        _anyCheckPending |= row.FilterRowPending;
#endif
        PruneRows();
        ApplyLabels(row); // the game may have refreshed the row's texts when the screen opened

        ShowList(row, new List<string>(row.Apps), current);
        Link(screen.customRadioFilterMenuButton, row.Button);

        var ids = mod?.Media.SeenSessionIds ?? Array.Empty<string>();
        var ptr = screen.Pointer;
        System.Threading.Tasks.Task.Run(() =>
        {
            try { _scan = new ScanResult { Screen = ptr, Apps = MusicApps.Available(current, ids) }; }
            catch (Exception e) { Log.Debug("Audio settings: app scan failed: " + e.Message); }
        });
    }

    /// <summary>Puts a list in the chooser, keeping the app that is on show (or waiting to be applied) selected.</summary>
    private static void ShowList(Row row, List<string> apps, string current)
    {
        string keep = _pendingApp ?? current;
        if (!apps.Any(a => a.Equals(keep, StringComparison.OrdinalIgnoreCase))) apps.Insert(0, keep);
        if (!apps.Any(a => a.Equals("Spotify", StringComparison.OrdinalIgnoreCase))) apps.Insert(0, "Spotify");
        row.Apps = apps;
        int idx = Math.Max(0, apps.FindIndex(a => a.Equals(keep, StringComparison.OrdinalIgnoreCase)));
        row.Chooser.SetChoices(MusicApps.UniqueNames(apps));
        row.Chooser.SetCurrentIndexWithoutOnChangedEvent(idx);
        Log.Debug($"Audio settings: music app list = {string.Join(", ", apps)} (current {current}).");
    }

    private static void Link(MenuButton? above, MenuButton ours)
    {
        if (above == null) return;
        try
        {
            var a = above.navigation;
            if (a.mode != Navigation.Mode.Explicit) return; // automatic navigation finds the row by itself
            var below = a.selectOnDown;
            if (below != null && below.Pointer == ours.Pointer) return; // already linked
            var o = ours.navigation;
            o.mode = Navigation.Mode.Explicit;
            o.selectOnUp = above;
            o.selectOnDown = below;
            ours.navigation = o;
            a.selectOnDown = ours;
            above.navigation = a;
            if (below != null)
            {
                var b = below.navigation;
                if (b.selectOnUp != null && b.selectOnUp.Pointer == above.Pointer) { b.selectOnUp = ours; below.navigation = b; }
            }
        }
        catch (Exception e) { Log.Debug("Audio settings: gamepad links not set: " + e.Message); }
    }

    /// <summary>The chooser moved: the player sees the new name at once, the app is only switched after ApplyAfterSeconds.</summary>
    private static void OnChanged(IntPtr screen)
    {
        try
        {
            if (!Rows.TryGetValue(screen, out var row) || row.Apps.Count == 0) return;
            int i = Math.Clamp(row.Chooser.currentIndex, 0, row.Apps.Count - 1);
            string app = row.Apps[i];
            _pendingApp = app.Equals(Config.AppProcessName, StringComparison.OrdinalIgnoreCase) ? null : app; // back on the current app: nothing to do
            _pendingAt = Time.unscaledTime;
        }
        catch (Exception e) { Log.Warn("Music app change failed: " + e.Message); }
    }

    private static void FlushPending()
    {
        var app = _pendingApp;
        if (app == null) return;
        _pendingApp = null;
        try { SpotifyRadioMod.I?.SetMusicApp(app); }
        catch (Exception e) { Log.Warn("Music app change failed: " + e.Message); }
    }

    /// <summary>Call every frame (SpotifyRadioMod.OnUpdate). Costs a few field reads unless a choice or a check is waiting
    /// (a check, test build only: one selection test per frame, VerboseLog only, while the Audio screen is open).</summary>
    public static void Tick()
    {
        if (_pendingApp != null && Time.unscaledTime - _pendingAt >= ApplyAfterSeconds) FlushPending();
        if (_pruneDue) { _pruneDue = false; PruneRows(); }

        var scan = _scan;
        if (scan != null)
        {
            _scan = null;
            if (Rows.TryGetValue(scan.Screen, out var row) && row.Go != null && !row.Go.WasCollected)
                ShowList(row, scan.Apps, Config.AppProcessName);
        }

#if SELFTESTS
        if (_anyCheckPending && Log.Verbose) CheckRows();
#endif
    }

#if SELFTESTS
    // ---------- selftest settings-row-label: what the selected row shows ----------

    /// <summary>
    /// Every frame while a check is pending (VerboseLog only, Audio screen open): is our row selected? A pointer compare per
    /// frame (IsChildOf only when the selection changed), so the first look happens on the first frame the row is seen
    /// selected. The text reads (Judge) run only then and at the settled look.
    /// </summary>
    private static void CheckRows()
    {
        float now = Time.unscaledTime;
        bool still = false;
        foreach (var kv in Rows)
        {
            var r = kv.Value;
            if (r.FilterRowPending)
            {
                if (r.Go == null || r.Go.WasCollected) r.FilterRowPending = false;
                else if (Time.frameCount >= r.FilterRowFrame && r.Screen.gameObject.activeInHierarchy)
                {
                    r.FilterRowPending = false;
                    JudgeFilterRow(r);
                }
                else if (Time.frameCount >= r.FilterRowFrame && now >= r.FilterRowDeadline)
                {
                    // Still hidden (e.g. a fade or another menu on top): what the player sees can't be read, so no verdict.
                    r.FilterRowPending = false;
                    Log.Debug($"SELFTEST {FilterRowKey}: no verdict this opening: Settings > Audio was still not on screen {FilterRowWaitSeconds:0} s after it opened.");
                }
                still |= r.FilterRowPending;
            }
            if (!r.CheckPending) continue;
            if (r.Go == null || r.Go.WasCollected) { r.CheckPending = false; continue; }
            if (!IsSelected(r) || !r.Go.activeInHierarchy)
            {
                r.SelectedSince = -1f;
                r.Judged = false; // deselected: the next selection of the row is judged again
            }
            else if (!r.Judged)
            {
                if (r.SelectedSince < 0f)
                {
                    // First look, on the first frame the row is seen selected (no settle): a vanilla label on show now is a
                    // flash the player saw, so it FAILs even if the settled look is clean.
                    r.SelectedSince = now;
                    if (Judge(r, firstLook: true)) { r.Judged = true; r.NextJudge = now + JudgeCooldownSeconds; }
                }
                else if (now - r.SelectedSince >= SettleSeconds && now >= r.NextJudge)
                {
                    r.Judged = true;
                    r.NextJudge = now + JudgeCooldownSeconds;
                    Judge(r, firstLook: false);
                }
            }
            still |= r.CheckPending;
        }
        _anyCheckPending = still;
    }

    // ---------- selftest settings-filter-row: the game's own Custom Radio Filter row is still there and still its own ----------

    /// <summary>
    /// Once per Audio screen opening, a couple of frames after OnScreenIn (after the game's own OnEnable / label writes):
    /// reads both rows as the player sees them (rendered text). The game's row and ours are two objects under the same parent,
    /// ours right below it. The game decides itself whether its row shows (AudioScreen.OnEnable: active =
    /// AudioManager.IsCustomRadioEnabled()): whenever it is on screen, it must show its own label (as read from it when our row
    /// was first copied, in the player's language) and not ours; if the game's rule says shown, it must be on screen. When the
    /// rule says hidden but the row is on screen, it is no verdict (we never touch that row), never a PASS; when the game hides its
    /// row itself (its custom radio is off), both rows can't be checked: no verdict, never a PASS. Our row must be shown
    /// and say "Radio Music App". VerboseLog only.
    /// </summary>
    private static void JudgeFilterRow(Row r)
    {
        try
        {
            var bad = new List<string>();
            var game = r.Screen.customRadioFilterMenuButton;
            GameObject? gameGo = game != null && !game.WasCollected ? game.gameObject : null;
            bool? gameShows = null;
            try { gameShows = AudioManager.IsCustomRadioEnabled(); } catch { /* reported below */ }

            string gameText = "none";
            if (gameGo == null) bad.Add("the game's Custom Radio Filter row could not be found");
            else
            {
                if (gameGo.Pointer == r.Go.Pointer) bad.Add("the game's row and ours are the same object");
                var gp = gameGo.transform.parent;
                var op = r.Go.transform.parent;
                if (gp == null || op == null || gp.Pointer != op.Pointer) bad.Add("our row is not under the same parent as the game's row");
                else if (r.Go.transform.GetSiblingIndex() != gameGo.transform.GetSiblingIndex() + 1)
                    bad.Add($"our row is at place {r.Go.transform.GetSiblingIndex()} in the list, not right below the game's row (place {gameGo.transform.GetSiblingIndex()})");

                var gameChooser = gameGo.GetComponentInChildren<ItemListChooser>(true);
                gameText = ShownLabels(gameGo, gameChooser, out bool gameVanilla, out bool gameOurs, r.OldLabels);
                if (gameShows == null) bad.Add("the game's own rule for its row (AudioManager.IsCustomRadioEnabled) could not be read");
                else if (gameShows == true && !gameGo.activeInHierarchy)
                    bad.Add("the game shows its Custom Radio Filter row (its custom radio is on), but the row is hidden");
                // Whenever the game's row is on screen (whatever the game's rule says), it must show its own label, not ours.
                if (gameGo.activeInHierarchy)
                {
                    if (!gameVanilla) bad.Add($"the game's row does not show its own label (shown: {gameText})");
                    if (gameOurs) bad.Add($"the game's row says '{Label}' (shown: {gameText})");
                }
            }

            string ourText = ShownLabels(r.Go, r.Chooser, out _, out bool ourLabel, r.OldLabels);
            if (!r.Go.activeInHierarchy) bad.Add("our row is hidden");
            else if (!ourLabel) bad.Add($"our row does not show '{Label}' (shown: {ourText})");

            // The game's rule says hidden but its row is on screen: we never touch that row, so this is no verdict, not a PASS.
            bool disagree = gameShows == false && gameGo != null && gameGo.activeInHierarchy;
            // The game hides its own row (its rule says so and it is off screen): only our row can be seen, so both rows can't be checked.
            bool hiddenByGame = gameShows == false && gameGo != null && !gameGo.activeInHierarchy;
            if (bad.Count == 0 && disagree)
                Log.Info($"Settings filter row check ({FilterRowKey}): Settings > Audio opened: no verdict: the game's own rule (AudioManager.IsCustomRadioEnabled) " +
                         $"says its Custom Radio Filter row is hidden (its custom radio is off), but the row is on screen with its own label {gameText}; " +
                         $"our row right below it shows {ourText}. Open Settings > Audio again.");
            else if (bad.Count == 0 && hiddenByGame)
                Log.Info($"Settings filter row check ({FilterRowKey}): Settings > Audio opened: no verdict: the game hides its own Custom Radio Filter row " +
                         $"itself because its custom radio is off, so both rows can't be checked; our row shows {ourText}.");
            else if (bad.Count == 0)
                Log.Info($"SELFTEST PASS {FilterRowKey}: Settings > Audio opened: the game's own row shows its label {gameText}, and our own row " +
                         $"right below it shows {ourText}; two separate rows.");
            else
                Log.Warn($"SELFTEST FAIL {FilterRowKey}: Settings > Audio opened: {string.Join("; ", bad)}. Game's row: {gameText}" +
                         $"{(gameGo != null ? $" (shown {gameGo.activeInHierarchy})" : "")}; our row: {ourText} (shown {r.Go.activeInHierarchy}).");
        }
        catch (Exception e) { Log.Warn($"SELFTEST FAIL {FilterRowKey}: could not read the Audio screen's rows: {e.Message}"); }
    }

    /// <summary>
    /// The label texts a row shows (rendered, not its choice texts), quoted for log lines. <paramref name="vanilla"/>: one of them
    /// is the vanilla row's own label (<paramref name="oldLabels"/>); <paramref name="ours"/>: one says "Radio Music App".
    /// </summary>
    private static string ShownLabels(GameObject go, ItemListChooser? chooser, out bool vanilla, out bool ours, HashSet<string> oldLabels)
    {
        vanilla = ours = false;
        var shown = new StringBuilder();
        foreach (var t in go.GetComponentsInChildren<TMP_Text>(true))
        {
            if (chooser != null && IsChoiceText(chooser, t)) continue;
            if (!t.enabled || !t.gameObject.activeInHierarchy) continue;
            string s = (t.GetParsedText() ?? "").Trim();
            if (s.Length == 0) continue;
            if (shown.Length > 0) shown.Append(", ");
            shown.Append('\'').Append(s).Append('\'');
            if (s.Contains(Label, StringComparison.Ordinal)) ours = true;
            else if (oldLabels.Contains(s)) vanilla = true;
        }
        return shown.Length > 0 ? shown.ToString() : "no label text";
    }

    private static bool IsSelected(Row r)
    {
        var es = EventSystem.current;
        if (es == null) return false;
        var sel = es.currentSelectedGameObject;
        IntPtr ptr = sel != null ? sel.Pointer : IntPtr.Zero;
        if (ptr == r.LastSelected) return r.LastWasOurs;
        r.LastSelected = ptr;
        r.LastWasOurs = sel != null && (ptr == r.Go.Pointer || sel.transform.IsChildOf(r.Go.transform));
        return r.LastWasOurs;
    }

    /// <summary>
    /// Reads what the selected row shows (rendered text) and says PASS / FAIL (STANDARDS 1). The first look (the first frame
    /// the row is seen selected) only FAILs: on a vanilla label in any text of the row (shown or hidden) or in visible text
    /// elsewhere on the menu; else it stays quiet and the settled look gives the verdict. The PASS line also counts the times
    /// the game's translation wrote the vanilla name over our label since the screen opened (OwnLabel). True when a verdict was logged.
    /// </summary>
    private static bool Judge(Row r, bool firstLook)
    {
        try
        {
            var all = new StringBuilder();
            bool shows = false;
            string? oldHit = null;
            int n = 0;
            foreach (var t in r.Go.GetComponentsInChildren<TMP_Text>(true))
            {
                n++;
                string s = t.GetParsedText() ?? "";
                bool visible = t.enabled && t.gameObject.activeInHierarchy;
                all.Append($"'{s}' at {HiFiDiagnostics.PathOf(t.transform)}{(visible ? "" : " (hidden)")}; ");
                if (IsChoiceText(r.Chooser, t)) continue;
                if (visible && s.Contains(Label, StringComparison.Ordinal)) shows = true;
                foreach (var old in r.OldLabels)
                    if (s.Contains(old, StringComparison.Ordinal)) { oldHit ??= $"'{s}' at {HiFiDiagnostics.PathOf(t.transform)}{(visible ? "" : " (hidden)")}"; break; }
            }

            // Visible text outside both rows that names the vanilla setting while OUR row is selected (a description of the
            // selected row, a tooltip or footer elsewhere on the menu canvas?): the player sees it, so it fails the check too.
            // Searched from the root canvas, not just the Audio screen (VerboseLog only, at most once per JudgeCooldownSeconds).
            string? otherHit = null;
            Canvas? canvas = r.Screen.GetComponentInParent<Canvas>();
            Component searchRoot = canvas != null && canvas.rootCanvas != null ? canvas.rootCanvas : r.Screen;
            foreach (var t in searchRoot.GetComponentsInChildren<TMP_Text>(false))
            {
                if (t.transform.IsChildOf(r.Go.transform) || t.transform.IsChildOf(r.Original.transform)) continue;
                if (!t.enabled || !t.gameObject.activeInHierarchy) continue;
                string s = t.GetParsedText() ?? "";
                if (s.Contains(VanillaLabel, StringComparison.Ordinal)) { otherHit = $"'{s}' at {HiFiDiagnostics.PathOf(t.transform)}"; break; }
            }

            if (firstLook && oldHit == null && otherHit == null) return false; // no flash; the settled look judges the rest
            if (shows && oldHit == null && otherHit == null)
            {
                string guard = r.Corrections == 0
                    ? "the game's translation did not write the vanilla name on our row since the screen opened"
                    : $"the game's translation wrote the vanilla name on our row {r.Corrections} time{(r.Corrections == 1 ? "" : "s")} since the screen opened; " +
                      "each time it was replaced in the same call, before the frame was drawn";
                Log.Info($"SELFTEST PASS {CheckKey}: {SettleSeconds:F1} s after it was selected the row shows '{Label}', and neither then nor on the first " +
                         $"frame it was seen selected did any of its {n} texts (shown or hidden) or any visible text elsewhere on the menu say " +
                         $"'{VanillaLabel}'; {guard}.");
                return true;
            }
            string when = firstLook ? "the moment it was selected (a flash of the vanilla name)" : $"{SettleSeconds:F1} s after it was selected";
            Log.Warn($"SELFTEST FAIL {CheckKey}: {when}, the selected row {(shows ? "shows" : "does not show")} '{Label}'" +
                     $"{(oldHit != null ? $" and still shows the vanilla label {oldHit}" : "")}" +
                     $"{(otherHit != null ? $"; while it is selected, other screen text shows the vanilla label: {otherHit}" : "")}. Texts: {all}");
            if (ApplyLabels(r) > 0) Log.Debug("Audio settings: re-applied the row's label.");
            return true;
        }
        catch (Exception e) { Log.Warn($"SELFTEST FAIL {CheckKey}: could not read the row's texts: {e.Message}"); return true; }
    }
#endif

    /// <summary>
    /// The game's translation component (StringTableLookup) writes its string-table text into a label in Awake (first time
    /// the object is shown) and in Apply. On OUR row's labels that text is the vanilla "Custom Radio Filter": it is put back
    /// to "Radio Music App" in the same call, before the frame is drawn, so the row never shows the vanilla name (row 47).
    /// Covers the copy StripLookups could not remove (the 1.1.0 test build's log still listed it after its destroy).
    /// Runs for every StringTableLookup in the game, so it returns at once while there is no row, and tests the known rows
    /// with IsChildOf (no names read, no strings made). A lookup on a row not registered yet (the row's active half wakes
    /// DURING Object.Instantiate in Ensure, before the row is in Rows) is not seen here: Ensure strips the lookups and runs
    /// ApplyLabels right after the copy, before the row is ever drawn.
    /// </summary>
    private static void OwnLabel(StringTableLookup lookup)
    {
        try
        {
            if (Rows.Count == 0 || lookup == null) return;
            var t = lookup.tmPro;
            if (t == null) return;
            var row = OurRow(lookup.transform);
            if (row == null) return;
            string before = t.text ?? "";
            if (before == Label) return;
            t.text = Label;
#if SELFTESTS
            row.Corrections++;
#endif
            Log.Debug($"Audio settings: the game's translation set '{before}' on our row ({HiFiDiagnostics.PathOf(t.transform)}); set back to '{Label}' before it was drawn.");
        }
        catch (Exception e) { Log.Debug("Audio settings: label guard failed: " + e.Message); }
    }

    /// <summary>The live row <paramref name="t"/> belongs to, or null. Rows whose screen is gone are pruned here too.</summary>
    private static Row? OurRow(Transform t)
    {
        bool dead = false;
        Row? hit = null;
        foreach (var row in Rows.Values)
        {
            if (row.Go == null || row.Go.WasCollected) { dead = true; continue; }
            if (hit == null && t.IsChildOf(row.Go.transform)) hit = row;
        }
        if (dead) _pruneDue = true; // pruned in Tick, never while Rows is being walked
        return hit;
    }

    /// <summary>Drops rows whose object is gone (a menu screen that was destroyed), so the per-lookup test stops early.</summary>
    private static void PruneRows()
    {
        List<IntPtr>? gone = null;
        foreach (var kv in Rows)
            if (kv.Value.Go == null || kv.Value.Go.WasCollected) (gone ??= new List<IntPtr>()).Add(kv.Key);
        if (gone == null) return;
        foreach (var k in gone) Rows.Remove(k);
        Log.Debug($"Audio settings: forgot {gone.Count} row(s) of a menu screen that no longer exists.");
    }

    [HarmonyPatch(typeof(StringTableLookup), nameof(StringTableLookup.Awake))]
    internal static class StringTableLookup_Awake
    {
        private static void Postfix(StringTableLookup __instance) => OwnLabel(__instance);
    }

    [HarmonyPatch(typeof(StringTableLookup), nameof(StringTableLookup.Apply))]
    internal static class StringTableLookup_Apply
    {
        private static void Postfix(StringTableLookup __instance) => OwnLabel(__instance);
    }

    [HarmonyPatch(typeof(AudioScreen), nameof(AudioScreen.OnScreenIn))]
    internal static class AudioScreen_OnScreenIn
    {
        private static void Postfix(AudioScreen __instance)
        {
            try { Refresh(__instance); }
            catch (Exception e) { Log.Warn("Audio settings: music app row failed: " + e.Message); }
        }
    }

    /// <summary>The screen closes: a choice still waiting is applied now, and this visit's check (test build) ends.</summary>
    [HarmonyPatch(typeof(AudioScreen), nameof(AudioScreen.OnDisable))]
    internal static class AudioScreen_OnDisable
    {
        private static void Postfix(AudioScreen __instance)
        {
            try
            {
#if SELFTESTS
                if (Rows.TryGetValue(__instance.Pointer, out var row)) row.CheckPending = row.FilterRowPending = false;
#endif
                FlushPending();
            }
            catch (Exception e) { Log.Warn("Audio settings: closing the screen failed: " + e.Message); }
        }
    }
}
