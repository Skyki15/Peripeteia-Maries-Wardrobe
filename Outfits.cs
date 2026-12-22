using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace MariesWardrobe;

/// <summary>
/// Marie's outfits, as the game keeps them. playerSkins.playModelList has one entry per outfit: a name, its third and
/// first person models (GameObjects), their renderers and materials. The game shows outfit MarieVersion by turning its
/// models on and every other outfit's models off (setMeshes), does the same on the other copies of Marie in the level
/// (setGlobalMeshes), and sets the worn outfit's renderers up for first or third person (setFirstThirdPerson).
/// </summary>
internal static class Outfits
{
    private static string _warnedName;
    private static bool _applyingFromMenu;
    private static int _frame;

    // The camera's own first person lists (Sneaky's coat, hair, face, hairpins, arms): the game handles those itself.
    private static readonly IntPtr[] ListsFor = new IntPtr[7]; // the camera, its coat and its five lists, as last read
    private static readonly IntPtr[] ListsNow = new IntPtr[7];
    private static readonly HashSet<IntPtr> CameraHandled = new();
    private static readonly HashSet<string> LoggedViews = new();

    /// <summary>
    /// How Marie looks in third person: for the objects right under her mesh root and under her head, whether each is
    /// switched on and its renderer shows. Recorded while she's seen in third person, for the menu's preview copy
    /// (in first person the game hides or shadow-only's her body, hair and face).
    /// </summary>
    internal static readonly Dictionary<string, (bool active, bool visible)> ThirdPersonLook = new();
    internal static IntPtr ThirdPersonLookFor;

    /// <summary>
    /// Where her head sits in third person. In first person the game pushes it forward every frame (PlayerMovement.Update
    /// sets mariesHead.localPosition to (0, 0.12, z)), so the camera doesn't see inside it; in third person it's
    /// (0, 0.12, 0).
    /// </summary>
    internal static Vector3? HeadThirdPerson;
    internal static readonly Vector3 HeadThirdPersonDefault = new(0f, 0.12f, 0f);

    /// <summary>The player's outfit component, or null outside a level.</summary>
    internal static playerSkins Current()
    {
        var hub = GameObjects.Instance;
        if (!Util.Alive(hub)) return null;
        var ps = hub.playerSkins;
        return Util.Alive(ps) ? ps : null;
    }

    internal static int Count(playerSkins ps)
    {
        var list = ps.playModelList;
        return list is null ? 0 : list.Length;
    }

    internal static string NameOf(playerSkins ps, int i)
    {
        try
        {
            var list = ps.playModelList;
            if (list is null || i < 0 || i >= list.Length) return "";
            return list[i].name ?? "";
        }
        catch { return ""; }
    }

    internal static int IndexOf(playerSkins ps, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return -1;
        name = name.Trim();
        int n = Count(ps);
        for (int i = 0; i < n; i++)
            if (string.Equals(NameOf(ps, i).Trim(), name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>The object all of Marie's body and outfit meshes hang under (GameObjects/Player/UpperMesh).</summary>
    internal static Transform MeshRoot(playerSkins ps)
    {
        var t = ps.lightControllerPlayerMesh;
        if (Util.Alive(t)) return t;
        var hub = GameObjects.Instance;
        if (Util.Alive(hub) && Util.Alive(hub.playerMesh)) return hub.playerMesh;
        try
        {
            var m = ps.playModelList[0].thirdPersonModels;
            if (m is not null && m.Length > 0 && Util.Alive(m[0])) return m[0].transform.parent;
        }
        catch { }
        return null;
    }

    /// <summary>The animator the game drives Marie with.</summary>
    internal static Animator PlayerAnimator()
    {
        var hub = GameObjects.Instance;
        var pm = Util.Alive(hub) ? hub.playerMovement : null;
        var ik = Util.Alive(pm) ? pm.IK : null;
        var a = Util.Alive(ik) ? ik.animator : null;
        return Util.Alive(a) ? a : null;
    }

    // ------------------------------------------------------------------ switching

    /// <summary>
    /// Whether the camera is inside her head right now (first person, not a conversation, photo mode or cutscene
    /// camera - those look at her from outside, and the game puts her head back for them too), or null outside a level.
    /// </summary>
    internal static bool? FirstPersonView()
    {
        var hub = GameObjects.Instance;
        var cam = Util.Alive(hub) ? hub.CameraPivot : null;
        if (!Util.Alive(cam)) return null;
        return cam.isInFirstPerson && !cam.convo && !cam.photoMode && !cam.CinematicCamera;
    }

    private static int _menuCheckedAt = -1000;
    private static bool _onMainMenu, _menuLogged;
    private static string _menuWhy = "";

    /// <summary>
    /// Whether the game shows its main menu: the menu scene has a hidden Marie of its own (in first person). Nothing of
    /// ours may show on her there (outfits, first person pieces, model parts). Looked up at most every 30 frames
    /// unless <paramref name="fresh"/>.
    /// The menu scene's SaveHandler has onMainMenuScene ticked in the scene itself (no game code writes it), and the
    /// scene is called "main menu" (the game's own autosave checks both); PlayerMovement.onMainMenu is only set a
    /// little after Marie starts (playerSkins.onStart saw it still off), so it's the last resort.
    /// </summary>
    internal static bool OnMainMenu(bool fresh = false)
    {
        int now = Time.frameCount;
        if (!fresh && now - _menuCheckedAt < 30 && now >= _menuCheckedAt) return _onMainMenu;
        _menuCheckedAt = now;
        string why = null;
        try
        {
            foreach (var sh in UnityEngine.Object.FindObjectsOfType<SaveHandler>())
                if (Util.Alive(sh) && sh.onMainMenuScene) { why = "the save handler's main menu setting"; break; }
        }
        catch { }
        if (why is null)
        {
            try
            {
                var ps = Current();
                if (ps is not null && IsMenuScene(ps.gameObject.scene.name)) why = "her scene's name";
                else if (IsMenuScene(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name)) why = "the active scene's name";
            }
            catch { }
        }
        if (why is null)
        {
            try
            {
                foreach (var pm in UnityEngine.Object.FindObjectsOfType<PlayerMovement>())
                    if (Util.Alive(pm) && pm.onMainMenu) { why = "the player's main menu flag"; break; }
            }
            catch { }
        }
        _menuWhy = why ?? "";
        return _onMainMenu = why is not null;
    }

    private static bool IsMenuScene(string name) => string.Equals(name?.Trim(), "main menu", StringComparison.OrdinalIgnoreCase);

    /// <summary>The scene she's in, for the log.</summary>
    private static string SceneOf(playerSkins ps)
    {
        try
        {
            string own = ps.gameObject.scene.name, active = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            return own == active ? $"'{own}'" : $"'{own}', active '{active}'";
        }
        catch { return "?"; }
    }

    /// <summary>
    /// Puts outfit <paramref name="index"/> on, the way the game does (setMeshes, setGlobalMeshes), and sets it up
    /// for the view she's in (the hidden cheat skips that, which leaves her outfit in front of the camera in first
    /// person).
    /// </summary>
    internal static void Apply(playerSkins ps, int index, bool fromMenu)
    {
        ps.MarieVersion = index;
        ps.setMeshes();
        GlobalMeshes(ps);
        ps.switchVersion = index;
        if (fromMenu && FirstPersonView() is bool fp) ps.setFirstThirdPerson(fp);
        KeepViewRight(ps);
    }

    /// <summary>
    /// The game's setGlobalMeshes (dresses the other copies of Marie in the level), without the copies that are gone:
    /// in some levels (karabash) playerPrefabs holds a destroyed one, and the game's loop throws on it, which stopped
    /// the rest of the outfit change. Dead entries are left out for the call and put back after it.
    /// </summary>
    private static void GlobalMeshes(playerSkins ps)
    {
        var list = ps.playerPrefabs;
        if (list is null) return;
        var dead = new List<(int, Transform)>();
        for (int i = list.Count - 1; i >= 0; i--)
            if (list[i] == null)
            {
                dead.Add((i, list[i]));
                list.RemoveAt(i);
            }
        if (dead.Count > 0 && _deadWarned++ == 0)
            Plugin.L.LogInfo($"{dead.Count} of the level's other copies of Marie are gone; they are skipped when her outfit changes.");
        try { ps.setGlobalMeshes(); }
        catch (Exception e) { Util.Warn("other copies of Marie", e); }
        finally
        {
            for (int k = dead.Count - 1; k >= 0; k--) list.Insert(dead[k].Item1, dead[k].Item2);
        }
    }
    private static int _deadWarned;

    /// <summary>
    /// The worn outfit set up for the view: in first person shadow-only (it still casts her shadow, but doesn't sit in
    /// front of the camera), in third person seen, as the game's setFirstThirdPerson does it. The game only does that
    /// while she holds something, so with empty hands every outfit but Sneaky (whose coat the camera hides through its
    /// own lists) stayed in front of the camera. The parts on the camera's own lists are left to the game.
    /// Pieces that sit wholly below her chest (skirts, boots, shin guards, belt pouches) stay seen in first person, so
    /// looking down shows the outfit's legs rather than her bare ones (only Sneaky has first person models of its own).
    /// </summary>
    internal static void KeepViewRight(playerSkins ps)
    {
        if (FirstPersonView() is not bool fp) return;
        int i = ps.MarieVersion;
        if (i < 0 || i >= Count(ps)) return;
        Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Renderer> rs;
        try { rs = ps.playModelList[i].thirdPersonRenderers; }
        catch { return; }
        if (rs is null) return;
        RefreshCameraLists();
        if (fp) FirstPerson.Ensure(ps);
        int changed = 0;
        for (int k = 0; k < rs.Length; k++)
        {
            var r = rs[k];
            if (!Util.Alive(r) || CameraHandled.Contains(r.Pointer)) continue;
            // With first person pieces of its own the whole piece stays shadow-only (the pieces show instead);
            // without, the pieces below the chest stay seen.
            bool hide = fp && (FirstPerson.Has(r) || !LowerPiece(ps, i, r));
            bool hidden = r.shadowCastingMode == ShadowCastingMode.ShadowsOnly;
            if (hidden == hide) continue;
            r.shadowCastingMode = hide ? ShadowCastingMode.ShadowsOnly : ShadowCastingMode.TwoSided;
            changed++;
        }
        if (changed > 0)
        {
            if (LoggedViews.Add($"{ps.Pointer}:{i}:{fp}"))
            {
                var parts = new List<string>();
                for (int k = 0; k < rs.Length; k++)
                {
                    var r = rs[k];
                    if (Util.Alive(r))
                        parts.Add($"{r.name} ({r.shadowCastingMode}{(r.enabled ? "" : ", off")}{(r.gameObject.activeInHierarchy ? "" : ", hidden")}" +
                                  $"{(CameraHandled.Contains(r.Pointer) ? ", the camera's" : "")})");
                }
                Plugin.L.LogInfo($"'{NameOf(ps, i)}' set up for {(fp ? "first" : "third")} person: {string.Join(", ", parts)}.");
            }
        }
        KeepExtrasRight(ps, i, fp);
        FirstPerson.Show(ps, fp);
        Models.KeepView(fp);
    }

    // ------------------------------------------------------------------ parts the game turns on by name

    private static IntPtr _extrasFor;
    private static int _extrasOutfit = -1;
    private static readonly List<Renderer> Extras = new();
    private static readonly Dictionary<IntPtr, (Renderer r, ShadowCastingMode mode)> ExtrasHidden = new();
    private static readonly List<IntPtr> ToRestore = new();
    private static readonly HashSet<int> LoggedExtras = new();

    /// <summary>
    /// Parts that aren't any outfit's, but that the game turns on with the worn one: its outfit switch
    /// (setGlobalMeshes) turns on every part under her mesh root and her head whose name CONTAINS one of the outfit's
    /// model names - "JacketRolledUpSleeve" with Balanced's "Jacket", "Maid_Marie_Short_Sleeve" with Maid's
    /// "Maid_Marie". They sit inside the worn outfit (JacketRolledUpSleeve is a second jacket with short sleeves,
    /// whose rolled cuffs stuck out of Balanced's sleeves), so they're kept shadow-only in both views.
    /// </summary>
    private static List<Renderer> WornExtras(playerSkins ps, int worn)
    {
        var root = MeshRoot(ps);
        if (root is null)
        {
            Extras.Clear();
            return Extras;
        }
        if (_extrasFor == root.Pointer && _extrasOutfit == worn) return Extras;
        _extrasFor = root.Pointer;
        _extrasOutfit = worn;
        Extras.Clear();
        var names = new List<string>();
        var models = new HashSet<IntPtr>();
        int n = Count(ps);
        for (int k = 0; k < n; k++)
        {
            try
            {
                var m = ps.playModelList[k];
                foreach (var arr in new[] { m.thirdPersonModels, m.firstPersonModels })
                    if (arr is not null)
                        for (int j = 0; j < arr.Length; j++)
                        {
                            if (!Util.Alive(arr[j])) continue;
                            models.Add(arr[j].transform.Pointer);
                            if (k == worn && !string.IsNullOrEmpty(arr[j].name)) names.Add(arr[j].name);
                        }
            }
            catch { }
        }
        var targets = new List<Transform>();
        for (int c = 0; c < root.childCount; c++) targets.Add(root.GetChild(c));
        var head = Util.FindDeep(root, "Marie_Head");
        if (head is not null)
            for (int c = 0; c < head.childCount; c++) targets.Add(head.GetChild(c));
        var found = new List<string>();
        foreach (var t in targets)
        {
            if (models.Contains(t.Pointer) || !names.Any(x => t.name.Contains(x))) continue;
            bool any = false;
            foreach (var r in t.GetComponentsInChildren<Renderer>(true))
                if (Util.Alive(r) && !CameraHandled.Contains(r.Pointer))
                {
                    Extras.Add(r);
                    any = true;
                }
            if (any) found.Add(t.name);
        }
        if (found.Count > 0 && LoggedExtras.Add(worn))
            Plugin.L.LogInfo($"'{NameOf(ps, worn)}': the game also turns on {string.Join(", ", found)} (its name contains a model name); " +
                             "kept hidden (shadow-only).");
        return Extras;
    }

    private static void KeepExtrasRight(playerSkins ps, int worn, bool fp)
    {
        var extras = WornExtras(ps, worn);
        // Put back what was hidden and isn't worn now.
        if (ExtrasHidden.Count > 0)
        {
            ToRestore.Clear();
            foreach (var kv in ExtrasHidden)
            {
                bool keep = extras.Any(e => Util.Alive(e) && e.Pointer == kv.Key);
                if (!keep) ToRestore.Add(kv.Key);
            }
            foreach (var key in ToRestore)
            {
                var (r, mode) = ExtrasHidden[key];
                if (Util.Alive(r)) r.shadowCastingMode = mode;
                ExtrasHidden.Remove(key);
            }
        }
        foreach (var r in extras)
        {
            if (!Util.Alive(r)) continue;
            if (!ExtrasHidden.ContainsKey(r.Pointer)) ExtrasHidden[r.Pointer] = (r, r.shadowCastingMode);
            if (r.shadowCastingMode != ShadowCastingMode.ShadowsOnly) r.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
        }
    }

    /// <summary>The renderers the camera code shows and hides itself in first person (Sneaky's coat, hair, face, arms).</summary>
    internal static HashSet<IntPtr> CameraHandledRenderers()
    {
        RefreshCameraLists();
        return CameraHandled;
    }

    private static readonly Dictionary<IntPtr, bool> Lower = new();
    private static readonly HashSet<int> LoggedLower = new();

    /// <summary>
    /// True if the piece sits wholly below her chest: its top under the hips plus 45% of the way up to the neck.
    /// Measured once per piece while she stands upright (the answer is kept).
    /// </summary>
    private static bool LowerPiece(playerSkins ps, int outfit, Renderer r)
    {
        if (Lower.TryGetValue(r.Pointer, out bool known)) return known;
        Classify(ps, outfit);
        return Lower.TryGetValue(r.Pointer, out known) && known;
    }

    /// <summary>Measures every piece of the outfit at once (when she stands upright), and logs the ones kept.</summary>
    private static void Classify(playerSkins ps, int outfit)
    {
        var anim = PlayerAnimator();
        if (anim is null || !anim.isHuman || anim.transform.up.y < 0.9f) return; // not upright now: ask again later
        var hips = anim.GetBoneTransform(HumanBodyBones.Hips);
        var neck = anim.GetBoneTransform(HumanBodyBones.Neck);
        if (!Util.Alive(neck)) neck = anim.GetBoneTransform(HumanBodyBones.Head);
        if (!Util.Alive(hips) || !Util.Alive(neck)) return;
        float hy = hips.position.y, ny = neck.position.y;
        if (ny - hy < 0.1f) return; // lying down, rolling: ask again later
        float line = hy + 0.45f * (ny - hy);
        Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Renderer> all;
        try { all = ps.playModelList[outfit].thirdPersonRenderers; }
        catch { return; }
        if (all is null) return;
        var kept = new List<string>();
        for (int k = 0; k < all.Length; k++)
        {
            var r = all[k];
            if (!Util.Alive(r) || !r.gameObject.activeInHierarchy) continue;
            var b = r.bounds;
            if (b.size.sqrMagnitude < 1e-6f) continue;
            bool lower = b.max.y <= line;
            Lower[r.Pointer] = lower;
            if (lower) kept.Add(r.name);
        }
        if (LoggedLower.Add(outfit))
            Plugin.L.LogInfo($"'{NameOf(ps, outfit)}': in first person {(kept.Count > 0 ? $"these stay seen (below the chest): {string.Join(", ", kept)}" : "nothing sits below the chest")}.");
    }

    /// <summary>
    /// Reads the camera's lists again when they changed. After she dies and respawns the camera is the same one, but the
    /// game gives it the new Marie's parts (playerSkins.SetGameObjectPrefabRendererDependancies), so the lists
    /// themselves are compared, not only the camera. With the old Marie's parts still in here, Sneaky's coat looked
    /// like one the camera doesn't handle and got first person pieces too: a second coat over the game's own.
    /// </summary>
    private static void RefreshCameraLists()
    {
        var hub = GameObjects.Instance;
        var cam = Util.Alive(hub) ? hub.CameraPivot : null;
        if (!Util.Alive(cam)) return;
        ListsNow[0] = cam.Pointer;
        ListsNow[1] = cam.FullCoat?.Pointer ?? IntPtr.Zero;
        ListsNow[2] = cam.onlyTPParts?.Pointer ?? IntPtr.Zero;
        ListsNow[3] = cam.hideElements?.Pointer ?? IntPtr.Zero;
        ListsNow[4] = cam.rotationHideparts?.Pointer ?? IntPtr.Zero;
        ListsNow[5] = cam.armParts?.Pointer ?? IntPtr.Zero;
        ListsNow[6] = cam.coatParts?.Pointer ?? IntPtr.Zero;
        if (ListsNow.AsSpan().SequenceEqual(ListsFor)) return;
        bool respawn = ListsFor[0] == ListsNow[0];
        ListsNow.CopyTo(ListsFor, 0);
        _extrasFor = IntPtr.Zero; // they leave out the camera's parts: look them up again
        CameraHandled.Clear();
        void Add(Renderer r)
        {
            if (Util.Alive(r)) CameraHandled.Add(r.Pointer);
        }
        try
        {
            Add(cam.FullCoat);
            foreach (var list in new[] { cam.onlyTPParts, cam.hideElements, cam.rotationHideparts, cam.armParts })
                if (list is not null)
                    for (int k = 0; k < list.Length; k++) Add(list[k]);
            var coat = cam.coatParts;
            if (coat is not null)
                for (int k = 0; k < coat.Length; k++)
                    if (Util.Alive(coat[k]))
                        foreach (var r in coat[k].GetComponentsInChildren<Renderer>(true)) Add(r);
        }
        catch (Exception e) { Util.Warn("camera-lists", e); }
        if (respawn) Plugin.L.LogInfo($"The camera got a new Marie's parts (she respawned): {CameraHandled.Count} parts are the game's to show and hide.");
    }

    /// <summary>Remembers what she wears (the menu), without putting it on again from the setting's change.</summary>
    internal static void Remember(string name)
    {
        _applyingFromMenu = true;
        try { Plugin.Outfit.Value = name; }
        finally { _applyingFromMenu = false; }
    }

    /// <summary>Puts the remembered outfit or skin on, if there is one and she isn't wearing it.</summary>
    internal static void ApplyRemembered(playerSkins ps, string why)
    {
        if (!Util.Alive(ps)) return;
        string name = Plugin.Outfit.Value?.Trim();
        if (string.IsNullOrEmpty(name)) return;
        var look = Skins.Find(ps, name);
        if (look is null)
        {
            if (_warnedName != name)
            {
                _warnedName = name;
                Plugin.L.LogWarning($"The remembered outfit '{name}' isn't one of Marie's outfits or skins here " +
                                    $"({string.Join(", ", Skins.Looks(ps).Select(l => l.Name))}).");
            }
            return;
        }
        if (Skins.IsWorn(ps, look)) return;
        Skins.Put(ps, look, false);
        Plugin.L.LogInfo($"Marie wears '{look.Name}' again ({why}).");
    }

    internal static void OnPlayerStart(playerSkins ps)
    {
        // The main menu is the intro's set, with a copy of Marie whose clothes are off until the intro plays. Putting an
        // outfit on goes through the game's setGlobalMeshes, which dresses every copy of her - that one too, floating
        // in front of the menu camera. So on the main menu her outfit stays as the game has it.
        if (OnMainMenu(fresh: true))
        {
            if (!_menuLogged)
            {
                _menuLogged = true;
                Plugin.L.LogInfo($"Main menu (scene {SceneOf(ps)}, seen by {_menuWhy}): her outfit is left as the game has it " +
                                 "(it's put on when a level starts).");
            }
            return;
        }
        ApplyRemembered(ps, $"level start, scene {SceneOf(ps)}");
        Keys.Check();
    }

    internal static void OnSettingChanged()
    {
        if (_applyingFromMenu) return;
        var ps = Current();
        if (ps is not null && !OnMainMenu(fresh: true)) ApplyRemembered(ps, "setting changed");
    }

    // ------------------------------------------------------------------ the third person look (for the preview)

    public static void Tick()
    {
        _frame++;
        if (_frame % 5 == 0)
        {
            var worn = Current();
            if (worn is not null) KeepViewRight(worn);
        }
        if (_frame % 20 != 0) return;
        try { Skins.KeepCameraLists(); }
        catch (Exception e) { Util.Warn("skin-camera", e); }
        if (Blocker.Open) return;
        var ps = Current();
        if (ps is null) return;
        var hub = GameObjects.Instance;
        var cam = Util.Alive(hub) ? hub.CameraPivot : null;
        if (!Util.Alive(cam) || cam.isInFirstPerson || cam.photoMode || cam.CinematicCamera || cam.convo) return;
        var root = MeshRoot(ps);
        if (root is null) return;
        if (ThirdPersonLookFor != root.Pointer)
        {
            ThirdPersonLook.Clear();
            HeadThirdPerson = null;
            ThirdPersonLookFor = root.Pointer;
        }
        var pm = Util.Alive(hub) ? hub.playerMovement : null;
        var mh = Util.Alive(pm) ? pm.mariesHead : null;
        if (Util.Alive(mh)) HeadThirdPerson = mh.localPosition;
        for (int i = 0; i < root.childCount; i++) Record(root, root.GetChild(i));
        var head = Util.FindDeep(root, "Marie_Head");
        if (head is not null)
        {
            Record(root, head);
            for (int i = 0; i < head.childCount; i++) Record(root, head.GetChild(i));
        }
    }

    private static void Record(Transform root, Transform t)
    {
        var r = t.GetComponent<Renderer>();
        bool visible = !Util.Alive(r) || (r.enabled && r.shadowCastingMode != ShadowCastingMode.ShadowsOnly);
        ThirdPersonLook[Util.RelPath(root, t)] = (t.gameObject.activeSelf, visible);
    }
}

/// <summary>Warns when the menu key or the sleeve editor key is also one of the game's keys.</summary>
internal static class Keys
{
    private static KeyCode _checked = (KeyCode)(-1), _checkedEditor = (KeyCode)(-1);

    public static void Check()
    {
        Check(Plugin.OpenKey.Value, ref _checked, "Skin menu key", "OpenKey");
        if (Plugin.SleeveEditorOn.Value) Check(Plugin.SleeveEditorKey.Value, ref _checkedEditor, "Sleeve editor key", "SleeveEditorKey");
    }

    private static void Check(KeyCode key, ref KeyCode done, string what, string setting)
    {
        if (key == done || key == KeyCode.None) return;
        try
        {
            var clashes = new List<string>();
            var binds = KeybindManager.binds;
            if (binds != null)
                foreach (var kv in binds)
                    if (kv.Value != null && kv.Value.keyIsConflicting(key)) clashes.Add(kv.Key);
            var axes = KeybindManager.axisBinds;
            if (axes != null)
                foreach (var kv in axes)
                    if (kv.Value != null && kv.Value.keyIsConflicting(key)) clashes.Add(kv.Key);
            if (binds == null && axes == null) return; // not loaded yet: check again later
            done = key;
            if (clashes.Count > 0)
                Plugin.L.LogWarning($"{what} {key} is also the game's '{string.Join("', '", clashes)}' key, so it does both. " +
                                    $"Change [Menu] {setting}, or that key in the game's controls.");
            else
                Plugin.L.LogInfo($"{what}: {key} (not one of the game's keys).");
        }
        catch (Exception e) { Util.Warn("key-check", e); }
    }
}
