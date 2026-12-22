using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace MariesWardrobe;

/// <summary>
/// A skin: one of the game's outfits with some of its textures (and Marie's own) repainted, and/or a model (made in
/// Blender on her skeleton) worn with it, hiding the parts of hers it lists.
/// </summary>
internal sealed class Skin
{
    public string Name, Folder, Base, Author;
    public readonly Dictionary<string, string> Files = new(StringComparer.OrdinalIgnoreCase); // picture name (no extension) -> file
    public string Model;                                                // the model file (.glb / .gltf), or null
    public readonly List<string> Hide = new();                          // her parts hidden while it's worn
    public ModelData ModelData;                                         // the model, made the first time it's needed
    public DateTime Stamp;
    public readonly Dictionary<string, Texture2D> Loaded = new(StringComparer.OrdinalIgnoreCase);
    public readonly Dictionary<IntPtr, Material> Materials = new();  // source material -> this skin's copy (or the source)
    public readonly Dictionary<IntPtr, Material> SourceOf = new();   // this skin's copy -> its source
    public readonly Dictionary<IntPtr, Texture> GameTexture = new(); // one of its pictures -> the game's texture it replaces
    public readonly HashSet<string> Used = new(StringComparer.OrdinalIgnoreCase);
    public bool Reported;

    /// <summary>Frees its pictures and material copies (it must not be worn).</summary>
    public void Unload()
    {
        foreach (var t in Loaded.Values)
            if (Util.Alive(t)) UnityEngine.Object.Destroy(t);
        foreach (var kv in Materials)
            if (Util.Alive(kv.Value) && kv.Value.Pointer != kv.Key) UnityEngine.Object.Destroy(kv.Value);
        Loaded.Clear();
        Materials.Clear();
        SourceOf.Clear();
        GameTexture.Clear();
        Used.Clear();
        ModelData?.Destroy();
        ModelData = null;
    }
}

/// <summary>An entry of the menu's library: one of the game's outfits, or a skin on one.</summary>
internal sealed class Look
{
    public string Name;
    public int Outfit;
    public Skin Skin;
}

/// <summary>
/// What a skin of one outfit may repaint: that outfit's parts (and the parts the game turns on with it by name), and
/// Marie's own body, hair and face; each texture they use has a file name (its own name, made unique), the same as the
/// exported template.
/// </summary>
internal sealed class Scope
{
    public readonly List<Renderer> Renderers = new();
    public readonly HashSet<IntPtr> ArmParts = new();        // her first person arm parts: the camera swaps their materials
    public readonly Dictionary<IntPtr, string> Keys = new(); // texture -> file name (without extension)
    public readonly List<(string key, Texture2D tex, string prop, string part)> Entries = new();
}

/// <summary>
/// Skins: folders in BepInEx\plugins\MariesWardrobe\Skins, each a skin.txt ("name = ...", "base = outfit") and
/// pictures named like the templates' (see SKINS-GUIDE.txt). Wearing one puts its base outfit on and gives the parts
/// copies of their materials with the repainted textures; taking it off puts the game's own materials back. Her first
/// person arm parts get theirs through the camera's own material lists (it swaps them between first and third person).
/// </summary>
internal static class Skins
{
    public static string Dir => Path.Combine(Plugin.Dir, "Skins");
    public static string TemplatesDir => Path.Combine(Plugin.Dir, "Templates");

    public static readonly List<Skin> All = new();
    private static readonly HashSet<string> Warned = new();

    private static void WarnOnce(string key, string text)
    {
        if (Warned.Add(key)) Plugin.L.LogWarning(text);
    }

    // ------------------------------------------------------------------ the folders

    public static void Scan()
    {
        try { Directory.CreateDirectory(Dir); }
        catch (Exception e) { Plugin.L.LogWarning($"Couldn't create {Dir}: {e.Message}"); }
        All.Clear();
        foreach (var dir in Folders())
        {
            var s = Read(dir);
            if (s is not null) All.Add(s);
        }
        if (All.Count > 0)
            Plugin.L.LogInfo($"Skins: {All.Count} found ({string.Join(", ", All.Select(s => $"'{s.Name}' on {s.Base}"))}).");
    }

    /// <summary>Reads the folders again (when the menu opens): changed skins are reloaded. True if anything changed.</summary>
    public static bool Rescan(playerSkins ps)
    {
        bool changed = false, reapply = false;
        var next = new List<Skin>();
        foreach (var dir in Folders())
        {
            var old = All.FirstOrDefault(s => string.Equals(s.Folder, dir, StringComparison.OrdinalIgnoreCase));
            var stamp = Stamp(dir);
            if (old is not null && old.Stamp == stamp)
            {
                next.Add(old);
                continue;
            }
            var s = Read(dir);
            if (old is not null) Retire(old, ref reapply);
            if (s is not null) next.Add(s);
            changed = true;
        }
        foreach (var old in All)
            if (!next.Contains(old) && Directory.Exists(old.Folder) == false)
            {
                Retire(old, ref reapply);
                changed = true;
            }
        All.Clear();
        All.AddRange(next);
        if (changed) Plugin.L.LogInfo($"Skins reloaded: {All.Count} ({string.Join(", ", All.Select(s => $"'{s.Name}' on {s.Base}"))}).");
        if (reapply && Util.Alive(ps)) Outfits.ApplyRemembered(ps, "skin files changed");
        return changed;
    }

    private static void Retire(Skin old, ref bool reapply)
    {
        if (_applied == old)
        {
            Off();
            reapply = true;
        }
        old.Unload();
    }

    private static IEnumerable<string> Folders()
    {
        try
        {
            if (!Directory.Exists(Dir)) return Array.Empty<string>();
            return Directory.GetDirectories(Dir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch { return Array.Empty<string>(); }
    }

    private static DateTime Stamp(string dir)
    {
        var t = DateTime.MinValue;
        try
        {
            foreach (var f in Directory.GetFiles(dir))
            {
                var w = File.GetLastWriteTimeUtc(f);
                if (w > t) t = w;
            }
        }
        catch { }
        return t;
    }

    private static Skin Read(string dir)
    {
        var s = new Skin { Folder = dir, Name = Path.GetFileName(dir) };
        try
        {
            string txt = Path.Combine(dir, "skin.txt");
            if (File.Exists(txt))
                foreach (var raw in File.ReadAllLines(txt))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("//")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line[..eq].Trim().ToLowerInvariant(), v = line[(eq + 1)..].Trim();
                    if (v.Length == 0) continue;
                    if (k == "name") s.Name = v;
                    else if (k == "base") s.Base = v;
                    else if (k == "author") s.Author = v;
                    else if (k == "model") s.Model = Path.Combine(dir, v);
                    else if (k == "hide")
                        foreach (var part in v.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                            if (part.Trim().Length > 0) s.Hide.Add(part.Trim());
                }
            var models = new List<string>();
            foreach (var f in Directory.GetFiles(dir))
            {
                string ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext is ".png" or ".jpg" or ".jpeg") s.Files[Path.GetFileNameWithoutExtension(f)] = f;
                else if (ext is ".glb" or ".gltf") models.Add(f);
            }
            if (s.Model is not null && !File.Exists(s.Model))
            {
                WarnOnce("model:" + s.Model, $"Skin '{s.Name}': its model file '{Path.GetFileName(s.Model)}' isn't in its folder.");
                s.Model = null;
            }
            s.Model ??= models.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            s.Stamp = Stamp(dir);
        }
        catch (Exception e)
        {
            WarnOnce("read:" + dir, $"Skin folder '{Path.GetFileName(dir)}' couldn't be read: {e.Message}");
            return null;
        }
        if (string.IsNullOrWhiteSpace(s.Base))
        {
            WarnOnce("base:" + dir, $"Skin folder '{Path.GetFileName(dir)}': skin.txt has no \"base = <outfit>\" line, so it's left out.");
            return null;
        }
        if (s.Files.Count == 0 && s.Model is null && s.Hide.Count == 0)
            WarnOnce("empty:" + dir, $"Skin '{s.Name}': no pictures (PNG or JPG) or model (.glb) in its folder, so it looks like {s.Base}.");
        return s;
    }

    // ------------------------------------------------------------------ the library

    /// <summary>The game's outfits, then the skins (on outfits she has).</summary>
    public static List<Look> Looks(playerSkins ps)
    {
        var list = new List<Look>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int n = Outfits.Count(ps);
        for (int k = 0; k < n; k++)
        {
            string nm = Outfits.NameOf(ps, k);
            list.Add(new Look { Name = nm, Outfit = k });
            names.Add(nm);
        }
        foreach (var s in All)
        {
            int b = Outfits.IndexOf(ps, s.Base);
            if (b < 0)
            {
                WarnOnce("outfit:" + s.Folder, $"Skin '{s.Name}': its base '{s.Base}' isn't one of Marie's outfits " +
                                               $"({string.Join(", ", list.Select(l => l.Name))}), so it's left out.");
                continue;
            }
            string nm = s.Name;
            if (names.Contains(nm)) nm = $"{s.Name} ({Path.GetFileName(s.Folder)})";
            for (int k = 2; names.Contains(nm); k++) nm = $"{s.Name} {k}";
            names.Add(nm);
            list.Add(new Look { Name = nm, Outfit = b, Skin = s });
        }
        return list;
    }

    public static Look Find(playerSkins ps, string name) =>
        Looks(ps).FirstOrDefault(l => string.Equals(l.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Which entry of <paramref name="looks"/> she wears now (-1: none).</summary>
    public static int WornIndex(playerSkins ps, List<Look> looks)
    {
        bool skinOn = _applied is not null && _appliedFor == Outfits.MeshRoot(ps)?.Pointer && ps.MarieVersion == _appliedOutfit;
        for (int i = 0; i < looks.Count; i++)
            if (skinOn ? looks[i].Skin == _applied : looks[i].Skin is null && looks[i].Outfit == ps.MarieVersion) return i;
        return -1;
    }

    // ------------------------------------------------------------------ what a skin may repaint

    private static readonly Dictionary<(IntPtr root, int outfit), Scope> Scopes = new();
    private static IntPtr _scopesFor;

    public static Scope ScopeOf(playerSkins ps, int outfit)
    {
        var root = Outfits.MeshRoot(ps);
        if (root is null) return new Scope();
        if (_scopesFor != root.Pointer)
        {
            Scopes.Clear();
            _scopesFor = root.Pointer;
        }
        if (Scopes.TryGetValue((root.Pointer, outfit), out var known)) return known;
        var sc = new Scope();
        Scopes[(root.Pointer, outfit)] = sc;

        int n = Outfits.Count(ps);
        var models = new HashSet<IntPtr>();
        var modelNames = new List<string>[n];
        var outfitModels = new List<GameObject>[n];
        for (int k = 0; k < n; k++)
        {
            modelNames[k] = new List<string>();
            outfitModels[k] = new List<GameObject>();
            try
            {
                var m = ps.playModelList[k];
                foreach (var arr in new[] { m.thirdPersonModels, m.firstPersonModels })
                    if (arr is not null)
                        for (int j = 0; j < arr.Length; j++)
                        {
                            var go = arr[j];
                            if (!Util.Alive(go)) continue;
                            models.Add(go.transform.Pointer);
                            if (!string.IsNullOrEmpty(go.name)) modelNames[k].Add(go.name);
                            outfitModels[k].Add(go);
                        }
            }
            catch { }
        }
        var targets = new List<Transform>();
        for (int c = 0; c < root.childCount; c++) targets.Add(root.GetChild(c));
        var head = Util.FindDeep(root, "Marie_Head");
        var headKids = new List<Transform>();
        if (head is not null)
            for (int c = 0; c < head.childCount; c++) headKids.Add(head.GetChild(c));
        targets.AddRange(headKids);
        // The parts the game turns on with an outfit because their names contain one of its model names.
        var matched = new HashSet<IntPtr>();
        var mine = new List<Transform>();
        for (int k = 0; k < n; k++)
            foreach (var t in targets)
            {
                if (models.Contains(t.Pointer) || !modelNames[k].Any(x => t.name.Contains(x))) continue;
                matched.Add(t.Pointer);
                if (k == outfit) mine.Add(t);
            }
        try
        {
            var parts = GameObjects.Instance?.CameraPivot?.armParts;
            if (parts is not null)
                for (int i = 0; i < parts.Length; i++)
                    if (Util.Alive(parts[i])) sc.ArmParts.Add(parts[i].Pointer);
        }
        catch { }

        var seen = new HashSet<IntPtr>();
        void Add(Renderer r)
        {
            if (Util.Alive(r) && !r.name.StartsWith("CSC ", StringComparison.Ordinal) && seen.Add(r.Pointer)) sc.Renderers.Add(r);
        }
        foreach (var go in outfitModels[outfit])
            foreach (var r in go.GetComponentsInChildren<Renderer>(true)) Add(r);
        foreach (var t in mine)
            foreach (var r in t.GetComponentsInChildren<Renderer>(true)) Add(r);
        // Her own body: the parts right under the mesh root (their own renderer: the skeleton's children are other
        // things, like what she carries), then her head's parts.
        for (int c = 0; c < root.childCount; c++)
        {
            var t = root.GetChild(c);
            if (!models.Contains(t.Pointer) && !matched.Contains(t.Pointer)) Add(t.GetComponent<Renderer>());
        }
        foreach (var t in headKids)
            if (!models.Contains(t.Pointer) && !matched.Contains(t.Pointer))
                foreach (var r in t.GetComponentsInChildren<Renderer>(true)) Add(r);

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in sc.Renderers)
        {
            var mats = sc.ArmParts.Contains(r.Pointer) ? (CameraDefaults(r) ?? Original(r)) : Original(r);
            if (mats is null) continue;
            for (int i = 0; i < mats.Length; i++)
            {
                var m = mats[i];
                if (!Util.Alive(m)) continue;
                Il2CppStringArray props;
                try { props = m.GetTexturePropertyNames(); }
                catch { continue; }
                foreach (var prop in props)
                {
                    Texture2D tex = null;
                    try { tex = m.GetTexture(prop)?.TryCast<Texture2D>(); } catch { }
                    if (!Util.Alive(tex) || sc.Keys.ContainsKey(tex.Pointer)) continue;
                    string key = Util.SafeFileName(string.IsNullOrEmpty(tex.name) ? "texture" : tex.name);
                    string unique = key;
                    for (int k = 2; !used.Add(unique); k++) unique = $"{key}~{k}";
                    sc.Keys[tex.Pointer] = unique;
                    sc.Entries.Add((unique, tex, prop, r.name));
                }
            }
        }
        return sc;
    }

    /// <summary>The third person materials the camera keeps for one of her arm parts.</summary>
    private static Il2CppReferenceArray<Material> CameraDefaults(Renderer r)
    {
        try
        {
            var defs = GameObjects.Instance?.CameraPivot?.marieDefMaterials;
            if (defs is null) return null;
            for (int i = 0; i < defs.Length; i++)
            {
                var d = defs[i];
                if (d is not null && Util.Alive(d.assignedRenderer) && d.assignedRenderer.Pointer == r.Pointer) return Unskinned(d.materials);
            }
        }
        catch { }
        return null;
    }

    public static bool IsLinear(string prop)
    {
        string p = prop.ToLowerInvariant();
        return p.Contains("normal") || p.Contains("bump") || p.Contains("mask") || p.Contains("detail") || p.Contains("height") ||
               p.Contains("spec") || p.Contains("metal") || p.Contains("smooth") || p.Contains("rough") || p.Contains("occlusion");
    }

    private static bool IsNormal(string prop)
    {
        string p = prop.ToLowerInvariant();
        return p.Contains("normal") || p.Contains("bump");
    }

    // ------------------------------------------------------------------ repainted materials

    /// <summary>The materials with the skin's pictures in place of the textures it repaints (the same array if none).</summary>
    public static Il2CppReferenceArray<Material> MaterialsFor(Il2CppReferenceArray<Material> src, Skin skin, Scope scope)
    {
        if (src is null || skin is null) return src;
        Il2CppReferenceArray<Material> res = null;
        for (int i = 0; i < src.Length; i++)
        {
            var m = src[i];
            if (!Util.Alive(m)) continue;
            var c = MaterialFor(m, skin, scope);
            if (c.Pointer == m.Pointer) continue;
            if (res is null)
            {
                res = new Il2CppReferenceArray<Material>(src.Length);
                for (int k = 0; k < src.Length; k++) res[k] = src[k];
            }
            res[i] = c;
        }
        return res ?? src;
    }

    private static Material MaterialFor(Material m, Skin skin, Scope scope)
    {
        if (skin.Materials.TryGetValue(m.Pointer, out var known) && Util.Alive(known)) return known;
        Material copy = null;
        try
        {
            foreach (var prop in m.GetTexturePropertyNames())
            {
                Texture tex = null;
                try { tex = m.GetTexture(prop); } catch { }
                if (!Util.Alive(tex) || !scope.Keys.TryGetValue(tex.Pointer, out var key) || !skin.Files.ContainsKey(key)) continue;
                var t = Picture(skin, key, prop, tex);
                if (t is null) continue;
                copy ??= new Material(m) { name = $"{m.name} ({skin.Name})", hideFlags = HideFlags.HideAndDontSave };
                copy.SetTexture(prop, t);
                skin.GameTexture[t.Pointer] = tex;
                skin.Used.Add(key);
            }
        }
        catch (Exception e) { Util.Warn("skin-material", e); }
        var result = copy ?? m;
        skin.Materials[m.Pointer] = result;
        if (copy is not null) skin.SourceOf[copy.Pointer] = m;
        return result;
    }

    /// <summary>One of the skin's pictures as a texture for this texture slot (sampled like the one it replaces).</summary>
    private static Texture2D Picture(Skin skin, string key, string prop, Texture like)
    {
        bool linear = IsLinear(prop);
        string id = key + (linear ? "#linear" : "");
        if (skin.Loaded.TryGetValue(id, out var t)) return Util.Alive(t) ? t : null;
        skin.Loaded[id] = null;
        if (!skin.Files.TryGetValue(key, out var file)) return null;
        byte[] bytes;
        try { bytes = File.ReadAllBytes(file); }
        catch (Exception e)
        {
            WarnOnce("file:" + file, $"Skin '{skin.Name}': {Path.GetFileName(file)} couldn't be read ({e.Message}).");
            return null;
        }
        var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true, linear) { name = $"{skin.Name} {key}", hideFlags = HideFlags.HideAndDontSave };
        bool ok;
        try { ok = ImageConversion.LoadImage(tex, bytes, false); }
        catch { ok = false; }
        if (!ok)
        {
            UnityEngine.Object.Destroy(tex);
            WarnOnce("image:" + file, $"Skin '{skin.Name}': {Path.GetFileName(file)} isn't a picture this mod can read (PNG or JPG).");
            return null;
        }
        if (IsNormal(prop))
        {
            // HDRP reads a normal map's X from R or A: an opaque alpha makes it R.
            var px = tex.GetPixels32();
            for (int i = 0; i < px.Length; i++)
            {
                var c = px[i];
                if (c.a != 255) px[i] = new Color32(c.r, c.g, c.b, 255);
            }
            tex.SetPixels32(px);
        }
        try
        {
            tex.wrapModeU = like.wrapModeU;
            tex.wrapModeV = like.wrapModeV;
            tex.filterMode = like.filterMode;
            tex.anisoLevel = Math.Max(1, like.anisoLevel);
        }
        catch { }
        tex.Apply(true, true);
        if (tex.width != like.width || tex.height != like.height)
            Plugin.L.LogInfo($"Skin '{skin.Name}': {Path.GetFileName(file)} is {tex.width}x{tex.height}, the game's is {like.width}x{like.height} " +
                             "(fine if it's painted on the same layout).");
        skin.Loaded[id] = tex;
        return tex;
    }

    // ------------------------------------------------------------------ on Marie

    private static Skin _applied;
    private static IntPtr _appliedFor;
    private static int _appliedOutfit = -1;

    /// <summary>The renderer's materials without the worn skin's copies.</summary>
    public static Il2CppReferenceArray<Material> Original(Renderer r) => Util.Alive(r) ? Unskinned(r.sharedMaterials) : null;

    /// <summary>The materials with the worn skin's copies swapped back for the game's own.</summary>
    public static Il2CppReferenceArray<Material> Unskinned(Il2CppReferenceArray<Material> cur)
    {
        if (_applied is null || cur is null || _applied.SourceOf.Count == 0) return cur;
        Il2CppReferenceArray<Material> res = null;
        for (int i = 0; i < cur.Length; i++)
        {
            var m = cur[i];
            if (!Util.Alive(m) || !_applied.SourceOf.TryGetValue(m.Pointer, out var src)) continue;
            if (!Util.Alive(src)) src = Remake(m) ?? src;
            if (res is null)
            {
                res = new Il2CppReferenceArray<Material>(cur.Length);
                for (int k = 0; k < cur.Length; k++) res[k] = cur[k];
            }
            res[i] = src;
        }
        return res ?? cur;
    }

    public static bool IsWorn(playerSkins ps, Look look)
    {
        if (ps.MarieVersion != look.Outfit || ps.switchVersion != look.Outfit) return false;
        bool here = _applied is not null && _appliedFor == Outfits.MeshRoot(ps)?.Pointer;
        return look.Skin is null ? !here : here && _applied == look.Skin && _appliedOutfit == look.Outfit;
    }

    /// <summary>Puts a look on: its outfit, then its skin's materials (or the game's own).</summary>
    public static void Put(playerSkins ps, Look look, bool fromMenu)
    {
        if (fromMenu || ps.MarieVersion != look.Outfit || ps.switchVersion != look.Outfit) Outfits.Apply(ps, look.Outfit, fromMenu);
        if (look.Skin is null) Off();
        else if (_applied != look.Skin || _appliedFor != Outfits.MeshRoot(ps)?.Pointer || _appliedOutfit != look.Outfit) On(ps, look.Skin, look.Outfit);
    }

    private static void On(playerSkins ps, Skin skin, int outfit)
    {
        Off();
        var root = Outfits.MeshRoot(ps);
        if (root is null) return;
        var scope = ScopeOf(ps, outfit);
        _applied = skin;
        _appliedFor = root.Pointer;
        _appliedOutfit = outfit;
        Paint(scope, skin);
        FirstPerson.MaterialsChanged();
        try { Models.Wear(ps, skin, outfit); }
        catch (Exception e) { Util.Warn("model-wear", e); }
        if (!skin.Reported)
        {
            skin.Reported = true;
            var unused = skin.Files.Keys.Where(k => !skin.Used.Contains(k)).ToList();
            Plugin.L.LogInfo($"Skin '{skin.Name}' on {Outfits.NameOf(ps, outfit)}: repaints {(skin.Used.Count > 0 ? string.Join(", ", skin.Used) : "nothing")}" +
                             (unused.Count > 0 ? $"; no texture of {Outfits.NameOf(ps, outfit)} or Marie is called {string.Join(", ", unused)} " +
                                                 $"(the names are in Templates\\{Util.SafeFileName(Outfits.NameOf(ps, outfit))}\\_textures.txt)" : "") + ".");
        }
    }

    /// <summary>Takes the worn skin off: the game's own materials back everywhere its copies went.</summary>
    public static void Off()
    {
        if (_applied is null) return;
        try { Models.TakeOff(); }
        catch (Exception e) { Util.Warn("model-off", e); }
        try { CameraOff(); }
        catch (Exception e) { Util.Warn("skin-camera-off", e); }
        var ps = Outfits.Current();
        if (ps is not null && Outfits.MeshRoot(ps)?.Pointer == _appliedFor && _appliedOutfit >= 0) Unpaint(ScopeOf(ps, _appliedOutfit));
        Release();
        _applied = null;
        _appliedFor = IntPtr.Zero;
        _appliedOutfit = -1;
        FirstPerson.MaterialsChanged();
    }

    /// <summary>The skin's materials on its parts, and in the camera's lists.</summary>
    private static void Paint(Scope scope, Skin skin)
    {
        foreach (var r in scope.Renderers)
        {
            if (!Util.Alive(r) || scope.ArmParts.Contains(r.Pointer)) continue;
            var cur = r.sharedMaterials;
            var mats = MaterialsFor(cur, skin, scope);
            if (ReferenceEquals(mats, cur)) continue;
            Keep(cur);
            r.sharedMaterials = mats;
        }
        try { CameraOn(scope, skin); }
        catch (Exception e) { Util.Warn("skin-camera", e); }
    }

    /// <summary>The game's own materials back on the parts (the worn skin's copies swapped for their sources).</summary>
    private static void Unpaint(Scope scope)
    {
        foreach (var r in scope.Renderers)
        {
            if (!Util.Alive(r)) continue;
            var cur = r.sharedMaterials;
            var back = Original(r);
            if (!ReferenceEquals(back, cur)) r.sharedMaterials = back;
        }
    }

    // ------------------------------------------------------------------ keeping the game's materials alive

    // While a skin is worn nothing the engine can see uses the game's materials it replaced: the parts and the camera's
    // lists hold the skin's copies, and the game's own are only held by this mod, which Unity doesn't count. Its
    // clean-up of unused assets (after a level loads) then destroys them, and taking the skin off would put destroyed
    // materials back (magenta, first person arms out of place). So they're marked DontUnloadUnusedAsset while they're
    // swapped out, and any destroyed all the same are made again from the skin's copies (Remake).

    private static readonly Dictionary<IntPtr, (Material mat, HideFlags flags)> Kept = new();

    private static void Keep(Il2CppReferenceArray<Material> mats)
    {
        if (mats is null) return;
        for (int i = 0; i < mats.Length; i++)
        {
            var m = mats[i];
            if (!Util.Alive(m) || Kept.ContainsKey(m.Pointer)) continue;
            var flags = m.hideFlags;
            if ((flags & HideFlags.DontUnloadUnusedAsset) != 0) continue; // the skin's copies, or kept anyway
            Kept[m.Pointer] = (m, flags);
            m.hideFlags = flags | HideFlags.DontUnloadUnusedAsset;
        }
    }

    /// <summary>The game's materials are in use again: Unity may clean them up as usual.</summary>
    private static void Release()
    {
        foreach (var (m, flags) in Kept.Values)
            if (Util.Alive(m)) m.hideFlags = flags;
        Kept.Clear();
    }

    /// <summary>
    /// One of the game's materials that was destroyed anyway, made again from the worn skin's copy of it: the same
    /// shader and settings, with the game's textures back in place of the skin's pictures.
    /// </summary>
    private static Material Remake(Material copy)
    {
        var skin = _applied;
        if (skin is null || !Util.Alive(copy) || !skin.SourceOf.ContainsKey(copy.Pointer)) return null;
        Material m;
        try
        {
            m = new Material(copy);
            string suffix = $" ({skin.Name})";
            string name = copy.name ?? "";
            m.name = name.EndsWith(suffix) ? name[..^suffix.Length] : name;
            m.hideFlags = HideFlags.None;
            foreach (var prop in copy.GetTexturePropertyNames())
            {
                Texture tex = null;
                try { tex = copy.GetTexture(prop); } catch { }
                if (Util.Alive(tex) && skin.GameTexture.TryGetValue(tex.Pointer, out var game) && Util.Alive(game)) m.SetTexture(prop, game);
            }
        }
        catch (Exception e)
        {
            Util.Warn("skin-remake", e);
            return null;
        }
        skin.SourceOf[copy.Pointer] = m;
        // The remade material stands for the destroyed one: it gets the same copy when the skin is worn again.
        foreach (var gone in skin.Materials.Where(kv => kv.Key != copy.Pointer && Util.Alive(kv.Value) && kv.Value.Pointer == copy.Pointer)
                                           .Select(kv => kv.Key).ToList())
            skin.Materials.Remove(gone);
        skin.Materials[m.Pointer] = copy;
        Plugin.L.LogWarning($"The game's material '{m.name}' was destroyed while '{skin.Name}' was worn; made again from the skin's copy.");
        return m;
    }

    /// <summary>The materials with destroyed ones made again from the skin's copies at the same places.</summary>
    private static Il2CppReferenceArray<Material> Remade(Il2CppReferenceArray<Material> orig, Il2CppReferenceArray<Material> copies)
    {
        if (orig is null || copies is null) return orig;
        Il2CppReferenceArray<Material> res = null;
        for (int i = 0; i < orig.Length; i++)
        {
            var o = orig[i];
            if (o is null || Util.Alive(o) || i >= copies.Length) continue; // empty slots stay empty
            var c = copies[i];
            if (!Util.Alive(c) || _applied is null || !_applied.SourceOf.TryGetValue(c.Pointer, out var src)) continue;
            var back = Util.Alive(src) ? src : Remake(c);
            if (back is null) continue;
            if (res is null)
            {
                res = new Il2CppReferenceArray<Material>(orig.Length);
                for (int k = 0; k < orig.Length; k++) res[k] = orig[k];
            }
            res[i] = back;
        }
        return res ?? orig;
    }

    // ------------------------------------------------------------------ the camera's material lists

    // The camera (CameraPivot) keeps materials for some of her parts and puts them on those parts again and again
    // (setMarieInhandMat, the third person ones about every frame): her arm parts (marieDefMaterials and
    // marieFPMaterials: third and first person) and the "third person only" parts (marieTPMaterials: Sneaky's coat, her
    // hair, face, body...). It builds the lists in LoadInNewPlayer. Their entries (ItemInfo.rendererMaterials) are
    // structs stored inside the arrays and the interop only hands out copies of them, so the skin's material arrays are
    // written straight into the arrays' memory, and the game's own are put back when the skin comes off.

    private sealed class CamSwap
    {
        public Il2CppReferenceArray<ItemInfo.rendererMaterials> List; // kept, so the array stays alive
        public int Index, Offset;
        public Il2CppReferenceArray<Material> Original, Swapped;      // kept, so both stay alive
    }

    private static readonly List<CamSwap> CamSwaps = new();
    private static readonly HashSet<IntPtr> CamSwapped = new();
    private static bool _layoutKnown, _layoutBad;
    private static int _elemSize, _offRenderer = -1, _offMaterials = -1, _offCamo = -1, _offTransparent = -1;

    private static IEnumerable<Il2CppReferenceArray<ItemInfo.rendererMaterials>> CameraLists()
    {
        var cam = GameObjects.Instance?.CameraPivot;
        if (!Util.Alive(cam)) yield break;
        yield return cam.marieDefMaterials;
        yield return cam.marieFPMaterials;
        yield return cam.marieTPMaterials;
    }

    /// <summary>Where an entry's fields are in the array: the struct's field offsets, without the object header.</summary>
    private static bool Layout(ItemInfo.rendererMaterials sample)
    {
        if (_layoutKnown) return !_layoutBad;
        _layoutKnown = true;
        try
        {
            var k = IL2CPP.il2cpp_object_get_class(sample.Pointer);
            int Field(string name)
            {
                var f = IL2CPP.il2cpp_class_get_field_from_name(k, name);
                return f == IntPtr.Zero ? -1 : (int)IL2CPP.il2cpp_field_get_offset(f) - 2 * IntPtr.Size;
            }
            uint align = 0;
            _elemSize = k == IntPtr.Zero ? 0 : IL2CPP.il2cpp_class_value_size(k, ref align);
            _offRenderer = Field("assignedRenderer");
            _offMaterials = Field("materials");
            _offCamo = Field("camoMaterials");
            _offTransparent = Field("transparentMaterials");
            int last = Math.Max(Math.Max(_offRenderer, _offMaterials), Math.Max(_offCamo, _offTransparent));
            _layoutBad = k == IntPtr.Zero || _offRenderer < 0 || _offMaterials < 0 || _elemSize < last + IntPtr.Size;
        }
        catch (Exception e)
        {
            Util.Warn("camera-layout", e);
            _layoutBad = true;
        }
        if (_layoutBad) LayoutWarning();
        return !_layoutBad;
    }

    private static void LayoutWarning() =>
        WarnOnce("camera-layout", "The camera's material lists can't be read in this game version: skins don't show on the parts " +
                                  "it handles itself (Sneaky's coat, her hair and face, her first person arms).");

    // An array's elements start after its header (class, monitor, bounds, length), one struct after the other.
    private static unsafe IntPtr* Slot(Il2CppReferenceArray<ItemInfo.rendererMaterials> list, int index, int offset) =>
        (IntPtr*)((byte*)list.Pointer + 4 * IntPtr.Size + (long)index * _elemSize + offset);

    private static Il2CppReferenceArray<Material> FieldOf(ItemInfo.rendererMaterials e, int offset) =>
        offset == _offMaterials ? e.materials :
        offset == _offCamo ? e.camoMaterials :
        offset == _offTransparent ? e.transparentMaterials : null;

    /// <summary>The skin's materials into the camera's entries for the skin's parts (the ones that don't have them yet).</summary>
    private static unsafe void CameraOn(Scope scope, Skin skin)
    {
        if (_layoutBad) return;
        var mine = new HashSet<IntPtr>();
        foreach (var r in scope.Renderers)
            if (Util.Alive(r)) mine.Add(r.Pointer);
        foreach (var list in CameraLists())
        {
            if (list is null) continue;
            for (int i = 0; i < list.Length; i++)
            {
                var e = list[i];
                var r = e?.assignedRenderer;
                if (!Util.Alive(r) || !mine.Contains(r.Pointer)) continue;
                if (!Layout(e)) return;
                if (*Slot(list, i, _offRenderer) != r.Pointer)
                {
                    _layoutBad = true;
                    LayoutWarning();
                    return;
                }
                foreach (int off in new[] { _offMaterials, _offCamo, _offTransparent })
                {
                    if (off < 0) continue;
                    var cur = FieldOf(e, off);
                    if (cur is null || CamSwapped.Contains(cur.Pointer)) continue;
                    var slot = Slot(list, i, off);
                    if (*slot != cur.Pointer) continue;
                    var swapped = MaterialsFor(cur, skin, scope);
                    if (ReferenceEquals(swapped, cur)) continue;
                    Keep(cur);
                    CamSwaps.Add(new CamSwap { List = list, Index = i, Offset = off, Original = cur, Swapped = swapped });
                    CamSwapped.Add(swapped.Pointer);
                    IL2CPP.il2cpp_gc_wbarrier_set_field(list.Pointer, (IntPtr)slot, swapped.Pointer);
                    if (SameSet(r.sharedMaterials, cur)) r.sharedMaterials = swapped;
                }
            }
        }
    }

    /// <summary>The game's own materials back into the camera's entries (where the skin's still are).</summary>
    private static unsafe void CameraOff()
    {
        for (int k = CamSwaps.Count - 1; k >= 0; k--)
        {
            var s = CamSwaps[k];
            try
            {
                if (s.List is null || s.List.WasCollected || s.Index >= s.List.Length) continue;
                var slot = Slot(s.List, s.Index, s.Offset);
                if (*slot != s.Swapped.Pointer) continue;
                var back = Remade(s.Original, s.Swapped);
                s.Original = back; // keeps a remade array alive too
                IL2CPP.il2cpp_gc_wbarrier_set_field(s.List.Pointer, (IntPtr)slot, back.Pointer);
            }
            catch (Exception e) { Util.Warn("skin-camera-off", e); }
        }
        CamSwaps.Clear();
        CamSwapped.Clear();
    }

    /// <summary>The camera is about to build its lists from her parts (LoadInNewPlayer): the game's own materials on them first.</summary>
    public static void BeforeCameraLists()
    {
        if (_applied is null) return;
        try { CameraOff(); }
        catch (Exception e) { Util.Warn("skin-camera-off", e); }
        var ps = Outfits.Current();
        if (ps is not null && Outfits.MeshRoot(ps)?.Pointer == _appliedFor && _appliedOutfit >= 0) Unpaint(ScopeOf(ps, _appliedOutfit));
        Release();
    }

    /// <summary>The camera built its lists: the worn skin on again.</summary>
    public static void AfterCameraLists()
    {
        if (_applied is null) return;
        var ps = Outfits.Current();
        if (ps is null || Outfits.MeshRoot(ps)?.Pointer != _appliedFor || _appliedOutfit < 0) return;
        Paint(ScopeOf(ps, _appliedOutfit), _applied);
        FirstPerson.MaterialsChanged();
        Plugin.L.LogInfo($"Skin '{_applied.Name}' put back on after the camera's new lists: {CamSwaps.Count} entries repainted.");
    }

    /// <summary>Every few frames: entries the camera made anew get the worn skin too.</summary>
    public static void KeepCameraLists()
    {
        if (_applied is null || _layoutBad) return;
        var ps = Outfits.Current();
        if (ps is null || Outfits.MeshRoot(ps)?.Pointer != _appliedFor || ps.MarieVersion != _appliedOutfit) return;
        CameraOn(ScopeOf(ps, _appliedOutfit), _applied);
    }

    private static bool SameSet(Il2CppReferenceArray<Material> a, Il2CppReferenceArray<Material> b)
    {
        if (a is null || b is null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            var x = a[i];
            var y = b[i];
            if (Util.Alive(x) != Util.Alive(y) || (Util.Alive(x) && x.Pointer != y.Pointer)) return false;
        }
        return true;
    }

    /// <summary>Wear a look from the menu, and remember it.</summary>
    public static void Wear(playerSkins ps, Look look)
    {
        Put(ps, look, true);
        Outfits.Remember(look.Name);
        Plugin.L.LogInfo($"Marie now wears '{look.Name}'.");
    }
}
